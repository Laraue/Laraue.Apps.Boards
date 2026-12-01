using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.WebApiHost.Controllers;
using Laraue.Apps.Boards.WebApiServices;
using Laraue.Core.Exceptions.Web;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// The space's backlog endpoints (BRD-395): the backlog is addressed by its space, never by its status.
/// </summary>
[Collection("IntegrationTest")]
public class SpacesControllerBacklogTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    private readonly Proxy<SpacesController> _spacesController = host.Controller<SpacesController>();

    [Fact]
    public async Task CreateBacklogIssue_ShouldCreateIssueInBacklogStatus_WhenSpaceExists()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e.WithName("Sprint"))));

        // A space other than the first gets the default Backlog epic (index 0) with its "New" status.
        var space = organization.GetSpace(1);
        var backlogStatus = organization.GetStatus(1, 0, 0);

        var issueKey = await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.CreateBacklogIssue(
                space.Key,
                new CreateBacklogIssueRequest
                {
                    Title = "Title",
                    Content = "Backlog issue",
                    AssigneeId = userId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueKey!);
        Assert.NotNull(issue);
        Assert.Equal(backlogStatus.Id, issue.StatusId);
        Assert.Equal("Backlog issue", issue.Content);
    }

    [Fact]
    public async Task CreateBacklogIssue_ShouldThrowNotFound_WhenSpaceDoesNotExist()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.CreateBacklogIssue(
                "NOPE",
                new CreateBacklogIssueRequest
                {
                    Title = "Title",
                    AssigneeId = userId,
                })));

        var notFound = ex.HasInnerException<NotFoundException>();
        Assert.Equal("Space: NOPE is not found", notFound.Message);
    }

    [Fact]
    public async Task CreateBacklogIssue_ShouldThrowNotFound_WhenUserCannotCreateIssues()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var readerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(readerId, u => u
                    .SetGlobalAccessLevel(x => x.CanRead = true)));

        var space = organization.GetSpace(0);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _spacesController
            .WithOrganizationAuthorization(organization.Id, readerId)
            .Execute(x => x.CreateBacklogIssue(
                space.Key,
                new CreateBacklogIssueRequest
                {
                    Title = "Title",
                    AssigneeId = readerId,
                })));

        var notFound = ex.HasInnerException<NotFoundException>();
        Assert.Equal($"Space: {space.Key} is not found", notFound.Message);
        Assert.False(await testScope.Database.Issues.AnyAsync());
    }

    [Fact]
    public async Task MoveToBacklog_ShouldMoveIssueToBacklogStatus_WhenIssueIsOnBoard()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e
                        .WithName("Sprint")
                        .AddStatus(b => b.WithName("In Progress"))
                        .AddIssue(userId, 1))));

        var space = organization.GetSpace(1);
        var issueData = organization.GetIssueData(1, 1, 1, 0);
        var backlogStatus = organization.GetStatus(1, 0, 0);

        var request = new MoveIssuesToBacklogRequest { IssueKeys = [issueData.Key] };
        await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.MoveToBacklog(space.Key, request));

        var issue = await testScope.Database.Issues
            .AsNoTracking()
            .SingleAsync(x => x.Id == issueData.Issue.Id);
        Assert.Equal(backlogStatus.Id, issue.StatusId);
    }

    [Fact]
    public async Task MoveToBacklog_ShouldThrowNotFound_WhenSpaceDoesNotExist()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        var request = new MoveIssuesToBacklogRequest { IssueKeys = [issueData.Key] };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.MoveToBacklog("NOPE", request)));

        var notFound = ex.HasInnerException<NotFoundException>();
        Assert.Equal("Space: NOPE is not found", notFound.Message);
    }
}
