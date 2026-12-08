using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Core.Exceptions.Web;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// The backlog in MCP (BRD-395): its single status is never picked by id - issues get there through
/// create_backlog_issue/move_to_backlog, and reads don't show that status.
/// </summary>
[Collection("IntegrationTest")]
public class IssueMcpServiceBacklogTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    [Fact]
    public async Task CreateBacklogIssue_ShouldCreateIssueInBacklog_WhenSpaceExists()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, s => s.AddEpic(ownerId)));
        var space = organization.GetSpace(1);

        var issueKey = await IssueMcpServiceTests.CreateIssueMcpService(testScope).CreateBacklogIssue(
            IssueMcpServiceTests.AuthDataFor(organization.Id, ownerId),
            "Content",
            "Title",
            space.Key,
            null,
            null,
            null,
            CancellationToken.None);

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueKey);
        Assert.NotNull(issue);
        Assert.Equal(organization.GetStatus(1, 0, 0).Id, issue.StatusId);
    }

    [Fact]
    public async Task CreateBacklogIssue_ShouldThrowNotFound_WhenSpaceDoesNotExist()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        var exception = await Assert.ThrowsAsync<NotFoundException>(() => IssueMcpServiceTests
            .CreateIssueMcpService(testScope)
            .CreateBacklogIssue(
                IssueMcpServiceTests.AuthDataFor(organization.Id, ownerId),
                "Content",
                "Title",
                "NOPE",
                null,
                null,
                null,
                CancellationToken.None));

        Assert.Equal("Space: NOPE is not found", exception.Message);
    }

    [Fact]
    public async Task CreateIssue_ShouldThrowNotFound_WhenStatusIsBacklog()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);
        var backlogStatusId = organization.GetStatus(0, 0, 0).Id;

        var exception = await Assert.ThrowsAsync<NotFoundException>(() => IssueMcpServiceTests
            .CreateIssueMcpService(testScope)
            .CreateIssue(
                IssueMcpServiceTests.AuthDataFor(organization.Id, ownerId),
                "Content",
                "Title",
                backlogStatusId,
                null,
                null,
                null,
                CancellationToken.None));

        Assert.Equal($"Status: {backlogStatusId} is not found", exception.Message);
        Assert.False(await testScope.Database.Issues.AnyAsync());
    }

    [Fact]
    public async Task EditIssueStatus_ShouldThrowNotFound_WhenStatusIsBacklog()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId, e => e
                    .AddStatus(b => b.WithName("In Progress"))
                    .AddIssue(ownerId, 1))));
        var issueData = organization.GetIssueData(1, 1, 1, 0);
        var backlogStatusId = organization.GetStatus(1, 0, 0).Id;

        var exception = await Assert.ThrowsAsync<NotFoundException>(() => IssueMcpServiceTests
            .CreateIssueMcpService(testScope)
            .EditIssueStatus(
                IssueMcpServiceTests.AuthDataFor(organization.Id, ownerId),
                issueData.Key,
                backlogStatusId,
                comment: null,
                CancellationToken.None));

        Assert.Equal($"Status: {backlogStatusId} is not found", exception.Message);
    }

    [Fact]
    public async Task MoveToBacklog_ShouldMoveIssueToBacklogAndPostComment_WhenIssueIsOnBoard()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId, e => e
                    .AddStatus(b => b.WithName("In Progress"))
                    .AddIssue(ownerId, 1))));
        var issueData = organization.GetIssueData(1, 1, 1, 0);

        await IssueMcpServiceTests.CreateIssueMcpService(testScope).MoveToBacklog(
            IssueMcpServiceTests.AuthDataFor(organization.Id, ownerId),
            issueData.Key,
            organization.GetSpace(1).Key,
            "Not now",
            CancellationToken.None);

        var issue = await testScope.Database.Issues
            .AsNoTracking()
            .SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.Equal(organization.GetStatus(1, 0, 0).Id, issue.StatusId);
        var comment = await testScope.Database.IssueComments.SingleAsyncEF(x => x.IssueId == issueData.Issue.Id);
        Assert.Equal("Not now", comment.Text);
    }

    [Fact]
    public async Task MoveToBacklog_ShouldReturnNewKey_WhenIssueMovesToAnotherSpace()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId, e => e
                    .AddIssue(ownerId, 0)))
            .AddSpace(ownerId, "OTH"));
        var targetSpaceKey = organization.GetSpace(2).Key;

        var reference = await IssueMcpServiceTests.CreateIssueMcpService(testScope).MoveToBacklog(
            IssueMcpServiceTests.AuthDataFor(organization.Id, ownerId),
            organization.GetIssueData(1, 1, 0, 0).Key,
            targetSpaceKey,
            null,
            CancellationToken.None);

        Assert.StartsWith($"{targetSpaceKey}-", reference.IssueKey);
        Assert.EndsWith($"/issues/{reference.IssueKey}", reference.Url);
    }

    [Fact]
    public async Task ListIssues_ShouldNotMatchBacklogStatus_WhenFilteredByItsId()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId));
        var authData = IssueMcpServiceTests.AuthDataFor(organization.Id, ownerId);
        var service = IssueMcpServiceTests.CreateIssueMcpService(testScope);

        var byStatus = await service.ListIssues(
            authData, null, null, organization.GetStatus(0, 0, 0).Id, null, null, false, null, null, CancellationToken.None);
        var byEpic = await service.ListIssues(
            authData, null, organization.GetEpic(0, 0).Id, null, null, null, false, null, null, CancellationToken.None);

        Assert.Empty(byStatus.Issues);
        var issue = Assert.Single(byEpic.Issues);
        Assert.Null(issue.Status);
    }
}
