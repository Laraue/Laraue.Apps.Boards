using System.Net;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.WebApiHost.Controllers;
using Laraue.Apps.Boards.WebApiServices;
using Laraue.Core.DataAccess.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// A board's columns saved with the rest of its settings, in one request.
/// </summary>
[Collection("IntegrationTest")]
public class BoardColumnsSaveTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    private readonly Proxy<EpicsController> _epicsController = host.Controller<EpicsController>();

    [Fact]
    public async Task UpdateEpic_ShouldReplaceColumnsInGivenOrder_WhenColumnsAreSent()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);
        var sprint = Sprint(organization);
        var first = StatusId(sprint, 0);
        var doing = StatusId(sprint, 1);
        var done = StatusId(sprint, 2);
        var issueId = sprint.Statuses![1].Issues!.Single().Id;

        await UpdateEpicAsync(organization.Id, ownerId, sprint.Id, "Sprint 2",
        [
            Column(done, "Finished", StatusCategory.Completed),
            Column(first, "To do", StatusCategory.Created),
            Column(null, "Review", StatusCategory.Review),
        ]);

        var columns = await testScope.Database.Statuses
            .AsNoTracking()
            .Where(x => x.EpicId == sprint.Id && x.DeletedAt == null)
            .OrderBy(x => x.SortOrder)
            .Select(x => new { x.Id, x.Name, x.Category })
            .ToListAsync();
        Assert.Equal(["Finished", "To do", "Review"], columns.Select(x => x.Name));
        Assert.Equal(done, columns[0].Id);
        Assert.Equal(StatusCategory.Review, columns[2].Category);
        Assert.NotNull((await testScope.Database.Statuses.AsNoTracking().SingleAsync(x => x.Id == doing)).DeletedAt);
        Assert.NotNull((await testScope.Database.Issues.AsNoTracking().SingleAsync(x => x.Id == issueId)).DeletedAt);
        Assert.Equal("Sprint 2", (await testScope.Database.Epics.AsNoTracking().SingleAsync(x => x.Id == sprint.Id)).Name);
    }

    [Fact]
    public async Task UpdateEpic_ShouldReturnBadRequestAndChangeNothing_WhenColumnIsAnotherBoardsStatus()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);
        var sprint = Sprint(organization);
        var otherBoardStatus = Space(organization).Epics!.Single(x => x.IsDefault).Statuses![0].Id;

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => UpdateEpicAsync(
            organization.Id,
            ownerId,
            sprint.Id,
            "Renamed",
            [Column(otherBoardStatus, "Stolen", StatusCategory.Created)]));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.Equal("Sprint", (await testScope.Database.Epics.AsNoTracking().SingleAsync(x => x.Id == sprint.Id)).Name);
        Assert.Equal(
            3,
            await testScope.Database.Statuses.CountAsync(x => x.EpicId == sprint.Id && x.DeletedAt == null));
    }

    [Fact]
    public async Task UpdateEpic_ShouldReturnBadRequest_WhenNoColumnIsLeft()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => UpdateEpicAsync(organization.Id, ownerId, Sprint(organization).Id, "Sprint", []));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task UpdateEpic_ShouldKeepColumns_WhenColumnsAreNotSent()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);
        var sprintId = Sprint(organization).Id;

        await UpdateEpicAsync(organization.Id, ownerId, sprintId, "Sprint 2", columns: null);

        Assert.Equal(3, await testScope.Database.Statuses.CountAsync(x => x.EpicId == sprintId && x.DeletedAt == null));
    }

    [Fact]
    public async Task GetEpic_ShouldLeaveOutDeletedColumns_WhenColumnWasDeleted()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);
        var sprint = Sprint(organization);
        var doing = StatusId(sprint, 1);

        await UpdateEpicAsync(organization.Id, ownerId, sprint.Id, "Sprint",
        [
            Column(StatusId(sprint, 0), "To do", StatusCategory.Created),
            Column(StatusId(sprint, 2), "Done", StatusCategory.Completed),
        ]);

        var epic = await GetEpicAsync(organization.Id, ownerId, sprint.Id);
        Assert.Equal(["To do", "Done"], epic.Statuses.OrderBy(x => x.SortOrder).Select(x => x.Name));
        Assert.DoesNotContain(epic.Statuses, x => x.Id == doing);
    }

    [Fact]
    public async Task UpdateEpic_ShouldSaveColumnsReturnedByGetEpic_WhenColumnWasDeletedBefore()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);
        var sprint = Sprint(organization);

        // The board settings page sends back the columns it loaded; a column deleted earlier must not be among them.
        await UpdateEpicAsync(organization.Id, ownerId, sprint.Id, "Sprint",
        [
            Column(StatusId(sprint, 0), "To do", StatusCategory.Created),
            Column(StatusId(sprint, 2), "Done", StatusCategory.Completed),
        ]);
        var loaded = await GetEpicAsync(organization.Id, ownerId, sprint.Id);

        await UpdateEpicAsync(organization.Id, ownerId, sprint.Id, "Sprint",
            loaded.Statuses
                .OrderBy(x => x.SortOrder)
                .Skip(1)
                .Select(x => Column(x.Id, x.Name, x.Category))
                .ToArray());

        Assert.Equal(
            ["Done"],
            await testScope.Database.Statuses
                .Where(x => x.EpicId == sprint.Id && x.DeletedAt == null)
                .Select(x => x.Name)
                .ToListAsync());
    }

    [Fact]
    public async Task SearchEpicsWithStatuses_ShouldLeaveOutDeletedColumns_WhenColumnWasDeleted()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);
        var sprint = Sprint(organization);
        var doing = StatusId(sprint, 1);

        await UpdateEpicAsync(organization.Id, ownerId, sprint.Id, "Sprint",
        [
            Column(StatusId(sprint, 0), "To do", StatusCategory.Created),
            Column(StatusId(sprint, 2), "Done", StatusCategory.Completed),
        ]);

        var result = await _epicsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.SearchEpicsWithStatuses(
                new SearchEpicStatusesRequest
                {
                    SpaceKey = SpaceKey,
                    Pagination = new PaginationData { Page = 0, PerPage = 10 },
                },
                CancellationToken.None));

        var found = Assert.Single(result.Data, x => x.EpicId == sprint.Id);
        Assert.Equal(["To do", "Done"], found.Statuses.Select(x => x.Name));
        Assert.DoesNotContain(found.Statuses, x => x.Id == doing);
    }

    [Fact]
    public async Task UpdateEpic_ShouldRecordDeletionInIssueHistory_WhenColumnWithIssueIsRemoved()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);
        var sprint = Sprint(organization);
        var issueId = DoingIssueId(sprint);

        await RemoveDoingColumnAsync(organization.Id, ownerId, sprint);

        var deleteLog = await testScope.Database.OrganizationLogs
            .Where(x => x.EntityType == LogEntityType.Issue
                && x.Action == LogAction.Delete
                && x.EntityId == issueId)
            .SingleAsync();
        Assert.Equal(ownerId, deleteLog.OwnerId);
        Assert.Equal(organization.Id, deleteLog.OrganizationId);
    }

    [Fact]
    public async Task UpdateEpic_ShouldCancelOpenAgentRun_WhenColumnWithHandedOffIssueIsRemoved()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);
        var sprint = Sprint(organization);
        var run = new IssueAgentRun
        {
            IssueId = DoingIssueId(sprint),
            State = AgentRunState.Ready,
            CreatedAt = DateTime.UtcNow,
            CreatedByUserId = ownerId,
        };
        testScope.Database.IssueAgentRuns.Add(run);
        await testScope.Database.SaveChangesAsync();

        await RemoveDoingColumnAsync(organization.Id, ownerId, sprint);

        var storedRun = await testScope.Database.IssueAgentRuns
            .AsNoTracking()
            .SingleAsync(x => x.Id == run.Id);
        Assert.Equal(AgentRunState.Cancelled, storedRun.State);
    }

    [Fact]
    public async Task UpdateEpic_ShouldKeepEarlierIssueDeletion_WhenIssueWasDeletedBeforeItsColumn()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var editorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, SpaceKey, space => space
                .AddEpic(ownerId, epic => epic
                    .WithName("Sprint")
                    .AddStatus(s => s.WithName("Doing").WithCategory(StatusCategory.InProgress))
                    .AddStatus(s => s.WithName("Done").WithCategory(StatusCategory.Completed))
                    .AddIssue(ownerId, 1)))
            .AddUser(editorId, builder => builder
                .SetSpaceAccessLevel(1, x => x.CanUpdateEpics = true)));
        var sprint = Sprint(organization);
        var issue = sprint.Statuses![1].Issues!.Single();
        await host.Controller<IssuesController>()
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.Delete(new IssueKey(SpaceKey, issue.IssueNumber!.Number).ToString()));
        var deletedBefore = await testScope.Database.Issues
            .AsNoTracking()
            .SingleAsync(x => x.Id == issue.Id);

        await RemoveDoingColumnAsync(organization.Id, editorId, sprint);

        var stored = await testScope.Database.Issues
            .AsNoTracking()
            .SingleAsync(x => x.Id == issue.Id);
        Assert.Equal(deletedBefore.DeletedAt, stored.DeletedAt);
        Assert.Equal(ownerId, stored.DeletedByUserId);
        var deleteLog = await testScope.Database.OrganizationLogs
            .Where(x => x.EntityType == LogEntityType.Issue
                && x.Action == LogAction.Delete
                && x.EntityId == issue.Id)
            .SingleAsync();
        Assert.Equal(ownerId, deleteLog.OwnerId);
    }

    [Fact]
    public async Task DeleteStatus_ShouldRecordDeletionInIssueHistory_WhenStatusHasIssue()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await InitializeAsync(testScope, ownerId);
        var sprint = Sprint(organization);
        var issueId = DoingIssueId(sprint);

        await host.Controller<StatusesController>()
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.Delete(StatusId(sprint, 1), CancellationToken.None));

        Assert.NotNull((await testScope.Database.Issues.AsNoTracking().SingleAsync(x => x.Id == issueId)).DeletedAt);
        Assert.True(await testScope.Database.OrganizationLogs
            .AnyAsync(x => x.EntityType == LogEntityType.Issue
                && x.Action == LogAction.Delete
                && x.EntityId == issueId));
    }

    [Fact]
    public async Task GetEpic_ShouldReturnActiveIssueCountPerColumn_WhenColumnsHaveIssues()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, SpaceKey, space => space
                .AddEpic(ownerId, epic => epic
                    .WithName("Sprint")
                    .AddStatus(s => s.WithName("Doing").WithCategory(StatusCategory.InProgress))
                    .AddIssue(ownerId, 1)
                    .AddIssue(ownerId, 1))));
        var sprint = Sprint(organization);
        var deleted = sprint.Statuses![1].Issues!.First();
        await host.Controller<IssuesController>()
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.Delete(new IssueKey(SpaceKey, deleted.IssueNumber!.Number).ToString()));

        var epic = await GetEpicAsync(organization.Id, ownerId, sprint.Id);

        Assert.Equal(0, epic.Statuses.Single(x => x.Id == StatusId(sprint, 0)).IssueCount);
        Assert.Equal(1, epic.Statuses.Single(x => x.Id == StatusId(sprint, 1)).IssueCount);
    }

    private const string SpaceKey = "COL";

    private static long DoingIssueId(Epic sprint)
    {
        return sprint.Statuses![1].Issues!.Single().Id;
    }

    private Task RemoveDoingColumnAsync(long organizationId, Guid userId, Epic sprint)
    {
        return UpdateEpicAsync(organizationId, userId, sprint.Id, "Sprint",
        [
            Column(StatusId(sprint, 0), "To do", StatusCategory.Created),
            Column(StatusId(sprint, 2), "Done", StatusCategory.Completed),
        ]);
    }

    /// <summary>
    /// A space with a "Sprint" board: its default column, "Doing" with one issue, and "Done".
    /// </summary>
    private static Task<Organization> InitializeAsync(WebApiTestHostScope testScope, Guid ownerId)
    {
        return testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, SpaceKey, space => space
                .AddEpic(ownerId, epic => epic
                    .WithName("Sprint")
                    .AddStatus(s => s.WithName("Doing").WithCategory(StatusCategory.InProgress))
                    .AddStatus(s => s.WithName("Done").WithCategory(StatusCategory.Completed))
                    .AddIssue(ownerId, 1))));
    }

    private static Space Space(Organization organization)
    {
        return organization.Spaces!.Single(x => x.Key == SpaceKey);
    }

    private static Epic Sprint(Organization organization)
    {
        return Space(organization).Epics!.Single(x => x.Name == "Sprint");
    }

    private static long StatusId(Epic epic, int index)
    {
        return epic.Statuses![index].Id;
    }

    private static UpdateEpicColumn Column(long? id, string name, StatusCategory category)
    {
        return new UpdateEpicColumn { Id = id, Name = name, Color = "#4774d4", Category = category };
    }

    private Task<EpicDto> GetEpicAsync(long organizationId, Guid userId, long epicId)
    {
        return _epicsController
            .WithOrganizationAuthorization(organizationId, userId)
            .Execute(x => x.Get(epicId, CancellationToken.None));
    }

    private Task UpdateEpicAsync(
        long organizationId,
        Guid userId,
        long epicId,
        string name,
        UpdateEpicColumn[]? columns)
    {
        var request = new UpdateEpicRequest { Name = name, Color = "#121212", Columns = columns };
        return _epicsController
            .WithOrganizationAuthorization(organizationId, userId)
            .Execute(x => x.Update(epicId, request, CancellationToken.None));
    }
}
