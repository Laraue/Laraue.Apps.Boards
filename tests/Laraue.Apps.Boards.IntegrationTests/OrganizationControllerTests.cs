using System.Net;
using System.Net.Http.Json;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.WebApiHost;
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
public class OrganizationControllerTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    private readonly Proxy<OrganizationsController> _organizationsController = host.Controller<OrganizationsController>();
    private readonly Proxy<AdminOrganizationsController> _adminOrganizationsController = host.Controller<AdminOrganizationsController>();
    private readonly Proxy<SpacesController> _spacesController = host.Controller<SpacesController>();
    private readonly Proxy<IssuesController> _issuesController = host.Controller<IssuesController>();

    [Fact]
    public async Task CreateOrganization_ShouldCreateNewOrganizationWithDefaults_Always()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        
        var response = await _organizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Create(
                new CreateOrganizationRequest
                {
                    Name = "Org 1",
                    Color = "#ffffff",
                    Slug = "org"
                }));

        var organizations = await testScope.Database.Organizations.ToListAsyncEF();
        
        var organization = Assert.Single(organizations);
        Assert.Equal("Org 1", organization.Name);
        Assert.Equal("#ffffff", organization.Color);
        Assert.Equal(userId, organization.OwnerId);
        Assert.Equal(response!.Id, organization.Id);
        Assert.Equal("org", response.Slug);
        Assert.Equal(4, response.SlugPostfix.Length);
        Assert.Equal(8, organization.JoinCode!.Length);
        Assert.True(organization.CreatedAt != default);
        Assert.True(organization.UpdatedAt != default);
        Assert.Equal(organization.CreatedAt, organization.SetupCompletedAt);
        
        var organizationUsers = await testScope.Database.OrganizationUsers.ToListAsyncEF();
        var organizationUser = Assert.Single(organizationUsers);
        Assert.Equal(userId, organizationUser.UserId);
        Assert.Equal(organization.Id, organizationUser.OrganizationId);
        Assert.True(organizationUser.CanCreateSpaces);
        Assert.True(organizationUser.CanUpdateSpaces);
        Assert.True(organizationUser.CanDeleteSpaces);
        Assert.True(organizationUser.CanRead);
        Assert.Equal(AdminAccessLevel.All, organizationUser.AdminAccessLevel);
        
        var spaces = await testScope.Database.Spaces.ToListAsyncEF();
        var space = Assert.Single(spaces);
        Assert.Equal("Org 1", space.Name);
        Assert.Equal("ORG", space.Key);
        Assert.False(string.IsNullOrEmpty(space.Color));
        Assert.Equal(userId, space.CreatorId);
        Assert.Equal(organization.Id, space.OrganizationId);
        Assert.True(space.CreatedAt != default);
        Assert.True(space.UpdatedAt != default);
        
        var epics = await testScope.Database.Epics.ToListAsyncEF();
        var epic = Assert.Single(epics);
        Assert.Equal("Backlog", epic.Name);
        Assert.False(string.IsNullOrEmpty(epic.Color));
        Assert.Equal(userId, epic.UserId);
        Assert.Equal(space.Id, epic.SpaceId);
        Assert.True(epic.CreatedAt != default);
        Assert.True(epic.UpdatedAt != default);
        Assert.True(epic.TouchedAt != default);
        Assert.True(epic.IsDefault);
    }

    [Fact]
    public async Task CreateOrganization_ShouldReturn402_WhenFreeTeamOrganizationLimitReached()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        await testScope.InitializeOrganization(userId, org => org.WithName("Existing team org"));

        host.BillingSubscriptionClientMock
            .Setup(x => x.GetActivePersonalSubscriptionAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActiveSubscriptionInfo { Code = "personal_free", IsPersonal = true, LimitFreeTeamOrganizationsCount = 1, StorageQuotaBytes = 1L << 40, IncludedTokensCount = 2_500_000, LimitPeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Create(
                new CreateOrganizationRequest
                {
                    Name = "One too many",
                    Color = "#ffffff",
                    Slug = "orgtwo",
                })));

        Assert.Equal(HttpStatusCode.PaymentRequired, ex.StatusCode);

        var organizationCount = await testScope.Database.Organizations.CountAsyncEF();
        Assert.Equal(1, organizationCount);
    }

    [Fact]
    public async Task CreateOrganization_ShouldCreateOrganization_WhenBelowFreeTeamOrganizationLimit()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        await testScope.InitializeOrganization(userId, org => org.WithName("Existing team org"));

        host.BillingSubscriptionClientMock
            .Setup(x => x.GetActivePersonalSubscriptionAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActiveSubscriptionInfo { Code = "personal_free", IsPersonal = true, LimitFreeTeamOrganizationsCount = 2, StorageQuotaBytes = 1L << 40, IncludedTokensCount = 2_500_000, LimitPeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) });

        await _organizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Create(
                new CreateOrganizationRequest
                {
                    Name = "Still within limit",
                    Color = "#ffffff",
                    Slug = "orgtwo",
                }));

        var organizationCount = await testScope.Database.Organizations.CountAsyncEF();
        Assert.Equal(2, organizationCount);
    }

    [Fact]
    public async Task GetBillingTransactions_ShouldReturnTransactionsWithDisplayNames_WhenCallerHasViewBillingAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser(x => x.DisplayName = "member1");
        var organization = await testScope.InitializeOrganization(ownerId, o => o.AddUser(memberId));

        var transactionId = Guid.NewGuid();
        var createdAt = DateTime.UtcNow;
        host.BillingTokenClientMock
            .Setup(x => x.GetOrganizationTransactionsAsync(
                organization.Id, null, It.IsAny<PaginationData>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShortPaginatedResult<TokenTransactionItem>(
                page: 0,
                perPage: 10,
                hasNextPage: false,
                data:
                [
                    new TokenTransactionItem
                    {
                        Id = transactionId,
                        OwnerId = memberId,
                        Status = TokenTransactionStatus.Confirmed,
                        Reason = TokenTransactionReason.Spend,
                        CreatedAt = createdAt,
                        Delta = -42,
                    },
                ]));

        var page = await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetBillingTransactions(
                new GetAdminBillingTransactionsRequest { Pagination = new PaginationData { Page = 0, PerPage = 10 } }));

        var item = Assert.Single(page!.Data);
        Assert.Equal(transactionId, item.Id);
        Assert.Equal(memberId, item.OwnerUserId);
        Assert.Equal("member1", item.OwnerDisplayName);
    }

    [Fact]
    public async Task GetBillingTransactions_ShouldPassUserIdFilterThrough_WhenProvided()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        host.BillingTokenClientMock
            .Setup(x => x.GetOrganizationTransactionsAsync(
                organization.Id, memberId, It.IsAny<PaginationData>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShortPaginatedResult<TokenTransactionItem>(0, 10, false, []));

        await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetBillingTransactions(
                new GetAdminBillingTransactionsRequest
                {
                    UserId = memberId,
                    Pagination = new PaginationData { Page = 0, PerPage = 10 },
                }));

        host.BillingTokenClientMock.Verify(
            x => x.GetOrganizationTransactionsAsync(organization.Id, memberId, It.IsAny<PaginationData>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetBillingTransactions_ShouldReturn404_WhenCallerHasNoViewBillingAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.None)));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetBillingTransactions(
                new GetAdminBillingTransactionsRequest { Pagination = new PaginationData { Page = 0, PerPage = 10 } })));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task GetBillingTransactions_ShouldReturn404_WhenOrganizationIsPersonal()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializePersonalOrganization(userId);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetBillingTransactions(
                new GetAdminBillingTransactionsRequest { Pagination = new PaginationData { Page = 0, PerPage = 10 } })));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task User_ShouldViewOwnedAndParticipatingOrganizations_Always()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var user2Id = await testScope.CreateUser();
        
        await testScope.InitializeOrganization(userId, org => org
            .WithName("Org 1")
            .WithColor("#ffffff")
            .AddUser(user2Id, builder => builder
                .SetGlobalAccessLevel(x => x.CanCreateSpaces = true)
                .SetAdminAccessLevel(AdminAccessLevel.DeleteOrganization)));
        
        await testScope.InitializePersonalOrganization(user2Id, org => org
            .WithName("Org 2")
            .WithColor("#000000"));
        
        // First user see only owned organization
        var organizations = await _organizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.GetOrganizations());
        var organization = Assert.Single(organizations!);
        
        Assert.True(organization.CanDelete);
        Assert.False(organization.CanLeave);
        Assert.True(organization.CanUpdate);
        Assert.Equal("Org 1", organization.Name);
        Assert.Equal("#ffffff", organization.Color);
        
        // Second user see owned organization and organization where he was added
        organizations = await _organizationsController
            .WithUserAuthorization(user2Id)
            .Execute(x => x.GetOrganizations());
        
        Assert.Equal(2, organizations!.Length);
        var (personalOrganization, additionalOrganization) = (organizations[1], organizations[0]);
        
        Assert.False(personalOrganization.IsPersonal);
        Assert.True(personalOrganization.CanDelete);
        Assert.True(personalOrganization.CanLeave);
        Assert.False(personalOrganization.CanUpdate);
        Assert.Equal("Org 1", personalOrganization.Name);
        Assert.Equal("#ffffff", personalOrganization.Color);
        
        Assert.True(additionalOrganization.IsPersonal);
        Assert.False(additionalOrganization.CanDelete);
        Assert.False(additionalOrganization.CanLeave);
        Assert.True(additionalOrganization.CanUpdate);
        Assert.Equal("Org 2", additionalOrganization.Name);
        Assert.Equal("#000000", additionalOrganization.Color);
    }
    
    [Fact]
    public async Task User_ShouldNotViewUnavailableOrganizations_Always()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var nonPermittedUserId = await testScope.CreateUser();

        await testScope.InitializeOrganization(userId);
        
        var organizations = await _organizationsController
            .WithUserAuthorization(nonPermittedUserId)
            .Execute(x => x.GetOrganizations());
        
        Assert.Empty(organizations!);
    }
    
    [Fact]
    public async Task User_ShouldUpdateOwnedOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();

        var date1 = new DateTime(2020, 01, 01, 0, 0, 0, DateTimeKind.Utc);
        var entity = await testScope.InitializeOrganization(userId, org => org
            .WithName("Org 1")
            .WithColor("#ffffff")
            .WithTimestamp(date1));
        
        await _adminOrganizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Update(
                entity.Id,
                new EditOrganizationRequest
                {
                    Name = "Org 2",
                    Color = "#000000",
                    Slug = "slug"
                }));

        var organizations = await testScope.Database.Organizations.ToListAsyncEF();
        
        var organization = Assert.Single(organizations);
        Assert.Equal("Org 2", organization.Name);
        Assert.Equal("#000000", organization.Color);
        Assert.Equal(date1, organization.CreatedAt);
        Assert.Equal("slug", organization.Slug);
        Assert.True(organization.UpdatedAt > date1);
    }
    
    [Fact]
    public async Task User_ShouldUpdateOrganization_WhenHasAccess()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();

        var entity = await testScope.InitializeOrganization(userId, org => org
            .AddUser(participatorId, builder => builder
                .SetAdminAccessLevel(AdminAccessLevel.UpdateOrganization)));
        
        await _adminOrganizationsController
            .WithUserAuthorization(participatorId)
            .Execute(x => x.Update(
                entity.Id,
                new EditOrganizationRequest
                {
                    Name = "Org 2",
                    Color = "#000000",
                    Slug =  "slug"
                }));
    }
    
    [Theory]
    [InlineData("acme-demo")]
    [InlineData("acme2")]
    [InlineData("studio-42-team")]
    public async Task CreateOrganization_ShouldCreateOrganization_WhenSlugFollowsRule(string slug)
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();

        var response = await _organizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Create(
                new CreateOrganizationRequest
                {
                    Name = "Acme Demo",
                    Color = "#ffffff",
                    Slug = slug,
                }));

        Assert.Equal(slug, response!.Slug);
    }

    [Theory]
    [InlineData("Acme")]
    [InlineData("acme_demo")]
    [InlineData("acme demo")]
    [InlineData("-acme")]
    [InlineData("acme-")]
    [InlineData("acme--demo")]
    [InlineData("ac")]
    public async Task CreateOrganization_ShouldReturn400_WhenSlugBreaksRule(string slug)
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Create(
                new CreateOrganizationRequest
                {
                    Name = "Acme Demo",
                    Color = "#ffffff",
                    Slug = slug,
                })));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Equal(0, await testScope.Database.Organizations.CountAsyncEF());
    }

    [Fact]
    public async Task UpdateOrganization_ShouldReturn400_WhenNewSlugBreaksRule()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var entity = await testScope.InitializeOrganization(userId);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Update(
                entity.Id,
                new EditOrganizationRequest
                {
                    Name = "Org 2",
                    Color = "#000000",
                    Slug = "acme_demo",
                })));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);

        var organization = await testScope.Database.Organizations.SingleAsync();
        Assert.NotEqual("acme_demo", organization.Slug);
    }

    [Fact]
    public async Task UpdateOrganization_ShouldKeepSlug_WhenUnchangedSlugPredatesRule()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var entity = await testScope.InitializeOrganization(userId);

        await testScope.Database.Organizations
            .Where(x => x.Id == entity.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Slug, "Ivan_99"));

        await _adminOrganizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Update(
                entity.Id,
                new EditOrganizationRequest
                {
                    Name = "Org 2",
                    Color = "#000000",
                    Slug = "Ivan_99",
                }));

        var organization = await testScope.Database.Organizations
            .AsNoTracking()
            .SingleAsync();
        Assert.Equal("Org 2", organization.Name);
        Assert.Equal("Ivan_99", organization.Slug);
    }

    [Fact]
    public async Task User_ShouldNotUpdateOrganization_WhenHasNoAccess()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();

        var entity = await testScope.InitializeOrganization(userId, org => org
            .AddUser(participatorId, builder => builder
                .SetAdminAccessLevel(AdminAccessLevel.None)));
        
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithUserAuthorization(participatorId)
            .Execute(x => x.Update(
                entity.Id,
                new EditOrganizationRequest
                {
                    Name = "Org 2",
                    Color = "#000000",
                    Slug =  "slug"
                })));
        
        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
    }
    
    [Fact]
    public async Task User_ShouldDeleteOwnedOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();

        var entity = await testScope.InitializeOrganization(userId);
        
        await _adminOrganizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Delete(entity.Id));

        var organization = await testScope.Database.Organizations.SingleAsyncEF(x => x.Id == entity.Id);
        Assert.NotNull(organization.DeletedAt);
        Assert.Equal(userId, organization.DeletedByUserId);
    }

    [Fact]
    public async Task User_ShouldSoftDeleteOrganizationAndAllDescendants_WhenOrganizationIsDeleted()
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

        await _adminOrganizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Delete(organization.Id));

        var deletedOrganization = await testScope.Database.Organizations.SingleAsyncEF(x => x.Id == organization.Id);
        Assert.NotNull(deletedOrganization.DeletedAt);
        Assert.Equal(userId, deletedOrganization.DeletedByUserId);

        var deletedSpace = await testScope.Database.Spaces.SingleAsyncEF(x => x.Id == space.Id);
        Assert.NotNull(deletedSpace.DeletedAt);

        var deletedEpic = await testScope.Database.Epics.SingleAsyncEF(x => x.Id == epic.Id);
        Assert.NotNull(deletedEpic.DeletedAt);

        var deletedStatus = await testScope.Database.Statuses.SingleAsyncEF(x => x.Id == status.Id);
        Assert.NotNull(deletedStatus.DeletedAt);

        var deletedIssue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.NotNull(deletedIssue.DeletedAt);
    }

    [Fact]
    public async Task User_ShouldDeleteOrganization_WhenHasAccess()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();

        var entity = await testScope.InitializeOrganization(userId, org => org
            .AddUser(participatorId, builder => builder
                .SetAdminAccessLevel(AdminAccessLevel.DeleteOrganization)));
        
        await _adminOrganizationsController
            .WithUserAuthorization(userId)
            .Execute(x => x.Delete(entity.Id));
        
        var organization = await testScope.Database.Organizations.SingleAsyncEF(x => x.Id == entity.Id);
        Assert.NotNull(organization.DeletedAt);
        Assert.Equal(userId, organization.DeletedByUserId);
    }

    [Fact]
    public async Task User_ShouldNotDeleteOrganization_WhenHasNotAccess()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();

        var entity = await testScope.InitializeOrganization(userId, org => org
            .AddUser(participatorId, builder => builder
                .SetAdminAccessLevel(AdminAccessLevel.UpdateOrganization)));
        
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithUserAuthorization(participatorId)
            .Execute(x => x.Delete(entity.Id)));
        
        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
    }
    
    [Fact]
    public async Task User_ShouldJoinOrganization_WhenIsNotOrganizationMember()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var newUserId = await testScope.CreateUser();

        var organization = new Organization
        {
            Name = "Org 1",
            OwnerId = ownerId,
            JoinCode = "abc",
            Color = "#ffffff"
        };
        
        testScope.Database.Organizations.Add(organization);
        await testScope.Database.SaveChangesAsync();

        await _organizationsController
            .WithUserAuthorization(newUserId)
            .Execute(x => x.Join("abc"));
        
        var organizationUsers = await testScope.Database.OrganizationUsers.ToListAsyncEF();
        var organizationUser = Assert.Single(organizationUsers);
        
        Assert.Equal(organization.Id, organizationUser.OrganizationId);
        Assert.Equal(newUserId, organizationUser.UserId);
        
        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>  _organizationsController
            .WithUserAuthorization(newUserId)
            .Execute(x => x.Join("abc")));
        
        Assert.Equal(HttpStatusCode.NotAcceptable, exception.StatusCode);
    }
    
    [Fact]
    public async Task User_ShouldNotJoinOrganization_WhenCodeIsWrong()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var newUserId = await testScope.CreateUser();

        var organization = new Organization
        {
            Name = "Org 1",
            OwnerId = ownerId,
            JoinCode = "abc",
            Color = "#ffffff"
        };
        
        testScope.Database.Organizations.Add(organization);
        await testScope.Database.SaveChangesAsync();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithUserAuthorization(newUserId)
            .Execute(x => x.Join("def")));
        
        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
    }
    
    [Fact]
    public async Task User_ShouldLeaveOrganization_WhenIsParticipator()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var newUserId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(newUserId));
        
        // Ensure that user was in DB
        var organizationUsers = await testScope.Database.OrganizationUsers.ToListAsyncEF();
        Assert.NotNull(organizationUsers.FirstOrDefault(x => x.UserId == newUserId));
        
        await _organizationsController
            .WithUserAuthorization(newUserId)
            .Execute(x => x.Leave(organization.Id));
        
        // The record is kept, so the former member's name is still shown, but they're no longer a member
        var formerMember = await testScope.Database.OrganizationUsers.AsNoTracking().SingleAsync(x => x.UserId == newUserId);
        Assert.NotNull(formerMember.LeftAt);
    }

    [Fact]
    public async Task Owner_ShouldNotLeaveOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithUserAuthorization(ownerId)
            .Execute(x => x.Leave(organization.Id)));

        Assert.Equal(HttpStatusCode.Forbidden, exception.StatusCode);
    }

    [Fact]
    public async Task User_ShouldSetEmployeeDirectAccessInOwnedOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var userIdToReceivePermissions = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(userIdToReceivePermissions));
        
        var space = organization.Spaces![0];
        var epic = space.Epics![0];
        var organizationUser = organization.Users![1];

        var request = new SetPermissionsRequest
        {
            UserPermissions = new UserPermissions
            {
                Direct = new Dictionary<string, DirectSpaceAccessLevel>
                {
                    [space.Key] = new()
                    {
                        CanDeleteIssues = true,
                    }
                },
                Admin = AdminAccessLevel.Manage,
                Global = new GlobalAccessLevels
                {
                    CanCreateSpaces = true,
                }
            }
        };
        
        await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.SetUserPermissions(organizationUser.Id, request));
        
        organizationUser = await testScope.Database.OrganizationUsers.FirstAsyncEF(x => x.Id == organizationUser.Id);
        Assert.True(organizationUser.CanCreateSpaces);
        Assert.True(organizationUser.CanCreateEpics);
        Assert.True(organizationUser.CanCreateIssues);
        Assert.True(organizationUser.CanRead);
        
        Assert.False(organizationUser.CanDeleteSpaces);
        Assert.False(organizationUser.CanDeleteEpics);
        Assert.False(organizationUser.CanDeleteIssues);
        
        Assert.Equal(AdminAccessLevel.Manage, organizationUser.AdminAccessLevel);
        
        var spaceOrganizationUser = await testScope.Database.DirectSpacePermissions.FirstAsyncEF(x => x.OrganizationUserId == organizationUser.Id);
        Assert.Equal(organizationUser.Id, spaceOrganizationUser.OrganizationUserId);
        Assert.Equal(space.Id, spaceOrganizationUser.SpaceId);
        
        Assert.True(spaceOrganizationUser.CanCreateEpics);
        Assert.True(spaceOrganizationUser.CanCreateIssues);
        Assert.False(spaceOrganizationUser.CanDelete);
        Assert.False(spaceOrganizationUser.CanDeleteEpics);
        Assert.True(spaceOrganizationUser.CanDeleteIssues);
        Assert.True(spaceOrganizationUser.CanRead);
    }
    
    [Fact]
    public async Task User_ShouldNotSetDirectAccessInOwnedOrganization_WhenDataIsIncorrect()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var userIdToReceivePermissions = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(userIdToReceivePermissions));
        
        var space = organization.GetSpace(0);
        var epic = organization.GetEpic(0, 0);
        var organizationUser = organization.Users![1];

        var request = new SetPermissionsRequest
        {
            UserPermissions = new UserPermissions
            {
                Direct = new Dictionary<string, DirectSpaceAccessLevel>
                {
                    [space.Key] = new ()
                    {
                        CanDelete = true, // Any space can be deleted, including the one created with the organization
                    },
                    ["GGG"] = new () // Unexists space
                    {
                        CanCreateEpics = true,
                    }
                },
                Admin = AdminAccessLevel.Manage
            }
        };
        
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.SetUserPermissions(organizationUser.Id, request)));
        var badRequest = ex.HasInnerException<BadRequestException>();
        var exceptedErrors = new[]
        {
            "Space: 'GGG'. Entity is not found",
        };
        Assert.Equal(exceptedErrors, badRequest.Errors["direct"]);
    }
    
    [Fact]
    public async Task User_ShouldSetEmployeeSectionAccess_WhenHasAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var adminId = await testScope.CreateUser();
        var userIdToReceivePermissions = await testScope.CreateUser();
        
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(adminId, builder => builder
                .SetAdminAccessLevel(AdminAccessLevel.Manage))
            .AddUser(userIdToReceivePermissions));
        
        var organizationUser = organization.Users![2];

        var request = new SetPermissionsRequest
        {
            UserPermissions = new UserPermissions()
        };
        
        await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, adminId)
            .Execute(x => x.SetUserPermissions(organizationUser.Id, request));
    }
    
    [Fact]
    public async Task User_ShouldNotSetEmployeeAccess_WhenHasNoAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var nonPermittedUserId = await testScope.CreateUser();
        var userIdToReceivePermissions = await testScope.CreateUser();
        
        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(nonPermittedUserId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.Manage))
            .AddUser(userIdToReceivePermissions));
        
        var organizationUser = organization.Users![2];

        var request = new SetPermissionsRequest
        {
            UserPermissions = new UserPermissions()
        };
        
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, userIdToReceivePermissions)
            .Execute(x => x.SetUserPermissions(organizationUser.Id, request)));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }
    
    [Fact]
    public async Task SetUserPermissions_ShouldReturn403_WhenAdminGrantsAdminAccessTheyDoNotHave()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var adminId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(adminId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.Manage))
            .AddUser(memberId));

        var request = new SetPermissionsRequest
        {
            UserPermissions = new UserPermissions { Admin = AdminAccessLevel.All }
        };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, adminId)
            .Execute(x => x.SetUserPermissions(organization.Users![2].Id, request)));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);

        var member = await testScope.Database.OrganizationUsers
            .AsNoTracking()
            .FirstAsyncEF(x => x.Id == organization.Users![2].Id);
        Assert.Equal(AdminAccessLevel.None, member.AdminAccessLevel);
    }

    [Fact]
    public async Task SetUserPermissions_ShouldGrantAdminAccess_WhenAdminHasIt()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var adminId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(adminId, builder => builder
                .SetAdminAccessLevel(AdminAccessLevel.Manage | AdminAccessLevel.MassMove))
            .AddUser(memberId));

        var request = new SetPermissionsRequest
        {
            UserPermissions = new UserPermissions { Admin = AdminAccessLevel.MassMove }
        };

        await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, adminId)
            .Execute(x => x.SetUserPermissions(organization.Users![2].Id, request));

        var member = await testScope.Database.OrganizationUsers
            .AsNoTracking()
            .FirstAsyncEF(x => x.Id == organization.Users![2].Id);
        Assert.Equal(AdminAccessLevel.MassMove, member.AdminAccessLevel);
    }

    [Fact]
    public async Task SetUserPermissions_ShouldReturn403_WhenAdminChangesOwnPermissions()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var adminId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(adminId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.Manage)));

        var request = new SetPermissionsRequest
        {
            UserPermissions = new UserPermissions { Admin = AdminAccessLevel.Manage }
        };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, adminId)
            .Execute(x => x.SetUserPermissions(organization.Users![1].Id, request)));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task SetUserPermissions_ShouldReturn403_WhenAdminChangesOwnerPermissions()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var adminId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(adminId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.All)));

        var request = new SetPermissionsRequest
        {
            UserPermissions = new UserPermissions()
        };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, adminId)
            .Execute(x => x.SetUserPermissions(organization.Users![0].Id, request)));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task SetUserPermissions_ShouldReturn403_WhenAdminChangesAdminWithMoreAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var adminId = await testScope.CreateUser();
        var seniorAdminId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(adminId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.Manage))
            .AddUser(seniorAdminId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.All)));

        var request = new SetPermissionsRequest
        {
            UserPermissions = new UserPermissions()
        };

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, adminId)
            .Execute(x => x.SetUserPermissions(organization.Users![2].Id, request)));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
    }

    [Fact]
    public async Task User_ShouldViewPermissionsOfNewEmployeeInOwnedOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organizationUserId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(organizationUserId));

        var organizationUser = organization.Users![1];
        var permissions = await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetUserPermissions(organizationUser.Id));

        Assert.NotNull(permissions);
        Assert.False(permissions.Global.CanCreateEpics);
        Assert.Equal(AdminAccessLevel.None, permissions.Admin);
        Assert.Empty(permissions.Direct);
    }

    [Fact]
    public async Task User_ShouldViewPermissionsOfNewEmployee_WhenHasAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var adminId = await testScope.CreateUser();
        var organizationUserId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(adminId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.Manage))
            .AddUser(organizationUserId));

        var organizationUser = organization.Users![2];
        var permissions = await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetUserPermissions(organizationUser.Id));

        Assert.NotNull(permissions);
    }

    [Fact]
    public async Task User_ShouldNotViewPermissionsOfNewEmployee_WhenHasNotAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var nonPermittedUserId = await testScope.CreateUser();
        var organizationUserId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(nonPermittedUserId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.None))
            .AddUser(organizationUserId));

        var organizationUser = organization.Users![2];

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, nonPermittedUserId)
            .Execute(x => x.GetUserPermissions(organizationUser.Id)));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }
    
    [Fact]
    public async Task User_ShouldViewEmployeePermissionsInOwnedOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organizationUserId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(organizationUserId, builder => builder
                .SetGlobalAccessLevel(x => x.CanCreateSpaces = true)));

        var organizationUser = organization.Users![1];

        var permissions = await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetUserPermissions(organizationUser.Id));

        Assert.NotNull(permissions);
        Assert.Equal(AdminAccessLevel.None, permissions.Admin);
    }

    [Fact]
    public async Task User_ShouldRevokeAccess_WhenHasPermissionManagementPermission()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var adminId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(adminId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.Manage))
            .AddUser(participatorId));

        var user = organization.Users![2];
        
        // Ensure that record exists
        var organizationUsers = await testScope.Database.OrganizationUsers.ToListAsyncEF();
        Assert.NotNull(organizationUsers.FirstOrDefault(x => x.UserId == participatorId));
        
        await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, adminId)
            .Execute(x => x.RevokeAccess(user.Id));
        
        // The record is kept, so the former member's name is still shown, but they're no longer a member
        var revoked = await testScope.Database.OrganizationUsers.AsNoTracking().SingleAsync(x => x.UserId == participatorId);
        Assert.NotNull(revoked.LeftAt);
        Assert.False(revoked.CanRead);
        Assert.Equal(AdminAccessLevel.None, revoked.AdminAccessLevel);
    }

    [Fact]
    public async Task User_ShouldRegenerateJoinCode_WhenHasManagePermission()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var adminId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(adminId, builder => builder.SetAdminAccessLevel(AdminAccessLevel.Manage)));
        
        var newCode = await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, adminId)
            .Execute(x => x.RegenerateCode());
        
        Assert.Equal(8, newCode!.Length);
        organization = await testScope.Database.Organizations.SingleAsyncEF();
        Assert.Equal(newCode, organization.JoinCode);
    }

    [Fact]
    public async Task Owner_ShouldRegenerateJoinCode_Always()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId);
        
        var newCode = await _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.RegenerateCode());
        
        Assert.Equal(8, newCode!.Length);
        organization = await testScope.Database.Organizations.SingleAsyncEF();
        Assert.Equal(newCode, organization.JoinCode);
    }
    
    [Fact]
    public async Task Login_ShouldReturnTokenForOwnedOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId);
        
        var organizationAuthToken = await _organizationsController
            .WithUserAuthorization(ownerId)
            .Execute(x => x.Login(
                new LoginRequest
                {
                    OrganizationId = organization.Id
                }));
        
        Assert.NotNull(organizationAuthToken);
        
        // Spaces are available with organization token
        var getSpacesResponse = await _spacesController
            .WithAuthorizationToken(organizationAuthToken)
            .Execute(x => x.GetAll());
        
        Assert.NotNull(getSpacesResponse);
    }
    
    [Fact]
    public async Task Cookies_ShouldAuthenticateUserAndOrganizationRequests()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var authService = host.Services.GetRequiredService<IAuthService>();

        using var userClient = host.CreateClient();
        userClient.DefaultRequestHeaders.Add(
            "Cookie",
            $"{AuthCookies.User}={authService.CreateUserToken(userId, tokenVersion: 0)}");

        var loginResponse = await userClient.PostAsJsonAsync(
            "/api/organizations/login",
            new LoginRequest { OrganizationId = organization.Id });

        loginResponse.EnsureSuccessStatusCode();
        var setCookie = Assert.Single(
            loginResponse.Headers.GetValues("Set-Cookie"),
            value => value.StartsWith($"{AuthCookies.Organization}=", StringComparison.Ordinal));
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);

        using var organizationClient = host.CreateClient();
        organizationClient.DefaultRequestHeaders.Add("Cookie", setCookie.Split(';')[0]);
        var spacesResponse = await organizationClient.GetAsync("/api/spaces");

        Assert.Equal(HttpStatusCode.OK, spacesResponse.StatusCode);
    }

    [Fact]
    public async Task Login_ShouldReturnTokenForOrganization_WhenHasAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(participatorId));
        
        var organizationAuthToken = await _organizationsController
            .WithUserAuthorization(participatorId)
            .Execute(x => x.Login(
                new LoginRequest
                {
                    OrganizationId = organization.Id
                }));
        
        Assert.NotNull(organizationAuthToken);
        
        // Spaces are available with organization token
        var getSpacesResponse = await _spacesController
            .WithAuthorizationToken(organizationAuthToken)
            .Execute(x => x.GetAll());
        
        Assert.NotNull(getSpacesResponse);
    }
    
    [Fact]
    public async Task Login_ShouldNotReturnTokenForOrganization_WhenHasNotAccess()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId);
        
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithUserAuthorization(participatorId)
            .Execute(x => x.Login(
                new LoginRequest
                {
                    OrganizationId = organization.Id
                })));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task Login_ShouldReturnNotFound_WhenUserIsNotMemberOfOrganization()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var otherUserId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId);
        await testScope.InitializeOrganization(otherUserId);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithUserAuthorization(otherUserId)
            .Execute(x => x.Login(
                new LoginRequest
                {
                    OrganizationId = organization.Id
                })));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task Login_ShouldReturnNotFound_WhenUserLeftOrganization()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var formerMemberId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(formerMemberId));
        await testScope.InitializeOrganization(formerMemberId);

        await _organizationsController
            .WithUserAuthorization(formerMemberId)
            .Execute(x => x.Leave(organization.Id));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithUserAuthorization(formerMemberId)
            .Execute(x => x.Login(
                new LoginRequest
                {
                    OrganizationId = organization.Id
                })));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task Login_ShouldReturnNotFound_WhenOrganizationIsDeleted()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();

        var organization = await testScope.InitializeOrganization(ownerId);
        await testScope.InitializeOrganization(ownerId);

        await _adminOrganizationsController
            .WithUserAuthorization(ownerId)
            .Execute(x => x.Delete(organization.Id));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithUserAuthorization(ownerId)
            .Execute(x => x.Login(
                new LoginRequest
                {
                    OrganizationId = organization.Id
                })));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task GetOrganizationHistory_ShouldOnlyIncludeReadableSpaces_WhenUserHasSpaceLevelAccessOnly()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var participatorId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o
                .AddUser(participatorId, u => u
                    .SetSpaceAccessLevel(1, x => x.CanRead = true))
                .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Default space issue"))
                .AddSpace(userId, space => space
                    .AddEpic(userId, e => e
                        .AddIssue(userId, 0, issue => issue.WithContent("Second space issue")))));

        var defaultSpaceIssue = organization.GetIssueData(0, 0, 0, 0);
        var secondSpaceIssue = organization.GetIssueData(1, 1, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(defaultSpaceIssue.Key, new UpdateIssueRequest
            {
                Title = "Title",
                AssigneeId = userId,
                Content = "Default space issue updated",
            }));

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(secondSpaceIssue.Key, new UpdateIssueRequest
            {
                Title = "Title",
                AssigneeId = userId,
                Content = "Second space issue updated",
            }));

        var request = new GetOrganizationHistoryRequest
        {
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 10,
            }
        };

        var historyData = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, participatorId)
            .Execute(x => x.GetOrganizationHistory(request));

        var historyItem = Assert.Single(historyData!.Data);
        Assert.Equal(secondSpaceIssue.Key, historyItem.IssueKey);
        Assert.Equal(LogEntityType.Issue, historyItem.EntityType);
        Assert.Equal(LogAction.Update, historyItem.Action);
    }

    [Fact]
    public async Task GetOrganizationHistory_ShouldExposeApiKeyName_WhenChangeWasMadeViaApiKey()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Fix the thing")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        var apiKeysService = testScope.Services.GetRequiredService<ICoreApiKeysService>();
        var apiKey = await apiKeysService.CreateAsync(organization.Id, userId, "Claude MCP", CancellationToken.None);

        var issuesService = testScope.Services.GetRequiredService<ICoreIssuesService>();
        await using (var transaction = await testScope.Database.Database.BeginTransactionAsync())
        {
            await issuesService.AddComment(
                issueData.Issue.Id, new Actor(userId, apiKey.Id), "Via API key", [], CancellationToken.None);
            await transaction.CommitAsync();
        }

        var request = new GetOrganizationHistoryRequest
        {
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 10,
            }
        };

        var historyData = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetOrganizationHistory(request));

        var historyItem = Assert.Single(historyData!.Data);
        Assert.Equal("Claude MCP", historyItem.ApiKeyName);
    }

    [Fact]
    public async Task GetOrganizationHistory_ShouldStillShowIssueHistory_WhenIssueWasDeleted()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, issue => issue.WithContent("Doomed issue")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(issueData.Key));

        // The issue row itself must survive (soft-deleted, not gone) for the history join below
        // to keep matching it.
        var deletedIssue = await testScope.Database.Issues.SingleAsyncEF(x => x.Id == issueData.Issue.Id);
        Assert.NotNull(deletedIssue.DeletedAt);
        Assert.Equal(userId, deletedIssue.DeletedByUserId);

        var request = new GetOrganizationHistoryRequest
        {
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 10,
            }
        };

        var historyData = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetOrganizationHistory(request));

        // Test seeding (AddIssueToDefaultStatus) writes the issue directly, bypassing
        // CoreIssuesService.Create - so only the explicit Delete call below produces a log entry.
        var historyItem = Assert.Single(historyData!.Data);
        Assert.Equal(issueData.Key, historyItem.IssueKey);
        Assert.Equal(LogAction.Delete, historyItem.Action);
        Assert.Equal(LogEntityType.Issue, historyItem.EntityType);
    }

    [Fact]
    public async Task GetOrganizationHistory_ShouldExposeIssueTitle_WhenIssueHasTitle()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, issue => issue.WithContent("Body").WithTitle("My title")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(issueData.Key));

        var historyData = await GetFirstHistoryPage(organization.Id, userId);

        Assert.Equal("My title", Assert.Single(historyData.Data).IssueTitle);
    }

    [Fact]
    public async Task GetOrganizationHistory_ShouldExposeStatusCategories_WhenStatusWasSoftDeleted()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId, o => o.AddIssueToDefaultStatus(userId, issue => issue.WithContent("Status history")));
        var issueData = organization.GetIssueData(0, 0, 0, 0);
        var oldStatus = await testScope.Database.Statuses.SingleAsync(x => x.Id == issueData.Issue.StatusId);
        oldStatus.Category = StatusCategory.Created;
        var newStatus = new Laraue.Apps.Boards.DataAccess.Models.Status
        {
            EpicId = oldStatus.EpicId,
            Name = "Finished",
            Color = "#00aa00",
            Category = StatusCategory.Completed,
            DeletedAt = DateTime.UtcNow,
        };
        testScope.Database.Statuses.Add(newStatus);
        await testScope.Database.SaveChangesAsync();
        testScope.Database.OrganizationLogs.Add(new OrganizationLog
        {
            OrganizationId = organization.Id,
            OwnerId = userId,
            EntityType = LogEntityType.Issue,
            EntityId = issueData.Issue.Id,
            Action = LogAction.Update,
            CreatedAt = DateTime.UtcNow,
            Items =
            [
                new OrganizationLogItem
                {
                    PropertyType = PropertyType.Status,
                    OldValueId = oldStatus.Id.ToString(),
                    OldDisplayValue = oldStatus.Name,
                    NewValueId = newStatus.Id.ToString(),
                    NewDisplayValue = newStatus.Name,
                },
            ],
        });
        await testScope.Database.SaveChangesAsync();

        var historyData = await GetFirstHistoryPage(organization.Id, userId);
        var change = Assert.IsType<IssueHistoryStatusChange>(Assert.Single(Assert.Single(historyData.Data).Changes));
        Assert.Equal(StatusCategory.Created, change.OldStatusCategory);
        Assert.Equal(StatusCategory.Completed, change.NewStatusCategory);
        Assert.Equal(oldStatus.Color, change.OldStatusColor);
        Assert.Equal(newStatus.Color, change.NewStatusColor);
    }

    private async Task<ShortPaginatedResult<OrganizationHistoryItem>> GetFirstHistoryPage(long organizationId, Guid userId)
    {
        var request = new GetOrganizationHistoryRequest
        {
            Pagination = new PaginationData { Page = 0, PerPage = 10 }
        };

        var historyData = await _organizationsController
            .WithOrganizationAuthorization(organizationId, userId)
            .Execute(x => x.GetOrganizationHistory(request));

        return historyData!;
    }

    [Fact]
    public async Task GetOrganizationHistory_ShouldStillShowIssueHistory_WhenIssueSpaceWasDeleted()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddSpace(userId, space => space
                .AddEpic(userId, epic => epic
                    .AddIssue(userId, 0, issue => issue.WithContent("Original")))));

        var space = organization.GetSpace(1);
        var issueData = organization.GetIssueData(1, 1, 0, 0);

        // Go through CoreIssuesService.Update (not the raw seed) so a real history entry exists
        // to still find after the space is deleted.
        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(issueData.Key, new UpdateIssueRequest
            {
                Title = "Title",
                AssigneeId = userId,
                Content = "Updated before space deletion",
            }));

        await _spacesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Delete(space.Key));

        var deletedSpace = await testScope.Database.Spaces.SingleAsyncEF(x => x.Id == space.Id);
        Assert.NotNull(deletedSpace.DeletedAt);

        var request = new GetOrganizationHistoryRequest
        {
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 10,
            }
        };

        var historyData = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetOrganizationHistory(request));

        // Newest first: the space delete records the issue's deletion too (BRD-376).
        Assert.Collection(
            historyData!.Data,
            deleted =>
            {
                Assert.Equal(issueData.Key, deleted.IssueKey);
                Assert.Equal(LogAction.Delete, deleted.Action);
            },
            updated =>
            {
                Assert.Equal(issueData.Key, updated.IssueKey);
                Assert.Equal(LogAction.Update, updated.Action);
            });
    }

    [Fact]
    public async Task GetOrganizationHistory_ShouldOnlyIncludeEntriesInDateRange_WhenDateFromAndDateToProvided()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(
            userId,
            o => o.AddIssueToDefaultStatus(userId, issue => issue.WithContent("Issue")));

        var issueData = organization.GetIssueData(0, 0, 0, 0);

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(issueData.Key, new UpdateIssueRequest
            {
                Title = "Title",
                AssigneeId = userId,
                Content = "Updated 1",
            }));

        await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Update(issueData.Key, new UpdateIssueRequest
            {
                Title = "Title",
                AssigneeId = userId,
                Content = "Updated 2",
            }));

        var logs = await testScope.Database.OrganizationLogs
            .AsTracking()
            .Where(x => x.OrganizationId == organization.Id)
            .OrderBy(x => x.Id)
            .ToListAsync();

        var oldEntry = logs[0];
        oldEntry.CreatedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var recentEntry = logs[1];
        recentEntry.CreatedAt = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await testScope.Database.SaveChangesAsync();

        var request = new GetOrganizationHistoryRequest
        {
            DateFrom = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            Pagination = new PaginationData
            {
                Page = 0,
                PerPage = 10,
            }
        };

        var historyData = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetOrganizationHistory(request));

        var historyItem = Assert.Single(historyData!.Data);
        Assert.Equal(recentEntry.CreatedAt, historyItem.CreatedAt);
    }

    [Fact]
    public async Task GetMembers_ShouldReturnOnlySpaceMembers_WhenSpaceKeyProvided()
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
                .SetSpaceAccessLevel(0, x => x.CanRead = true)) // member of the DEF space
            .AddSpace(ownerId)
            .AddUser(otherSpaceMemberId, b => b
                .SetSpaceAccessLevel(1, x => x.CanRead = true))); // member of the ADD space

        var defSpaceKey = organization.Spaces![0].Key;

        var members = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, otherSpaceMemberId)
            .Execute(x => x.GetMembers(defSpaceKey));

        Assert.Equal(2, members!.Length);
        Assert.Equal(["AA", "BB"], members.Select(x => x.Initials).OrderBy(x => x));
        Assert.DoesNotContain(members, x => x.UserId == otherSpaceMemberId);
    }

    [Fact]
    public async Task GetMembers_ShouldReturnUsersAcrossAllReadableSpaces_WhenSpaceKeyOmitted()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser(x => x.DisplayName = "aa");
        var spaceMemberId = await testScope.CreateUser(x => x.DisplayName = "bb");
        var otherSpaceMemberId = await testScope.CreateUser(x => x.DisplayName = "cc");

        var organization = await testScope.InitializeOrganization(ownerId, org => org
            .AddUser(spaceMemberId, b => b
                .SetSpaceAccessLevel(0, x => x.CanRead = true)) // member of the DEF space only
            .AddSpace(ownerId)
            .AddUser(otherSpaceMemberId, b => b
                .SetSpaceAccessLevel(1, x => x.CanRead = true))); // member of the ADD space only

        // Only readable space for spaceMemberId is DEF, so only its members should come back.
        var members = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, spaceMemberId)
            .Execute(x => x.GetMembers(null));

        Assert.Equal(2, members!.Length);
        Assert.Contains(members, x => x.UserId == ownerId);
        Assert.Contains(members, x => x.UserId == spaceMemberId);
        Assert.DoesNotContain(members, x => x.UserId == otherSpaceMemberId);

        // Owner has org-wide read, so every space's members are visible.
        members = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetMembers(null));

        Assert.Equal(3, members!.Length);
        Assert.True(Assert.Single(members, x => x.UserId == ownerId).IsCurrentUser);
    }

    [Fact]
    public async Task UpdateMemberProfile_ShouldSetNameAndColorOnlyInCurrentOrganization_Always()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(user => user.DisplayName = "default name");
        var organization = await testScope.InitializeOrganization(userId);
        var otherOrganization = await testScope.InitializeOrganization(userId);
        var color = Palette.Colors[^1];

        await _organizationsController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateMemberProfile(
                new UpdateMemberProfileRequest { DisplayName = " Ivan Petrov ", Color = color },
                default));

        var result = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetOrganization(default));
        Assert.Equal("Ivan Petrov", result!.MemberProfile.DisplayName);
        Assert.Equal("IP", result.MemberProfile.Initials);
        Assert.Equal(color, result.MemberProfile.Color);

        var otherMember = await testScope.Database.OrganizationUsers
            .AsNoTracking()
            .SingleAsync(x => x.OrganizationId == otherOrganization.Id && x.UserId == userId);
        var otherResult = await _organizationsController
            .WithOrganizationAuthorization(otherOrganization.Id, userId)
            .Execute(x => x.GetOrganization(default));
        Assert.Equal("default name", otherResult!.MemberProfile.DisplayName);
        Assert.Equal(otherMember.Color, otherResult.MemberProfile.Color);
    }

    [Fact]
    public async Task UpdateMemberProfile_ShouldTakeNameFromIdentityProfile_WhenNameIsCleared()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser(user => user.DisplayName = "identity name");
        var organization = await testScope.InitializeOrganization(userId);
        var proxy = _organizationsController.WithOrganizationAuthorization(organization.Id, userId);
        var color = Palette.Colors[^1];

        await proxy.Execute(x => x.UpdateMemberProfile(
            new UpdateMemberProfileRequest { DisplayName = "Ivan Petrov", Color = Palette.FirstColor },
            default));
        await proxy.Execute(x => x.UpdateMemberProfile(
            new UpdateMemberProfileRequest { DisplayName = "  ", Color = color },
            default));

        var result = await proxy.Execute(x => x.GetOrganization(default));
        Assert.Equal("identity name", result!.MemberProfile.DisplayName);
        Assert.Equal("ID", result.MemberProfile.Initials);
        Assert.Equal(color, result.MemberProfile.Color);
    }

    [Fact]
    public async Task UpdateMemberProfile_ShouldReturn400_WhenColorIsNotHexColor()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateMemberProfile(
                new UpdateMemberProfileRequest { Color = "blue" },
                default)));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    [Fact]
    public async Task UpdateMemberProfile_ShouldReturn401_WhenUserIsNotMember()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.UpdateMemberProfile(
                new UpdateMemberProfileRequest { DisplayName = "Ivan", Color = Palette.FirstColor },
                default)));

        // An organization token of a non-member is rejected by authentication itself (BRD-350).
        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
    }

    [Fact]
    public async Task GetMembers_ShouldShowOrganizationProfile_WhenMemberSetOne()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser(user => user.DisplayName = "owner");
        var memberId = await testScope.CreateUser(user => user.DisplayName = "member");
        var organization = await testScope.InitializeOrganization(ownerId, o => o
            .AddUser(memberId, b => b.SetGlobalAccessLevel(g => g.CanRead = true)));

        await _organizationsController
            .WithOrganizationAuthorization(organization.Id, memberId)
            .Execute(x => x.UpdateMemberProfile(
                new UpdateMemberProfileRequest { DisplayName = "Ivan Petrov", Color = Palette.FirstColor },
                default));

        var members = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetMembers(null, default));

        var member = Assert.Single(members!, x => x.UserId == memberId);
        Assert.Equal("Ivan Petrov", member.DisplayName);
        Assert.Equal("IP", member.Initials);
        Assert.Equal("owner", Assert.Single(members!, x => x.UserId == ownerId).DisplayName);
    }

    [Fact]
    public async Task Join_ShouldShowMemberByIdentityProfile_WhenUserJoinsFirstTime()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var newUserId = await testScope.CreateUser(user => user.DisplayName = "Ivan Petrov");
        var organization = await testScope.InitializeOrganization(ownerId);

        await _organizationsController
            .WithUserAuthorization(newUserId)
            .Execute(x => x.Join(organization.JoinCode!));

        var member = await testScope.Database.OrganizationUsers
            .AsNoTracking()
            .SingleAsync(x => x.OrganizationId == organization.Id && x.UserId == newUserId);
        Assert.Equal("Ivan Petrov", member.DisplayName);
        Assert.Equal("IV", member.Initials);
        Assert.Contains(member.Color, Palette.Colors);
    }

    [Fact]
    public async Task Join_ShouldBringFormerMemberBackWithTheirNameAndNoPermissions_WhenTheyLeftBefore()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, o => o
            .AddUser(memberId, b => b.SetGlobalAccessLevel(g => g.CanRead = true)));

        await _organizationsController
            .WithOrganizationAuthorization(organization.Id, memberId)
            .Execute(x => x.UpdateMemberProfile(
                new UpdateMemberProfileRequest { DisplayName = "Ivan Petrov", Color = Palette.FirstColor },
                default));
        await _organizationsController
            .WithUserAuthorization(memberId)
            .Execute(x => x.Leave(organization.Id));
        await _organizationsController
            .WithUserAuthorization(memberId)
            .Execute(x => x.Join(organization.JoinCode!));

        var member = await testScope.Database.OrganizationUsers
            .AsNoTracking()
            .SingleAsync(x => x.OrganizationId == organization.Id && x.UserId == memberId);
        Assert.Null(member.LeftAt);
        Assert.Equal("Ivan Petrov", member.DisplayName);
        Assert.Equal(Palette.FirstColor, member.Color);
        Assert.False(member.CanRead);
    }

    [Fact]
    public async Task Leave_ShouldRemoveUserFromMembersAndOrganizations_WhenTheyLeft()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, o => o
            .AddUser(memberId, b => b
                .SetGlobalAccessLevel(g => g.CanRead = true)
                .SetSpaceAccessLevel(0, l => l.CanRead = true)));

        await _organizationsController
            .WithUserAuthorization(memberId)
            .Execute(x => x.Leave(organization.Id));

        var members = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetMembers(null, default));
        Assert.DoesNotContain(members!, x => x.UserId == memberId);

        var organizations = await _organizationsController
            .WithUserAuthorization(memberId)
            .Execute(x => x.GetOrganizations(default));
        Assert.DoesNotContain(organizations!, x => x.Id == organization.Id);

        Assert.False(await testScope.Database.DirectSpacePermissions.AnyAsync(x => x.OrganizationUser!.UserId == memberId));
    }

    [Fact]
    public async Task RevokeAccess_ShouldReturn404_WhenMemberBelongsToAnotherOrganization()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var otherOwnerId = await testScope.CreateUser();
        var otherMemberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);
        var otherOrganization = await testScope.InitializeOrganization(otherOwnerId, o => o.AddUser(otherMemberId));
        var otherMember = await testScope.Database.OrganizationUsers
            .AsNoTracking()
            .SingleAsync(x => x.OrganizationId == otherOrganization.Id && x.UserId == otherMemberId);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _adminOrganizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.RevokeAccess(otherMember.Id)));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.Null((await testScope.Database.OrganizationUsers.AsNoTracking().SingleAsync(x => x.Id == otherMember.Id)).LeftAt);
    }

    [Fact]
    public async Task GetOrganization_ShouldReturnSetupWithFirstSpace_WhenOrganizationIsNotSetUp()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, o => o
            .AddIssueToDefaultStatus(ownerId, issue => issue.WithContent("Saved from Telegram"))
            .AddSpace(ownerId, "SEC"));

        var result = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetOrganization());

        Assert.NotNull(result);
        Assert.NotNull(result.Setup);
        Assert.NotNull(result.Setup.Space);
        Assert.Equal("DEF", result.Setup.Space.Key);
        Assert.Equal("Default Space", result.Setup.Space.Name);
        Assert.Equal(1, result.Setup.Space.IssueCount);
    }

    [Fact]
    public async Task GetOrganization_ShouldReturnNoSetup_WhenUserIsNotOwner()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, o => o
            .AddUser(memberId, b => b.SetAdminAccessLevel(AdminAccessLevel.All)));

        var result = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, memberId)
            .Execute(x => x.GetOrganization());

        Assert.NotNull(result);
        Assert.Null(result.Setup);
    }

    [Fact]
    public async Task CompleteSetup_ShouldHideSetup_WhenCompleted()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        await _organizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.CompleteSetup(new CompleteOrganizationSetupRequest { DemoDataAdded = true }));

        var setupCompletedAt = await testScope.Database.Organizations
            .Where(x => x.Id == organization.Id)
            .Select(x => x.SetupCompletedAt)
            .SingleAsyncEF();
        Assert.NotNull(setupCompletedAt);

        var result = await _organizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.GetOrganization());
        Assert.NotNull(result);
        Assert.Null(result.Setup);
    }

    [Fact]
    public async Task CompleteSetup_ShouldFail_WhenOrganizationIsAlreadySetUp()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        await _organizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.CompleteSetup(new CompleteOrganizationSetupRequest()));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.CompleteSetup(new CompleteOrganizationSetupRequest())));

        var badRequest = ex.HasInnerException<BadRequestException>();
        Assert.Equal(new[] { "The organization is already set up" }, badRequest.Errors["demoDataAdded"]);
    }

    [Fact]
    public async Task CompleteSetup_ShouldBeForbidden_WhenUserIsNotOwner()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var memberId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId, o => o
            .AddUser(memberId, b => b.SetAdminAccessLevel(AdminAccessLevel.All)));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _organizationsController
            .WithOrganizationAuthorization(organization.Id, memberId)
            .Execute(x => x.CompleteSetup(new CompleteOrganizationSetupRequest())));

        var forbidden = ex.HasInnerException<ForbiddenException>();
        Assert.Equal("Only the organization owner can set up the organization.", forbidden.Message);

        var setupCompletedAt = await testScope.Database.Organizations
            .Where(x => x.Id == organization.Id)
            .Select(x => x.SetupCompletedAt)
            .SingleAsyncEF();
        Assert.Null(setupCompletedAt);
    }
}
