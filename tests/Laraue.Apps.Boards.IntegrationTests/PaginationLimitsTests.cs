using System.Net;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.WebApiHost.Controllers;
using Laraue.Apps.Boards.WebApiServices;
using Laraue.Core.DataAccess.Contracts;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// A page or batch that is too large or out of range is rejected before it reaches the database, and search text is
/// matched literally, wildcards included (BRD-350).
/// </summary>
[Collection("IntegrationTest")]
public class PaginationLimitsTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    private readonly Proxy<IssuesController> _issuesController = host.Controller<IssuesController>();

    [Fact]
    public async Task Search_ShouldReturnBadRequest_WhenPerPageIsTooLarge()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest { Page = 0, PerPage = PaginationLimitsFilter.MaxPerPage + 1 },
                default)));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task Search_ShouldReturnBadRequest_WhenPageOverflowsSkip()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest { Page = int.MaxValue, PerPage = 10 },
                default)));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task GetIssueComments_ShouldReturnBadRequest_WhenPerPageIsTooLarge()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Hi")));
        var issue = organization.GetIssueData(0, 0, 0, 0);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.GetIssueComments(
                issue.Key,
                new GetIssueCommentsRequest
                {
                    Pagination = new PaginationData { Page = 0, PerPage = PaginationLimitsFilter.MaxPerPage + 1 },
                },
                default)));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task SearchIssuesByStatus_ShouldReturnBadRequest_WhenTakeIsTooLarge()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var status = organization.GetEpic(0, 0).Statuses![0];

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.SearchIssuesByStatus(
                status.Id,
                new GetIssuesRequest { Take = PaginationLimitsFilter.MaxTake + 1 },
                default)));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
    }

    [Fact]
    public async Task Search_ShouldMatchPercentLiterally_WhenSearchStringIsPercent()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Done for 100%"))
            .AddIssueToDefaultStatus(userId, issue => issue.WithContent("No wildcards here")));

        var result = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest { SearchString = "%", Page = 0, PerPage = 10 },
                default));

        var issue = Assert.Single(result!.Data);
        Assert.Equal("Done for 100%", issue.Content);
    }

    [Fact]
    public async Task Search_ShouldMatchUnderscoreLiterally_WhenSearchStringHasUnderscore()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, o => o
            .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Rename user_id"))
            .AddIssueToDefaultStatus(userId, issue => issue.WithContent("Rename userXid")));

        var result = await _issuesController
            .WithOrganizationAuthorization(organization.Id, userId)
            .Execute(x => x.Search(
                new SearchRequest { SearchString = "user_id", Page = 0, PerPage = 10 },
                default));

        var issue = Assert.Single(result!.Data);
        Assert.Equal("Rename user_id", issue.Content);
    }
}
