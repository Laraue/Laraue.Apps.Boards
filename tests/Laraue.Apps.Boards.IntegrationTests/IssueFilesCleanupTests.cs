using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.McpHost.Services;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.WebApiServices.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// Deleting issues - alone, or with their status, epic, space or organization - deletes their files too, so none
/// is left in Storage taking the organization's quota; and files saved before BRD-413 are brought to the same flow.
/// </summary>
[Collection("IntegrationTest")]
public class IssueFilesCleanupTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    [Fact]
    public async Task DeleteIssue_ShouldDeleteFilesOfIssueAndItsComments_Always()
    {
        using var testScope = host.CreateTestScope();
        var (mcpService, authData, spaceKey, _) = await Setup(testScope);
        var issueKey = await mcpService.CreateBacklogIssue(authData, "Content", "Title", spaceKey, null, null, [NotesFile()], CancellationToken.None);
        await mcpService.CreateComment(authData, issueKey, "See the notes", [NotesFile()], CancellationToken.None);
        var referenceIds = await ReferenceIds(testScope);
        Assert.Equal(2, referenceIds.Length);

        await mcpService.DeleteIssue(authData, issueKey, CancellationToken.None);
        await RunSender();

        AssertDeleted(referenceIds);
        Assert.Empty(await testScope.Database.Attachments.ToListAsync());
    }

    [Fact]
    public async Task DeleteIssue_ShouldDeleteFiles_WhenAttachmentCameFromTelegramMessage()
    {
        using var testScope = host.CreateTestScope();
        var (mcpService, authData, spaceKey, _) = await Setup(testScope);
        var issueKey = await mcpService.CreateBacklogIssue(authData, "Content", "Title", spaceKey, null, null, [NotesFile()], CancellationToken.None);
        var attachmentId = await testScope.Database.Attachments.Select(x => x.Id).SingleAsync();
        testScope.Database.TelegramMessages.Add(new TelegramMessage
        {
            ExternalMessageId = 1,
            ExternalChatId = 1,
            AttachmentId = attachmentId,
        });
        await testScope.Database.SaveChangesAsync();

        await mcpService.DeleteIssue(authData, issueKey, CancellationToken.None);

        Assert.Empty(await testScope.Database.Attachments.ToListAsync());
        Assert.Null(await testScope.Database.TelegramMessages.Select(x => x.AttachmentId).SingleAsync());
    }

    [Fact]
    public async Task DeleteSpace_ShouldDeleteFilesOfItsIssues_Always()
    {
        using var testScope = host.CreateTestScope();
        var (mcpService, authData, spaceKey, organization) = await Setup(testScope);
        await mcpService.CreateBacklogIssue(authData, "Content", "Title", spaceKey, null, null, [NotesFile()], CancellationToken.None);
        var referenceIds = await ReferenceIds(testScope);
        Assert.Single(referenceIds);

        await testScope.Services
            .GetRequiredService<ICoreSpacesService>()
            .Delete(organization.GetSpace(0).Id, authData.UserId, CancellationToken.None);
        await RunSender();

        AssertDeleted(referenceIds);
        Assert.Empty(await testScope.Database.Attachments.ToListAsync());
    }

    [Fact]
    public async Task DeleteOrganization_ShouldDeleteFilesOfItsIssues_Always()
    {
        using var testScope = host.CreateTestScope();
        var (mcpService, authData, spaceKey, organization) = await Setup(testScope);
        var issueKey = await mcpService.CreateBacklogIssue(authData, "Content", "Title", spaceKey, null, null, [NotesFile()], CancellationToken.None);
        await mcpService.CreateComment(authData, issueKey, "See the notes", [NotesFile()], CancellationToken.None);
        var referenceIds = await ReferenceIds(testScope);
        Assert.Equal(2, referenceIds.Length);

        await testScope.Services
            .GetRequiredService<ICoreOrganizationsService>()
            .Delete(organization.Id, authData.UserId, CancellationToken.None);
        await RunSender();

        AssertDeleted(referenceIds);
        Assert.Empty(await testScope.Database.Attachments.ToListAsync());
    }

    [Fact]
    public async Task Backfill_ShouldDeleteFilesOfDeletedIssues_WhenTheyWereDeletedBeforeBRD413()
    {
        using var testScope = host.CreateTestScope();
        var (mcpService, authData, spaceKey, _) = await Setup(testScope);
        var issueKey = await mcpService.CreateBacklogIssue(authData, "Content", "Title", spaceKey, null, null, [NotesFile()], CancellationToken.None);
        var referenceIds = await ReferenceIds(testScope);

        // The state an older version left: the issue is deleted, its file isn't.
        var issueId = await testScope.Database.Issues.MaxAsync(x => x.Id);
        await testScope.Database.Issues
            .Where(x => x.Id == issueId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.DeletedAt, DateTime.UtcNow));

        await CreateBackfill().RunOnceAsync(CancellationToken.None);
        await RunSender();

        AssertDeleted(referenceIds);
        Assert.Empty(await testScope.Database.Attachments.ToListAsync());
        Assert.NotNull(issueKey);
    }

    [Fact]
    public async Task Backfill_ShouldMoveTelegramFileToStorage_WhenAttachmentIsOnLiveIssue()
    {
        using var testScope = host.CreateTestScope();
        var (mcpService, authData, spaceKey, _) = await Setup(testScope);
        var issueKey = await mcpService.CreateBacklogIssue(authData, "Content", "Title", spaceKey, null, null, null, CancellationToken.None);
        var issueId = await testScope.Database.Issues.MaxAsync(x => x.Id);

        var attachment = new Attachment
        {
            CreatedAt = DateTime.UtcNow,
            OwnerId = authData.UserId,
            Type = AttachmentType.Document,
            File = new DataAccess.Models.File
            {
                Name = "notes.txt",
                MimeType = "text/plain",
                TelegramFile = new TelegramFile { ExternalFileId = "legacyFileId", ExternalFileUniqueId = "legacyUniqueId" },
            },
        };
        testScope.Database.IssueAttachments.Add(new IssueAttachment { IssueId = issueId, Attachment = attachment });
        await testScope.Database.SaveChangesAsync();

        await CreateBackfill().RunOnceAsync(CancellationToken.None);

        testScope.Database.ChangeTracker.Clear();
        var moved = await testScope.Database.Attachments
            .Where(x => x.Id == attachment.Id)
            .Select(x => new
            {
                x.File!.StorageFile!.ReferenceId,
                x.File.StorageFile.TelegramFileUniqueId,
                HasTelegramFile = x.File.TelegramFile != null,
            })
            .SingleAsync();

        Assert.NotNull(moved.ReferenceId);
        Assert.Equal("legacyUniqueId", moved.TelegramFileUniqueId);
        Assert.False(moved.HasTelegramFile);
        Assert.Empty(await testScope.Database.TelegramFiles.ToListAsync());
        Assert.True(await testScope.Database.StorageReferenceOperations.AnyAsync(
            x => x.ReferenceId == moved.ReferenceId && x.Kind == StorageReferenceOperationKind.Confirm));
        Assert.NotNull(issueKey);
    }

    private TelegramFilesBackfill CreateBackfill()
    {
        return new TelegramFilesBackfill(
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<TelegramFilesBackfill>.Instance);
    }

    private Task RunSender()
    {
        return host.Services.GetRequiredService<StorageReferenceOperationsSender>().RunOnceAsync(CancellationToken.None);
    }

    private void AssertDeleted(IEnumerable<Guid> referenceIds)
    {
        foreach (var referenceId in referenceIds)
            Assert.False(host.StorageClient.References.ContainsKey(referenceId));
    }

    /// <summary>
    /// The references of the files in the organization the test just made: its organization is the newest.
    /// </summary>
    private static async Task<Guid[]> ReferenceIds(WebApiTestHostScope testScope)
    {
        var organizationId = await testScope.Database.Organizations.MaxAsync(x => x.Id);

        return await testScope.Database.IssueAttachments
            .Where(x => x.Issue!.Status!.Epic!.Space!.OrganizationId == organizationId)
            .Select(x => x.Attachment!.File!.StorageFile!.ReferenceId!.Value)
            .Concat(testScope.Database.IssueCommentsAttachments
                .Where(x => x.Comment!.Issue!.Status!.Epic!.Space!.OrganizationId == organizationId)
                .Select(x => x.Attachment!.File!.StorageFile!.ReferenceId!.Value))
            .ToArrayAsync();
    }

    private static async Task<(IIssueMcpService, Laraue.Apps.Boards.Common.OrganizationAuthData, string, Organization)> Setup(
        WebApiTestHostScope testScope)
    {
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org.SetIsPersonal(false));
        var spaceKey = organization.GetSpace(0).Key;

        return (
            IssueMcpServiceTests.CreateIssueMcpService(testScope),
            IssueMcpServiceTests.AuthDataFor(organization.Id, ownerId),
            spaceKey,
            organization);
    }

    private static FileAttachment NotesFile() => new("notes.txt", "text/plain", Convert.ToBase64String("notes"u8.ToArray()));
}
