using System.Diagnostics.Metrics;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.WebApiServices.Metrics;
using Laraue.Apps.Retro.WebApiHost.Controllers;
using Laraue.Apps.Retro.WebApiServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Laraue.Apps.Boards.IntegrationTests;

/// <summary>
/// Scrapes the hosts' Prometheus endpoints after real operations. Meters are process-wide, so another test can add
/// to the same series - assert that a series exists, not its exact count.
/// </summary>
[Collection("IntegrationTest")]
public class BoardsMetricsTests(WebApiTestHost host, RetroWebApiTestHost retroHost)
    : IClassFixture<WebApiTestHost>, IClassFixture<RetroWebApiTestHost>
{
    [Fact]
    public async Task Metrics_ShouldExposeIssuesCreatedBySource_WhenIssuesAreCreatedByWebAndApiKey()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);

        await CreateIssueAsync(testScope, organization, new Actor(userId));
        var apiKey = await testScope.Services.GetRequiredService<ICoreApiKeysService>()
            .CreateAsync(organization.Id, userId, "Metrics key", CancellationToken.None);
        await CreateIssueAsync(testScope, organization, new Actor(userId, apiKey.Id));

        var metrics = await ScrapeAsync(host.CreateClient());

        Assert.Contains(SeriesLines(metrics, "boards_issues_created_total"), line => line.Contains("source=\"web\""));
        Assert.Contains(SeriesLines(metrics, "boards_issues_created_total"), line => line.Contains("source=\"mcp\""));
    }

    [Fact]
    public async Task Metrics_ShouldExposeEverySeriesFromStart_WhenNoEventHappenedYet()
    {
        // No test creates a Telegram issue or deletes one in a way that matters here - the series exist only
        // because the counters record a zero for every known label value on start.
        var metrics = await ScrapeAsync(host.CreateClient());

        Assert.Contains(SeriesLines(metrics, "boards_issues_created_total"), line => line.Contains("source=\"telegram\""));
        Assert.Contains(SeriesLines(metrics, "boards_organizations_created_total"), line => line.Contains("type=\"personal\""));
        Assert.NotEmpty(SeriesLines(metrics, "boards_issues_completed_total"));
        Assert.NotEmpty(SeriesLines(metrics, "boards_issues_deleted_total"));
    }

    [Fact]
    public async Task Metrics_ShouldExposeDeletedIssues_WhenIssueIsDeleted()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var issueId = await CreateIssueAsync(testScope, organization, new Actor(userId));
        await CreateIssueAsync(testScope, organization, new Actor(userId));

        await using (var transaction = await testScope.Database.Database.BeginTransactionAsync())
        {
            await testScope.Services.GetRequiredService<ICoreIssuesService>()
                .Delete(issueId, new Actor(userId), CancellationToken.None);
            await transaction.CommitAsync();
        }

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        Assert.Contains(SeriesLines(metrics, "boards_issues_deleted_total"), line => !line.EndsWith(" 0"));
        Assert.Equal("1", GaugeValue(metrics, "boards_issues_soft_deleted"));
    }

    [Fact]
    public async Task StateMetrics_ShouldNotReportDeletedIssues_WhenNotRefreshedYet()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var issueId = await CreateIssueAsync(testScope, organization, new Actor(userId));
        await testScope.Database.Issues
            .Where(x => x.Id == issueId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, DateTime.UtcNow));

        // A fresh instance on its own meter factory: the host's one was refreshed long ago.
        await using var meterServices = new ServiceCollection()
            .AddMetrics()
            .BuildServiceProvider();
        var meterFactory = meterServices.GetRequiredService<IMeterFactory>();
        var stateMetrics = ActivatorUtilities.CreateInstance<BoardsStateMetrics>(host.Services, meterFactory);

        var deletedIssues = new List<long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Scope == meterFactory && instrument.Name == "boards.issues.soft_deleted")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => deletedIssues.Add(value));
        listener.Start();

        listener.RecordObservableInstruments();
        Assert.Empty(deletedIssues);

        await stateMetrics.RefreshAsync(CancellationToken.None);
        listener.RecordObservableInstruments();
        Assert.Equal([1L], deletedIssues);
    }

    [Fact]
    public async Task Metrics_ShouldExposeCompletedIssues_WhenIssueIsMovedToCompletedStatus()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var openStatus = organization.GetStatus(0, 0, 0);
        var doneStatus = new DataAccess.Models.Status
        {
            Name = "Done",
            Color = "#2f9e44",
            EpicId = openStatus.EpicId,
            SortOrder = 99,
            Category = StatusCategory.Completed,
        };
        testScope.Database.Statuses.Add(doneStatus);
        await testScope.Database.SaveChangesAsync();
        var issueId = await CreateIssueAsync(testScope, organization, new Actor(userId), openStatus.Id);

        await using (var transaction = await testScope.Database.Database.BeginTransactionAsync())
        {
            await testScope.Services.GetRequiredService<ICoreIssuesService>()
                .UpdateIssuesStatus([issueId], doneStatus.Id, new Actor(userId), comment: null, CancellationToken.None);
            await transaction.CommitAsync();
        }

        var metrics = await ScrapeAsync(host.CreateClient());

        Assert.NotEmpty(SeriesLines(metrics, "boards_issues_completed_total"));
    }

    [Fact]
    public async Task Metrics_ShouldExposeCreatedOrganizations_WhenOrganizationIsCreated()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();

        await testScope.Services.GetRequiredService<ICoreOrganizationsService>()
            .Create(userId, "metrics-org", "Metrics org", "#4774d4", "MET", CancellationToken.None);

        var metrics = await ScrapeAsync(host.CreateClient());

        Assert.Contains(SeriesLines(metrics, "boards_organizations_created_total"), line =>
            line.Contains("type=\"organization\""));
    }

    [Fact]
    public async Task Metrics_ShouldExposeStartedRetros_WhenRetroIsCreated()
    {
        using var testScope = host.CreateTestScope();
        var ownerId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(ownerId);

        await retroHost.Controller<RetroController>(host.Services)
            .WithOrganizationAuthorization(organization.Id, ownerId)
            .Execute(x => x.Create(new CreateRetroRequest { Name = "Metrics retro" }));

        var metrics = await ScrapeAsync(retroHost.CreateClient());

        Assert.NotEmpty(SeriesLines(metrics, "boards_retros_started_total"));
    }

    [Fact]
    public async Task StateMetrics_ShouldExposeTotalsAndActiveUsers_WhenRefreshed()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        await CreateIssueAsync(testScope, organization, new Actor(userId));
        // Another user who was never seen doesn't count as active.
        await testScope.CreateUser();
        await UpdateUser(testScope, userId, createdAt: DateTime.UtcNow.AddDays(-3), lastSeenAt: DateTime.UtcNow);

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        Assert.Contains(SeriesLines(metrics, "boards_issues"), line => line.Contains("state=\"active\""));
        Assert.Contains(SeriesLines(metrics, "boards_issues"), line => line.Contains("state=\"completed\""));
        foreach (var status in new[] { "new", "active", "done" })
        {
            Assert.Contains(SeriesLines(metrics, "boards_epics"), line => line.Contains($"status=\"{status}\""));
        }

        Assert.Equal("1", GaugeValue(metrics, "boards_organizations", "type=\"organization\""));
        Assert.Contains(SeriesLines(metrics, "boards_organizations"), line => line.Contains("type=\"personal\""));
        Assert.Contains(SeriesLines(metrics, "boards_retros"), line => line.Contains("state=\"running\""));
        Assert.Contains(SeriesLines(metrics, "boards_retros"), line => line.Contains("state=\"finished\""));
        Assert.Equal("1", GaugeValue(metrics, "boards_active_users", "window=\"1d\""));
        Assert.Equal("1", GaugeValue(metrics, "boards_active_users", "window=\"30d\""));
    }

    [Fact]
    public async Task StateMetrics_ShouldCountFunnelStepsPerCohortAndMethod_WhenUsersReachedDifferentSteps()
    {
        using var testScope = host.CreateTestScope();
        var now = DateTime.UtcNow;

        // Signed up 10 days ago with Telegram and went all the way: a team organization, an issue of their own
        // forwarded to the bot and done, a teammate, and still coming back.
        var activeUserId = await testScope.CreateUser();
        var teammateId = await testScope.CreateUser();
        var teamOrganization = await testScope.InitializeOrganization(activeUserId, org => org.AddUser(teammateId));
        await SetOrganizationTimes(testScope, teamOrganization.Id, createdAt: now.AddDays(-10), setupCompletedAt: now.AddDays(-10).AddMinutes(5));
        var botIssueId = await CreateIssueAsync(testScope, teamOrganization, new Actor(activeUserId));
        var doneStatus = await AddDoneStatus(testScope, teamOrganization);
        await testScope.Database.Issues
            .Where(x => x.Id == botIssueId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.CreatedVia, IssueCreatedVia.Telegram)
                .SetProperty(x => x.StatusId, doneStatus.Id));
        await UpdateUser(testScope, activeUserId, createdAt: now.AddDays(-10), lastSeenAt: now);

        // The teammate signed up long ago and did nothing themselves.
        await UpdateUser(testScope, teammateId, createdAt: now.AddDays(-60), lastSeenAt: null);

        // Signed up 2 days ago with Google, finished the setup with demo data and never came back: the demo
        // issue was created before the setup completed, so it isn't their first issue.
        var googleUserId = await testScope.CreateUser(user => user.TelegramId = null);
        var personalOrganization = await testScope.InitializePersonalOrganization(googleUserId);
        await CreateIssueAsync(testScope, personalOrganization, new Actor(googleUserId));
        await SetOrganizationTimes(testScope, personalOrganization.Id, createdAt: now.AddDays(-2), setupCompletedAt: now.AddMinutes(1));
        await testScope.Database.Users
            .Where(x => x.Id == googleUserId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.GoogleSubject, "google-subject"));
        await UpdateUser(testScope, googleUserId, createdAt: now.AddDays(-2), lastSeenAt: now.AddHours(-47));

        // Signed up before organization setup existed: the BRD-293 migration marked their organization as set
        // up at its creation, which doesn't count as finishing the setup.
        var backfilledUserId = await testScope.CreateUser();
        var backfilledOrganization = await testScope.InitializePersonalOrganization(backfilledUserId);
        await SetOrganizationTimes(testScope, backfilledOrganization.Id, createdAt: now.AddDays(-90), setupCompletedAt: now.AddDays(-90));
        await UpdateUser(testScope, backfilledUserId, createdAt: now.AddDays(-90), lastSeenAt: null);

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        string Funnel(string cohort, string method, string step) => GaugeValue(
            metrics,
            "boards_funnel_users",
            $"cohort=\"{cohort}\"",
            $"method=\"{method}\"",
            $"step=\"{step}\"");

        foreach (var step in BoardsStateMetrics.FunnelSteps)
        {
            Assert.Equal("1", Funnel("30d", "telegram", step));
            Assert.Equal("0", Funnel("7d", "telegram", step));
            Assert.Equal("0", Funnel("all", "both", step));
        }

        Assert.Equal("3", Funnel("all", "telegram", "registered"));
        Assert.Equal("3", Funnel("all", "telegram", "telegram_linked"));
        Assert.Equal("1", Funnel("all", "telegram", "first_issue"));
        Assert.Equal("1", Funnel("all", "telegram", "first_bot_issue"));
        Assert.Equal("1", Funnel("all", "telegram", "first_issue_completed"));

        Assert.Equal("1", Funnel("7d", "google", "registered"));
        Assert.Equal("0", Funnel("7d", "google", "telegram_linked"));
        Assert.Equal("0", Funnel("7d", "google", "first_issue"));
        Assert.Equal("0", Funnel("7d", "google", "org_created"));
        Assert.Equal("0", Funnel("7d", "google", "returned_d1"));
    }

    [Fact]
    public async Task StateMetrics_ShouldCountIssuesCreatedPerWindowAndVia_WhenIssuesAreCreatedAtDifferentTimes()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(userId);
        var apiKey = await testScope.Services.GetRequiredService<ICoreApiKeysService>()
            .CreateAsync(organization.Id, userId, "Metrics key", CancellationToken.None);

        await CreateIssueAsync(testScope, organization, new Actor(userId));
        await CreateIssueAsync(testScope, organization, new Actor(userId, apiKey.Id));
        var tenDaysOld = await CreateIssueAsync(testScope, organization, new Actor(userId));
        var deleted = await CreateIssueAsync(testScope, organization, new Actor(userId));
        await testScope.Database.Issues
            .Where(x => x.Id == tenDaysOld)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CreatedAt, DateTime.UtcNow.AddDays(-10)));
        await testScope.Database.Issues
            .Where(x => x.Id == deleted)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, DateTime.UtcNow));

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        string Created(string window, string via) => GaugeValue(
            metrics,
            "boards_issues_created_in_window",
            $"window=\"{window}\"",
            $"via=\"{via}\"");

        // The deleted issue still counts: the gauge counts creations.
        Assert.Equal("2", Created("1d", "web"));
        Assert.Equal("1", Created("1d", "mcp"));
        Assert.Equal("3", Created("30d", "web"));
        Assert.Equal("0", Created("30d", "telegram"));
        Assert.Equal("0", Created("30d", "agent"));
    }

    [Fact]
    public async Task StateMetrics_ShouldCountBotMessagesByOutcome_WhenWelcomesWereSent()
    {
        using var testScope = host.CreateTestScope();
        var now = DateTime.UtcNow;

        // Got the welcome 2 days ago and forwarded a message to the bot an hour later.
        var convertedId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(convertedId);
        var issueId = await CreateIssueAsync(testScope, organization, new Actor(convertedId));
        await testScope.Database.Issues
            .Where(x => x.Id == issueId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.CreatedVia, IssueCreatedVia.Telegram)
                .SetProperty(x => x.CreatedAt, now.AddDays(-2).AddHours(1)));

        // Got the welcome and did nothing; the bot couldn't write to the third one.
        var idleId = await testScope.CreateUser();
        var unreachableId = await testScope.CreateUser();

        testScope.Database.UserBotMessages.AddRange(
            Welcome(convertedId, now.AddDays(-2), BotMessageStatus.Sent),
            Welcome(idleId, now.AddHours(-3), BotMessageStatus.Sent),
            Welcome(unreachableId, now.AddDays(-10), BotMessageStatus.Failed));
        await testScope.Database.SaveChangesAsync();

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        string Messages(string window, string outcome) => GaugeValue(
            metrics,
            "boards_bot_messages_in_window",
            $"window=\"{window}\"",
            "kind=\"welcome\"",
            $"outcome=\"{outcome}\"");

        Assert.Equal("1", Messages("7d", "card_within_24h"));
        Assert.Equal("1", Messages("7d", "no_card"));
        Assert.Equal("0", Messages("7d", "failed"));
        Assert.Equal("1", Messages("30d", "failed"));
        Assert.Equal("0", Messages("1d", "card_within_24h"));
        Assert.Equal("1", Messages("1d", "no_card"));
    }

    [Fact]
    public async Task StateMetrics_ShouldLeaveOutInternalUsers_WhenTheyAreActive()
    {
        using var testScope = host.CreateTestScope();
        var now = DateTime.UtcNow;

        // The global id is the second one in the tests' BoardsMetrics:InternalGlobalUserIds; the Boards id is unrelated.
        var internalUserId = Guid.NewGuid();
        testScope.Database.Users.Add(new DataAccess.Models.User
        {
            Id = internalUserId,
            TelegramId = 5_000_000_001,
            GlobalUserId = Guid.Parse("00000000-0000-0000-0000-0000000005a8"),
            CreatedAt = now.AddDays(-2),
            LastSeenAt = now,
        });
        await testScope.Database.SaveChangesAsync();
        var realUserId = await testScope.CreateUser();
        await UpdateUser(testScope, realUserId, createdAt: now.AddDays(-2), lastSeenAt: now);

        // Both create an issue today - the internal one through an API key, as an agent would.
        var internalOrganization = await testScope.InitializeOrganization(internalUserId);
        var apiKey = await testScope.Services.GetRequiredService<ICoreApiKeysService>()
            .CreateAsync(internalOrganization.Id, internalUserId, "Agent key", CancellationToken.None);
        await CreateIssueAsync(testScope, internalOrganization, new Actor(internalUserId, apiKey.Id));
        var realOrganization = await testScope.InitializeOrganization(realUserId);
        await CreateIssueAsync(testScope, realOrganization, new Actor(realUserId));

        // The internal user also deleted an issue and started a retro; content of theirs is left out too.
        var deletedInternalIssueId = await CreateIssueAsync(testScope, internalOrganization, new Actor(internalUserId));
        await testScope.Database.Issues
            .Where(x => x.Id == deletedInternalIssueId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, now));
        await retroHost.Controller<RetroController>(host.Services)
            .WithOrganizationAuthorization(internalOrganization.Id, internalUserId)
            .Execute(x => x.Create(new CreateRetroRequest { Name = "Internal retro" }));
        var realEpics = await testScope.Database.Epics
            .CountAsync(x => x.DeletedAt == null && x.Space!.OrganizationId == realOrganization.Id);

        testScope.Database.UserBotMessages.AddRange(
            Welcome(internalUserId, now.AddHours(-1), BotMessageStatus.Sent),
            Welcome(realUserId, now.AddHours(-1), BotMessageStatus.Sent));
        await testScope.Database.SaveChangesAsync();

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        Assert.Equal("1", GaugeValue(metrics, "boards_active_users", "window=\"1d\""));
        Assert.Equal("1", GaugeValue(metrics, "boards_issues_created_in_window", "window=\"1d\"", "via=\"web\""));
        Assert.Equal("0", GaugeValue(metrics, "boards_issues_created_in_window", "window=\"1d\"", "via=\"mcp\""));
        Assert.Equal("1", GaugeValue(
            metrics,
            "boards_bot_messages_in_window",
            "window=\"1d\"",
            "kind=\"welcome\"",
            "outcome=\"no_card\""));
        Assert.Equal("1", GaugeValue(
            metrics,
            "boards_funnel_users",
            "cohort=\"7d\"",
            "method=\"telegram\"",
            "step=\"registered\""));

        Assert.Equal("1", GaugeValue(metrics, "boards_issues", "state=\"active\""));
        Assert.Equal("0", GaugeValue(metrics, "boards_issues_soft_deleted"));
        Assert.Equal("1", GaugeValue(metrics, "boards_organizations", "type=\"organization\""));
        Assert.Equal("0", GaugeValue(metrics, "boards_retros", "state=\"running\""));
        Assert.Equal(
            realEpics,
            SeriesLines(metrics, "boards_epics")
                .Sum(line => int.Parse(line[(line.LastIndexOf(' ') + 1)..])));
    }

    [Fact]
    public async Task StateMetrics_ShouldSplitFunnelBySource_WhenUsersCameFromDifferentPlaces()
    {
        using var testScope = host.CreateTestScope();
        var now = DateTime.UtcNow;

        // Product Hunt (a known source) and created a card; a blog nobody listed; and no source at all.
        var fromProductHuntId = await testScope.CreateUser();
        var organization = await testScope.InitializeOrganization(fromProductHuntId);
        await CreateIssueAsync(testScope, organization, new Actor(fromProductHuntId));
        var fromBlogId = await testScope.CreateUser();
        var directId = await testScope.CreateUser();
        foreach (var (userId, source) in new[] { (fromProductHuntId, "producthunt"), (fromBlogId, "some-blog"), (directId, (string?)null) })
        {
            await testScope.Database.Users
                .Where(x => x.Id == userId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.CreatedAt, now.AddDays(-3))
                    .SetProperty(x => x.SignUpSource, source));
        }

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        string BySource(string source, string step) => GaugeValue(
            metrics,
            "boards_funnel_users_by_source",
            "cohort=\"7d\"",
            $"source=\"{source}\"",
            $"step=\"{step}\"");

        Assert.Equal("1", BySource("producthunt", "registered"));
        Assert.Equal("1", BySource("producthunt", "first_issue"));
        Assert.Equal("1", BySource("other", "registered"));
        Assert.Equal("0", BySource("other", "first_issue"));
        Assert.Equal("1", BySource("direct", "registered"));
        // A known source with nobody yet still has its series.
        Assert.Equal("0", BySource("invite", "registered"));
    }

    [Fact]
    public async Task StateMetrics_ShouldSplitFunnelBySignUpVia_WhenUsersSignedUpDifferently()
    {
        using var testScope = host.CreateTestScope();
        var now = DateTime.UtcNow;

        // Signed up on the web, by writing to the bot, and before BRD-398 recorded how.
        foreach (var signUpVia in new SignUpVia?[] { SignUpVia.Web, SignUpVia.Bot, null })
        {
            var userId = await testScope.CreateUser();
            await testScope.Database.Users
                .Where(x => x.Id == userId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.SignUpVia, signUpVia)
                    .SetProperty(x => x.CreatedAt, now.AddDays(-2)));
        }

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        string BySignUpVia(string signUpVia, string step) => GaugeValue(
            metrics,
            "boards_funnel_users_by_sign_up_via",
            "cohort=\"7d\"",
            $"sign_up_via=\"{signUpVia}\"",
            $"step=\"{step}\"");

        Assert.Equal("1", BySignUpVia("web", "registered"));
        Assert.Equal("1", BySignUpVia("bot", "registered"));
        Assert.Equal("1", BySignUpVia("unknown", "registered"));
        Assert.Equal("0", BySignUpVia("web", "first_issue"));
    }

    [Fact]
    public async Task StateMetrics_ShouldCountHintCardsByState_AndNotAsTheUsersFirstIssue()
    {
        using var testScope = host.CreateTestScope();
        var userId = await testScope.CreateUser();
        var organization = await testScope.InitializePersonalOrganization(userId);
        var doneStatus = await AddDoneStatus(testScope, organization);

        // The Drag card done, the Invite card deleted, the Telegram card still open.
        var hints = new[] { OnboardingHint.Drag, OnboardingHint.Invite, OnboardingHint.Telegram };
        foreach (var hint in hints)
        {
            var issueId = await CreateIssueAsync(testScope, organization, new Actor(userId));
            await testScope.Database.Issues
                .Where(x => x.Id == issueId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.CreatedVia, IssueCreatedVia.Onboarding)
                    .SetProperty(x => x.StatusId, x => hint == OnboardingHint.Drag ? doneStatus.Id : x.StatusId)
                    .SetProperty(x => x.DeletedAt, x => hint == OnboardingHint.Invite ? DateTime.UtcNow : null));
            testScope.Database.IssueOnboardingHints.Add(new IssueOnboardingHint { IssueId = issueId, Hint = hint });
        }

        await testScope.Database.SaveChangesAsync();
        await UpdateUser(testScope, userId, createdAt: DateTime.UtcNow.AddDays(-1), lastSeenAt: null);

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        string Hints(string hint, string state) => GaugeValue(
            metrics,
            "boards_onboarding_hints",
            "cohort=\"7d\"",
            $"hint=\"{hint}\"",
            $"state=\"{state}\"");

        Assert.Equal("1", Hints("drag", "done"));
        Assert.Equal("1", Hints("invite", "deleted"));
        Assert.Equal("1", Hints("telegram", "open"));
        Assert.Equal("0", Hints("telegram", "done"));
        // A hint nobody has yet still has its series.
        Assert.Equal("0", Hints("create_issue", "open"));

        // A done hint card is neither an issue of the user's own nor a completed one.
        string Funnel(string step) => GaugeValue(
            metrics,
            "boards_funnel_users",
            "cohort=\"7d\"",
            "method=\"telegram\"",
            $"step=\"{step}\"");

        Assert.Equal("1", Funnel("registered"));
        Assert.Equal("0", Funnel("first_issue"));
        Assert.Equal("0", Funnel("first_issue_completed"));
    }

    [Fact]
    public async Task StateMetrics_ShouldCountFinishedTours_WhenUsersCompletedOrDismissedThem()
    {
        using var testScope = host.CreateTestScope();
        var completedId = await testScope.CreateUser();
        var dismissedId = await testScope.CreateUser();

        testScope.Database.UserOnboardings.AddRange(
            new UserOnboarding { UserId = completedId, OnboardingId = OnboardingId.BasicsV1, Status = OnboardingStatus.Completed },
            new UserOnboarding { UserId = completedId, OnboardingId = OnboardingId.AdminV1, Status = OnboardingStatus.Completed },
            new UserOnboarding { UserId = dismissedId, OnboardingId = OnboardingId.BasicsV1, Status = OnboardingStatus.Dismissed });
        await testScope.Database.SaveChangesAsync();
        foreach (var userId in new[] { completedId, dismissedId })
        {
            await UpdateUser(testScope, userId, createdAt: DateTime.UtcNow.AddDays(-1), lastSeenAt: null);
        }

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        string Tours(string tour, string status) => GaugeValue(
            metrics,
            "boards_onboarding_tours",
            "cohort=\"7d\"",
            $"tour=\"{tour}\"",
            $"status=\"{status}\"");

        Assert.Equal("1", Tours("basics_v1", "completed"));
        Assert.Equal("1", Tours("basics_v1", "dismissed"));
        Assert.Equal("1", Tours("admin_v1", "completed"));
        Assert.Equal("0", Tours("create_spaces_v1", "completed"));
    }

    [Fact]
    public async Task StateMetrics_ShouldCountUsersOldEnoughForRetention_WhenTheySignedUpAtDifferentTimes()
    {
        using var testScope = host.CreateTestScope();
        var now = DateTime.UtcNow;

        // Signed up 2 hours, 3 days and 10 days ago: only the last two could have come back a day later, only the
        // last one a week later.
        foreach (var createdAt in new[] { now.AddHours(-2), now.AddDays(-3), now.AddDays(-10) })
        {
            var userId = await testScope.CreateUser();
            await UpdateUser(testScope, userId, createdAt, lastSeenAt: now);
        }

        await host.Services.GetRequiredService<BoardsStateMetrics>().RefreshAsync(CancellationToken.None);
        var metrics = await ScrapeAsync(host.CreateClient());

        string Funnel(string cohort, string step) => GaugeValue(
            metrics,
            "boards_funnel_users",
            $"cohort=\"{cohort}\"",
            "method=\"telegram\"",
            $"step=\"{step}\"");

        Assert.Equal("3", Funnel("30d", "registered"));
        Assert.Equal("2", Funnel("30d", "eligible_d1"));
        Assert.Equal("2", Funnel("30d", "returned_d1"));
        Assert.Equal("1", Funnel("30d", "eligible_w1"));
        Assert.Equal("1", Funnel("30d", "returned_w1"));
        Assert.Equal("1", Funnel("7d", "eligible_d1"));
        Assert.Equal("0", Funnel("7d", "eligible_w1"));
    }

    private static UserBotMessage Welcome(Guid userId, DateTime sentAt, BotMessageStatus status)
    {
        return new UserBotMessage
        {
            UserId = userId,
            Kind = BotMessageKind.Welcome,
            SentAt = sentAt,
            Status = status,
        };
    }

    private static Task UpdateUser(WebApiTestHostScope testScope, Guid userId, DateTime createdAt, DateTime? lastSeenAt)
    {
        return testScope.Database.Users
            .Where(x => x.Id == userId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.CreatedAt, createdAt)
                .SetProperty(x => x.LastSeenAt, lastSeenAt));
    }

    private static Task SetOrganizationTimes(
        WebApiTestHostScope testScope,
        long organizationId,
        DateTime createdAt,
        DateTime setupCompletedAt)
    {
        return testScope.Database.Organizations
            .Where(x => x.Id == organizationId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.CreatedAt, createdAt)
                .SetProperty(x => x.SetupCompletedAt, setupCompletedAt));
    }

    private static async Task<DataAccess.Models.Status> AddDoneStatus(WebApiTestHostScope testScope, Organization organization)
    {
        var doneStatus = new DataAccess.Models.Status
        {
            Name = "Done",
            Color = "#2f9e44",
            EpicId = organization.GetStatus(0, 0, 0).EpicId,
            SortOrder = 99,
            Category = StatusCategory.Completed,
        };
        testScope.Database.Statuses.Add(doneStatus);
        await testScope.Database.SaveChangesAsync();

        return doneStatus;
    }

    private static async Task<long> CreateIssueAsync(
        WebApiTestHostScope testScope,
        Organization organization,
        Actor actor,
        long? statusId = null)
    {
        var request = new IssueCreateRequest(
            statusId ?? organization.GetStatus(0, 0, 0).Id,
            DateTime.UtcNow,
            "Metrics issue",
            isTitleSetExplicitly: true);

        await using var transaction = await testScope.Database.Database.BeginTransactionAsync();
        var issueId = await testScope.Services.GetRequiredService<ICoreIssuesService>()
            .Create(actor, request, CancellationToken.None);
        await transaction.CommitAsync();

        return issueId;
    }

    private static Task<string> ScrapeAsync(HttpClient client) => client.GetStringAsync("/_metrics");

    private static IEnumerable<string> SeriesLines(string metrics, string series)
        => metrics.Split('\n').Where(line => line.StartsWith(series + "{"));

    private static string GaugeValue(string metrics, string series, params string[] labels)
    {
        var line = SeriesLines(metrics, series).Single(x => labels.All(x.Contains));

        return line[(line.LastIndexOf(' ') + 1)..];
    }
}
