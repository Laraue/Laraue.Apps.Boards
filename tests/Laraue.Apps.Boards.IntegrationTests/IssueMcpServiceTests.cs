using Laraue.Apps.Boards.Services.Storage;
using System.Security.Claims;
using System.Text;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.McpHost.Services;
using Laraue.Apps.Boards.McpHost.Tools;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Attributes;
using Laraue.Apps.Boards.Services.Backlog;
using Laraue.Apps.Boards.Services.Members;
using Laraue.Apps.Boards.Services.History;
using Laraue.Apps.Boards.Services.Links;
using Laraue.Apps.Boards.Services.Sources;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.Exceptions.Web;
using LinqToDB.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// Exercises <see cref="IssueMcpService"/> directly, bypassing the actual MCP HTTP/SSE transport -
/// there's no permission/mutation logic here that isn't already covered by
/// <see cref="IAccessService"/>/<c>ICoreIssuesService</c> themselves, so this only needs to confirm
/// the service wires the caller's identity and those checks together correctly.
/// <see cref="Laraue.Apps.Boards.McpHost.Tools.IssueTools"/> itself is a thin MCP adapter with
/// nothing left to test beyond "does it call this service" - the same reason a controller doesn't
/// usually get its own dedicated tests separate from the service it calls into. The exception is
/// <c>get_attachment</c>, which builds the MCP content block itself (encoding the file to base64).
/// </summary>
[Collection("IntegrationTest")]
public class IssueMcpServiceTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    // Mirrors IssueMcpService's own MaxResults - the page size returned per ListIssues call.
    private const int IssuesPerPage = 50;

    private const string WebAppUrl = "https://boards.example.com";

    internal static IIssueMcpService CreateIssueMcpService(WebApiTestHostScope testScope)
    {
        return new IssueMcpService(
            testScope.Database,
            testScope.Services.GetRequiredService<IAccessService>(),
            testScope.Services.GetRequiredService<ICoreIssuesService>(),
            testScope.Services.GetRequiredService<ICoreSpacesService>(),
            testScope.Services.GetRequiredService<ICoreIssueAttributesService>(),
            testScope.Services.GetRequiredService<ICoreFilesService>(),
            testScope.Services.GetRequiredService<IStorageFilesService>(),
            testScope.Services.GetRequiredService<IStorageReferenceOutbox>(),
            testScope.Services.GetRequiredService<IDateTimeProvider>(),
            new IssueUrlBuilder(Options.Create(new WebAppOptions { Url = WebAppUrl })),
            new OrganizationHistoryReader(testScope.Database, new MemberProfileReader(testScope.Database)),
            new IssueLinksReader(testScope.Database),
            new IssueSourceReader(testScope.Database, new MemberProfileReader(testScope.Database)),
            testScope.Services.GetRequiredService<ICoreIssueLinksService>(),
            new MemberProfileReader(testScope.Database),
            testScope.Services.GetRequiredService<IAttributeSettingsReader>(),
            new BacklogStatusReader(testScope.Database));
    }

    internal static OrganizationAuthData AuthDataFor(long organizationId, Guid userId, Guid? apiKeyId = null)
    {
        return new OrganizationAuthData { OrganizationId = organizationId, UserId = userId, ApiKeyId = apiKeyId };
    }

    /// <summary>
    /// What <see cref="IssueTools"/> reads the caller from - the same claims the API key scheme sets.
    /// </summary>
    private static IHttpContextAccessor HttpContextAccessorFor(OrganizationAuthData authData)
    {
        var identity = new ClaimsIdentity([
            new Claim("orgId", authData.OrganizationId.ToString()),
            new Claim("id", authData.UserId.ToString()),
        ]);

        return new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
    }

    [Fact]
    public async Task ListIssues_ShouldOnlyReturnAccessibleIssues_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId)
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var expectedStatus = organization.GetStatus(0, 0, 0);
        var ownerDisplayName = await testScope.Database.OrganizationUsers
            .Where(x => x.OrganizationId == organization.Id && x.UserId == ownerId)
            .Select(x => x.DisplayName)
            .SingleAsyncEF();

        var issueMcpService = CreateIssueMcpService(testScope);

        var ownerIssues = await issueMcpService.ListIssues(
            AuthDataFor(organization.Id, ownerId), null, null, null, null, null, false, null, null, CancellationToken.None);
        var memberIssues = await issueMcpService.ListIssues(
            AuthDataFor(organization.Id, memberId), null, null, null, null, null, false, null, null, CancellationToken.None);

        var issue = Assert.Single(ownerIssues.Issues);
        Assert.Equal(issueData.Key, issue.Key);
        Assert.Equal("Title", issue.Title);
        // The issue is in the backlog, whose status isn't shown (BRD-395).
        Assert.Null(issue.Status);
        Assert.Equal((int)expectedStatus.Category, issue.StatusCategoryId);
        Assert.Equal(ownerDisplayName, issue.Assignee);
        Assert.False(ownerIssues.HasNextPage);
        Assert.Empty(memberIssues.Issues);
    }

    [Fact]
    public async Task GetMe_ShouldReturnUserAndOrganization_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser(user => user.DisplayName = "Ada");
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x => x.CanRead = true)));
        var organizationName = await testScope.Database.Organizations
            .Where(x => x.Id == organization.Id)
            .Select(x => x.Name)
            .SingleAsync();

        var meInfo = await CreateIssueMcpService(testScope).GetMe(
            AuthDataFor(organization.Id, memberId), CancellationToken.None);

        Assert.Equal(new MeUser(memberId, "Ada"), meInfo.User);
        Assert.Equal(new MeOrganization(organization.Id, organizationName, false), meInfo.Organization);
    }

    [Fact]
    public async Task ListIssues_ShouldReturnIssueWebUrl_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;

        var page = await CreateIssueMcpService(testScope).ListIssues(
            AuthDataFor(organization.Id, ownerId), null, null, null, null, null, false, null, null, CancellationToken.None);

        var issue = Assert.Single(page.Issues);
        Assert.Equal(await ExpectedIssueUrlAsync(testScope, organization.Id, issueKey), issue.Url);
    }

    [Fact]
    public async Task GetIssue_ShouldReturnIssueWebUrl_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;

        var issue = await CreateIssueMcpService(testScope).GetIssue(
            AuthDataFor(organization.Id, ownerId), issueKey, CancellationToken.None);

        Assert.Equal(await ExpectedIssueUrlAsync(testScope, organization.Id, issueKey), issue.Url);
    }

    [Fact]
    public async Task GetIssue_ShouldReturnStatusAndEpicIds_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId, e => e
                    .AddStatus(b => b.WithName("In Progress"))
                    .AddIssue(ownerId, 1))));
        var issueKey = organization.GetIssueData(1, 1, 1, 0).Key;

        var issue = await CreateIssueMcpService(testScope).GetIssue(
            AuthDataFor(organization.Id, ownerId), issueKey, CancellationToken.None);

        Assert.Equal(organization.GetStatus(1, 1, 1).Id, issue.StatusId);
        Assert.Equal("In Progress", issue.Status);
        Assert.Equal(organization.GetEpic(1, 1).Id, issue.EpicId);
    }

    [Fact]
    public async Task GetIssue_ShouldReturnNoStatus_WhenIssueIsInBacklog()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;

        var issue = await CreateIssueMcpService(testScope).GetIssue(
            AuthDataFor(organization.Id, ownerId), issueKey, CancellationToken.None);

        Assert.Null(issue.Status);
        Assert.Null(issue.StatusId);
        Assert.Equal(organization.GetEpic(0, 0).Id, issue.EpicId);
    }

    private static async Task<string> ExpectedIssueUrlAsync(
        WebApiTestHostScope testScope,
        long organizationId,
        string issueKey)
    {
        var organization = await testScope.Database.Organizations.SingleAsync(x => x.Id == organizationId);

        return $"{WebAppUrl}/organizations/{organization.Slug}-{organization.SlugPostfix}/issues/{issueKey}";
    }

    [Fact]
    public async Task ListIssues_ShouldApplyFilters_WhenGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var otherAssignee = await testScope.CreateUser(u => u.DisplayName = "other_assignee");
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            // A space added via AddSpace auto-gets an implicit "Backlog" epic at index 0 and,
            // within every epic in it, an implicit default status at index 0 - so this test's own
            // explicit epic/status land at index 1.
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("In Progress"))
                    .AddIssue(ownerId, 1, issue => issue.WithContent("Target"))
                    .AddIssue(ownerId, 0, issue => issue.WithContent("Wrong status"))))
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Wrong space")));

        var targetIssueData = organization.GetIssueData(1, 1, 1, 0);
        await testScope.Database.Issues
            .Where(x => x.Id == targetIssueData.Issue.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.AssigneeId, otherAssignee));

        var wrongStatusIssueKey = organization.GetIssueData(1, 1, 0, 0).Key;
        var inProgressStatusId = organization.GetStatus(1, 1, 1).Id;

        var issueMcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        var bySpace = await issueMcpService.ListIssues(
            authData, organization.GetSpace(1).Key, null, null, null, null, false, null, null, CancellationToken.None);
        var byStatus = await issueMcpService.ListIssues(
            authData, null, null, inProgressStatusId, null, null, false, null, null, CancellationToken.None);
        var byAssignee = await issueMcpService.ListIssues(
            authData, null, null, null, null, otherAssignee, false, null, null, CancellationToken.None);

        Assert.Equal(
            new HashSet<string> { targetIssueData.Key, wrongStatusIssueKey },
            bySpace.Issues.Select(x => x.Key).ToHashSet());
        Assert.Equal(targetIssueData.Key, Assert.Single(byStatus.Issues).Key);
        Assert.Equal(targetIssueData.Key, Assert.Single(byAssignee.Issues).Key);
    }

    [Fact]
    public async Task ListIssues_ShouldFilterByEpic_WhenEpicIdGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddIssue(ownerId, 0, issue => issue.WithContent("Target")))
                .AddEpic(ownerId, epic => epic
                    .AddIssue(ownerId, 0, issue => issue.WithContent("Other epic")))));

        var targetIssueKey = organization.GetIssueData(1, 1, 0, 0).Key;

        var result = await CreateIssueMcpService(testScope).ListIssues(
            AuthDataFor(organization.Id, ownerId),
            null,
            organization.GetEpic(1, 1).Id,
            null,
            null,
            null,
            false,
            null,
            null,
            CancellationToken.None);

        Assert.Equal(targetIssueKey, Assert.Single(result.Issues).Key);
    }

    [Fact]
    public async Task ListIssues_ShouldFilterByStatusCategory_WhenStatusCategoryIdGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        // Statuses with different names in two epics share the category the filter looks for.
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("Done").WithCategory(StatusCategory.Completed))
                    .AddIssue(ownerId, 0, issue => issue.WithContent("Not started"))
                    .AddIssue(ownerId, 1, issue => issue.WithContent("Done in epic 1")))
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("Shipped").WithCategory(StatusCategory.Completed))
                    .AddIssue(ownerId, 1, issue => issue.WithContent("Shipped in epic 2")))));

        var result = await CreateIssueMcpService(testScope).ListIssues(
            AuthDataFor(organization.Id, ownerId),
            null,
            null,
            null,
            (int)StatusCategory.Completed,
            null,
            false,
            null,
            null,
            CancellationToken.None);

        Assert.Equal(
            new HashSet<string> { organization.GetIssueData(1, 1, 1, 0).Key, organization.GetIssueData(1, 2, 1, 0).Key },
            result.Issues.Select(x => x.Key).ToHashSet());
        Assert.All(result.Issues, x => Assert.Equal("Completed", x.StatusCategory));
        Assert.All(result.Issues, x => Assert.Equal(2, x.StatusCategoryId));
    }

    [Fact]
    public async Task ListIssues_ShouldReturnOnlyReviewIssues_WhenReviewStatusCategoryIdGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("In Progress").WithCategory(StatusCategory.InProgress))
                    .AddStatus(s => s.WithName("Review").WithCategory(StatusCategory.Review))
                    .AddStatus(s => s.WithName("Done").WithCategory(StatusCategory.Completed))
                    .AddIssue(ownerId, 1, issue => issue.WithContent("Being worked on"))
                    .AddIssue(ownerId, 2, issue => issue.WithContent("Waiting for review"))
                    .AddIssue(ownerId, 3, issue => issue.WithContent("Done")))));

        var result = await CreateIssueMcpService(testScope).ListIssues(
            AuthDataFor(organization.Id, ownerId),
            null,
            null,
            null,
            (int)StatusCategory.Review,
            null,
            false,
            null,
            null,
            CancellationToken.None);

        var issue = Assert.Single(result.Issues);
        Assert.Equal(organization.GetIssueData(1, 1, 2, 0).Key, issue.Key);
        Assert.Equal(3, issue.StatusCategoryId);
        Assert.Equal("Review", issue.StatusCategory);
    }

    [Fact]
    public async Task ListIssues_ShouldThrowBadRequest_WhenStatusCategoryIdIsUnknown()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        await Assert.ThrowsAsync<BadRequestException>(() => CreateIssueMcpService(testScope).ListIssues(
            AuthDataFor(organization.Id, ownerId),
            null,
            null,
            null,
            4,
            null,
            false,
            null,
            null,
            CancellationToken.None));
    }

    [Fact]
    public async Task GetIssue_ShouldReturnStatusCategory_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("Review").WithCategory(StatusCategory.InProgress))
                    .AddIssue(ownerId, 1, issue => issue.WithContent("Under review")))));

        var issue = await CreateIssueMcpService(testScope).GetIssue(
            AuthDataFor(organization.Id, ownerId),
            organization.GetIssueData(1, 1, 1, 0).Key,
            CancellationToken.None);

        Assert.Equal(1, issue.StatusCategoryId);
        Assert.Equal("InProgress", issue.StatusCategory);
    }

    [Fact]
    public async Task ListIssues_ShouldPaginate_WhenMoreIssuesExistThanOnePage()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org =>
        {
            for (var i = 0; i < IssuesPerPage + 1; i++)
                org.AddIssueToDefaultStatus(ownerId, issue => issue.WithContent($"Issue {i}"));
        });

        var issueMcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        var firstPage = await issueMcpService.ListIssues(authData, null, null, null, null, null, false, null, null, CancellationToken.None);
        var secondPage = await issueMcpService.ListIssues(authData, null, null, null, null, null, false, 1, null, CancellationToken.None);

        Assert.Equal(IssuesPerPage, firstPage.Issues.Count);
        Assert.True(firstPage.HasNextPage);
        Assert.Equal(0, firstPage.Page);

        Assert.Single(secondPage.Issues);
        Assert.False(secondPage.HasNextPage);
        Assert.Equal(1, secondPage.Page);

        Assert.Empty(firstPage.Issues.Select(x => x.Key).Intersect(secondPage.Issues.Select(x => x.Key)));
    }

    [Fact]
    public async Task ListIssues_ShouldRespectCount_WhenGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org =>
        {
            for (var i = 0; i < 5; i++)
                org.AddIssueToDefaultStatus(ownerId, issue => issue.WithContent($"Issue {i}"));
        });

        var issueMcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        var firstPage = await issueMcpService.ListIssues(authData, null, null, null, null, null, false, null, 2, CancellationToken.None);
        var secondPage = await issueMcpService.ListIssues(authData, null, null, null, null, null, false, 1, 2, CancellationToken.None);
        var clampedPage = await issueMcpService.ListIssues(authData, null, null, null, null, null, false, null, 1000, CancellationToken.None);

        Assert.Equal(2, firstPage.Issues.Count);
        Assert.True(firstPage.HasNextPage);

        Assert.Equal(2, secondPage.Issues.Count);
        Assert.True(secondPage.HasNextPage);

        Assert.Equal(5, clampedPage.Issues.Count);
    }

    [Fact]
    public async Task GetIssue_ShouldReturnContentAndCommentCount_WhenAccessible()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue
                .WithContent("Fix the thing")
                .AddComment(ownerId, "First comment")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var expectedStatus = organization.GetStatus(0, 0, 0);
        var ownerDisplayName = await testScope.Database.OrganizationUsers
            .Where(x => x.OrganizationId == organization.Id && x.UserId == ownerId)
            .Select(x => x.DisplayName)
            .SingleAsyncEF();

        var detail = await CreateIssueMcpService(testScope)
            .GetIssue(AuthDataFor(organization.Id, ownerId), issueData.Key, CancellationToken.None);

        Assert.Equal(issueData.Key, detail.Key);
        Assert.Equal("Fix the thing", detail.Description);
        // The issue is in the backlog, whose status isn't shown (BRD-395).
        Assert.Null(detail.Status);
        Assert.Equal((int)expectedStatus.Category, detail.StatusCategoryId);
        Assert.Equal(ownerDisplayName, detail.Assignee);
        Assert.Equal(issueData.Issue.CreatedAt, detail.CreatedAt, new TimeSpan(10));
        Assert.Equal(issueData.Issue.UpdatedAt, detail.UpdatedAt, new TimeSpan(10));
        Assert.Equal(1, detail.CommentCount);
    }

    [Fact]
    public async Task GetIssueHistory_ShouldDescribeChangesNewestFirst_WhenAccessible()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser(user => user.DisplayName = "Ada");
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;
        var apiKey = await testScope.Services.GetRequiredService<ICoreApiKeysService>()
            .CreateAsync(organization.Id, ownerId, "Claude", CancellationToken.None);
        var authData = AuthDataFor(organization.Id, ownerId, apiKey.Id);
        var mcpService = CreateIssueMcpService(testScope);
        await mcpService.EditIssue(authData, issueKey, "Fix the thing properly", "Title", null, null, null, null, CancellationToken.None);
        await mcpService.CreateComment(authData, issueKey, "Done", null, CancellationToken.None);

        var history = await mcpService.GetIssueHistory(authData, issueKey, null, null, CancellationToken.None);

        Assert.False(history.HasNextPage);
        Assert.Collection(
            history.Entries,
            comment =>
            {
                Assert.Equal("comment", comment.Entity);
                Assert.Equal("create", comment.Action);
                Assert.Equal(["content: \"Done\""], comment.Changes);
            },
            edit =>
            {
                Assert.Equal("issue", edit.Entity);
                Assert.Equal("update", edit.Action);
                Assert.Equal("Ada", edit.Author);
                Assert.Equal("Claude", edit.ApiKeyName);
                Assert.Equal(["content: \"Fix the thing\" -> \"Fix the thing properly\""], edit.Changes);
            });
    }

    [Fact]
    public async Task GetIssueHistory_ShouldDescribeTitleChange_WhenTitleWasSet()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Body").WithTitle("Fix the thing")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var authData = AuthDataFor(organization.Id, ownerId, apiKeyId: null);

        await using (var transaction = await testScope.Database.Database.BeginTransactionAsync())
        {
            var update = new IssueUpdateRequest().SetTitle("Custom title");
            await testScope.Services.GetRequiredService<ICoreIssuesService>()
                .Update(issueData.Issue.Id, new Actor(ownerId, null), update, CancellationToken.None);
            await transaction.CommitAsync();
        }

        var history = await CreateIssueMcpService(testScope)
            .GetIssueHistory(authData, issueData.Key, null, null, CancellationToken.None);

        var entry = Assert.Single(history.Entries);
        Assert.Equal(["title: \"Fix the thing\" -> \"Custom title\""], entry.Changes);
    }

    [Fact]
    public async Task GetIssueHistory_ShouldPaginate_WhenCountIsGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;
        var authData = AuthDataFor(organization.Id, ownerId);
        var mcpService = CreateIssueMcpService(testScope);
        await mcpService.CreateComment(authData, issueKey, "First", null, CancellationToken.None);
        await mcpService.CreateComment(authData, issueKey, "Second", null, CancellationToken.None);

        var firstPage = await mcpService.GetIssueHistory(authData, issueKey, null, 1, CancellationToken.None);
        var secondPage = await mcpService.GetIssueHistory(authData, issueKey, 1, 1, CancellationToken.None);

        Assert.Equal(["content: \"Second\""], Assert.Single(firstPage.Entries).Changes);
        Assert.True(firstPage.HasNextPage);
        Assert.Equal(["content: \"First\""], Assert.Single(secondPage.Entries).Changes);
    }

    [Fact]
    public async Task GetIssueHistory_ShouldThrowNotFound_WhenCallerCannotReadIssue()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, _ => { })
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).GetIssueHistory(
            AuthDataFor(organization.Id, memberId), issueKey, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task ListIssueComments_ShouldReturnCommentsOldestFirst_WhenAccessible()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue
                .WithContent("Fix the thing")
                .AddComment(ownerId, "First comment")
                .AddComment(ownerId, "Second comment")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var expectedComment = issueData.Issue.IssueComments!.OrderBy(x => x.Id).First();
        var ownerDisplayName = await testScope.Database.OrganizationUsers
            .Where(x => x.OrganizationId == organization.Id && x.UserId == ownerId)
            .Select(x => x.DisplayName)
            .SingleAsyncEF();

        var page = await CreateIssueMcpService(testScope).ListIssueComments(
            AuthDataFor(organization.Id, ownerId), issueData.Key, null, null, CancellationToken.None);

        Assert.Equal(["First comment", "Second comment"], page.Comments.Select(x => x.Text));
        Assert.False(page.HasNextPage);
        var comment = page.Comments[0];
        Assert.Equal(expectedComment.Id, comment.Id);
        Assert.Equal(ownerDisplayName, comment.Author);
        Assert.Equal(expectedComment.CreatedAt, comment.CreatedAt, new TimeSpan(10));
        Assert.Equal(expectedComment.UpdatedAt, comment.UpdatedAt, new TimeSpan(10));
        Assert.Empty(comment.Attachments);
    }

    [Fact]
    public async Task ListIssueComments_ShouldPaginate_WhenCountIsGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue
                .WithContent("Fix the thing")
                .AddComment(ownerId, "First comment")
                .AddComment(ownerId, "Second comment")
                .AddComment(ownerId, "Third comment")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        var firstPage = await mcpService.ListIssueComments(authData, issueKey, null, 2, CancellationToken.None);
        var secondPage = await mcpService.ListIssueComments(authData, issueKey, 1, 2, CancellationToken.None);

        Assert.Equal(["First comment", "Second comment"], firstPage.Comments.Select(x => x.Text));
        Assert.True(firstPage.HasNextPage);
        Assert.Equal(["Third comment"], secondPage.Comments.Select(x => x.Text));
        Assert.False(secondPage.HasNextPage);
    }

    [Fact]
    public async Task ListIssueComments_ShouldThrowNotFound_WhenCallerCannotReadIssue()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, _ => { })
            .AddIssueToDefaultStatus(ownerId, issue => issue
                .WithContent("Fix the thing")
                .AddComment(ownerId, "First comment")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).ListIssueComments(
            AuthDataFor(organization.Id, memberId), issueKey, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task GetAttachmentContent_ShouldReturnCommentAttachment_WhenListedOnComment()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var mediaInfo = await testScope.Services.GetRequiredService<IStorageFilesService>().Upload(
            organization.Id, "photo.png", AttachmentFileTypes.Png, Convert.FromBase64String(SampleImageBase64()), CancellationToken.None);
        await using (var transaction = await testScope.Database.Database.BeginTransactionAsync())
        {
            await testScope.Services.GetRequiredService<ICoreIssuesService>().AddComment(
                issueData.Issue.Id, ownerId, "See the photo", [mediaInfo], CancellationToken.None);
            await transaction.CommitAsync();
        }
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);
        var comments = await mcpService.ListIssueComments(authData, issueData.Key, null, null, CancellationToken.None);
        var attachment = Assert.Single(Assert.Single(comments.Comments).Attachments);

        var content = await mcpService.GetAttachmentContent(attachment.Id, CancellationToken.None);

        await using var stream = content.Content;
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream);
        Assert.Equal("photo.png", attachment.FileName);
        Assert.Equal("image/png", content.MimeType);
        Assert.NotEmpty(memoryStream.ToArray());
    }

    [Fact]
    public async Task EditIssueStatus_ShouldUpdateStatus_WhenCallerCanUpdateIssues()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("In Progress"))
                    .AddIssue(ownerId, 0, issue => issue.WithContent("Fix the thing")))));

        // A space added via AddSpace (unlike the org's own default space) auto-gets an implicit
        // "Backlog" epic at index 0 and, within every epic in it, an implicit default status at
        // index 0 - so this test's own explicit epic/status land at index 1, not 0.
        var issueData = organization.GetIssueData(1, 1, 0, 0);
        var targetStatus = organization.GetStatus(1, 1, 1);

        await CreateIssueMcpService(testScope).EditIssueStatus(
            AuthDataFor(organization.Id, ownerId), issueData.Key, targetStatus.Id, comment: null, CancellationToken.None);

        var updatedIssue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.Equal(targetStatus.Id, updatedIssue.StatusId);
    }

    [Fact]
    public async Task EditIssueStatus_ShouldRecordApiKeyIdOnHistory_WhenCallerAuthenticatedWithApiKey()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("In Progress"))
                    .AddIssue(ownerId, 0, issue => issue.WithContent("Fix the thing")))));

        var issueData = organization.GetIssueData(1, 1, 0, 0);
        var targetStatus = organization.GetStatus(1, 1, 1);

        var apiKeysService = testScope.Services.GetRequiredService<ICoreApiKeysService>();
        var apiKey = await apiKeysService.CreateAsync(organization.Id, ownerId, "Claude MCP", CancellationToken.None);

        await CreateIssueMcpService(testScope).EditIssueStatus(
            AuthDataFor(organization.Id, ownerId, apiKey.Id), issueData.Key, targetStatus.Id, comment: null, CancellationToken.None);

        var log = await testScope.Database.OrganizationLogs.SingleAsyncEF(x =>
            x.EntityType == LogEntityType.Issue && x.EntityId == issueData.Issue.Id);
        Assert.Equal(apiKey.Id, log.ApiKeyId);
    }

    [Fact]
    public async Task EditIssueStatus_ShouldThrow_WhenCallerLacksUpdatePermission()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x => x.CanRead = true))
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("In Progress"))
                    .AddIssue(ownerId, 0, issue => issue.WithContent("Fix the thing")))));

        var issueData = organization.GetIssueData(1, 1, 0, 0);
        var targetStatusId = organization.GetStatus(1, 1, 1).Id;

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateIssueMcpService(testScope).EditIssueStatus(
            AuthDataFor(organization.Id, memberId), issueData.Key, targetStatusId, comment: null, CancellationToken.None));
    }

    [Fact]
    public async Task EditIssueStatus_ShouldMoveToStatusInDifferentEpic_WhenCallerCanUpdateIssues()
    {
        // Unlike the earlier name-based design (which had to scope status lookup to the issue's
        // own epic to disambiguate a name), a status id has no such ambiguity - and the REST API
        // itself allows moving an issue to any status the caller can access, regardless of epic.
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddIssue(ownerId, 0, issue => issue.WithContent("Fix the thing")))
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("OtherEpicStatus")))));

        var issueData = organization.GetIssueData(1, 1, 0, 0);
        var otherEpicStatus = organization.GetStatus(1, 2, 1);

        await CreateIssueMcpService(testScope).EditIssueStatus(
            AuthDataFor(organization.Id, ownerId), issueData.Key, otherEpicStatus.Id, comment: null, CancellationToken.None);

        var updatedIssue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.Equal(otherEpicStatus.Id, updatedIssue.StatusId);
    }

    [Fact]
    public async Task EditIssueStatus_ShouldPostComment_WhenCommentGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .AddStatus(s => s.WithName("In Progress"))
                    .AddIssue(ownerId, 0, issue => issue.WithContent("Fix the thing")))));

        var issueData = organization.GetIssueData(1, 1, 0, 0);
        var targetStatus = organization.GetStatus(1, 1, 1);

        await CreateIssueMcpService(testScope).EditIssueStatus(
            AuthDataFor(organization.Id, ownerId), issueData.Key, targetStatus.Id, "Moving this along", CancellationToken.None);

        var comment = await testScope.Database.IssueComments.SingleAsyncEF(x => x.IssueId == issueData.Issue.Id);
        Assert.Equal("Moving this along", comment.Text);
        Assert.Equal(ownerId, comment.OwnerId);
    }

    [Fact]
    public async Task EditIssueStatus_ShouldNotPostComment_WhenIssueAlreadyAtTargetStatus()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId, e => e
                    .AddStatus(b => b.WithName("In Progress"))
                    .AddIssue(ownerId, 1))));

        var issueData = organization.GetIssueData(1, 1, 1, 0);
        var currentStatusId = issueData.Issue.StatusId;

        await CreateIssueMcpService(testScope).EditIssueStatus(
            AuthDataFor(organization.Id, ownerId), issueData.Key, currentStatusId, "Should not land", CancellationToken.None);

        Assert.False(await testScope.Database.IssueComments.AnyAsyncEF(x => x.IssueId == issueData.Issue.Id));
    }

    [Fact]
    public async Task EditIssueStatus_ShouldThrow_WhenStatusIdDoesNotExist()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).EditIssueStatus(
            AuthDataFor(organization.Id, ownerId), issueData.Key, statusId: 999_999, comment: null, CancellationToken.None));
    }

    [Fact]
    public async Task CreateIssue_ShouldUseGivenStatus_WhenStatusIdGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic.AddStatus(s => s.WithName("In Progress")))));

        var space = organization.GetSpace(1);
        var targetStatus = organization.GetStatus(1, 1, 1); // explicit "In Progress", not the epic's implicit default status

        var issueKey = await CreateIssueMcpService(testScope).CreateIssue(
            AuthDataFor(organization.Id, ownerId), "New issue content", "Title", targetStatus.Id, null, null, null, CancellationToken.None);

        var createdIssue = await testScope.Database.Issues
            .Where(x => x.IssueNumber!.Space!.Key == space.Key)
            .Select(x => new { x.Content, x.StatusId, x.AssigneeId, x.IssueNumber!.Number })
            .SingleAsyncEF();
        Assert.Equal("New issue content", createdIssue.Content);
        Assert.Equal(targetStatus.Id, createdIssue.StatusId);
        Assert.Equal(ownerId, createdIssue.AssigneeId);
        Assert.EndsWith(createdIssue.Number.ToString(), issueKey);
    }

    [Fact]
    public async Task CreateIssue_ShouldSaveGivenTitle_WhenTitleGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        var issueKey = await mcpService.CreateBacklogIssue(
            authData, "# First line\nbody", "Custom", organization.GetSpace(0).Key, null, null, null, CancellationToken.None);

        var issue = await mcpService.GetIssue(authData, issueKey, CancellationToken.None);
        Assert.Equal("Custom", issue.Title);
        Assert.Equal("# First line\nbody", issue.Description);
    }

    [Fact]
    public async Task EditIssue_ShouldSetGivenTitle_WhenTitleGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Original")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        await mcpService.EditIssue(authData, issueKey, "Second", "Custom", null, null, null, null, CancellationToken.None);

        var issue = await mcpService.GetIssue(authData, issueKey, CancellationToken.None);
        Assert.Equal("Custom", issue.Title);
        Assert.Equal("Second", issue.Description);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task CreateIssue_ShouldThrowBadRequest_WhenTitleIsBlank(string title)
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        await Assert.ThrowsAsync<BadRequestException>(() => CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId), "Content", title, organization.GetSpace(0).Key, null, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task CreateIssue_ShouldThrow_WhenCallerCannotCreateIssues()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x => x.CanRead = true)));

        var statusId = organization.GetStatus(0, 0, 0).Id;

        // Matches the REST API's own IssuesService.Create - a missing CanCreateIssue is reported
        // as NotFound (via EnsureOrThrowNotFound), not Forbidden.
        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).CreateIssue(
            AuthDataFor(organization.Id, memberId), "New issue content", "Title", statusId, null, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task EditIssue_ShouldReplaceContent_WhenCallerCanUpdateIssues()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Original content")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await CreateIssueMcpService(testScope).EditIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, "Updated content", "Title", null, null, null, null, CancellationToken.None);

        var updatedIssue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.Equal("Updated content", updatedIssue.Content);
    }

    [Fact]
    public async Task CreateComment_ShouldCreateComment_WhenCallerCanUpdateIssues()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        var commentId = await CreateIssueMcpService(testScope).CreateComment(
            AuthDataFor(organization.Id, ownerId), issueData.Key, "A new comment", null, CancellationToken.None);

        var comment = await testScope.Database.IssueComments.SingleAsyncEF(x => x.Id == commentId);
        Assert.Equal("A new comment", comment.Text);
        Assert.Equal(ownerId, comment.OwnerId);
    }

    [Fact]
    public async Task CreateComment_ShouldRecordApiKeyIdOnHistory_WhenCallerAuthenticatedWithApiKey()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var apiKeysService = testScope.Services.GetRequiredService<ICoreApiKeysService>();
        var apiKey = await apiKeysService.CreateAsync(organization.Id, ownerId, "Claude MCP", CancellationToken.None);

        var commentId = await CreateIssueMcpService(testScope).CreateComment(
            AuthDataFor(organization.Id, ownerId, apiKey.Id), issueData.Key, "A new comment", null, CancellationToken.None);

        var log = await testScope.Database.OrganizationLogs.SingleAsyncEF(x =>
            x.EntityType == LogEntityType.Comment && x.EntityId == commentId);
        Assert.Equal(apiKey.Id, log.ApiKeyId);
    }

    [Fact]
    public async Task ListIssueComments_ShouldNameApiKey_WhenCommentWasWrittenThroughOne()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;
        var apiKey = await testScope.Services.GetRequiredService<ICoreApiKeysService>()
            .CreateAsync(organization.Id, ownerId, "boards-agent", CancellationToken.None);
        var service = CreateIssueMcpService(testScope);
        await service.CreateComment(AuthDataFor(organization.Id, ownerId), issueKey, "By hand", null, CancellationToken.None);
        await service.CreateComment(AuthDataFor(organization.Id, ownerId, apiKey.Id), issueKey, "By the agent", null, CancellationToken.None);

        var page = await service.ListIssueComments(AuthDataFor(organization.Id, ownerId), issueKey, null, null, CancellationToken.None);

        Assert.Collection(
            page.Comments,
            byHand => Assert.Null(byHand.ApiKeyName),
            byAgent => Assert.Equal("boards-agent", byAgent.ApiKeyName));
    }

    [Fact]
    public async Task CreateComment_ShouldRecordNoApiKeyIdOnHistory_WhenCallerAuthenticatedWithoutApiKey()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        var commentId = await CreateIssueMcpService(testScope).CreateComment(
            AuthDataFor(organization.Id, ownerId), issueData.Key, "A new comment", null, CancellationToken.None);

        var log = await testScope.Database.OrganizationLogs.SingleAsyncEF(x =>
            x.EntityType == LogEntityType.Comment && x.EntityId == commentId);
        Assert.Null(log.ApiKeyId);
    }

    [Fact]
    public async Task EditComment_ShouldReplaceText_WhenCallerOwnsComment()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue
                .WithContent("Fix the thing")
                .AddComment(ownerId, "Original comment")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var commentId = issueData.Issue.IssueComments!.Single().Id;

        await CreateIssueMcpService(testScope).EditComment(
            AuthDataFor(organization.Id, ownerId), commentId, "Edited comment", null, null, CancellationToken.None);

        var updatedComment = await testScope.Database.IssueComments.SingleAsyncEF(x => x.Id == commentId);
        Assert.Equal("Edited comment", updatedComment.Text);
    }

    [Fact]
    public async Task EditComment_ShouldThrow_WhenCallerDoesNotOwnComment()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x =>
            {
                x.CanRead = true;
                x.CanUpdateIssues = true;
            }))
            .AddIssueToDefaultStatus(ownerId, issue => issue
                .WithContent("Fix the thing")
                .AddComment(ownerId, "Original comment")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var commentId = issueData.Issue.IssueComments!.Single().Id;

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateIssueMcpService(testScope).EditComment(
            AuthDataFor(organization.Id, memberId), commentId, "Edited comment", null, null, CancellationToken.None));
    }

    [Fact]
    public async Task EditComment_ShouldThrowNotFound_WhenCommentDoesNotExist()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).EditComment(
            AuthDataFor(organization.Id, ownerId), commentId: 999_999, "Edited comment", null, null, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteComment_ShouldSoftDeleteComment_WhenCallerOwnsComment()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue
                .WithContent("Fix the thing")
                .AddComment(ownerId, "Original comment")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var commentId = issueData.Issue.IssueComments!.Single().Id;

        await CreateIssueMcpService(testScope).DeleteComment(
            AuthDataFor(organization.Id, ownerId), commentId, CancellationToken.None);

        var deletedComment = await testScope.Database.IssueComments.SingleAsyncEF(x => x.Id == commentId);
        Assert.NotNull(deletedComment.DeletedAt);
    }

    [Fact]
    public async Task DeleteComment_ShouldThrow_WhenCallerDoesNotOwnComment()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x =>
            {
                x.CanRead = true;
                x.CanUpdateIssues = true;
            }))
            .AddIssueToDefaultStatus(ownerId, issue => issue
                .WithContent("Fix the thing")
                .AddComment(ownerId, "Original comment")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var commentId = issueData.Issue.IssueComments!.Single().Id;

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateIssueMcpService(testScope).DeleteComment(
            AuthDataFor(organization.Id, memberId), commentId, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteComment_ShouldThrowNotFound_WhenCommentDoesNotExist()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).DeleteComment(
            AuthDataFor(organization.Id, ownerId), commentId: 999_999, CancellationToken.None));
    }

    [Fact]
    public async Task GetSpace_ShouldReturnDescriptionAndLinks_WhenCallerCanReadSpace()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space.WithName("Team Board")));
        var space = organization.GetSpace(1);
        await testScope.Database.Spaces
            .Where(x => x.Id == space.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Description, "The team's board."));
        testScope.Database.SpaceLinks.Add(new SpaceLink
        {
            SpaceId = space.Id,
            Url = "https://github.com/Laraue/laraue-boards",
            Description = "Web app",
            CreatedAt = DateTime.UtcNow,
            CreatedByUserId = ownerId,
        });
        await testScope.Database.SaveChangesAsync();

        var result = await CreateIssueMcpService(testScope)
            .GetSpace(AuthDataFor(organization.Id, ownerId), space.Key, CancellationToken.None);

        Assert.Equal("Team Board", result.Name);
        Assert.Equal("The team's board.", result.Description);
        var link = Assert.Single(result.Links);
        Assert.Equal("https://github.com/Laraue/laraue-boards", link.Url);
        Assert.Equal("Web app", link.Description);
    }

    [Fact]
    public async Task GetSpace_ShouldThrowNotFound_WhenCallerCannotReadSpace()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org.AddUser(memberId));

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope)
            .GetSpace(AuthDataFor(organization.Id, memberId), organization.GetSpace(0).Key, CancellationToken.None));
    }

    [Fact]
    public async Task ListSpaces_ShouldReturnAvailableSpaces_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId)
            .AddSpace(ownerId, space => space.WithName("Team Board")));

        var defaultSpace = organization.GetSpace(0);
        var extraSpace = organization.GetSpace(1);

        var ownerSpaces = await CreateIssueMcpService(testScope)
            .ListSpaces(AuthDataFor(organization.Id, ownerId), CancellationToken.None);
        var memberSpaces = await CreateIssueMcpService(testScope)
            .ListSpaces(AuthDataFor(organization.Id, memberId), CancellationToken.None);

        Assert.Equal(
            new HashSet<string> { defaultSpace.Key, extraSpace.Key },
            ownerSpaces.Select(x => x.Key).ToHashSet());
        Assert.Contains(ownerSpaces, x => x.Key == extraSpace.Key && x.Name == "Team Board");

        // The member has no CanRead grant on either space, so neither is visible to them.
        Assert.Empty(memberSpaces);
    }

    [Fact]
    public async Task ListSpaces_ShouldExposeIcon_AndGetSpaceToo()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);
        var space = organization.GetSpace(0);
        await testScope.Database.Spaces
            .Where(x => x.Id == space.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Icon, AppIcon.Rocket));
        var authData = AuthDataFor(organization.Id, ownerId);

        var listed = await CreateIssueMcpService(testScope).ListSpaces(authData, CancellationToken.None);
        var detail = await CreateIssueMcpService(testScope).GetSpace(authData, space.Key, CancellationToken.None);

        Assert.Equal("Rocket", Assert.Single(listed, x => x.Key == space.Key).Icon);
        Assert.Equal("Rocket", detail.Icon);
    }

    [Fact]
    public async Task ListSpaces_ShouldExposeCanCreateIssue_BasedOnCallerPermissions()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x =>
            {
                x.CanRead = true;
                x.CanCreateIssues = false;
            })));

        var space = organization.GetSpace(0);

        var ownerSpaces = await CreateIssueMcpService(testScope)
            .ListSpaces(AuthDataFor(organization.Id, ownerId), CancellationToken.None);
        var memberSpaces = await CreateIssueMcpService(testScope)
            .ListSpaces(AuthDataFor(organization.Id, memberId), CancellationToken.None);

        Assert.True(Assert.Single(ownerSpaces, x => x.Key == space.Key).CanCreateIssue);
        Assert.False(Assert.Single(memberSpaces, x => x.Key == space.Key).CanCreateIssue);
    }

    [Fact]
    public async Task ListStatuses_ShouldGroupByEpic_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic.WithName("Epic A").AddStatus(s => s.WithName("In Progress")))
                .AddEpic(ownerId, epic => epic.WithName("Epic B").AddStatus(s => s.WithName("Review")))));

        var space = organization.GetSpace(1);

        var result = await CreateIssueMcpService(testScope)
            .ListStatuses(AuthDataFor(organization.Id, ownerId), space.Key, CancellationToken.None);

        // The two explicit epics - the implicit "Backlog" has no statuses to pick (BRD-395).
        Assert.Equal(2, result.Count);
        var epicA = Assert.Single(result, x => x.EpicName == "Epic A");
        Assert.Equal(organization.GetEpic(1, 1).Id, epicA.EpicId);
        var epicAStatus = Assert.Single(epicA.Statuses, x => x.Name == "In Progress");
        Assert.Equal(organization.GetStatus(1, 1, 1).Id, epicAStatus.Id);
        var epicB = Assert.Single(result, x => x.EpicName == "Epic B");
        var epicBStatus = Assert.Single(epicB.Statuses, x => x.Name == "Review");
        Assert.Equal(organization.GetStatus(1, 2, 1).Id, epicBStatus.Id);
    }

    [Fact]
    public async Task ListStatuses_ShouldReturnCategory_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic
                    .WithName("Epic A")
                    .AddStatus(s => s.WithName("Done").WithCategory(StatusCategory.Completed)))));

        var result = await CreateIssueMcpService(testScope)
            .ListStatuses(AuthDataFor(organization.Id, ownerId), organization.GetSpace(1).Key, CancellationToken.None);

        var epicA = Assert.Single(result, x => x.EpicName == "Epic A");
        var created = Assert.Single(epicA.Statuses, x => x.Name == "New");
        Assert.Equal(0, created.CategoryId);
        Assert.Equal("Created", created.Category);
        var completed = Assert.Single(epicA.Statuses, x => x.Name == "Done");
        Assert.Equal(2, completed.CategoryId);
        Assert.Equal("Completed", completed.Category);
    }

    [Fact]
    public async Task ListEpics_ShouldReturnOnlyThatSpacesEpics_WhenSpaceKeyGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic.WithName("Sprint 1").WithStatus(EpicStatus.Active))));

        var space = organization.GetSpace(1);
        var backlog = organization.GetEpic(1, 0);
        var sprint = organization.GetEpic(1, 1);

        var result = await CreateIssueMcpService(testScope).ListEpics(
            AuthDataFor(organization.Id, ownerId), space.Key, null, null, CancellationToken.None);

        // The implicit "Backlog" epic + the explicit one; the default space's epic is left out.
        Assert.Equal([backlog.Id, sprint.Id], result.Epics.Select(x => x.Id));
        Assert.All(result.Epics, x => Assert.Equal(space.Key, x.SpaceKey));
        Assert.True(result.Epics[0].IsDefault);
        Assert.Equal(new EpicSummary(sprint.Id, "Sprint 1", space.Key, false, "Active"), result.Epics[1]);
        Assert.False(result.HasNextPage);
    }

    [Fact]
    public async Task ListEpics_ShouldReturnEpicsOfReadableSpacesOnly_WhenSpaceKeyOmitted()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetSpaceAccessLevel(1, x => x.CanRead = true))
            .AddSpace(ownerId, space => space.AddEpic(ownerId, epic => epic.WithName("Sprint 1"))));

        var issueMcpService = CreateIssueMcpService(testScope);

        var ownerEpics = await issueMcpService.ListEpics(
            AuthDataFor(organization.Id, ownerId), null, null, null, CancellationToken.None);
        var memberEpics = await issueMcpService.ListEpics(
            AuthDataFor(organization.Id, memberId), null, null, null, CancellationToken.None);

        Assert.Equal(
            organization.Spaces!
                .SelectMany(x => x.Epics!)
                .Select(x => x.Id)
                .ToHashSet(),
            ownerEpics.Epics
                .Select(x => x.Id)
                .ToHashSet());
        Assert.Equal(
            organization.GetSpace(1).Epics!
                .Select(x => x.Id)
                .ToHashSet(),
            memberEpics.Epics
                .Select(x => x.Id)
                .ToHashSet());
    }

    [Fact]
    public async Task ListEpics_ShouldHideDeletedEpics_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space.AddEpic(ownerId, epic => epic.WithName("Deleted sprint"))));

        var space = organization.GetSpace(1);
        var deletedEpicId = organization.GetEpic(1, 1).Id;
        await testScope.Database.Epics
            .Where(x => x.Id == deletedEpicId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DeletedAt, DateTime.UtcNow));

        var issueMcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        var bySpace = await issueMcpService.ListEpics(authData, space.Key, null, null, CancellationToken.None);
        var all = await issueMcpService.ListEpics(authData, null, null, null, CancellationToken.None);

        Assert.DoesNotContain(bySpace.Epics, x => x.Id == deletedEpicId);
        Assert.DoesNotContain(all.Epics, x => x.Id == deletedEpicId);
        Assert.Contains(bySpace.Epics, x => x.Id == organization.GetEpic(1, 0).Id);
    }

    [Fact]
    public async Task ListEpics_ShouldThrowNotFound_WhenCallerCannotReadSpace()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, _ => { }));

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).ListEpics(
            AuthDataFor(organization.Id, memberId), organization.GetSpace(0).Key, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task ListEpics_ShouldThrowNotFound_WhenSpaceDoesNotExist()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).ListEpics(
            AuthDataFor(organization.Id, ownerId), "NOPE", null, null, CancellationToken.None));
    }

    [Fact]
    public async Task ListEpics_ShouldPaginate_WhenCountIsGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space.AddEpic(ownerId, epic => epic.WithName("Sprint 1"))));

        var space = organization.GetSpace(1);
        var issueMcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        var firstPage = await issueMcpService.ListEpics(authData, space.Key, null, 1, CancellationToken.None);
        var secondPage = await issueMcpService.ListEpics(authData, space.Key, 1, 1, CancellationToken.None);

        Assert.Equal(organization.GetEpic(1, 0).Id, Assert.Single(firstPage.Epics).Id);
        Assert.True(firstPage.HasNextPage);
        Assert.Equal(organization.GetEpic(1, 1).Id, Assert.Single(secondPage.Epics).Id);
        Assert.False(secondPage.HasNextPage);
    }

    [Fact]
    public async Task ListAttributes_ShouldReturnListValues_ForListTypedAttributes()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddTextAttribute("Summary")
            .AddListAttribute("Priority", ["Low", "High"]));

        var result = await CreateIssueMcpService(testScope)
            .ListAttributes(AuthDataFor(organization.Id, ownerId), epicId: null, CancellationToken.None);

        var summaryAttribute = organization.GetAttribute(0);
        var priorityAttribute = organization.GetAttribute(1);

        var summary = Assert.Single(result, x => x.Name == "Summary");
        Assert.Equal(summaryAttribute.Id, summary.Id);
        Assert.Equal(nameof(AttributeType.Text), summary.Type);
        Assert.Null(summary.ListValues);

        var priority = Assert.Single(result, x => x.Name == "Priority");
        Assert.Equal(priorityAttribute.Id, priority.Id);
        Assert.Equal(nameof(AttributeType.List), priority.Type);
        Assert.Equal(
            priorityAttribute.AttributeListValues!.Select(v => (v.Id, v.Value)).ToHashSet(),
            priority.ListValues!.Select(v => (v.Id, v.Value)).ToHashSet());
    }

    [Fact]
    public async Task ListMembers_ShouldReturnOnlyVisibleMembers_WhenCalled()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var outsiderId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x => x.CanRead = true)));

        var ownerDisplayName = await testScope.Database.OrganizationUsers
            .Where(x => x.OrganizationId == organization.Id && x.UserId == ownerId)
            .Select(x => x.DisplayName)
            .SingleAsyncEF();
        var memberDisplayName = await testScope.Database.OrganizationUsers
            .Where(x => x.OrganizationId == organization.Id && x.UserId == memberId)
            .Select(x => x.DisplayName)
            .SingleAsyncEF();

        var result = await CreateIssueMcpService(testScope)
            .ListMembers(AuthDataFor(organization.Id, ownerId), null, CancellationToken.None);

        Assert.Equal(
            new Dictionary<Guid, string> { [ownerId] = ownerDisplayName, [memberId] = memberDisplayName },
            result.ToDictionary(x => x.Id, x => x.DisplayName));
        Assert.DoesNotContain(result, x => x.Id == outsiderId);
    }

    [Fact]
    public async Task ListMembers_ShouldOnlyReturnMembersVisibleInGivenSpace_WhenSpaceKeyGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var targetSpaceMemberId = await testScope.CreateUser();
        var otherSpaceMemberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space.WithName("Team Board"))
            .AddUser(targetSpaceMemberId, builder => builder.SetSpaceAccessLevel(1, x => x.CanRead = true))
            .AddUser(otherSpaceMemberId, builder => builder.SetSpaceAccessLevel(0, x => x.CanRead = true)));

        var targetSpace = organization.GetSpace(1);

        var result = await CreateIssueMcpService(testScope)
            .ListMembers(AuthDataFor(organization.Id, ownerId), targetSpace.Key, CancellationToken.None);

        Assert.Contains(result, x => x.Id == targetSpaceMemberId);
        Assert.DoesNotContain(result, x => x.Id == otherSpaceMemberId);
    }

    [Fact]
    public async Task ListMembers_ShouldThrow_WhenCallerCannotReadGivenSpace()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x => x.CanRead = false)));

        var space = organization.GetSpace(0);

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).ListMembers(
            AuthDataFor(organization.Id, memberId), space.Key, CancellationToken.None));
    }

    [Fact]
    public async Task CreateIssue_ShouldSetAttributes_WhenGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddTextAttribute("Summary")
            .AddListAttribute("Priority", ["Low", "High"]));

        var space = organization.GetSpace(0);
        var spaceKey = organization.GetSpace(0).Key;
        var summaryAttribute = organization.GetAttribute(0);
        var priorityAttribute = organization.GetAttribute(1);
        var highValue = priorityAttribute.AttributeListValues!.Single(x => x.Value == "High");

        var issueKey = await CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId),
            "New issue content",
            "Title",
            spaceKey,
            null,
            new Dictionary<long, string>
            {
                [summaryAttribute.Id] = "A short summary",
                [priorityAttribute.Id] = highValue.Id.ToString(),
            },
            null, CancellationToken.None);

        var issueId = await testScope.Database.Issues
            .Where(x => x.IssueNumber!.Space!.Key == space.Key)
            .Select(x => x.Id)
            .SingleAsyncEF();

        var textValue = await testScope.Database.IssueAttributeTextValues
            .SingleAsyncEF(x => x.IssueId == issueId && x.AttributeId == summaryAttribute.Id);
        Assert.Equal("A short summary", textValue.Value);

        var listValue = await testScope.Database.IssueAttributeListValues
            .SingleAsyncEF(x => x.IssueId == issueId && x.AttributeId == priorityAttribute.Id);
        Assert.Equal(highValue.Id, listValue.AttributeListValueId);
    }

    [Fact]
    public async Task CreateIssue_ShouldThrow_WhenAttributeListValueIsInvalid()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddListAttribute("Priority", ["Low", "High"]));

        var space = organization.GetSpace(0);
        var spaceKey = organization.GetSpace(0).Key;
        var priorityAttribute = organization.GetAttribute(0);

        await Assert.ThrowsAsync<BadRequestException>(() => CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId),
            "New issue content",
            "Title",
            spaceKey,
            null,
            new Dictionary<long, string> { [priorityAttribute.Id] = "999999" }, // no such list value id
            null, CancellationToken.None));
    }

    [Fact]
    public async Task CreateIssue_ShouldReportEveryBadAttribute_WhenMultipleAreInvalid()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddListAttribute("Priority", ["Low", "High"])
            .AddIntegerAttribute("Estimate"));

        var space = organization.GetSpace(0);
        var spaceKey = organization.GetSpace(0).Key;
        var priorityAttribute = organization.GetAttribute(0);
        var estimateAttribute = organization.GetAttribute(1);
        const long unknownAttributeId = 999999;

        var exception = await Assert.ThrowsAsync<BadRequestException>(() => CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId),
            "New issue content",
            "Title",
            spaceKey,
            null,
            new Dictionary<long, string>
            {
                [priorityAttribute.Id] = "999999", // no such list value id
                [estimateAttribute.Id] = "not a number",
                [unknownAttributeId] = "whatever",
            },
            null, CancellationToken.None));

        Assert.Equal(3, exception.Errors["attributes"].Length);
    }

    [Fact]
    public async Task EditIssue_ShouldSetAttributes_WhenGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIntegerAttribute("Estimate")
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var estimateAttribute = organization.GetAttribute(0);

        await CreateIssueMcpService(testScope).EditIssue(
            AuthDataFor(organization.Id, ownerId),
            issueData.Key,
            "Fix the thing",
            "Title",
            null,
            new Dictionary<long, string> { [estimateAttribute.Id] = "5" },
            null,
            null, CancellationToken.None);

        var integerValue = await testScope.Database.IssueAttributeIntegerValues
            .SingleAsyncEF(x => x.IssueId == issueData.Issue.Id && x.AttributeId == estimateAttribute.Id);
        Assert.Equal(5, integerValue.Value);
    }

    [Fact]
    public async Task EditIssue_ShouldClearAllAttributes_WhenEmptyDictionaryGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIntegerAttribute("Estimate")
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var estimateAttribute = organization.GetAttribute(0);
        var mcpService = CreateIssueMcpService(testScope);

        await mcpService.EditIssue(
            AuthDataFor(organization.Id, ownerId),
            issueData.Key,
            "Fix the thing",
            "Title",
            null,
            new Dictionary<long, string> { [estimateAttribute.Id] = "5" },
            null,
            null, CancellationToken.None);

        // An empty (but non-null) dictionary means "clear every attribute", distinct from
        // omitting the parameter entirely ("leave attributes untouched").
        await mcpService.EditIssue(
            AuthDataFor(organization.Id, ownerId),
            issueData.Key,
            "Fix the thing",
            "Title",
            null,
            new Dictionary<long, string>(),
            null,
            null, CancellationToken.None);

        var hasIntegerValue = await testScope.Database.IssueAttributeIntegerValues
            .AnyAsyncEF(x => x.IssueId == issueData.Issue.Id && x.AttributeId == estimateAttribute.Id);
        Assert.False(hasIntegerValue);
    }

    private static string SampleImageBase64() => Convert.ToBase64String(SampleImage);

    // A PNG signature - enough for the type to be recognized by content.
    private static readonly byte[] SampleImage = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5];

    [Fact]
    public async Task CreateIssue_ShouldAttachFiles_WhenGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => { });

        var spaceKey = organization.GetSpace(0).Key;

        await CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId),
            "New issue content",
            "Title",
            spaceKey,
            null,
            null,
            [new FileAttachment("photo.png", "image/png", SampleImageBase64())], CancellationToken.None);

        var issueId = await testScope.Database.Issues
            .Where(x => x.IssueNumber!.Space!.Key == organization.GetSpace(0).Key)
            .Select(x => x.Id)
            .SingleAsyncEF();

        var attachment = await testScope.Database.IssueAttachments
            .Where(x => x.IssueId == issueId)
            .Select(x => new { x.Attachment!.Type })
            .SingleAsyncEF();
        Assert.Equal(AttachmentType.Image, attachment.Type);
    }

    [Fact]
    public async Task CreateIssue_ShouldThrow_WhenFileIsSvg()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => { });
        var spaceKey = organization.GetSpace(0).Key;
        var svg = Convert.ToBase64String("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"u8.ToArray());

        var exception = await Assert.ThrowsAsync<BadRequestException>(() => CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId),
            "New issue content",
            "Title",
            spaceKey,
            null,
            null,
            [new FileAttachment("logo.svg", "image/svg+xml", svg)], CancellationToken.None));

        Assert.Contains("logo.svg", Assert.Single(exception.Errors["files"]));
    }

    [Fact]
    public async Task CreateIssue_ShouldThrow_WhenContentDoesNotMatchExtension()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => { });
        var spaceKey = organization.GetSpace(0).Key;

        // Neither a PDF by content nor text: a renamed binary is rejected whatever it declares.
        var notAPdf = Convert.ToBase64String(new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00 });

        await Assert.ThrowsAsync<BadRequestException>(() => CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId),
            "New issue content",
            "Title",
            spaceKey,
            null,
            null,
            [
                new FileAttachment("report.pdf", "application/pdf", notAPdf),
                new FileAttachment("notes.txt", "text/plain", notAPdf),
            ],
            CancellationToken.None));
    }

    [Fact]
    public async Task CreateIssue_ShouldThrow_WhenImageExceedsImageLimit()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => { });
        var spaceKey = organization.GetSpace(0).Key;

        // Under the document limit, over the image one.
        var largeImage = new byte[AttachmentFileTypes.MaxImageSizeBytes + 1];
        SampleImage.CopyTo(largeImage, 0);

        await Assert.ThrowsAsync<BadRequestException>(() => CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId),
            "New issue content",
            "Title",
            spaceKey,
            null,
            null,
            [new FileAttachment("photo.png", "image/png", Convert.ToBase64String(largeImage))], CancellationToken.None));
    }

    [Fact]
    public async Task CreateIssue_ShouldAttachDocument_WhenFileIsMarkdown()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => { });
        var spaceKey = organization.GetSpace(0).Key;
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        // The declared content type is ignored: the extension and UTF-8 content make it Markdown.
        var issueKey = await mcpService.CreateBacklogIssue(
            authData,
            "New issue content",
            "Title",
            spaceKey,
            null,
            null,
            [new FileAttachment("notes.md", "application/octet-stream", Convert.ToBase64String("# Notes\nПривет"u8.ToArray()))],
            CancellationToken.None);

        var detail = await mcpService.GetIssue(authData, issueKey, CancellationToken.None);
        var attachment = Assert.Single(detail.Attachments);
        Assert.Equal("notes.md", attachment.FileName);
        Assert.Equal(nameof(AttachmentType.Document), attachment.Type);
        Assert.Equal("text/markdown", attachment.MimeType);
    }

    [Fact]
    public async Task CreateComment_ShouldAttachFiles_WhenGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        await mcpService.CreateComment(
            authData,
            issueKey,
            "The dashboard",
            [
                new FileAttachment("dashboard.json", "application/json", Convert.ToBase64String("{\"panels\": []}"u8.ToArray())),
                new FileAttachment("photo.png", "image/png", SampleImageBase64()),
            ],
            CancellationToken.None);

        var comments = await mcpService.ListIssueComments(authData, issueKey, null, null, CancellationToken.None);
        var attachments = Assert.Single(comments.Comments).Attachments;
        Assert.Collection(
            attachments.OrderBy(x => x.FileName),
            json =>
            {
                Assert.Equal("dashboard.json", json.FileName);
                Assert.Equal(nameof(AttachmentType.Document), json.Type);
                Assert.Equal("application/json", json.MimeType);
            },
            image => Assert.Equal(nameof(AttachmentType.Image), image.Type));
    }

    [Fact]
    public async Task EditComment_ShouldReplaceAttachment_WhenFilesAndRemoveAttachmentIdsGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueKey = organization.GetIssueData(0, 0, 0, 0).Key;
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);
        var commentId = await mcpService.CreateComment(
            authData,
            issueKey,
            "The report",
            [new FileAttachment("report.txt", "text/plain", Convert.ToBase64String("v1"u8.ToArray()))],
            CancellationToken.None);
        var comments = await mcpService.ListIssueComments(authData, issueKey, null, null, CancellationToken.None);
        var oldAttachmentId = Assert.Single(Assert.Single(comments.Comments).Attachments).Id;

        await mcpService.EditComment(
            authData,
            commentId,
            "The report, updated",
            [new FileAttachment("report-v2.txt", "text/plain", Convert.ToBase64String("v2"u8.ToArray()))],
            [oldAttachmentId],
            CancellationToken.None);

        comments = await mcpService.ListIssueComments(authData, issueKey, null, null, CancellationToken.None);
        var attachment = Assert.Single(Assert.Single(comments.Comments).Attachments);
        Assert.Equal("report-v2.txt", attachment.FileName);
    }

    [Fact]
    public async Task GetAttachment_ShouldReturnText_WhenAttachmentIsTextDocument()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => { });
        var spaceKey = organization.GetSpace(0).Key;
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);
        var issueKey = await mcpService.CreateBacklogIssue(
            authData,
            "New issue content",
            "Title",
            spaceKey,
            null,
            null,
            [new FileAttachment("notes.txt", "text/plain", Convert.ToBase64String("notes"u8.ToArray()))],
            CancellationToken.None);
        var detail = await mcpService.GetIssue(authData, issueKey, CancellationToken.None);
        var tools = new IssueTools(mcpService, HttpContextAccessorFor(authData));

        var result = await tools.GetAttachment(Assert.Single(detail.Attachments).Id, CancellationToken.None);

        // Read back from Storage (the test host's fake keeps what was uploaded).
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        Assert.Equal("notes", text.Text);
    }

    [Fact]
    public async Task GetAttachment_ShouldReturnEmbeddedResource_WhenAttachmentIsPdf()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => { });
        var spaceKey = organization.GetSpace(0).Key;
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);
        var issueKey = await mcpService.CreateBacklogIssue(
            authData,
            "New issue content",
            "Title",
            spaceKey,
            null,
            null,
            [new FileAttachment("spec.pdf", "application/pdf", Convert.ToBase64String("%PDF-1.7\n"u8.ToArray()))],
            CancellationToken.None);
        var detail = await mcpService.GetIssue(authData, issueKey, CancellationToken.None);
        var tools = new IssueTools(mcpService, HttpContextAccessorFor(authData));

        var result = await tools.GetAttachment(Assert.Single(detail.Attachments).Id, CancellationToken.None);

        var resource = Assert.IsType<EmbeddedResourceBlock>(Assert.Single(result.Content));
        var blob = Assert.IsType<BlobResourceContents>(resource.Resource);
        Assert.Equal("application/pdf", blob.MimeType);
    }

    [Fact]
    public async Task CreateIssue_ShouldThrow_WhenFileBase64IsInvalid()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => { });
        var spaceKey = organization.GetSpace(0).Key;

        await Assert.ThrowsAsync<BadRequestException>(() => CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId),
            "New issue content",
            "Title",
            spaceKey,
            null,
            null,
            [new FileAttachment("photo.png", "image/png", "not-valid-base64!!")], CancellationToken.None));
    }

    [Fact]
    public async Task CreateIssue_ShouldThrow_WhenFileIsTooLarge()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => { });
        var spaceKey = organization.GetSpace(0).Key;

        var tooLarge = Convert.ToBase64String(new byte[AttachmentFileTypes.MaxFileSizeBytes + 1]);

        await Assert.ThrowsAsync<BadRequestException>(() => CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId),
            "New issue content",
            "Title",
            spaceKey,
            null,
            null,
            [new FileAttachment("photo.png", "image/png", tooLarge)], CancellationToken.None));
    }

    [Fact]
    public async Task EditIssue_ShouldAttachFiles_WhenGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await CreateIssueMcpService(testScope).EditIssue(
            AuthDataFor(organization.Id, ownerId),
            issueData.Key,
            "Fix the thing",
            "Title",
            null,
            null,
            [new FileAttachment("photo.png", "image/png", SampleImageBase64())],
            null, CancellationToken.None);

        var attachment = await testScope.Database.IssueAttachments
            .Where(x => x.IssueId == issueData.Issue.Id)
            .Select(x => new { x.Attachment!.Type })
            .SingleAsyncEF();
        Assert.Equal(AttachmentType.Image, attachment.Type);
    }

    [Fact]
    public async Task EditIssue_ShouldRemoveAttachment_WhenRemoveAttachmentIdsGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var mcpService = CreateIssueMcpService(testScope);

        await mcpService.EditIssue(
            AuthDataFor(organization.Id, ownerId),
            issueData.Key,
            "Fix the thing",
            "Title",
            null,
            null,
            [new FileAttachment("photo.png", "image/png", SampleImageBase64())],
            null, CancellationToken.None);

        var detailWithAttachment = await mcpService.GetIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, CancellationToken.None);
        var attachmentId = Assert.Single(detailWithAttachment.Attachments).Id;

        await mcpService.EditIssue(
            AuthDataFor(organization.Id, ownerId),
            issueData.Key,
            "Fix the thing",
            "Title",
            null,
            null,
            null,
            [attachmentId], CancellationToken.None);

        var detailAfterRemoval = await mcpService.GetIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, CancellationToken.None);
        Assert.Empty(detailAfterRemoval.Attachments);
    }

    [Fact]
    public async Task GetAttachmentContent_ShouldReturnFileContent_WhenAccessible()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var mcpService = CreateIssueMcpService(testScope);

        await mcpService.EditIssue(
            AuthDataFor(organization.Id, ownerId),
            issueData.Key,
            "Fix the thing",
            "Title",
            null,
            null,
            [new FileAttachment("photo.png", "image/png", SampleImageBase64())],
            null, CancellationToken.None);

        var detail = await mcpService.GetIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, CancellationToken.None);
        var attachmentId = Assert.Single(detail.Attachments).Id;

        var content = await mcpService.GetAttachmentContent(attachmentId, CancellationToken.None);

        await using var stream = content.Content;
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream, CancellationToken.None);

        Assert.Equal("image/png", content.MimeType);
        Assert.NotEmpty(memoryStream.ToArray());
    }

    [Fact]
    public async Task GetAttachment_ShouldReturnBase64EncodedFileContent_WhenAccessible()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var mcpService = CreateIssueMcpService(testScope);
        var authData = AuthDataFor(organization.Id, ownerId);

        await mcpService.EditIssue(
            authData,
            issueData.Key,
            "Fix the thing",
            "Title",
            null,
            null,
            [new FileAttachment("photo.png", "image/png", SampleImageBase64())],
            null, CancellationToken.None);
        var detail = await mcpService.GetIssue(authData, issueData.Key, CancellationToken.None);
        var attachmentId = Assert.Single(detail.Attachments).Id;
        var tools = new IssueTools(mcpService, HttpContextAccessorFor(authData));

        var result = await tools.GetAttachment(attachmentId, CancellationToken.None);

        var image = Assert.IsType<ImageContentBlock>(Assert.Single(result.Content));
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(SampleImageBase64(), Encoding.UTF8.GetString(image.Data.Span));
    }

    [Fact]
    public async Task GetAttachmentContent_ShouldThrow_WhenAttachmentDoesNotExist()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).GetAttachmentContent(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task GetAttachmentContent_ShouldThrow_WhenFileExceedsDownloadSizeLimit()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var mcpService = CreateIssueMcpService(testScope);

        await mcpService.EditIssue(
            AuthDataFor(organization.Id, ownerId),
            issueData.Key,
            "Fix the thing",
            "Title",
            null,
            null,
            [new FileAttachment("photo.png", "image/png", SampleImageBase64())],
            null, CancellationToken.None);

        var detail = await mcpService.GetIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, CancellationToken.None);
        var attachmentId = Assert.Single(detail.Attachments).Id;

        // Uploads are already capped at AttachmentFileTypes.MaxFileSizeBytes, so simulate a
        // legacy/otherwise-oversized file by overwriting its recorded size directly.
        var fileId = await testScope.Database.Attachments
            .Where(x => x.Id == attachmentId)
            .Select(x => x.FileId)
            .SingleAsyncEF();
        await testScope.Database.Files
            .Where(x => x.Id == fileId)
            .ExecuteUpdateAsync(x => x.SetProperty(f => f.Size, AttachmentFileTypes.MaxFileSizeBytes + 1));

        await Assert.ThrowsAsync<BadRequestException>(() => mcpService.GetAttachmentContent(attachmentId, CancellationToken.None));
    }

    [Fact]
    public async Task CreateIssue_ShouldAssignToGivenUser_WhenAssigneeIdGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x => x.CanRead = true)));

        var spaceKey = organization.GetSpace(0).Key;

        await CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId), "New issue content", "Title", spaceKey, memberId, null, null, CancellationToken.None);

        var assigneeId = await testScope.Database.Issues
            .Where(x => x.IssueNumber!.Space!.Key == organization.GetSpace(0).Key)
            .Select(x => x.AssigneeId)
            .SingleAsyncEF();
        Assert.Equal(memberId, assigneeId);
    }

    [Fact]
    public async Task CreateIssue_ShouldThrow_WhenAssigneeDoesNotBelongToOrganization()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);
        var spaceKey = organization.GetSpace(0).Key;
        var outsiderId = await testScope.CreateUser();

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).CreateBacklogIssue(
            AuthDataFor(organization.Id, ownerId), "New issue content", "Title", spaceKey, outsiderId, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task EditIssue_ShouldReassignIssue_WhenAssigneeIdGiven()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x => x.CanRead = true))
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await CreateIssueMcpService(testScope).EditIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, "Fix the thing", "Title", memberId, null, null, null, CancellationToken.None);

        var updatedIssue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.Equal(memberId, updatedIssue.AssigneeId);
    }

    [Fact]
    public async Task EditIssue_ShouldLeaveAssigneeUnchanged_WhenAssigneeIdOmitted()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await CreateIssueMcpService(testScope).EditIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, "Updated content", "Title", null, null, null, null, CancellationToken.None);

        var updatedIssue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.Equal(ownerId, updatedIssue.AssigneeId);
    }

    [Fact]
    public async Task EditIssue_ShouldThrow_WhenAssigneeDoesNotBelongToOrganization()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var outsiderId = await testScope.CreateUser();

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).EditIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, "Fix the thing", "Title", outsiderId, null, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteIssue_ShouldSoftDeleteIssue_WhenCallerCanDeleteIssues()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await CreateIssueMcpService(testScope).DeleteIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, CancellationToken.None);

        var deletedIssue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.NotNull(deletedIssue.DeletedAt);
    }

    [Fact]
    public async Task DeleteIssue_ShouldThrow_WhenCallerLacksDeletePermission()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x => x.CanRead = true))
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await Assert.ThrowsAsync<ForbiddenException>(() => CreateIssueMcpService(testScope).DeleteIssue(
            AuthDataFor(organization.Id, memberId), issueData.Key, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteIssue_ShouldThrow_WhenIssueDoesNotExist()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);
        var missingKey = new IssueKey(organization.GetSpace(0).Key, 999_999).ToString();

        await Assert.ThrowsAsync<NotFoundException>(() => CreateIssueMcpService(testScope).DeleteIssue(
            AuthDataFor(organization.Id, ownerId), missingKey, CancellationToken.None));
    }

    [Fact]
    public async Task ListIssues_ShouldExposeCanEditAndCanDelete_BasedOnCallerPermissions()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x =>
            {
                x.CanRead = true;
                x.CanUpdateIssues = true;
                x.CanDeleteIssues = false;
            }))
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueMcpService = CreateIssueMcpService(testScope);

        var ownerIssues = await issueMcpService.ListIssues(
            AuthDataFor(organization.Id, ownerId), null, null, null, null, null, false, null, null, CancellationToken.None);
        var memberIssues = await issueMcpService.ListIssues(
            AuthDataFor(organization.Id, memberId), null, null, null, null, null, false, null, null, CancellationToken.None);

        var ownerIssue = Assert.Single(ownerIssues.Issues);
        Assert.True(ownerIssue.CanEdit);
        Assert.True(ownerIssue.CanDelete);

        var memberIssue = Assert.Single(memberIssues.Issues);
        Assert.True(memberIssue.CanEdit);
        Assert.False(memberIssue.CanDelete);
    }

    [Fact]
    public async Task GetIssue_ShouldExposeCanEditAndCanDelete_BasedOnCallerPermissions()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x =>
            {
                x.CanRead = true;
                x.CanUpdateIssues = false;
                x.CanDeleteIssues = false;
            }))
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var issueMcpService = CreateIssueMcpService(testScope);

        var ownerDetail = await issueMcpService.GetIssue(
            AuthDataFor(organization.Id, ownerId), issueData.Key, CancellationToken.None);
        var memberDetail = await issueMcpService.GetIssue(
            AuthDataFor(organization.Id, memberId), issueData.Key, CancellationToken.None);

        Assert.True(ownerDetail.CanEdit);
        Assert.True(ownerDetail.CanDelete);
        Assert.False(memberDetail.CanEdit);
        Assert.False(memberDetail.CanDelete);
    }

    [Fact]
    public async Task ListIssueComments_ShouldExposeCanManagePerComment_BasedOnCommentOwnership()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(memberId, builder => builder.SetGlobalAccessLevel(x =>
            {
                x.CanRead = true;
                x.CanUpdateIssues = true;
            }))
            .AddIssueToDefaultStatus(ownerId, issue => issue
                .WithContent("Fix the thing")
                .AddComment(ownerId, "Owner's comment")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var issueMcpService = CreateIssueMcpService(testScope);

        var ownerPage = await issueMcpService.ListIssueComments(
            AuthDataFor(organization.Id, ownerId), issueData.Key, null, null, CancellationToken.None);
        var memberPage = await issueMcpService.ListIssueComments(
            AuthDataFor(organization.Id, memberId), issueData.Key, null, null, CancellationToken.None);

        Assert.True(Assert.Single(ownerPage.Comments).CanManage);
        Assert.False(Assert.Single(memberPage.Comments).CanManage);
    }
}
