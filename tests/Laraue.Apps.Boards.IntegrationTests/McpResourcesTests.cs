using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// McpHost has no resources, but answers the list methods for clients which call them anyway (BRD-406).
/// </summary>
[Collection("IntegrationTest")]
public class McpResourcesTests(WebApiTestHost webApiHost, McpHostTestHost mcpHost)
    : IClassFixture<WebApiTestHost>, IClassFixture<McpHostTestHost>
{
    [Fact]
    public async Task ListResourcesAndTemplates_ShouldReturnEmptyLists_WhenClientRequestsThem()
    {
        using var testScope = webApiHost.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);
        var apiKey = await testScope.Services.GetRequiredService<ICoreApiKeysService>()
            .CreateAsync(organization.Id, ownerId, "Test key", CancellationToken.None);
        await using var client = await mcpHost.ConnectMcpClientAsync(apiKey.RawKey);

        var resources = await client.ListResourcesAsync();
        var templates = await client.ListResourceTemplatesAsync();

        Assert.Empty(resources);
        Assert.Empty(templates);
    }
}
