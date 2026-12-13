using System.Net;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.Services.Storage;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Ai;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.Services.AttributeRequests;
using Laraue.Apps.Boards.Services.Sorting;
using Laraue.Apps.Boards.WebApiHost.Controllers;
using Laraue.Apps.Boards.WebApiServices;
using Laraue.Core.DataAccess.Contracts;
using Laraue.Core.Exceptions.Web;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Laraue.Apps.Boards.Services.History;

namespace Laraue.Apps.Boards.IntegrationTests;

[Collection("IntegrationTest")]
public class IssuesControllerTests(WebApiTestHost host)  : IClassFixture<WebApiTestHost>
{
    private readonly Proxy<IssuesController> _issuesController = host.Controller<IssuesController>();
    
    [Fact]
    public async Task User_ShouldCreateIssue_WhenIsOrganizationOwner()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(x => 
        {
            x.DisplayName = "user1";
            x.Color = "#000000";
        });
        var organization = await testScope.InitializeOrganization(userId);

        var status = organization.GetStatus(0, 0, 0);
        var space = organization.GetSpace(0);
        var epic = organization.GetEpic(0, 0);
        
        var issueKey = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "New Issue",
                    StatusId = status.Id,
                    AssigneeId = userId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueKey!);
        Assert.NotNull(issue);
        Assert.Equal("New Issue", issue.Content);
        
        var issueNumber = await testScope.Database.IssueNumbers.FirstAsyncEF(e => e.IssueId == issue.Id);
        Assert.Equal(1, issueNumber.Number);
        
        var historyChange = await testScope.Database.OrganizationLogs.Include(x => x.Items).SingleAsyncEF();
        Assert.Equal(issue.Id, historyChange.EntityId);
        Assert.Equal(LogEntityType.Issue, historyChange.EntityType);
        Assert.Equal(LogAction.Create, historyChange.Action);
        // Created in the backlog, so its technical status isn't recorded.
        Assert.Equal(4, historyChange.Items!.Count);

        var spaceChange = historyChange.Items[0];
        var epicChange = historyChange.Items[1];
        var contentChange = historyChange.Items[2];
        var assigneeChange = historyChange.Items[3];
        
        Assert.Null(spaceChange.OldDisplayValue);
        Assert.Equal(space.Name, spaceChange.NewDisplayValue);
        Assert.Equal(space.Id.ToString(), spaceChange.NewValueId);
        Assert.Equal(PropertyType.Space, spaceChange.PropertyType);
        
        Assert.Null(epicChange.OldDisplayValue);
        Assert.Equal(epic.Name, epicChange.NewDisplayValue);
        Assert.Equal(epic.Id.ToString(), epicChange.NewValueId);
        Assert.Equal(PropertyType.Epic, epicChange.PropertyType);
        
        Assert.Null(contentChange.OldDisplayValue);
        Assert.Equal("New Issue", contentChange.NewDisplayValue);
        Assert.Null(contentChange.PropertyName);
        Assert.Equal(PropertyType.Content, contentChange.PropertyType);
        
        Assert.Null(assigneeChange.OldDisplayValue);
        Assert.Equal("user1", assigneeChange.NewDisplayValue);
        Assert.Equal(userId.ToString(), assigneeChange.NewValueId);
        Assert.Equal(PropertyType.Assignee, assigneeChange.PropertyType);
    }
    
    [Fact]
    public async Task Create_ShouldRecordStatus_WhenIssueIsCreatedOutsideBacklog()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e
                        .WithName("Sprint")
                        .AddStatus(b => b.WithName("In Progress")))));

        var status = organization.GetStatus(1, 1, 1);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "New Issue",
                    StatusId = status.Id,
                    AssigneeId = userId,
                }));

        var historyChange = await testScope.Database.OrganizationLogs.Include(x => x.Items).SingleAsyncEF();
        var statusChange = Assert.Single(historyChange.Items!, x => x.PropertyType == PropertyType.Status);
        Assert.Null(statusChange.OldDisplayValue);
        Assert.Equal("In Progress", statusChange.NewDisplayValue);
        Assert.Equal(status.Id.ToString(), statusChange.NewValueId);
    }

    [Fact]
    public async Task User_ShouldNotCreateIssue_WhenHasNoAccess()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            organization => organization.AddUser(participatorId));

        var status = organization.GetStatus(0, 0, 0);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "New Issue",
                    StatusId = status.Id,
                    AssigneeId = userId,
                })));
        
        var notFound = ex.HasInnerException<NotFoundException>();
        Assert.Equal($"Status: {status.Id} is not found", notFound.Message);
    }
    
    [Fact]
    public async Task User_ShouldCreateIssue_WhenHasGlobalAccessToCreateIssues()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            organization => organization
                .AddUser(participatorId, u => u
                    .SetGlobalAccessLevel(x => x.CanCreateIssues = true)));

        var status = organization.GetStatus(0, 0, 0);
        
        var issueId = await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "New Issue",
                    StatusId = status.Id,
                    AssigneeId = userId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueId!);
        Assert.NotNull(issue);
        Assert.Equal("New Issue", issue.Content);
        Assert.Equal(userId, issue.AssigneeId);
    }
    
    [Fact]
    public async Task User_ShouldCreateIssue_WhenHasIssuesAccessOnSpaceLevel()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            organization => organization
                .AddUser(participatorId, u => u
                    .SetSpaceAccessLevel(0, x => x.CanCreateIssues = true)));

        var status = organization.GetStatus(0, 0, 0);
        
        var issueId = await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "New Issue",
                    StatusId = status.Id,
                    AssigneeId = participatorId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueId!);
        Assert.NotNull(issue);
        Assert.Equal("New Issue", issue.Content);
        Assert.Equal(participatorId, issue.AssigneeId);
    }
    
    [Fact]
    public async Task User_ShouldNotCreateIssue_WhenHasIssuesAccessOnOtherSpaceLevel()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            organization => organization
                .AddSpace(userId)
                .AddUser(participatorId, u => u
                    .SetSpaceAccessLevel(0, x => x.CanCreateIssues = true)));

        var statusWhereSpaceAccessMissing = organization.GetStatus(1, 0, 0);
        
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "New Issue",
                    StatusId = statusWhereSpaceAccessMissing.Id,
                    AssigneeId = participatorId,
                })));
        
        var notFound = ex.HasInnerException<NotFoundException>();
        Assert.Equal($"Status: {statusWhereSpaceAccessMissing.Id} is not found", notFound.Message);
    }
    
    [Fact]
    public async Task User_ShouldUpdateIssue_WhenIsOrganizationOwner()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Hi")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest
                {
                    Title = "Title",
                    Content = "New",
                    AttributeValues = Array.Empty<AttributeValue>(),
                    AssigneeId = userId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.NotNull(issue);
        Assert.Equal("New", issue.Content);
    }
    
    [Fact]
    public async Task User_ShouldNotUpdateIssue_WhenHasNotAccess()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetGlobalAccessLevel( x => x.CanCreateIssues = true))
                .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Hi")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest
                {
                    Title = "Title",
                    Content = "New",
                    AttributeValues = Array.Empty<AttributeValue>(),
                    AssigneeId = userId,
                })));
        
        var notFound = ex.HasInnerException<ForbiddenException>();
        Assert.Equal($"Issue: {issueData.Key} update is forbidden", notFound.Message);
    }

    [Fact]
    public async Task Create_ShouldReturnBadRequest_WhenContentIsTooLong()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var status = organization.GetStatus(0, 0, 0);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = new string('a', Constraints.MaxContentLength + 1),
                    StatusId = status.Id,
                    AssigneeId = userId,
                })));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.False(await testScope.Database.Issues.AnyAsyncEF());
    }

    [Fact]
    public async Task Update_ShouldReturnBadRequest_WhenContentIsTooLong()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Hi")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest
                {
                    Title = "Title",
                    Content = new string('a', Constraints.MaxContentLength + 1),
                    AttributeValues = Array.Empty<AttributeValue>(),
                    AssigneeId = userId,
                })));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.Equal("Hi", issue!.Content);
    }

    [Fact]
    public async Task User_ShouldUpdateIssue_WhenHasGlobalAccessToUpdateIssues()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(u => u.DisplayName = "first_user");
        var participatorId = await testScope.CreateUser(u => u.DisplayName = "second_user");
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetGlobalAccessLevel( x => x.CanUpdateIssues = true))
                .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Hi")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest
                {
                    Title = "Title",
                    Content = "New",
                    AttributeValues = Array.Empty<AttributeValue>(),
                    AssigneeId = participatorId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.NotNull(issue);
        Assert.Equal("New", issue.Content);

        var historyChange = await testScope.Database.OrganizationLogs.Include(x => x.Items).SingleAsyncEF();
        Assert.Equal(issue.Id, historyChange.EntityId);
        Assert.Equal(LogEntityType.Issue, historyChange.EntityType);
        Assert.Equal(LogAction.Update, historyChange.Action);
        Assert.Equal(2, historyChange.Items!.Count);

        var contentChange = historyChange.Items[0];
        var assigneeChange = historyChange.Items[1];
        
        Assert.Equal("Hi", contentChange.OldDisplayValue);
        Assert.Equal("New", contentChange.NewDisplayValue);
        Assert.Null(contentChange.PropertyName);
        Assert.Null(contentChange.PropertyName);
        Assert.Equal(PropertyType.Content, contentChange.PropertyType);
        
        Assert.Equal("first_user", assigneeChange.OldDisplayValue);
        Assert.Equal("second_user", assigneeChange.NewDisplayValue);
        Assert.Null(assigneeChange.PropertyName);
        Assert.Equal(userId.ToString(), assigneeChange.OldValueId);
        Assert.Equal(participatorId.ToString(), assigneeChange.NewValueId);
        Assert.Null(assigneeChange.PropertyName);
        Assert.Equal(PropertyType.Assignee, assigneeChange.PropertyType);
    }
    
    [Fact]
    public async Task User_ShouldUpdateIssue_WhenHasAccessToUpdateIssuesOnSpaceLevel()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetSpaceAccessLevel(0, x => x.CanUpdateIssues = true))
                .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Hi")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest
                {
                    Title = "Title",
                    Content = "New",
                    AttributeValues = Array.Empty<AttributeValue>(),
                    AssigneeId = participatorId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.NotNull(issue);
        Assert.Equal("New", issue.Content);
        Assert.Equal(participatorId, issue.AssigneeId);
    }
    
    [Fact]
    public async Task User_ShouldDeleteIssue_WhenIsOrganizationOwner()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(issueData.Key));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.Null(issue);
        
        var historyChange = await testScope.Database.OrganizationLogs.Include(x => x.Items).SingleAsyncEF();
        Assert.Equal(issueData.Issue.Id, historyChange.EntityId);
        Assert.Equal(LogEntityType.Issue, historyChange.EntityType);
        Assert.Equal(LogAction.Delete, historyChange.Action);
        Assert.Empty(historyChange.Items!);
    }

    [Fact]
    public async Task User_ShouldSoftDeleteIssue_WhenIsOrganizationOwner()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(issueData.Key));

        // The row itself must survive the delete - only FindIssueByKey (which excludes
        // soft-deleted rows) should treat it as gone.
        var issue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.NotNull(issue.DeletedAt);
        Assert.Equal(userId, issue.DeletedByUserId);
    }

    [Fact]
    public async Task Create_ShouldComputeInitialLexoRankIgnoringSoftDeletedIssues_WhenOnlyExistingIssueWasDeleted()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, issue => issue.WithContent("First")));

        var firstIssue = organization.GetIssueData(0, 0, 0, 0);
        var status = organization.GetStatus(0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(firstIssue.Key));

        var secondIssueKey = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(new CreateIssueRequest
            {
                Title = "Title",
                Content = "Second",
                StatusId = status.Id,
                AssigneeId = userId,
            }));

        var secondIssue = await testScope.Database.FindIssueByKey(organization.Id, secondIssueKey!);
        Assert.NotNull(secondIssue);
        // Same rank a very first issue in the organization would get - proves the deleted
        // issue's LexoRank was not used as the base to compute this one.
        Assert.Equal("0|hzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", secondIssue.LexoRank);
    }

    [Fact]
    public async Task GetIssuesByStatus_ShouldNotReturnSoftDeletedIssue_WhenIssueWasDeleted()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Kept"))
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Deleted")));

        var status = organization.GetStatus(0, 0, 0);
        var deletedIssue = organization.GetIssueData(0, 0, 0, 1);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(deletedIssue.Key));

        var result = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssuesByStatus(status.Id, new GetIssuesRequest { Take = 20 }));

        var issue = Assert.Single(result!.Data);
        Assert.Equal("Kept", issue.Content);
    }

    [Fact]
    public async Task GetIssueHistory_ShouldStillReturnHistory_WhenIssueWasDeleted()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, issue => issue.WithContent("Doomed issue")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(issueData.Key, new UpdateIssueRequest
            {
                Title = "Title",
                AssigneeId = userId,
                Content = "Updated before delete",
            }));

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(issueData.Key));

        var request = new GetIssueHistoryRequest
        {
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 10,
            }
        };

        var historyData = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssueHistory(issueData.Key, request));

        Assert.Equal(2, historyData!.Data.Count);
        Assert.Equal(LogAction.Delete, historyData.Data[0].Action);
        Assert.Equal(LogAction.Update, historyData.Data[1].Action);
    }

    [Fact]
    public async Task User_ShouldNotDeleteIssue_WhenHasNotAccess()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId,  u => u
                    .SetGlobalAccessLevel( x => x.CanCreateIssues = true))
                .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Hi")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Delete(issueData.Key)));
        
        var notFound = ex.HasInnerException<ForbiddenException>();
        Assert.Equal($"Issue: {issueData.Key} delete is forbidden", notFound.Message);
    }
    
    [Fact]
    public async Task User_ShouldDeleteIssue_WhenHasGlobalAccessToDeleteIssues()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId,  u => u
                    .SetGlobalAccessLevel( x => x.CanDeleteIssues = true))
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Delete(issueData.Key));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.Null(issue);
    }

    [Fact]
    public async Task User_ShouldDeleteIssue_WhenHasAccessToDeleteIssuesOnSpaceLevel()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId,  u => u
                    .SetSpaceAccessLevel(0, x => x.CanDeleteIssues = true))
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Delete(issueData.Key));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.Null(issue);
    }

    [Fact]
    public async Task User_ShouldViewIssue_WhenIsOrganizationOwner()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(user => user.DisplayName = "assignee");
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        var issueDto = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssue(issueData.Key));

        var space = organization.GetSpace(0);
        Assert.NotNull(issueDto);
        Assert.Equal(userId, issueDto.AssigneeId);
        Assert.Equal("assignee", issueDto.Assignee.DisplayName);
        Assert.Equal("AS", issueDto.Assignee.Initials);
        Assert.True(issueDto.Assignee.IsCurrentUser);
        Assert.Equal(space.Key, issueDto.SpaceKey);
        Assert.Equal(space.Name, issueDto.SpaceName);
    }
    
    [Fact]
    public async Task User_ShouldNotViewIssue_WhenHasNotPermissions()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId)
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetIssue(issueData.Key)));
        
        var notFound = ex.HasInnerException<NotFoundException>();
        Assert.Equal($"Issue: {issueData.Key} is not found or not accessible", notFound.Message);
    }

    [Fact]
    public async Task User_ShouldViewIssue_WhenHasGlobalAccessToReadIssues()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetGlobalAccessLevel( x => x.CanRead = true))
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        var issueDto = await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetIssue(issueData.Key));
        
        Assert.NotNull(issueDto);
        Assert.False(issueDto.Assignee.IsCurrentUser);
    }

    [Fact]
    public async Task GetIssue_ShouldReturnTelegramSource_WhenIssueWasCreatedFromTelegramMessage()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId)
                .AddIssueToDefaultStatus(userId));

        var telegramIssue = organization.GetIssueData(0, 0, 0, 0);
        var webIssue = organization.GetIssueData(0, 0, 0, 1);
        var sentAt = new DateTime(2026, 10, 20, 9, 30, 0, DateTimeKind.Utc);

        var message = new TelegramMessage
        {
            ExternalChatId = -1007777777777,
            ExternalMessageId = 12,
            SenderId = userId,
            SentAt = sentAt,
            LinkedTelegramChat = new LinkedTelegramChat
            {
                ExternalChatId = -1007777777777,
                Title = "Team",
                Username = "team_chat",
                OrganizationId = organization.Id,
                DestinationType = LinkDestinationType.Status,
                DestinationId = organization.GetStatus(0, 0, 0).Id,
            },
        };
        testScope.Database.Add(message);
        await testScope.Database.SaveChangesAsync();
        await testScope.Database.Issues
            .Where(x => x.Id == telegramIssue.Issue.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.TelegramMessageId, message.Id));

        var telegramIssueDto = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssue(telegramIssue.Key));
        var webIssueDto = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssue(webIssue.Key));

        var source = telegramIssueDto!.Source;
        Assert.NotNull(source);
        Assert.False(source.IsPrivateChat);
        Assert.Equal("Team", source.ChatTitle);
        Assert.Equal(telegramIssueDto.Owner, source.Sender);
        Assert.Equal(sentAt, source.SentAt);
        Assert.Equal("https://t.me/team_chat/12", source.MessageUrl);
        Assert.Null(webIssueDto!.Source);
    }

    [Fact]
    public async Task User_ShouldViewIssue_WhenHasSpaceAccessToReadIssues()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetSpaceAccessLevel(0, x => x.CanRead = true))
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        
        var issueDto = await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetIssue(issueData.Key));
        
        Assert.NotNull(issueDto);
    }

    [Fact]
    public async Task User_ShouldSearchAllIssues_WhenHasIssuesAccessOnGlobalLevel()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetGlobalAccessLevel(x => x.CanRead = true))
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Hi"))
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("John")));
        
        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    SearchString = "jo",
                    Page = 0,
                    PerPage = 10,
                }));
        
        Assert.NotNull(issuesResult);
        var issueDto = Assert.Single(issuesResult.Data);
        Assert.Equal("John", issueDto.Content);
        Assert.False(issueDto.CanEdit);
    }
    
    [Fact]
    public async Task Search_ShouldReturnSpaceIcon_Always()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, issue => issue.WithContent("John")));
        await testScope.Database.Spaces
            .Where(x => x.Id == organization.GetSpace(0).Id)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Icon, AppIcon.Rocket));

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    SearchString = "jo",
                    Page = 0,
                    PerPage = 10,
                }));

        Assert.Equal(AppIcon.Rocket, Assert.Single(issuesResult!.Data).Space.Icon);
    }

    [Fact]
    public async Task User_ShouldSearchIssues_WhenSoftDeletedSpaceSharesKeyWithLiveSpace()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, "TEX", space => space
                    .AddEpic(userId, epic => epic
                        .AddIssue(userId, 0, issue => issue.WithContent("John"))))
                .AddSpace(userId, "OLD"));

        // The unique index on the key is filtered by deleted_at, so a deleted space may share a live one's key.
        var deletedSpaceId = organization.GetSpace(2).Id;
        await testScope.Database.Spaces
            .Where(x => x.Id == deletedSpaceId)
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.Key, "TEX")
                .SetProperty(p => p.DeletedAt, DateTime.UtcNow));

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    SearchString = "jo",
                    Page = 0,
                    PerPage = 10,
                }));

        var issueDto = Assert.Single(issuesResult!.Data);
        Assert.Equal("John", issueDto.Content);
    }

    [Fact]
    public async Task User_ShouldSearchOnlyPermittedSpaceIssues_WhenHasIssuesAccessOnSpaceLevel()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetSpaceAccessLevel(1, x => { x.CanRead = true; x.CanUpdateIssues = true; }))
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("John 1"))
                .AddSpace(userId, space => space
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0, issue => issue.WithContent("John 2")))));
        
        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    SearchString = "jo",
                    Page = 0,
                    PerPage = 10,
                }));
        
        Assert.NotNull(issuesResult);
        var issueDto = Assert.Single(issuesResult.Data);
        Assert.Equal("John 2", issueDto.Content);
        Assert.True(issueDto.CanEdit);
    }

    [Fact]
    public async Task User_ShouldFindIssueByItsKey_WhenSearchStringIsAnIssueKey()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, issue => issue.WithTitle("First"))
                .AddIssueToDefaultStatus(userId, issue => issue.WithTitle("Second")));
        var second = organization.GetIssueData(0, 0, 0, 1);

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    SearchString = second.Key.ToLowerInvariant(),
                    Page = 0,
                    PerPage = 10,
                }));

        Assert.NotNull(issuesResult);
        Assert.Equal(second.Key, Assert.Single(issuesResult.Data).Key);
    }

    [Fact]
    public async Task User_ShouldFindIssuesWithThatNumberInEverySpace_WhenSearchStringIsANumber()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, issue => issue.WithTitle("First"))
                .AddIssueToDefaultStatus(userId, issue => issue.WithTitle("Second"))
                .AddSpace(userId, "TEX", space => space
                    .AddEpic(userId, epic => epic
                        .AddIssue(userId, 0, issue => issue.WithTitle("Other first")))));

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    SearchString = " 1 ",
                    Page = 0,
                    PerPage = 10,
                }));

        Assert.NotNull(issuesResult);
        Assert.Equal(
            ["First", "Other first"],
            issuesResult.Data
                .Select(x => x.Title)
                .Order());
    }

    [Fact]
    public async Task User_ShouldFindIssuesMentioningTheNumber_WhenSearchStringIsANumber()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, issue => issue.WithTitle("First"))
                .AddIssueToDefaultStatus(userId, issue => issue
                    .WithTitle("Second")
                    .WithContent("Fixed in build 250")));

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    SearchString = "250",
                    Page = 0,
                    PerPage = 10,
                }));

        Assert.NotNull(issuesResult);
        Assert.Equal("Second", Assert.Single(issuesResult.Data).Title);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("tex-2")]
    public async Task User_ShouldGetIssueWithThatKeyFirst_WhenSearchStringIsANumberOrKey(string searchString)
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, "TEX", space => space
                    .AddEpic(userId, epic => epic
                        .AddIssue(userId, 0, issue => issue.WithTitle("About TEX-2"))
                        .AddIssue(userId, 0, issue => issue.WithTitle("Second")))));

        // By title "About TEX-2" comes first; the issue TEX-2 itself still goes before it.
        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    SearchString = searchString,
                    Sorting = new ByPropertyIssueSorting
                    {
                        Direction = SortingDirection.Ascending,
                        Property = IssueProperty.Title,
                    },
                    Page = 0,
                    PerPage = 10,
                }));

        Assert.NotNull(issuesResult);
        Assert.Equal(
            ["Second", "About TEX-2"],
            issuesResult.Data
                .Select(x => x.Title));
    }

    [Fact]
    public async Task User_ShouldSearchIssuesByEpicStatus_WhenEpicStatusesProvided()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Backlog Issue"))
                .AddSpace(userId, space => space
                    .AddEpic(userId, e => e
                        .WithStatus(EpicStatus.Done)
                        .AddIssue(userId, 0, issue => issue.WithContent("Done Epic Issue")))));

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    EpicStatuses = new[] { EpicStatus.Done },
                    Page = 0,
                    PerPage = 10,
                }));

        Assert.NotNull(issuesResult);
        var issueDto = Assert.Single(issuesResult.Data);
        Assert.Equal("Done Epic Issue", issueDto.Content);
    }

    [Fact]
    public async Task User_ShouldSearchIssuesByStatusCategory_WhenStatusCategoriesProvided()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Not started issue"))
                .AddSpace(userId, space => space
                    .AddEpic(userId, e => e
                        .AddStatus(s => s.WithName("Review").WithCategory(StatusCategory.InProgress))
                        .AddStatus(s => s.WithName("Done").WithCategory(StatusCategory.Completed))
                        .AddIssue(userId, 1, issue => issue.WithContent("Review issue"))
                        .AddIssue(userId, 2, issue => issue.WithContent("Done issue")))));

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    StatusCategories = new[] { StatusCategory.InProgress, StatusCategory.Completed },
                    Page = 0,
                    PerPage = 10,
                }));

        Assert.NotNull(issuesResult);
        Assert.Equal(
            new HashSet<string?> { "Review issue", "Done issue" },
            issuesResult.Data.Select(x => x.Content).ToHashSet());
    }

    [Fact]
    public async Task User_ShouldSearchIssuesInReview_WhenReviewStatusCategoryProvided()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Not started issue"))
                .AddSpace(userId, space => space
                    .AddEpic(userId, e => e
                        .AddStatus(s => s.WithName("In Progress").WithCategory(StatusCategory.InProgress))
                        .AddStatus(s => s.WithName("Review").WithCategory(StatusCategory.Review))
                        .AddStatus(s => s.WithName("Done").WithCategory(StatusCategory.Completed))
                        .AddIssue(userId, 1, issue => issue.WithContent("In progress issue"))
                        .AddIssue(userId, 2, issue => issue.WithContent("Review issue"))
                        .AddIssue(userId, 3, issue => issue.WithContent("Done issue")))));

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    StatusCategories = new[] { StatusCategory.Review },
                    Page = 0,
                    PerPage = 10,
                }));

        Assert.NotNull(issuesResult);
        var issue = Assert.Single(issuesResult.Data);
        Assert.Equal("Review issue", issue.Content);
        Assert.Equal(StatusCategory.Review, issue.Status!.Category);
    }

    [Theory]
    [InlineData("all", 3)]
    [InlineData("owner", 2)]
    [InlineData("member", 1)]
    [InlineData("both", 3)]
    [InlineData("unknown", 0)]
    public async Task IssueLists_ShouldFilterByAssignees_BeforePagination(string selection, int expectedCount)
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(memberId, u => u.SetGlobalAccessLevel(x => x.CanRead = true))
                .AddIssueToDefaultStatus(userId)
                .AddIssueToDefaultStatus(memberId)
                .AddIssueToDefaultStatus(userId));
        Guid[] assigneeIds = selection switch
        {
            "owner" => [userId],
            "member" => [memberId],
            "both" => [userId, memberId],
            "unknown" => [Guid.NewGuid()],
            _ => [],
        };

        var search = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(new SearchRequest
            {
                AssigneeIds = assigneeIds,
                Page = 0,
                PerPage = 1,
            }));
        Assert.Equal(Math.Min(1, expectedCount), search!.Data.Count());
        Assert.Equal(expectedCount > 1, search.HasNextPage);
        Assert.All(search.Data, issue => Assert.True(assigneeIds.Length == 0 || assigneeIds.Contains(issue.AssigneeId)));

        var columns = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetBoard(new GetBoardRequest
            {
                AssigneeIds = assigneeIds,
                EpicId = organization.GetEpic(0, 0).Id,
                Take = 1,
            }));
        var column = Assert.Single(columns!);
        Assert.Equal(expectedCount, column.Items.TotalCount);
        Assert.Equal(expectedCount > 1, column.Items.HasNext);
        Assert.All(column.Items.Data, issue => Assert.True(assigneeIds.Length == 0 || assigneeIds.Contains(issue.AssigneeId)));

        var status = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssuesByStatus(organization.GetStatus(0, 0, 0).Id, new GetIssuesRequest
            {
                AssigneeIds = assigneeIds,
                Skip = 1,
                Take = 1,
            }));
        Assert.Equal(Math.Min(1, Math.Max(0, expectedCount - 1)), status!.Data.Count());
        Assert.Equal(expectedCount > 2, status.HasNext);
        Assert.All(status.Data, issue => Assert.True(assigneeIds.Length == 0 || assigneeIds.Contains(issue.AssigneeId)));
    }

    [Fact]
    public async Task User_ShouldGetBoard_WhenIsOrganizationOwner()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("John 1"))
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("John 2")));

        var epic = organization.GetEpic(0, 0);
        
        var boardColumns = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetBoard(
                new GetBoardRequest
                {
                    SearchString = "jo",
                    EpicId = epic.Id,
                    Take = 10
                }));
        
        Assert.NotNull(boardColumns);
        var boardColumn = Assert.Single(boardColumns);
        Assert.Equal(2, boardColumn.Items.TotalCount);
    }
    
    [Fact]
    public async Task User_ShouldNotGetBoard_WhenHasNotAccess()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializePersonalOrganization(
            userId,
            o => o
                .AddUser(participatorId)
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("John 1"))
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("John 2")));

        var epic = organization.GetEpic(0, 0);
        
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetBoard(
                new GetBoardRequest
                {
                    EpicId = epic.Id,
                    Take = 10
                })));
        
        var notFound = ex.HasInnerException<NotFoundException>();
        Assert.Equal($"Epic: {epic.Id} is not found", notFound.Message);
    }

    [Fact]
    public async Task UpdateStatus_ShouldRecordOnlyEpicChange_WhenIssueIsMovedToBacklog()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                // A space other than the first gets the default Backlog epic (index 0) with its "New"
                // status added by the builder; every epic also gets that default status at index 0.
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e
                        .WithName("Sprint")
                        .AddStatus(b => b.WithName("In Progress"))
                        .AddIssue(userId, 1))));

        var issueData = organization.GetIssueData(1, 1, 1, 0);
        var backlogStatus = organization.GetStatus(1, 0, 0);

        var request = new UpdateIssuesStatusRequest { IssueKeys = [issueData.Key], StatusId = backlogStatus.Id };
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request));

        var historyChange = await testScope.Database.OrganizationLogs.Include(x => x.Items).SingleAsyncEF();
        var epicChange = Assert.Single(historyChange.Items!);
        Assert.Equal(PropertyType.Epic, epicChange.PropertyType);
        Assert.Equal("Sprint", epicChange.OldDisplayValue);
        Assert.Equal("Backlog", epicChange.NewDisplayValue);
    }

    [Fact]
    public async Task UpdateStatus_ShouldRecordStatusChange_WhenIssueIsMovedOutOfBacklog()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e
                        .WithName("Sprint")
                        .AddStatus(b => b.WithName("In Progress"))))
                .AddIssueToDefaultStatus(userId));

        // The first space's default epic is its Backlog.
        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var sprintStatus = organization.GetStatus(1, 1, 1);

        var request = new UpdateIssuesStatusRequest { IssueKeys = [issueData.Key], StatusId = sprintStatus.Id };
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request));

        var historyChange = await testScope.Database.OrganizationLogs.Include(x => x.Items).SingleAsyncEF();
        Assert.Equal(
            [PropertyType.Space, PropertyType.Epic, PropertyType.Status],
            historyChange.Items!.Select(x => x.PropertyType));
        Assert.Equal("New", historyChange.Items[2].OldDisplayValue);
        Assert.Equal("In Progress", historyChange.Items[2].NewDisplayValue);
    }

    /// <summary>
    /// The Sprint epic is created first, so its "In Progress" issue gets a lower rank than the backlog ones.
    /// </summary>
    private static async Task<(Organization Organization, Guid UserId)> CreateOrganizationWithThreeBacklogIssues(
        WebApiTestHostScope testScope)
    {
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e
                        .WithName("Sprint")
                        .AddStatus(b => b.WithName("In Progress"))
                        .AddIssue(userId, 1)))
                .AddIssueToDefaultStatus(userId)
                .AddIssueToDefaultStatus(userId)
                .AddIssueToDefaultStatus(userId));

        return (organization, userId);
    }

    private static async Task<string> GetRank(WebApiTestHostScope testScope, Issue issue)
    {
        var entity = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issue.Id);
        return entity.LexoRank;
    }

    [Fact]
    public async Task UpdateStatus_ShouldMoveIssueToTopOfColumn_WhenStatusChanged()
    {
        using var testScope = host.CreateTestScope();
        var (organization, userId) = await CreateOrganizationWithThreeBacklogIssues(testScope);
        var movedIssue = organization.GetIssueData(0, 0, 0, 2);
        var columnIssue = organization.GetIssueData(1, 1, 1, 0);
        var sprintStatus = organization.GetStatus(1, 1, 1);

        var request = new UpdateIssuesStatusRequest { IssueKeys = [movedIssue.Key], StatusId = sprintStatus.Id };
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request));

        var movedRank = await GetRank(testScope, movedIssue.Issue);
        var columnRank = await GetRank(testScope, columnIssue.Issue);
        Assert.True(string.CompareOrdinal(movedRank, columnRank) < 0);
    }

    [Fact]
    public async Task UpdateStatus_ShouldKeepRelativeOrderOfMovedIssues_WhenSeveralIssuesMoved()
    {
        using var testScope = host.CreateTestScope();
        var (organization, userId) = await CreateOrganizationWithThreeBacklogIssues(testScope);
        var second = organization.GetIssueData(0, 0, 0, 1);
        var third = organization.GetIssueData(0, 0, 0, 2);
        var columnIssue = organization.GetIssueData(1, 1, 1, 0);
        var sprintStatus = organization.GetStatus(1, 1, 1);

        var request = new UpdateIssuesStatusRequest { IssueKeys = [third.Key, second.Key], StatusId = sprintStatus.Id };
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request));

        var secondRank = await GetRank(testScope, second.Issue);
        var thirdRank = await GetRank(testScope, third.Issue);
        var columnRank = await GetRank(testScope, columnIssue.Issue);
        Assert.True(string.CompareOrdinal(secondRank, thirdRank) < 0);
        Assert.True(string.CompareOrdinal(thirdRank, columnRank) < 0);
    }

    [Fact]
    public async Task UpdateStatus_ShouldNotChangeRank_WhenIssueIsAlreadyInStatus()
    {
        using var testScope = host.CreateTestScope();
        var (organization, userId) = await CreateOrganizationWithThreeBacklogIssues(testScope);
        var lastIssue = organization.GetIssueData(0, 0, 0, 2);
        var backlogStatus = organization.GetStatus(0, 0, 0);
        var rankBefore = await GetRank(testScope, lastIssue.Issue);

        var request = new UpdateIssuesStatusRequest { IssueKeys = [lastIssue.Key], StatusId = backlogStatus.Id };
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request));

        Assert.Equal(rankBefore, await GetRank(testScope, lastIssue.Issue));
    }

    [Fact]
    public async Task User_ShouldMoveIssue_WhenIsOwner()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, s => s
                    .WithName("NEW SPACE")
                    .AddEpic(userId, e => e
                        .WithName("NEW EPIC")
                        .AddStatus(b => b
                            .WithName("NEW STATUS"))))
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var defaultSpace = organization.GetSpace(0);
        var defaultEpic = organization.GetEpic(0, 0);
        var defaultStatus = organization.GetStatus(0, 0, 0);
        var newSpace = organization.GetSpace(1);
        var newEpic = organization.GetEpic(1, 1);
        var newStatus = organization.GetStatus(1, 1, 1);

        var request = new UpdateIssuesStatusRequest { IssueKeys = [issueData.Key], StatusId = newStatus.Id };
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request));

        var issue = await testScope.Database.Issues.FirstAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.Equal(newStatus.Id, issue.StatusId);
        
        var historyChange = await testScope.Database.OrganizationLogs.Include(x => x.Items).SingleAsyncEF();
        Assert.Equal(issue.Id, historyChange.EntityId);
        Assert.Equal(LogEntityType.Issue, historyChange.EntityType);
        Assert.Equal(LogAction.Update, historyChange.Action);
        Assert.Equal(3, historyChange.Items!.Count);
        
        var spaceChange = historyChange.Items[0];
        var epicChange = historyChange.Items[1];
        var statusChange = historyChange.Items[2];
        
        Assert.Equal(defaultSpace.Name, spaceChange.OldDisplayValue);
        Assert.Equal("NEW SPACE", spaceChange.NewDisplayValue);
        Assert.Equal(defaultSpace.Id.ToString(), spaceChange.OldValueId);
        Assert.Equal(newSpace.Id.ToString(), spaceChange.NewValueId);
        Assert.Equal(PropertyType.Space, spaceChange.PropertyType);
        
        Assert.Equal(defaultEpic.Name, epicChange.OldDisplayValue);
        Assert.Equal("NEW EPIC", epicChange.NewDisplayValue);
        Assert.Equal(defaultEpic.Id.ToString(), epicChange.OldValueId);
        Assert.Equal(newEpic.Id.ToString(), epicChange.NewValueId);
        Assert.Equal(PropertyType.Epic, epicChange.PropertyType);
        
        Assert.Equal(defaultStatus.Name, statusChange.OldDisplayValue);
        Assert.Equal("NEW STATUS", statusChange.NewDisplayValue);
        Assert.Equal(defaultStatus.Id.ToString(), statusChange.OldValueId);
        Assert.Equal(newStatus.Id.ToString(), statusChange.NewValueId);
        Assert.Equal(PropertyType.Status, statusChange.PropertyType);
    }

    [Fact]
    public async Task User_ShouldPostComment_WhenCommentGivenOnStatusMove()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e
                        .AddStatus(b => b.WithName("NEW STATUS"))))
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var newStatus = organization.GetStatus(1, 1, 1);

        var request = new UpdateIssuesStatusRequest
        {
            IssueKeys = [issueData.Key],
            StatusId = newStatus.Id,
            Comment = "Moving this along",
        };
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request));

        var comment = await testScope.Database.IssueComments.SingleAsyncEF(x => x.IssueId == issueData.Issue.Id);
        Assert.Equal("Moving this along", comment.Text);
        Assert.Equal(userId, comment.OwnerId);
    }

    [Fact]
    public async Task User_ShouldMoveIssue_WhenHasCreateIssuesAccessInEpicAndIssueUpdateAccess()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetGlobalAccessLevel(x => { x.CanCreateIssues = true; x.CanUpdateIssues = true; }))
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e.AddStatus()))
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var newStatus = organization.GetStatus(1, 1, 1);
        
        var request = new UpdateIssuesStatusRequest { IssueKeys = [issueData.Key], StatusId = newStatus.Id };
        var keysMap = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request));

        var issue = await testScope.Database.Issues
            .Where(x => x.Id == issueData.Issue.Id)
            .Select(x => new { x.StatusId, Key = new IssueKey(x.Status!.Epic!.Space!.Key, x.IssueNumber!.Number) })
            .FirstAsyncEF();
        
        Assert.Equal(newStatus.Id, issue.StatusId);
        
        var pair = Assert.Single(keysMap!);
        Assert.Equal(issueData.Key, pair.Key);
        Assert.Equal(issue.Key.ToString(), pair.Value);
        Assert.NotEqual(pair.Key, pair.Value);
    }

    [Fact]
    public async Task User_ShouldNotMoveIssue_WhenHasCreateIssuesAccessInEpicButIssueUpdateAccessMissing()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetGlobalAccessLevel(x => x.CanCreateIssues = true))
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e.AddStatus()))
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var newStatus = organization.GetStatus(1, 1, 1);
        
        var request = new UpdateIssuesStatusRequest { IssueKeys = [issueData.Key], StatusId = newStatus.Id };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.UpdateStatus(request)));
        
        var notFound = ex.HasInnerException<ForbiddenException>();
        Assert.Equal($"Issue: {issueData.Key} is not available for this action", notFound.Message);
    }

    [Fact]
    public async Task User_ShouldNotMoveIssue_WhenHasIssueUpdateAccessButCreateIssueAccessIsMissing()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetGlobalAccessLevel(x => x.CanUpdateIssues = true))
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e.AddStatus()))
                .AddIssueToDefaultStatus(userId));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var newStatus = organization.GetStatus(1, 1, 1);
        
        var request = new UpdateIssuesStatusRequest { IssueKeys = [issueData.Key], StatusId = newStatus.Id };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.UpdateStatus(request)));
        
        var notFound = ex.HasInnerException<NotFoundException>();
        Assert.Equal($"Status: {newStatus.Id} is not found", notFound.Message);
    }
    
    
    [Fact]
    public async Task User_ShouldMovePersonalIssue_WhenStatusExists()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializePersonalOrganization(
            userId,
            o => o
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e
                        .AddStatus(st => st.WithName("Beautiful status"))
                        .AddIssue(userId, 0))));

        var issueData = organization.GetIssueData(1, 1, 0, 0);
        var newStatus = organization.GetStatus(1, 1, 1);
        
        var request = new UpdateIssuesStatusRequest { IssueKeys = [issueData.Key], StatusId = newStatus.Id };
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.NotNull(issue);
        Assert.Equal(newStatus.Id, issue.StatusId);
    }
    
    [Fact]
    public async Task User_ShouldNotMovePersonalIssue_WhenStatusNotExists()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializePersonalOrganization(
            userId,
            o => o
                .AddSpace(userId, s => s
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0))));

        var issueData = organization.GetIssueData(1, 1, 0, 0);

        var request = new UpdateIssuesStatusRequest { IssueKeys = [issueData.Key], StatusId = 0 };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateStatus(request)));
        
        var notFoundException = ex.HasInnerException<NotFoundException>();
        Assert.Equal("Status: 0 is not found", notFoundException.Message);
    }
    
    [Fact]
    public async Task User_ShouldSeeIssueComments_WhenIssueAvailable()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(
                    participatorId,
                    permissions => permissions
                        .SetGlobalAccessLevel(l => l.CanRead = true))
                .AddIssueToDefaultStatus(userId, builder => builder
                    .AddComment(userId, "Comment 1")
                    .AddComment(participatorId, "Comment 2")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        var request = new GetIssueCommentsRequest
        {
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 8,
            }
        };
        
        var commentsData = await _issuesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetIssueComments(issueData.Key, request));

        var data = commentsData!.Data;
        Assert.Equal(2, data.Count);

        var userComment = data[0];
        var participatorComment = data[1];
        
        Assert.False(userComment.CanModify);
        Assert.Equal("Comment 1", userComment.Text);
        
        Assert.True(participatorComment.CanModify);
        Assert.Equal("Comment 2", participatorComment.Text);
    }

    [Fact]
    public async Task GetIssueComments_ShouldReturnEachCommentsAttachments_WhenSomeCommentsHaveFiles()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddIssueToDefaultStatus(userId));
        var issueData = organization.GetIssueData(0, 0, 0, 0);

        // A PNG signature is enough for the type check.
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5];
        var file = await testScope.Services.GetRequiredService<IStorageFilesService>().Upload(
            organization.Id,
            "photo.png",
            AttachmentFileTypes.Png,
            png,
            CancellationToken.None);

        var coreIssuesService = testScope.Services.GetRequiredService<ICoreIssuesService>();
        await using (var transaction = await testScope.Database.Database.BeginTransactionAsync())
        {
            await coreIssuesService.AddComment(issueData.Issue.Id, userId, "See the photo", [file], CancellationToken.None);
            await coreIssuesService.AddComment(issueData.Issue.Id, userId, "No files here", [], CancellationToken.None);
            await transaction.CommitAsync();
        }

        var comments = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssueComments(
                issueData.Key,
                new GetIssueCommentsRequest { Pagination = new PaginationData { Page = 0, PerPage = 10 } }));

        Assert.Collection(
            comments!.Data,
            withFile => Assert.Equal("photo.png", Assert.Single(withFile.Attachments).FileName),
            withoutFile => Assert.Empty(withoutFile.Attachments));
    }
    
    [Fact]
    public async Task User_ShouldSeeIssueHistory_WhenIssueAvailable()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(x =>
        {
            x.DisplayName = "user1";
            x.Color = "#111111";
        });
        var participatorId = await testScope.CreateUser(x =>
        {
            x.DisplayName = "user2";
            x.Color = "#222222";
        });
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer
                .AddUser(participatorId)
                .AddListAttribute("Type", ["Bug", "Feature"])
                .AddListAttribute("Urgency", ["Low", "High"], "#333333")
                .AddTextAttribute("Note")
                .AddTextAttribute("Description", "#444444")
                .AddIssueToDefaultStatus(participatorId, builder => builder
                    .AddAttachment("old.jpg", AttachmentType.Image)
                    .WithAttributeValue(0, 0) // Type = Bug
                    .WithAttributeValue(1, 0) // Urgency = Low
                    .WithAttributeValue(2, "Ask mr. John") // Note = Ask mr. John
                    .WithAttributeValue(3, "50 cents debt") // Description = 50 cents debt
                    .WithContent("Old")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var typeAttribute = organization.Attributes![0];
        var urgencyAttribute = organization.Attributes![1];
        var noteAttribute = organization.Attributes![2];
        var descriptionAttribute = organization.Attributes![3];
        
        var updateIssueRequest = new UpdateIssueRequest
        {
            Title = "Title",
            AssigneeId = userId,
            Content = "New",
            AttributeValues =
            [
                new EnumAttributeValue // Type = Bug, unchanged
                {
                    ValueId = typeAttribute.AttributeListValues![0].Id,
                    AttributeId = typeAttribute.Id,
                },
                new EnumAttributeValue // Urgency = High, changed
                {
                    ValueId = urgencyAttribute.AttributeListValues![1].Id,
                    AttributeId = urgencyAttribute.Id,
                },
                new StringAttributeValue // Note, unchanged
                {
                    AttributeId = noteAttribute.Id,
                    Value = "Ask mr. John"
                },
                // Description deleted
            ],
            AddFiles =
            [
                FormFileUtility.GetFormFile("image.jpg"),
            ],
            RemoveAttachmentIds = [issueData.Issue.IssueAttachments![0].AttachmentId]
        };
        
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(issueData.Key, updateIssueRequest));

        var addCommentRequest = new AddCommentRequest
        {
            Text = "Comment 1",
            IssueKey = issueData.Key,
        };
        
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.AddComment(addCommentRequest));

        var request = new GetIssueHistoryRequest
        {
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 8,
            }
        };
        
        var historyData = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssueHistory(issueData.Key!, request));

        Assert.Equal(2, historyData!.Data.Count);

        var commentChanged = historyData.Data[0];
        var issueChanged = historyData.Data[1];
        
        Assert.Equal(LogEntityType.Issue, issueChanged.EntityType);
        Assert.Equal(LogAction.Update, issueChanged.Action);
        Assert.Equal("user1", issueChanged.Owner.DisplayName);
        
        Assert.Equal(LogEntityType.Comment, commentChanged.EntityType);
        Assert.Equal(LogAction.Create, commentChanged.Action);
        Assert.Equal("user1", commentChanged.Owner.DisplayName);
        
        var issueChanges = issueChanged.Changes;
        Assert.Equal(6, issueChanges.Length);
        
        var contentChange = Assert.IsType<IssueHistoryContentChange>(issueChanges[0]);
        var assigneeChange = Assert.IsType<IssueHistoryAssigneeChange>(issueChanges[1]);
        var attachmentAddChange = Assert.IsType<IssueHistoryAttachmentChange>(issueChanges[2]);
        var attachmentDeleteChange = Assert.IsType<IssueHistoryAttachmentChange>(issueChanges[3]);
        var descriptionAttributeChange = Assert.IsType<IssueHistoryPropertyChange>(issueChanges[4]);
        var urgencyAttributeChange = Assert.IsType<IssueHistoryPropertyChange>(issueChanges[5]);
        
        Assert.Equal("Old", contentChange.OldContent);
        Assert.Equal("New", contentChange.NewContent);
        
        Assert.Equal("user2", assigneeChange.OldAssigneeDisplayName);
        Assert.Equal("user1", assigneeChange.NewAssigneeDisplayName);
        Assert.Equal("#222222", assigneeChange.OldAssigneeColor);
        Assert.Equal("#111111", assigneeChange.NewAssigneeColor);
        
        Assert.Equal("image.jpg", attachmentAddChange.FileName);
        Assert.NotNull(attachmentAddChange.PreviewFileId);
        Assert.Equal(AttachmentAction.Created, attachmentAddChange.Action);
        
        Assert.Equal("old.jpg", attachmentDeleteChange.FileName);
        Assert.Equal(issueData.Issue.IssueAttachments[0].Attachment!.PreviewFileId, attachmentDeleteChange.PreviewFileId);
        Assert.Equal(AttachmentAction.Deleted, attachmentDeleteChange.Action);
        
        Assert.Equal("Description", descriptionAttributeChange.PropertyName);
        Assert.Equal(AttributeType.Text, descriptionAttributeChange.AttributeType);
        Assert.Null(descriptionAttributeChange.NewValueName);
        Assert.Equal("#444444", descriptionAttributeChange.NewValueColor);
        Assert.Equal("50 cents debt", descriptionAttributeChange.OldValueName);
        Assert.Equal("#444444", descriptionAttributeChange.OldValueColor);
        
        Assert.Equal("Urgency", urgencyAttributeChange.PropertyName);
        Assert.Equal(AttributeType.List, urgencyAttributeChange.AttributeType);
        Assert.Equal("High", urgencyAttributeChange.NewValueName);
        Assert.Equal("Low", urgencyAttributeChange.OldValueName);
        Assert.Equal("#333333", urgencyAttributeChange.NewValueColor);
        Assert.Equal("#333333", urgencyAttributeChange.OldValueColor);

        var commentChange = Assert.IsType<IssueHistoryContentChange>(Assert.Single(commentChanged.Changes));
        Assert.Null(commentChange.OldContent);
        Assert.Equal("Comment 1", commentChange.NewContent);
    }

    [Fact]
    public async Task Update_ShouldClearAllAttributeValues_WhenAttributeValuesIsEmpty()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer
                .AddTextAttribute("Note")
                .AddIssueToDefaultStatus(userId, builder => builder
                    .WithAttributeValue(0, "Ask mr. John")
                    .WithContent("Old")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        var updateIssueRequest = new UpdateIssueRequest
        {
            Title = "Title",
            AssigneeId = userId,
            Content = "Old",
            AttributeValues = [],
        };

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(issueData.Key, updateIssueRequest));

        var request = new GetIssueHistoryRequest
        {
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 8,
            }
        };

        var historyData = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssueHistory(issueData.Key!, request));

        var issueChanged = Assert.Single(historyData!.Data);
        var noteAttributeChange = Assert.IsType<IssueHistoryPropertyChange>(Assert.Single(issueChanged.Changes));

        Assert.Equal("Note", noteAttributeChange.PropertyName);
        Assert.Equal("Ask mr. John", noteAttributeChange.OldValueName);
        Assert.Null(noteAttributeChange.NewValueName);
    }

    [Fact]
    public async Task Update_ShouldLogDecimalAndDateTimeAttributeChanges_WhenAttributesChanged()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var oldDueDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var newDueDate = new DateTime(2026, 2, 2, 12, 30, 0, DateTimeKind.Utc);
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer
                .AddDecimalAttribute("Points")
                .AddDateTimeAttribute("Due")
                .AddIssueToDefaultStatus(userId, builder => builder
                    .WithAttributeValue(0, 5m)
                    .WithAttributeValue(1, oldDueDate)
                    .WithContent("Old")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var pointsAttribute = organization.Attributes![0];
        var dueAttribute = organization.Attributes![1];

        var updateIssueRequest = new UpdateIssueRequest
        {
            Title = "Title",
            AssigneeId = userId,
            Content = "Old",
            AttributeValues =
            [
                new DecimalAttributeValue
                {
                    AttributeId = pointsAttribute.Id,
                    Value = 8m,
                },
                new DateTimeAttributeValue
                {
                    AttributeId = dueAttribute.Id,
                    Value = newDueDate,
                },
            ],
        };

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(issueData.Key, updateIssueRequest));

        var request = new GetIssueHistoryRequest
        {
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 8,
            }
        };

        var historyData = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssueHistory(issueData.Key!, request));

        var issueChanged = Assert.Single(historyData!.Data);
        Assert.Equal(2, issueChanged.Changes.Length);

        var pointsChange = Assert.IsType<IssueHistoryPropertyChange>(issueChanged.Changes[0]);
        var dueChange = Assert.IsType<IssueHistoryPropertyChange>(issueChanged.Changes[1]);

        Assert.Equal("Points", pointsChange.PropertyName);
        Assert.Equal("5", pointsChange.OldValueName);
        Assert.Equal("8", pointsChange.NewValueName);

        Assert.Equal("Due", dueChange.PropertyName);
        Assert.Equal(oldDueDate.ToString("O"), dueChange.OldValueName);
        Assert.Equal(newDueDate.ToString("O"), dueChange.NewValueName);

        var issueDto = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssue(issueData.Key));

        var pointsValue = Assert.Single(issueDto!.AttributeValues, x => x.Id == pointsAttribute.Id);
        var dueValue = Assert.Single(issueDto.AttributeValues, x => x.Id == dueAttribute.Id);

        Assert.Equal("8", pointsValue.Value);
        Assert.Equal(newDueDate.ToString("O"), dueValue.Value);
    }

    [Fact]
    public async Task Search_ShouldFilterIssuesByDecimalAttributeRange_WhenMinAndMaxProvided()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer
                .AddDecimalAttribute("Points")
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Low").WithAttributeValue(0, 1m))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Mid").WithAttributeValue(0, 5m))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("High").WithAttributeValue(0, 10m)));

        var pointsAttribute = organization.Attributes![0];

        var filters = new Dictionary<long, AttributeFilterValue>
        {
            [pointsAttribute.Id] = new DecimalAttributeFilterValue { Min = 3m, Max = 8m },
        };

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    Page = 0,
                    PerPage = 10,
                    Filters = filters,
                }));

        var issueDto = Assert.Single(issuesResult!.Data);
        Assert.Equal("Mid", issueDto.Content);
    }

    [Fact]
    public async Task Search_ShouldFilterIssuesByDateAttributeRange_WhenFromAndToProvided()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer
                .AddDateAttribute("Due")
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Early").WithAttributeValue(0, new DateOnly(2026, 1, 1)))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Middle").WithAttributeValue(0, new DateOnly(2026, 3, 1)))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Late").WithAttributeValue(0, new DateOnly(2026, 6, 1))));

        var dueAttribute = organization.Attributes![0];

        var filters = new Dictionary<long, AttributeFilterValue>
        {
            [dueAttribute.Id] = new DateAttributeFilterValue
            {
                From = new DateOnly(2026, 2, 1),
                To = new DateOnly(2026, 4, 1),
            },
        };

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    Page = 0,
                    PerPage = 10,
                    Filters = filters,
                }));

        var issueDto = Assert.Single(issuesResult!.Data);
        Assert.Equal("Middle", issueDto.Content);
    }

    [Fact]
    public async Task Search_ShouldFilterIssuesByDateTimeAttributeRange_WhenFromAndToProvided()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer
                .AddDateTimeAttribute("Due")
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Early").WithAttributeValue(0, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Middle").WithAttributeValue(0, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Late").WithAttributeValue(0, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc))));

        var dueAttribute = organization.Attributes![0];

        var filters = new Dictionary<long, AttributeFilterValue>
        {
            [dueAttribute.Id] = new DateTimeAttributeFilterValue
            {
                From = new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc),
                To = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc),
            },
        };

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    Page = 0,
                    PerPage = 10,
                    Filters = filters,
                }));

        var issueDto = Assert.Single(issuesResult!.Data);
        Assert.Equal("Middle", issueDto.Content);
    }

    [Fact]
    public async Task Search_ShouldFilterIssuesByIntegerAttributeRange_WhenMinAndMaxProvided()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer
                .AddIntegerAttribute("Rank")
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Low").WithAttributeValue(0, 1L))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("Mid").WithAttributeValue(0, 5L))
                .AddIssueToDefaultStatus(userId, i => i.WithContent("High").WithAttributeValue(0, 10L)));

        var rankAttribute = organization.Attributes![0];

        var filters = new Dictionary<long, AttributeFilterValue>
        {
            [rankAttribute.Id] = new IntegerAttributeFilterValue { Min = 3, Max = 8 },
        };

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    Page = 0,
                    PerPage = 10,
                    Filters = filters,
                }));

        var issueDto = Assert.Single(issuesResult!.Data);
        Assert.Equal("Mid", issueDto.Content);
    }

    [Fact]
    public async Task Search_ShouldSortIssuesByScalarAttributes_WhenSortingProvided()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer
                .AddDecimalAttribute("Points")
                .AddDateTimeAttribute("Due")
                .AddIssueToDefaultStatus(userId, i => i
                    .WithContent("C")
                    .WithAttributeValue(0, 3m)
                    .WithAttributeValue(1, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)))
                .AddIssueToDefaultStatus(userId, i => i
                    .WithContent("A")
                    .WithAttributeValue(0, 1m)
                    .WithAttributeValue(1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)))
                .AddIssueToDefaultStatus(userId, i => i
                    .WithContent("B")
                    .WithAttributeValue(0, 2m)
                    .WithAttributeValue(1, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc))));

        var pointsAttribute = organization.Attributes![0];
        var dueAttribute = organization.Attributes![1];

        var byNumber = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    Page = 0,
                    PerPage = 10,
                    Sorting = new ByAttributeIssueSorting
                    {
                        AttributeId = pointsAttribute.Id,
                        Direction = SortingDirection.Ascending,
                    },
                }));

        Assert.Equal(["A", "B", "C"], byNumber!.Data.Select(x => x.Content));

        var byDate = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest
                {
                    Page = 0,
                    PerPage = 10,
                    Sorting = new ByAttributeIssueSorting
                    {
                        AttributeId = dueAttribute.Id,
                        Direction = SortingDirection.Descending,
                    },
                }));

        Assert.Equal(["C", "B", "A"], byDate!.Data.Select(x => x.Content));
    }

    [Fact]
    public async Task Search_ShouldReturnAssigneeId_WhenIssueHasAssignee()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId));

        var result = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(new SearchRequest { Page = 0, PerPage = 10 }));

        Assert.Equal(userId, Assert.Single(result!.Data).AssigneeId);
    }

    [Fact]
    public async Task Search_ShouldReturnStatusCategory_WhenIssueHasBoardStatus()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddSpace(userId, s => s.AddEpic(userId, e => e
                .AddStatus(st => st.WithCategory(StatusCategory.Completed))
                .AddIssue(userId, 1))));

        var result = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(new SearchRequest { Page = 0, PerPage = 10 }));

        Assert.Equal(StatusCategory.Completed, Assert.Single(result!.Data).Status!.Category);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task Create_ShouldSaveIssueWithoutContent_WhenTitleIsFilledAndContentIsEmpty(string? content)
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var issueKey = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title only",
                    Content = content,
                    StatusId = status.Id,
                    AssigneeId = userId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueKey!);
        Assert.NotNull(issue);
        Assert.Equal("Title only", issue.Title);
        Assert.Null(issue.Content);
    }

    [Fact]
    public async Task Create_ShouldFail_WhenTitleAndContentAreEmpty()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Content = "",
                    StatusId = status.Id,
                    AssigneeId = userId,
                })));

        ex.HasInnerException<BadRequestException>();
    }

    [Fact]
    public async Task Update_ShouldClearContent_WhenTitleIsFilledAndContentIsEmpty()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Hi")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest
                {
                    Title = "Title",
                    Content = "",
                    AssigneeId = userId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.NotNull(issue);
        Assert.Equal("Title", issue.Title);
        Assert.Null(issue.Content);
    }

    [Fact]
    public async Task Summarize_ShouldReturnBeautifiedContent_WhenAiSummarizerSucceeds()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        const string beautified = "- Login fails on retry\n- Add logging";

        host.AiContentSummarizerMock
            .Setup(x => x.SummarizeAsync(
                "fix login bug, fails on retry, need logs pls",
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiSummarizationResult("Fix login bug", beautified, InputTokensCount: 10, OutputTokensCount: 20));

        var result = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Summarize(
                new SummarizeIssueContentRequest
                {
                    Content = "fix login bug, fails on retry, need logs pls",
                }));

        Assert.NotNull(result);
        Assert.Equal("Fix login bug", result.Title);
        Assert.Equal(beautified, result.Content);
    }

    [Fact]
    public async Task GetIssueHistory_ShouldShowTitleChangeAndIssueTitle_WhenTitleWasSetExplicitly()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Body").WithTitle("First line")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest { Content = "Body", Title = "Custom title", AssigneeId = userId }));

        var historyData = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssueHistory(
                issueData.Key,
                new GetIssueHistoryRequest { Pagination = new PaginationData { Page = 0, PerPage = 10 } }));

        var historyItem = Assert.Single(historyData!.Data);
        var titleChange = Assert.IsType<IssueHistoryTitleChange>(Assert.Single(historyItem.Changes));
        Assert.Equal("First line", titleChange.OldTitle);
        Assert.Equal("Custom title", titleChange.NewTitle);
        Assert.Equal("Custom title", historyItem.IssueTitle);
    }

    [Fact]
    public async Task Summarize_ShouldAskForTitle_WhenGenerateTitleIsSet()
    {
        const string notes = "notes for the generate title flag";
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        host.AiContentSummarizerMock
            .Setup(x => x.SummarizeAsync(notes, It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiSummarizationResult(null, "Content", InputTokensCount: 1, OutputTokensCount: 1));

        var withTitle = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Summarize(new SummarizeIssueContentRequest { Content = notes, GenerateTitle = true }));
        var withoutTitle = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Summarize(new SummarizeIssueContentRequest { Content = notes }));

        Assert.NotNull(withTitle);
        Assert.NotNull(withoutTitle);
        host.AiContentSummarizerMock.Verify(
            x => x.SummarizeAsync(notes, true, It.IsAny<CancellationToken>()), Times.Once);
        host.AiContentSummarizerMock.Verify(
            x => x.SummarizeAsync(notes, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Create_ShouldSaveExplicitTitle_WhenTitleIsPassed()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var issueKey = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Content = "First line\nbody",
                    Title = "Custom title",
                    StatusId = organization.GetStatus(0, 0, 0).Id,
                    AssigneeId = userId,
                }));

        var issueDto = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssue(issueKey!));

        Assert.NotNull(issueDto);
        Assert.Equal("Custom title", issueDto.Title);
        Assert.True(issueDto.IsTitleSetExplicitly);
    }

    [Fact]
    public async Task Create_ShouldGenerateTitle_WhenTitleIsNotPassed()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        const string content = "login fails on retry, need logs (generate the title)";

        host.AiContentSummarizerMock
            .Setup(x => x.GenerateTitleAsync(content, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiTitleResult("Fix login retry", InputTokensCount: 5, OutputTokensCount: 5));

        var issueKey = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Content = content,
                    StatusId = organization.GetStatus(0, 0, 0).Id,
                    AssigneeId = userId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueKey!);
        Assert.NotNull(issue);
        Assert.Equal("Fix login retry", issue.Title);
        Assert.False(issue.IsTitleSetExplicitly);
        // The AI is only asked for the title - the issue keeps the text the user wrote.
        Assert.Equal(content, issue.Content);
    }

    [Fact]
    public async Task Create_ShouldReturn402_WhenThereAreNoCreditsToGenerateTitle()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        host.BillingTokenClientMock
            .Setup(x => x.ReserveTokensAsync(organization.Id, userId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InsufficientTokenBalanceException("insufficient balance"));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Content = "content without credits to generate the title",
                    StatusId = organization.GetStatus(0, 0, 0).Id,
                    AssigneeId = userId,
                })));

        Assert.Equal(System.Net.HttpStatusCode.PaymentRequired, ex.StatusCode);
        Assert.False(await testScope.Database.Issues.AnyAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Create_ShouldReturn400_WhenTitleCannotBeGenerated(bool aiFails)
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var content = $"content the AI cannot title, it fails: {aiFails}";

        var setup = host.AiContentSummarizerMock
            .Setup(x => x.GenerateTitleAsync(content, It.IsAny<CancellationToken>()));
        if (aiFails)
            setup.ThrowsAsync(new AiContentSummarizationException("DeepSeek API request failed."));
        else
            setup.ReturnsAsync(new AiTitleResult(null, InputTokensCount: 5, OutputTokensCount: 5));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "  ",
                    Content = content,
                    StatusId = organization.GetStatus(0, 0, 0).Id,
                    AssigneeId = userId,
                })));

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, ex.StatusCode);
        Assert.False(await testScope.Database.Issues.AnyAsync());
    }

    [Fact]
    public async Task Create_ShouldReturn400_WhenTitleAndContentAreBlank()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Content = " ",
                    StatusId = organization.GetStatus(0, 0, 0).Id,
                    AssigneeId = userId,
                })));

        Assert.Equal(System.Net.HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task Update_ShouldGenerateTitle_WhenTitleIsNotPassed()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Old").WithTitle("Old title")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);
        const string content = "new content, the title is generated by the AI";
        host.AiContentSummarizerMock
            .Setup(x => x.GenerateTitleAsync(content, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiTitleResult("Generated title", InputTokensCount: 5, OutputTokensCount: 5));

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest { Content = content, AssigneeId = userId }));

        // The seeded issue is still tracked with its old values.
        var issue = await testScope.Database.Issues.AsNoTracking().SingleAsync(x => x.Id == issueData.Issue.Id);
        Assert.Equal("Generated title", issue.Title);
        Assert.Equal(content, issue.Content);
        // Only the title was asked for - the text was not rewritten.
        host.AiContentSummarizerMock.Verify(
            x => x.SummarizeAsync(content, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Update_ShouldSetExplicitTitle_WhenTitleChanges()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddIssueToDefaultStatus(userId, builder => builder.WithContent("Old").WithTitle("Old title")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest { Content = "New", Title = "New title", AssigneeId = userId }));

        // The seeded issue is still tracked with its old values.
        var issue = await testScope.Database.Issues.AsNoTracking().SingleAsync(x => x.Id == issueData.Issue.Id);
        Assert.Equal("New title", issue.Title);
        Assert.True(issue.IsTitleSetExplicitly);
    }

    [Fact]
    public async Task User_ShouldFindIssueByTitle_WhenSearchStringMatchesOnlyTitle()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Body one").WithTitle("Login bug"))
            .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Body two").WithTitle("Other")));

        var issuesResult = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest { SearchString = "login", Page = 0, PerPage = 10 }));

        Assert.NotNull(issuesResult);
        var issueDto = Assert.Single(issuesResult.Data);
        Assert.Equal("Login bug", issueDto.Title);
        Assert.Equal("Body one", issueDto.Content);
    }

    [Fact]
    public async Task Summarize_ShouldReturn503_WhenAiSummarizerFails()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        host.AiContentSummarizerMock
            .Setup(x => x.SummarizeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AiContentSummarizationException("DeepSeek API request failed."));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Summarize(
                new SummarizeIssueContentRequest
                {
                    Content = "notes",
                })));

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, ex.StatusCode);
    }

    [Fact]
    public async Task Summarize_ShouldCommitActualUsage_WhenSummarizationSucceeds()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var tokenTransactionId = Guid.NewGuid();
        host.BillingTokenClientMock
            .Setup(x => x.ReserveTokensAsync(organization.Id, userId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(tokenTransactionId);

        host.AiContentSummarizerMock
            .Setup(x => x.SummarizeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiSummarizationResult(null, "Title\n---\nContent", InputTokensCount: 10, OutputTokensCount: 42));

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Summarize(
                new SummarizeIssueContentRequest
                {
                    Content = "notes",
                }));

        host.BillingTokenClientMock.Verify(
            x => x.CommitTokensSpentAsync(tokenTransactionId, 42, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Summarize_ShouldReturn402_WhenTokenBalanceInsufficient()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        host.BillingTokenClientMock
            .Setup(x => x.ReserveTokensAsync(organization.Id, userId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InsufficientTokenBalanceException("insufficient balance"));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Summarize(
                new SummarizeIssueContentRequest
                {
                    Content = "notes",
                })));

        Assert.Equal(System.Net.HttpStatusCode.PaymentRequired, ex.StatusCode);
        host.AiContentSummarizerMock.Verify(
            x => x.SummarizeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Summarize_ShouldCancelReservation_WhenAiSummarizerFails()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var tokenTransactionId = Guid.NewGuid();
        host.BillingTokenClientMock
            .Setup(x => x.ReserveTokensAsync(organization.Id, userId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(tokenTransactionId);

        host.AiContentSummarizerMock
            .Setup(x => x.SummarizeAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AiContentSummarizationException("DeepSeek API request failed."));

        await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Summarize(
                new SummarizeIssueContentRequest
                {
                    Content = "notes",
                })));

        host.BillingTokenClientMock.Verify(
            x => x.CancelTokensReservationAsync(tokenTransactionId, It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Create_ShouldNormalizeLineEndings_WhenContentUsesCrlf()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetStatus(0, 0, 0);

        var issueKey = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "Line1\r\nLine2",
                    StatusId = status.Id,
                    AssigneeId = userId,
                }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueKey!);
        Assert.Equal("Line1\nLine2", issue!.Content);
    }

    [Fact]
    public async Task Update_ShouldNotRecordContentChange_WhenNewContentOnlyDiffersByLineEndings()
    {
        // Regression test: the web app and Telegram send the same text with different line
        // endings (browser textarea vs. Telegram's message text). Before content was normalized
        // in IssueChange.SetContent, re-saving semantically-identical content from the other
        // source produced a spurious history entry whose old/new values rendered identically.
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer.AddIssueToDefaultStatus(userId, builder => builder.WithContent("Hi")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest { Title = "Title", AssigneeId = userId, Content = "Line1\r\nLine2" }));

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                issueData.Key,
                new UpdateIssueRequest { Title = "Title", AssigneeId = userId, Content = "Line1\nLine2" }));

        var issue = await testScope.Database.FindIssueByKey(organization.Id, issueData.Key);
        Assert.Equal("Line1\nLine2", issue!.Content);

        // Only the first (real) content-changing update should have logged anything - the
        // second update should not have produced a row at all, since nothing actually changed.
        var historyChanges = await testScope.Database.OrganizationLogs.ToListAsyncEF();
        Assert.Single(historyChanges);
    }

    [Fact]
    public async Task Create_ShouldReturn402_WhenMonthlyIssueLimitReached()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer.AddIssueToDefaultStatus(userId, builder => builder.WithContent("Existing")));

        var status = organization.GetStatus(0, 0, 0);

        // AddIssueToDefaultStatus seeds the Issue row directly, bypassing CoreIssuesService.Create
        // (and so IssuePeriodCount, which only that code path increments) - seed the counter
        // to match, same as it would be after a real creation, in the period Billing reports.
        testScope.Database.IssuePeriodCounts.Add(new IssuePeriodCount
        {
            OrganizationId = organization.Id,
            PeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            Count = 1,
        });
        await testScope.Database.SaveChangesAsync();

        host.BillingSubscriptionClientMock
            .Setup(x => x.GetActiveSubscriptionAsync(organization.Id, userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActiveSubscriptionInfo { Code = "personal_free", IsPersonal = true, LimitIssuesPerMonth = 1, StorageQuotaBytes = 1L << 40, IncludedTokensCount = 2_500_000, LimitPeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "One too many",
                    StatusId = status.Id,
                    AssigneeId = userId,
                })));

        Assert.Equal(System.Net.HttpStatusCode.PaymentRequired, ex.StatusCode);

        var issueCount = await testScope.Database.Issues.CountAsyncEF();
        Assert.Equal(1, issueCount);
    }

    [Fact]
    public async Task Create_ShouldReturn402AndCountInThePeriod_WhenPersonalOrganizationReachedItsLimit()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializePersonalOrganization(
            userId,
            initializer => initializer.AddIssueToDefaultStatus(userId, builder => builder.WithContent("Existing")));

        var status = organization.GetStatus(0, 0, 0);

        testScope.Database.IssuePeriodCounts.Add(new IssuePeriodCount
        {
            OrganizationId = organization.Id,
            PeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            Count = 1,
        });
        await testScope.Database.SaveChangesAsync();

        // The personal plan of the user limits the personal organization exactly like a team plan limits a team.
        host.BillingSubscriptionClientMock
            .Setup(x => x.GetActiveSubscriptionAsync(organization.Id, userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActiveSubscriptionInfo
            {
                Code = "personal_free",
                IsPersonal = true,
                LimitIssuesPerMonth = 1,
                StorageQuotaBytes = 1L << 40,
                IncludedTokensCount = 25_000,
                LimitPeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "One too many",
                    StatusId = status.Id,
                    AssigneeId = userId,
                })));

        Assert.Equal(System.Net.HttpStatusCode.PaymentRequired, ex.StatusCode);
    }

    [Fact]
    public async Task Create_ShouldCreateIssue_WhenBelowMonthlyIssueLimit()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer.AddIssueToDefaultStatus(userId, builder => builder.WithContent("Existing")));

        var status = organization.GetStatus(0, 0, 0);

        testScope.Database.IssuePeriodCounts.Add(new IssuePeriodCount
        {
            OrganizationId = organization.Id,
            PeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
            Count = 1,
        });
        await testScope.Database.SaveChangesAsync();

        host.BillingSubscriptionClientMock
            .Setup(x => x.GetActiveSubscriptionAsync(organization.Id, userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActiveSubscriptionInfo { Code = "personal_free", IsPersonal = true, LimitIssuesPerMonth = 2, StorageQuotaBytes = 1L << 40, IncludedTokensCount = 2_500_000, LimitPeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) });

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "Still within limit",
                    StatusId = status.Id,
                    AssigneeId = userId,
                }));

        var issueCount = await testScope.Database.Issues.CountAsyncEF();
        Assert.Equal(2, issueCount);

        var periodCount = await testScope.Database.IssuePeriodCounts
            .SingleAsyncEF(x => x.OrganizationId == organization.Id && x.PeriodStartedAt == new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.Equal(2, periodCount.Count);
    }

    [Fact]
    public async Task Create_ShouldCreateIssueAndStartTheCounterOfTheNewPeriod_WhenThePreviousPeriodWasFull()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            initializer => initializer.AddIssueToDefaultStatus(userId, builder => builder.WithContent("Existing")));

        var status = organization.GetStatus(0, 0, 0);
        var oldPeriod = new DateTime(2026, 9, 5, 12, 0, 0, DateTimeKind.Utc);
        var newPeriod = new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);

        // The limit of 1 was reached in the old period; Billing now reports a new one.
        testScope.Database.IssuePeriodCounts.Add(new IssuePeriodCount
        {
            OrganizationId = organization.Id,
            PeriodStartedAt = oldPeriod,
            Count = 1,
        });
        await testScope.Database.SaveChangesAsync();

        host.BillingSubscriptionClientMock
            .Setup(x => x.GetActiveSubscriptionAsync(organization.Id, userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActiveSubscriptionInfo
            {
                Code = "personal_free",
                IsPersonal = true,
                LimitIssuesPerMonth = 1,
                StorageQuotaBytes = 1L << 40,
                IncludedTokensCount = 2_500_000,
                LimitPeriodStartedAt = newPeriod,
            });

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateIssueRequest
                {
                    Title = "Title",
                    Content = "First of the new period",
                    StatusId = status.Id,
                    AssigneeId = userId,
                }));

        var counts = await testScope.Database.IssuePeriodCounts
            .Where(x => x.OrganizationId == organization.Id)
            .OrderBy(x => x.PeriodStartedAt)
            .Select(x => new PeriodCount(x.PeriodStartedAt, x.Count))
            .ToListAsyncEF();
        Assert.Equal(
            [new PeriodCount(oldPeriod, 1), new PeriodCount(newPeriod, 1)],
            counts);
    }

    /// <summary>How many issues an organization created in the period starting at <see cref="PeriodStartedAt"/>.</summary>
    private sealed record PeriodCount(DateTime PeriodStartedAt, int Count);

    [Fact]
    public async Task GetIssue_ShouldShowOrganizationProfile_OnlyInThatOrganization()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(user => user.DisplayName = "default name");
        var organization = await testScope.InitializeOrganization(userId, o => o.AddIssueToDefaultStatus(userId));
        var otherOrganization = await testScope.InitializeOrganization(userId, o => o.AddIssueToDefaultStatus(userId));
        var color = Palette.Colors[^1];

        await host.Controller<OrganizationsController>()
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateMemberProfile(
                new UpdateMemberProfileRequest { DisplayName = "Ivan Petrov", Color = color },
                default));

        var issueDto = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssue(organization.GetIssueData(0, 0, 0, 0).Key));

        Assert.Equal("Ivan Petrov", issueDto!.Assignee.DisplayName);
        Assert.Equal("IP", issueDto.Assignee.Initials);
        Assert.Equal(color, issueDto.Assignee.Color);
        Assert.Equal("Ivan Petrov", issueDto.Owner.DisplayName);

        var otherIssueDto = await _issuesController
            .WithOrganizationAuthorization(otherOrganization.Id, userId)
            .Execute(x => x.GetIssue(otherOrganization.GetIssueData(0, 0, 0, 0).Key));

        Assert.Equal("default name", otherIssueDto!.Assignee.DisplayName);
        Assert.Equal("default name", otherIssueDto.Owner.DisplayName);
    }
}
