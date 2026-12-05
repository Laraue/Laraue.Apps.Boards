using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.WebApiHost.Controllers;
using Laraue.Apps.Boards.WebApiServices;
using Laraue.Core.DataAccess.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// A comment names the API key it was written through, and none when it was written in the app (BRD-325).
/// </summary>
[Collection("IntegrationTest")]
public class CommentApiKeyTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    private readonly Proxy<IssuesController> _issuesController = host.Controller<IssuesController>();

    [Fact]
    public async Task GetIssueComments_ShouldReturnNoKeyName_WhenCommentWasWrittenInApp()
    {
        using var testScope = host.CreateTestScope();
        var setup = await Setup(testScope);

        await _issuesController
            .WithOrganizationAuthorization(setup.OrganizationId, setup.UserId)
            .Execute(x => x.AddComment(new AddCommentRequest { Text = "From the app", IssueKey = setup.IssueKey }));

        var comment = Assert.Single(await GetComments(setup));
        Assert.Null(comment.ApiKeyName);
    }

    [Fact]
    public async Task GetIssueComments_ShouldReturnKeyName_WhenCommentWasWrittenWithApiKey()
    {
        using var testScope = host.CreateTestScope();
        var setup = await Setup(testScope);
        var keyId = (await setup.TestScope.Services.GetRequiredService<ICoreApiKeysService>()
            .CreateAsync(setup.OrganizationId, setup.UserId, "My laptop", CancellationToken.None)).Id;

        await IssueMcpServiceTests.CreateIssueMcpService(setup.TestScope).CreateComment(
            IssueMcpServiceTests.AuthDataFor(setup.OrganizationId, setup.UserId, keyId),
            setup.IssueKey,
            "From MCP",
            null,
            CancellationToken.None);

        var comment = Assert.Single(await GetComments(setup));
        Assert.Equal("My laptop", comment.ApiKeyName);
    }

    private sealed record TestSetup(WebApiTestHostScope TestScope, long OrganizationId, Guid UserId, string IssueKey);

    private static async Task<TestSetup> Setup(WebApiTestHostScope testScope)
    {
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, org => org
            .AddIssueToDefaultStatus(userId));

        return new TestSetup(testScope, organization.Id, userId, organization.GetIssueData(0, 0, 0, 0).Key);
    }

    private async Task<IList<CommentDto>> GetComments(TestSetup setup)
    {
        var comments = await _issuesController
            .WithOrganizationAuthorization(setup.OrganizationId, setup.UserId)
            .Execute(x => x.GetIssueComments(
                setup.IssueKey,
                new GetIssueCommentsRequest { Pagination = new PaginationData { Page = 0, PerPage = 10 } }));

        return comments!.Data.ToList();
    }
}
