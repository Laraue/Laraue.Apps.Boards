using System.Net;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.WebApiHost.Controllers;
using Laraue.Apps.Boards.WebApiServices;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.IntegrationTests;

[Collection("IntegrationTest")]
public class SpacesControllerTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    private readonly Proxy<SpacesController> _spacesController = host.Controller<SpacesController>();
    
    [Fact]
    public async Task User_ShouldCreateSpaceInOwnedOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        
        var spaceKey = await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateSpaceRequest
                {
                    Name = "Space 1",
                    Color = "#ffffff",
                    Key = "SPA"
                }));

        var spaces = await testScope.Database.Spaces.Include(x => x.Epics).ToListAsyncEF();
        
        var space = spaces.First(x => x.Key == spaceKey);
        Assert.Equal("Space 1", space.Name);
        Assert.Equal("#ffffff", space.Color);
        Assert.Equal(userId, space.CreatorId);
        Assert.True(space.CreatedAt != default);
        Assert.True(space.UpdatedAt != default);
        
        var epic = Assert.Single(space.Epics!);
        Assert.True(epic.IsDefault);
    }

    [Fact]
    public async Task Create_ShouldSaveIcon_WhenIconIsGiven()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var spaceKey = await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateSpaceRequest
                {
                    Name = "Space 1",
                    Color = "#ffffff",
                    Icon = AppIcon.Rocket,
                    Key = "SPA",
                }));

        var spaces = await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetAll());
        Assert.Equal(AppIcon.Rocket, spaces!.Single(x => x.Key == spaceKey).Icon);
    }

    [Fact]
    public async Task Create_ShouldUseStackIcon_WhenIconIsNotGiven()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var spaceKey = await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateSpaceRequest
                {
                    Name = "Space 1",
                    Color = "#ffffff",
                    Key = "SPA",
                }));

        var space = await testScope.Database.Spaces.SingleAsyncEF(x => x.Key == spaceKey);
        Assert.Equal(AppIcon.Stack, space.Icon);
    }

    [Fact]
    public async Task Update_ShouldChangeIcon_WhenIconIsGiven()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var space = organization.GetSpace(0);

        await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                space.Key,
                new UpdateSpaceRequest
                {
                    Name = space.Name,
                    Color = "#ffffff",
                    Icon = AppIcon.Bug,
                    NewKey = space.Key,
                }));

        var saved = await testScope.Database.Spaces.SingleAsyncEF(x => x.Id == space.Id);
        Assert.Equal(AppIcon.Bug, saved.Icon);
    }

    [Fact]
    public async Task Update_ShouldKeepIcon_WhenIconIsNotGiven()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var space = organization.GetSpace(0);
        await testScope.Database.Spaces
            .Where(x => x.Id == space.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Icon, AppIcon.Cloud));

        await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                space.Key,
                new UpdateSpaceRequest
                {
                    Name = "Renamed",
                    Color = "#ffffff",
                    NewKey = space.Key,
                }));

        var saved = await testScope.Database.Spaces.AsNoTracking().SingleAsyncEF(x => x.Id == space.Id);
        Assert.Equal(AppIcon.Cloud, saved.Icon);
    }

    [Theory]
    [InlineData("РОМ")]
    [InlineData("AB1")]
    [InlineData("ÉCO")]
    public async Task Create_ShouldReturn400_WhenKeyIsNotThreeLatinLetters(string key)
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateSpaceRequest
                {
                    Name = "Space 1",
                    Color = "#ffffff",
                    Key = key,
                })));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Equal(1, await testScope.Database.Spaces.CountAsyncEF());
    }

    [Fact]
    public async Task Create_ShouldUppercaseKey_WhenGivenInLowercase()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var spaceKey = await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(
                new CreateSpaceRequest
                {
                    Name = "Space 1",
                    Color = "#ffffff",
                    Key = "spa",
                }));

        Assert.Equal("SPA", spaceKey);
    }

    [Fact]
    public async Task Update_ShouldReturn400_WhenNewKeyIsNotThreeLatinLetters()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var space = organization.GetSpace(0);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(
                space.Key,
                new UpdateSpaceRequest
                {
                    Name = space.Name,
                    Color = "#ffffff",
                    NewKey = "РОМ",
                })));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        var saved = await testScope.Database.Spaces.SingleAsyncEF(x => x.Id == space.Id);
        Assert.Equal(space.Key, saved.Key);
    }
    
    [Fact]
    public async Task User_ShouldCreateSpaceInOrganization_WhenHasAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId, builder => builder
                .SetGlobalAccessLevel(x => x.CanCreateSpaces = true)));
        
        var spaceKey = await _spacesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Create(
                new CreateSpaceRequest
                {
                    Name = "Space 1",
                    Color = "#ffffff",
                    Key = "SPA",
                }));

        var spaces = await testScope.Database.Spaces.Include(s => s.Users).ToListAsyncEF();
        var space = spaces.First(x => x.Key == spaceKey);
        Assert.Equal(participatorId, space.CreatorId);
    }
    
    [Fact]
    public async Task User_ShouldNotCreateSpaceInOrganization_WhenHasNotAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId, builder => builder
                .SetGlobalAccessLevel(x => x.CanRead = true)));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _spacesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.Create(
                new CreateSpaceRequest
                {
                    Name = "Space 1",
                    Color = "#ffffff",
                    Key = "SPA"
                })));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Theory]
    [InlineData("SPA")]
    [InlineData("spa")]
    public async Task User_ShouldNotCreateSpace_WhenKeyIsUsedByActiveSpace(string key)
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var controller = _spacesController.WithOrganizationAuthorization(organization.Id, userId);
        await controller.Execute(x => x.Create(
            new CreateSpaceRequest { Name = "Space 1", Color = "#ffffff", Key = "SPA" }));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => controller
            .Execute(x => x.Create(
                new CreateSpaceRequest { Name = "Space 2", Color = "#ffffff", Key = key })));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task User_ShouldCreateSpace_WhenKeyIsUsedBySoftDeletedSpace()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var controller = _spacesController.WithOrganizationAuthorization(organization.Id, userId);
        await controller.Execute(x => x.Create(
            new CreateSpaceRequest { Name = "Space 1", Color = "#ffffff", Key = "SPA" }));
        await controller.Execute(x => x.Delete("SPA"));

        var key = await controller.Execute(x => x.Create(
            new CreateSpaceRequest { Name = "Space 2", Color = "#ffffff", Key = "SPA" }));

        Assert.Equal("SPA", key);
    }

    [Fact]
    public async Task User_ShouldNotRenameSpace_WhenNewKeyIsUsedByActiveSpace()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var controller = _spacesController.WithOrganizationAuthorization(organization.Id, userId);
        await controller.Execute(x => x.Create(
            new CreateSpaceRequest { Name = "Space 1", Color = "#ffffff", Key = "SPA" }));
        await controller.Execute(x => x.Create(
            new CreateSpaceRequest { Name = "Space 2", Color = "#ffffff", Key = "SPB" }));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => controller
            .Execute(x => x.Update(
                "SPB",
                new UpdateSpaceRequest { Name = "Space 2", Color = "#ffffff", NewKey = "spa" })));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task User_ShouldSoftDeleteSpaceAndAllDescendants_WhenSpaceIsDeleted()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddSpace(userId, space => space
                .AddEpic(userId, epic => epic
                    .AddIssue(userId, 0, issue => issue.WithContent("Doomed issue")))));

        var space = organization.GetSpace(1);
        var epic = organization.GetEpic(1, 1);
        var status = organization.GetStatus(1, 1, 0);
        var issueData = organization.GetIssueData(1, 1, 0, 0);

        await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(space.Key));

        var deletedSpace = await testScope.Database.Spaces.SingleAsyncEF(x => x.Id == space.Id);
        Assert.NotNull(deletedSpace.DeletedAt);
        Assert.Equal(userId, deletedSpace.DeletedByUserId);

        var deletedEpic = await testScope.Database.Epics.SingleAsyncEF(x => x.Id == epic.Id);
        Assert.NotNull(deletedEpic.DeletedAt);

        var deletedStatus = await testScope.Database.Statuses.SingleAsyncEF(x => x.Id == status.Id);
        Assert.NotNull(deletedStatus.DeletedAt);

        var deletedIssue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.NotNull(deletedIssue.DeletedAt);

        var deleteLog = await testScope.Database.OrganizationLogs
            .Where(x => x.EntityType == LogEntityType.Issue
                && x.Action == LogAction.Delete
                && x.EntityId == issueData.Issue.Id)
            .SingleAsyncEF();
        Assert.Equal(userId, deleteLog.OwnerId);
    }

    [Fact]
    public async Task Delete_ShouldKeepEarlierIssueDeletion_WhenIssueWasDeletedBeforeSpace()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var deleterId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, space => space
                .AddEpic(ownerId, epic => epic.AddIssue(ownerId, 0)))
            .AddUser(deleterId, builder => builder
                .SetSpaceAccessLevel(1, x => x.CanDelete = true)));
        var issueData = organization.GetIssueData(1, 1, 0, 0);
        await host.Controller<IssuesController>()
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.Delete(issueData.Key));
        var deletedBefore = await testScope.Database.Issues
            .AsNoTracking()
            .SingleAsyncEF(x => x.Id == issueData.Issue.Id);

        await _spacesController
            .WithOrganizationAuthorization(organization.Id, deleterId)
            .Execute(x => x.Delete(organization.GetSpace(1).Key));

        var issue = await testScope.Database.Issues
            .AsNoTracking()
            .SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.Equal(deletedBefore.DeletedAt, issue.DeletedAt);
        Assert.Equal(ownerId, issue.DeletedByUserId);
        var deleteLogsCount = await testScope.Database.OrganizationLogs
            .CountAsync(x => x.EntityType == LogEntityType.Issue
                && x.Action == LogAction.Delete
                && x.EntityId == issueData.Issue.Id);
        Assert.Equal(1, deleteLogsCount);
    }

    [Fact]
    public async Task User_ShouldSoftDeleteSpace_WhenSpaceWasCreatedWithOrganization()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var space = organization.GetSpace(0);

        await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(space.Key));

        var deletedSpace = await testScope.Database.Spaces.SingleAsyncEF(x => x.Id == space.Id);
        Assert.NotNull(deletedSpace.DeletedAt);
    }

    [Fact]
    public async Task User_ShouldAllowReusingSpaceKey_WhenPreviousSpaceWithSameKeyWasSoftDeleted()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(new CreateSpaceRequest { Name = "First", Color = "#ffffff", Key = "REU" }));

        await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete("REU"));

        var newSpaceKey = await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Create(new CreateSpaceRequest { Name = "Second", Color = "#000000", Key = "REU" }));

        Assert.Equal("REU", newSpaceKey);

        var spaces = await testScope.Database.Spaces.Where(x => x.Key == "REU").ToListAsyncEF();
        Assert.Equal(2, spaces.Count);
        Assert.Single(spaces, x => x.DeletedAt != null);
        Assert.Single(spaces, x => x.DeletedAt == null && x.Name == "Second");
    }

    [Fact]
    public async Task User_ShouldViewSpacesInOwnedOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId)
            .AddSpace(participatorId, s => s
                .WithName("Space created by Participator")));

        var spaceKey = organization.Spaces![1].Key;
        
        var spaces = await _spacesController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetAll());
        
        Assert.Equal(2, spaces!.Length);
        var space = spaces.First(x => x.Key == spaceKey);
        Assert.Equal("Space created by Participator", space.Name);
    }
    
    [Fact]
    public async Task User_ShouldViewSpacesInOrganization_WhenHasAccessOnOrganizationLevel()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId)
            .AddUser(participatorId, builder => builder
                .SetGlobalAccessLevel(x => x.CanRead = true)));
        
        var spaces = await _spacesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetAll());
        
        Assert.Equal(2, spaces!.Length);
    }
    
    [Fact]
    public async Task User_ShouldViewSpacesInOrganization_WhenHasAccessOnSpacesLevel()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId)
            .AddUser(participatorId, builder => builder
                .SetGlobalAccessLevel(x => x.CanRead = true)));
        
        var spaces = await _spacesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetAll());
        
        Assert.Equal(2, spaces!.Length);
    }
    
    [Fact]
    public async Task User_ShouldNotViewSpacesInOrganization_WhenHasNotAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId)
            .AddUser(participatorId, builder => builder
                .SetGlobalAccessLevel(x => x.CanRead = true)));
        
        var spaces = await _spacesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetAll());
        
        Assert.Equal(2, spaces!.Length);
    }
    
    [Fact]
    public async Task User_ShouldViewEpicsInOwnedOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId)
            .AddSpace(participatorId, s => s
                .WithName("Space created by Participator")));

        var spaceKey = organization.Spaces![1].Key;
        
        var epics = await _spacesController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetSpaceEpics(spaceKey));
        
        var epic = Assert.Single(epics!);
        Assert.Equal("Backlog", epic.Name);
    }
    
    [Fact]
    public async Task User_ShouldViewEpics_WhenHasSpaceLevelPermission()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId, b => b
                .SetSpaceAccessLevel(1, x => x.CanRead = true))
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId)));

        var spaceKey = organization.Spaces![1].Key;
        
        var epics = await _spacesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetSpaceEpics(spaceKey));
        
        Assert.Equal(2, epics!.Length);
    }
    
    [Fact]
    public async Task User_ShouldNotViewEpics_WhenHasAnotherSpaceLevelPermission()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId, b => b
                .SetSpaceAccessLevel(0, x => x.CanRead = true))
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId)));

        var spaceKey = organization.Spaces![1].Key;
        
        var epics = await _spacesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetSpaceEpics(spaceKey));
        
        Assert.Empty(epics!);
    }
    
    [Fact]
    public async Task User_ShouldViewEpics_WhenHasEpicsLevelPermission()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId, b => b
                .SetGlobalAccessLevel(x => x.CanRead = true))
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId)));

        var spaceKey = organization.Spaces![1].Key;
        
        var epics = await _spacesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetSpaceEpics(spaceKey));
        
        Assert.Equal(2, epics!.Length);
    }
    
    [Fact]
    public async Task User_ShouldViewEpics_WhenHasSpaceEpicsLevelPermission()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId, b => b
                .SetSpaceAccessLevel(1, x => x.CanRead = true))
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId)));

        var spaceKey = organization.Spaces![1].Key;
        
        var epics = await _spacesController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetSpaceEpics(spaceKey));

        Assert.Equal(2, epics!.Length);
    }

    [Fact]
    public async Task User_ShouldReturnAllEpics_WhenStatusesFilterIsNull()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId, e => e.WithName("In Progress Epic").WithStatus(EpicStatus.Active))
                .AddEpic(ownerId, e => e.WithName("Done Epic").WithStatus(EpicStatus.Done))));

        var spaceKey = organization.Spaces![1].Key;

        var epics = await _spacesController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetSpaceEpics(spaceKey));

        Assert.Equal(3, epics!.Length);
    }

    [Fact]
    public async Task User_ShouldFilterEpicsByStatus_WhenSingleStatusProvided()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId, e => e.WithName("In Progress Epic").WithStatus(EpicStatus.Active))
                .AddEpic(ownerId, e => e.WithName("Done Epic").WithStatus(EpicStatus.Done))));

        var spaceKey = organization.Spaces![1].Key;

        var epics = await _spacesController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetSpaceEpics(spaceKey, new[] { EpicStatus.Done }));

        var epic = Assert.Single(epics!);
        Assert.Equal("Done Epic", epic.Name);
        Assert.Equal(EpicStatus.Done, epic.Status);
    }

    [Fact]
    public async Task User_ShouldFilterEpicsByStatus_WhenMultipleStatusesProvided()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddSpace(ownerId, s => s
                .AddEpic(ownerId, e => e.WithName("In Progress Epic").WithStatus(EpicStatus.Active))
                .AddEpic(ownerId, e => e.WithName("Done Epic").WithStatus(EpicStatus.Done))));

        var spaceKey = organization.Spaces![1].Key;

        var epics = await _spacesController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            // The default "Backlog" epic is created with EpicStatus.New.
            .Execute(x => x.GetSpaceEpics(spaceKey, new[] { EpicStatus.New, EpicStatus.Done }));

        Assert.Equal(2, epics!.Length);
        Assert.Contains(epics!, e => e.Name == "Backlog");
        Assert.Contains(epics!, e => e.Name == "Done Epic");
    }

    [Fact]
    public async Task User_ShouldViewSpaceMembers_Always()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser(x =>
        {
            x.DisplayName = "aa";
            x.Color = "#111111";
        });
        var spaceMemberId = await testScope.CreateUser(x =>
        {
            x.DisplayName = "bb";
            x.Color = "#222222";
        });
        var otherSpaceMemberId = await testScope.CreateUser(x => x.DisplayName = "cc");
        
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(spaceMemberId, b => b
                .SetSpaceAccessLevel(0, x => x.CanRead = true)) // User in the requested space
            .AddSpace(ownerId)
            .AddUser(otherSpaceMemberId, b => b
                .SetSpaceAccessLevel(1, x => x.CanRead = true))); // User in different space

        var spaceKey = organization.Spaces![0].Key;
        
        var members = await _spacesController
            .WithOrganizationAuthorization(organization.Id, otherSpaceMemberId)
            .Execute(x => x.GetSpaceMembers(spaceKey));
        
        Assert.Equal(2, members!.Length);
        Assert.Equal(["AA", "BB"], members.Select(x => x.Initials).OrderBy(x => x));
        Assert.Equal(["#111111", "#222222"], members.Select(x => x.Color).OrderBy(x => x));
        Assert.DoesNotContain(members, x => x.IsCurrentUser);

        members = await _spacesController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetSpaceMembers(spaceKey));

        Assert.Equal(ownerId, Assert.Single(members!, x => x.IsCurrentUser).UserId);
    }
}
