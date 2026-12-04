using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;

namespace Laraue.Apps.Boards.IntegrationTests.Infrastructure;

public static class DatabaseContextTestExtensions
{
    /// <summary>
    /// Every issue except the hint cards a new account's "Getting started" board comes with (BRD-398), for tests that
    /// sign a user up and then count the issues their actions created.
    /// </summary>
    public static IQueryable<Issue> UserIssues(this DatabaseContext database)
    {
        return database.Issues.Where(x => x.CreatedVia != IssueCreatedVia.Onboarding);
    }
}
