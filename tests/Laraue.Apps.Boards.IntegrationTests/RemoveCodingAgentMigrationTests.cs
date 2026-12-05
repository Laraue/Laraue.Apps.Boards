using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Migrations;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// Runs <see cref="RemoveCodingAgent"/>'s data cleanup on seeded rows - the migration itself ran on an empty test
/// database. The agent sign-in table it reads is gone by now, so a stand-in is created; everything happens in a
/// transaction that is rolled back, leaving the schema and the other tests' data as they were.
/// </summary>
[Collection("IntegrationTest")]
public class RemoveCodingAgentMigrationTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    private const int AgentRunPropertyType = 8;
    private const int AgentCreatedVia = 3;

    [Fact]
    public async Task DataCleanup_ShouldRevokeAgentKeysAndDropAgentTraces_WhenAgentWorkedInOrganization()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId, org => org
            .AddIssueToDefaultStatus(userId));
        var issueId = organization.GetIssueData(0, 0, 0, 0).Issue.Id;

        var db = testScope.Database;
        var agentKey = CreateApiKey(organization.Id, userId, "Claude Code agent (dev-laptop)");
        var otherKey = CreateApiKey(organization.Id, userId, "My laptop");
        var runOnly = CreateLog(organization.Id, userId, issueId, (PropertyType)AgentRunPropertyType);
        var mixed = CreateLog(
            organization.Id, userId, issueId, (PropertyType)AgentRunPropertyType, PropertyType.Title);
        var title = CreateLog(organization.Id, userId, issueId, PropertyType.Title);
        var withoutItems = CreateLog(organization.Id, userId, issueId);
        db.AddRange(agentKey, otherKey, runOnly, mixed, title, withoutItems);
        await db.SaveChangesAsync();

        await using var transaction = await db.Database.BeginTransactionAsync();

        await db.Database.ExecuteSqlRawAsync("create table agent_sign_in_requests (api_key_id uuid)");
        await db.Database.ExecuteSqlAsync($"insert into agent_sign_in_requests values ({agentKey.Id})");
        await db.Database.ExecuteSqlAsync($"update issues set created_via = {AgentCreatedVia} where id = {issueId}");

        await db.Database.ExecuteSqlRawAsync(RemoveCodingAgent.DataCleanupSql);

        var keys = await db.Set<ApiKey>()
            .AsNoTracking()
            .Where(x => x.Id == agentKey.Id || x.Id == otherKey.Id)
            .ToDictionaryAsync(x => x.Id, x => x.RevokedAt);
        Assert.NotNull(keys[agentKey.Id]);
        Assert.Null(keys[otherKey.Id]);

        var createdVia = await db.Issues
            .AsNoTracking()
            .Where(x => x.Id == issueId)
            .Select(x => x.CreatedVia)
            .SingleAsync();
        Assert.Equal(IssueCreatedVia.Mcp, createdVia);

        long[] seeded = [runOnly.Id, mixed.Id, title.Id, withoutItems.Id];
        var logs = await db.OrganizationLogs
            .AsNoTracking()
            .Where(x => seeded.Contains(x.Id))
            .Select(x => new { x.Id, Properties = x.Items!.Select(i => i.PropertyType).ToList() })
            .ToDictionaryAsync(x => x.Id, x => x.Properties);
        Assert.Equal([mixed.Id, title.Id, withoutItems.Id], logs.Keys.Order());
        Assert.Equal([PropertyType.Title], logs[mixed.Id]);
        Assert.Equal([PropertyType.Title], logs[title.Id]);

        await transaction.RollbackAsync();
    }

    private static ApiKey CreateApiKey(long organizationId, Guid userId, string name)
    {
        return new ApiKey
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            CreatedByUserId = userId,
            Name = name,
            KeyHash = Guid.NewGuid().ToString("N"),
            KeyPrefix = Guid.NewGuid().ToString("N")[..16],
            CreatedAt = DateTime.UtcNow,
        };
    }

    private static OrganizationLog CreateLog(
        long organizationId,
        Guid userId,
        long issueId,
        params PropertyType[] properties)
    {
        return new OrganizationLog
        {
            OrganizationId = organizationId,
            OwnerId = userId,
            EntityId = issueId,
            EntityType = LogEntityType.Issue,
            Action = LogAction.Update,
            CreatedAt = DateTime.UtcNow,
            Items = properties
                .Select(x => new OrganizationLogItem { PropertyType = x })
                .ToList(),
        };
    }
}
