using System.Diagnostics.Metrics;
using System.Text.RegularExpressions;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services.Metrics;
using Laraue.Core.DateTime.Services.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Laraue.Apps.Boards.WebApiServices.Metrics;

/// <summary>
/// Gauges of Boards' state, read from the database: how many issues, epics, organizations and retros there are now,
/// how many people used Boards in the last day, week and month, and how far the people who signed up got
/// (<c>boards.funnel.users</c>, BRD-348). Internal users (BoardsMetrics:InternalGlobalUserIds) are left out of all of
/// them, content included (BRD-393). They answer "what is true now" and survive a
/// restart, which event counters cannot - plot them over time to see the totals change. Registered by
/// <c>WebApiHost</c> only; refreshed in the background, a scrape only reads the last snapshot. With several
/// replicas each publishes the same numbers, so query them with <c>max()</c>.
/// </summary>
public sealed class BoardsStateMetrics : BackgroundService
{
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(60);

    private static readonly (string Label, TimeSpan Window)[] ActiveUserWindows =
    [
        ("1d", TimeSpan.FromDays(1)),
        ("7d", TimeSpan.FromDays(7)),
        ("30d", TimeSpan.FromDays(30)),
    ];

    /// <summary>
    /// Sign-up windows of the funnel; null is every user ever.
    /// </summary>
    private static readonly (string Label, TimeSpan? Window)[] FunnelCohorts =
    [
        ("7d", TimeSpan.FromDays(7)),
        ("30d", TimeSpan.FromDays(30)),
        ("all", null),
    ];

    public const string MethodTelegram = "telegram";
    public const string MethodGoogle = "google";
    public const string MethodBoth = "both";

    private static readonly string[] FunnelMethods = [MethodTelegram, MethodGoogle, MethodBoth];

    /// <summary>
    /// Funnel steps in the order a user usually reaches them. Each is counted on its own: a user who created a team
    /// organization without an issue of their own counts in <c>org_created</c> but not in <c>first_issue</c>.
    /// <c>eligible_d1</c>/<c>eligible_w1</c> are the users who signed up at least 1/7 days ago - the ones who could
    /// have reached <c>returned_d1</c>/<c>returned_w1</c> - so retention in a 7d or 30d cohort divides by them rather
    /// than by everyone who signed up (BRD-356). <c>setup_completed</c> was retired with the setup window (BRD-398).
    /// </summary>
    public static readonly string[] FunnelSteps =
    [
        "registered",
        "telegram_linked",
        "first_issue",
        "first_bot_issue",
        "first_issue_completed",
        "org_created",
        "teammate_joined",
        "returned_d1",
        "returned_w1",
        "eligible_d1",
        "eligible_w1",
    ];

    public const string SignUpViaUnknown = "unknown";

    /// <summary>
    /// How a user signed up (<see cref="User.SignUpVia"/>); <c>unknown</c> for users from before BRD-398.
    /// </summary>
    private static readonly string[] SignUpViaLabels = Enum.GetValues<SignUpVia>()
        .Select(x => Label(x))
        .Append(SignUpViaUnknown)
        .ToArray();

    public const string HintDone = "done";
    public const string HintDeleted = "deleted";
    public const string HintOpen = "open";

    private static readonly string[] HintStates = [HintDone, HintDeleted, HintOpen];

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDateTimeProvider _dateTimeProvider;
    private readonly ILogger<BoardsStateMetrics> _logger;
    private readonly Guid[] _internalGlobalUserIds;
    private readonly string[] _knownSignUpSources;

    private volatile Snapshot _snapshot = Snapshot.Empty;

    public BoardsStateMetrics(
        IMeterFactory meterFactory,
        IServiceScopeFactory scopeFactory,
        IDateTimeProvider dateTimeProvider,
        ILogger<BoardsStateMetrics> logger,
        IOptions<BoardsMetricsOptions> options)
    {
        _scopeFactory = scopeFactory;
        _dateTimeProvider = dateTimeProvider;
        _logger = logger;
        _internalGlobalUserIds = options.Value.GetInternalGlobalUserIds();
        _knownSignUpSources = options.Value.KnownSignUpSources
            .Select(x => x.Trim().ToLowerInvariant())
            .Where(x => x.Length > 0 && x != SourceOther && x != SourceDirect)
            .Distinct()
            .ToArray();

        var meter = meterFactory.Create(BoardsMetrics.MeterName);

        meter.CreateObservableGauge(
            "boards.issues",
            () => Measurements(_snapshot.Issues, "state"),
            description: "Issues now, by state: active (not completed) or completed. Deleted issues are not counted, see boards_issues_soft_deleted; the total is the sum. Issues of internal users (BoardsMetrics:InternalGlobalUserIds), their API keys included, are left out.");

        meter.CreateObservableGauge<long>(
            "boards.issues.soft_deleted",
            // Nothing before the first refresh: a 0 would read as every deleted issue gone (BRD-393).
            () => _snapshot.DeletedIssues is { } deletedIssues
                ? [new Measurement<long>(deletedIssues)]
                : Array.Empty<Measurement<long>>(),
            description: "Soft-deleted issues now, including those deleted with their space, epic or organization. boards_issues plus this is every issue ever created. Issues of internal users (BoardsMetrics:InternalGlobalUserIds) are left out.");

        meter.CreateObservableGauge(
            "boards.epics",
            () => Measurements(_snapshot.Epics, "status"),
            description: "Epics now, by status (new, active, done). Deleted epics are not counted. Epics of organizations owned by internal users (BoardsMetrics:InternalGlobalUserIds) are left out.");

        meter.CreateObservableGauge(
            "boards.organizations",
            () => Measurements(_snapshot.Organizations, "type"),
            description: "Organizations now, by type: organization, or the personal one every user gets. Deleted ones are not counted. Organizations owned by internal users (BoardsMetrics:InternalGlobalUserIds) are left out.");

        meter.CreateObservableGauge(
            "boards.retros",
            () => Measurements(_snapshot.Retros, "state"),
            description: "Retros ever started and not deleted with their organization, by state: running or finished. The total is the sum. Retros started by internal users (BoardsMetrics:InternalGlobalUserIds) are left out.");

        meter.CreateObservableGauge(
            "boards.active_users",
            () => Measurements(_snapshot.ActiveUsers, "window"),
            description: "Distinct users seen (a web request, a Telegram update or an MCP call) in the last day, 7 days and 30 days. Seen times are written at most once an hour. Internal users (BoardsMetrics:InternalGlobalUserIds) are left out.");

        meter.CreateObservableGauge(
            "boards.issues.created_in_window",
            () => _snapshot.IssuesCreatedInWindow.Select(x => new Measurement<long>(
                x.Count,
                new KeyValuePair<string, object?>("window", x.Window),
                new KeyValuePair<string, object?>("via", x.Via))),
            description: "Issues created in the last day, 7 days and 30 days, by how they were created (web, telegram, mcp, agent). Deleted issues count too: it counts creations. Read from the database, so unlike boards_issues_created_total it survives a restart. Issues of internal users (BoardsMetrics:InternalGlobalUserIds), their API keys included, are left out.");

        meter.CreateObservableGauge(
            "boards.bot_messages.in_window",
            () => _snapshot.BotMessagesInWindow.Select(x => new Measurement<long>(
                x.Count,
                new KeyValuePair<string, object?>("window", x.Window),
                new KeyValuePair<string, object?>("kind", x.Kind),
                new KeyValuePair<string, object?>("outcome", x.Outcome))),
            description: "Messages the bot sent users on its own (kind: welcome) in the last day, 7 days and 30 days, by outcome: failed (Telegram refused, e.g. the user didn't allow the bot to write), card_within_24h (the user created a card from Telegram within 24 hours), no_card (none yet - a message younger than a day may still get one). Internal users (BoardsMetrics:InternalGlobalUserIds) are left out.");

        meter.CreateObservableGauge(
            "boards.funnel.users",
            () => _snapshot.Funnel.Select(x => new Measurement<long>(
                x.Count,
                new KeyValuePair<string, object?>("cohort", x.Cohort),
                new KeyValuePair<string, object?>("method", x.Method),
                new KeyValuePair<string, object?>("step", x.Step))),
            description: "Users who signed up in the cohort window (7d, 30d, all) and reached each step, by sign-in method (telegram, google, both). Steps: registered, telegram_linked (can use the bot: signed in with Telegram or connected it), first_issue (created an issue, not counting hint cards or the old setup window's demo data), first_bot_issue (created an issue from Telegram), first_issue_completed (an issue they created, not a hint card, is in a Completed status), org_created (created a team organization), teammate_joined (a team organization they own has another member), returned_d1 and returned_w1 (seen at least 1 and 7 days after signing up), eligible_d1 and eligible_w1 (signed up at least 1 and 7 days ago: the base for returned_d1 and returned_w1). Internal users (BoardsMetrics:InternalGlobalUserIds) are left out.");

        meter.CreateObservableGauge(
            "boards.funnel.users_by_source",
            () => _snapshot.FunnelBySource.Select(x => new Measurement<long>(
                x.Count,
                new KeyValuePair<string, object?>("cohort", x.Cohort),
                new KeyValuePair<string, object?>("source", x.Source),
                new KeyValuePair<string, object?>("step", x.Step))),
            description: "The funnel of boards_funnel_users by where users signed up from (a link's ref/utm_source, the referring site, a bot /start parameter, a Mini App start_param, invite): one of BoardsMetrics:KnownSignUpSources, other for any other value, direct when there was none. Internal users are left out.");

        meter.CreateObservableGauge(
            "boards.funnel.users_by_sign_up_via",
            () => _snapshot.FunnelBySignUpVia.Select(x => new Measurement<long>(
                x.Count,
                new KeyValuePair<string, object?>("cohort", x.Cohort),
                new KeyValuePair<string, object?>("sign_up_via", x.SignUpVia),
                new KeyValuePair<string, object?>("step", x.Step))),
            description: "The funnel of boards_funnel_users by how the user signed up: web (the web app or Mini App), bot (by writing to the bot), unknown (signed up before BRD-398 recorded it). Internal users are left out.");

        meter.CreateObservableGauge(
            "boards.onboarding.hints",
            () => _snapshot.OnboardingHints.Select(x => new Measurement<long>(
                x.Count,
                new KeyValuePair<string, object?>("cohort", x.Cohort),
                new KeyValuePair<string, object?>("hint", x.Hint),
                new KeyValuePair<string, object?>("state", x.State))),
            description: "Hint cards on the Getting started board (BRD-398) of users who signed up in the cohort window (7d, 30d, all), by hint (drag, telegram, open_issue, create_issue, invite) and state: done (in a Completed status), deleted, open. Each user who signed up since BRD-398 has one of each. Internal users are left out.");

        meter.CreateObservableGauge(
            "boards.onboarding.tours",
            () => _snapshot.OnboardingTours.Select(x => new Measurement<long>(
                x.Count,
                new KeyValuePair<string, object?>("cohort", x.Cohort),
                new KeyValuePair<string, object?>("tour", x.Tour),
                new KeyValuePair<string, object?>("status", x.Status))),
            description: "Users who signed up in the cohort window (7d, 30d, all) and finished a web app tour, by tour (organizations_v1, app_layout_v1 - the sidebar tour before BRD-398, basics_v1, create_spaces_v1, admin_v1) and how: completed (went through it) or dismissed (closed it). A user who hasn't seen a tour has no row. Internal users are left out.");
    }

    /// <summary>
    /// An enum value as a label: <c>CreateSpacesV1</c> → <c>create_spaces_v1</c>.
    /// </summary>
    private static string Label<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        return Regex.Replace(value.ToString(), "(?<=[a-z0-9])(?=[A-Z])", "_").ToLowerInvariant();
    }

    public const string SourceOther = "other";
    public const string SourceDirect = "direct";

    private static IEnumerable<Measurement<long>> Measurements(IReadOnlyDictionary<string, long> values, string label)
        => values.Select(x => new Measurement<long>(x.Value, new KeyValuePair<string, object?>(label, x.Key)));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RefreshInterval);

        do
        {
            try
            {
                await RefreshAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The gauges keep their last values; the next tick tries again.
                _logger.LogWarning(ex, "Refreshing the Boards state metrics failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        var now = _dateTimeProvider.UtcNow;

        // Every metric below leaves out the team's own accounts (BoardsMetricsOptions.InternalGlobalUserIds): issues,
        // organizations and retros by their owner, epics by their organization's owner.
        var internalUserIds = _internalGlobalUserIds;

        var issues = await context.ActiveIssues()
            .Where(x => !internalUserIds.Contains(x.Owner!.GlobalUserId))
            .GroupBy(x => x.Status!.Category == StatusCategory.Completed)
            .Select(x => new { IsCompleted = x.Key, Count = x.LongCount() })
            .ToListAsync(cancellationToken);

        var deletedIssues = await context.Issues
            .Where(x => x.DeletedAt != null)
            .Where(x => !internalUserIds.Contains(x.Owner!.GlobalUserId))
            .LongCountAsync(cancellationToken);

        var epics = await context.ActiveEpics()
            .Where(x => !internalUserIds.Contains(x.Space!.Organization!.Owner!.GlobalUserId))
            .GroupBy(x => x.Status)
            .Select(x => new { Status = x.Key, Count = x.LongCount() })
            .ToListAsync(cancellationToken);

        var organizations = await context.ActiveOrganizations()
            .Where(x => !internalUserIds.Contains(x.Owner!.GlobalUserId))
            .GroupBy(x => x.Type)
            .Select(x => new { Type = x.Key, Count = x.LongCount() })
            .ToListAsync(cancellationToken);

        var retros = await context.Retros
            .Where(x => x.Organization!.DeletedAt == null)
            .Where(x => !internalUserIds.Contains(x.Owner!.GlobalUserId))
            .GroupBy(x => x.FinishedAt != null)
            .Select(x => new { IsFinished = x.Key, Count = x.LongCount() })
            .ToListAsync(cancellationToken);

        var activeUsers = new Dictionary<string, long>();
        foreach (var (label, window) in ActiveUserWindows)
        {
            var since = now - window;
            activeUsers[label] = await context.ActiveUsers()
                .Where(x => !internalUserIds.Contains(x.GlobalUserId))
                .Where(x => x.LastSeenAt >= since)
                .LongCountAsync(cancellationToken);
        }

        var issuesCreatedInWindow = new List<IssuesCreatedCount>();
        foreach (var (label, window) in ActiveUserWindows)
        {
            var since = now - window;
            var counts = await context.Issues
                .Where(x => !internalUserIds.Contains(x.Owner!.GlobalUserId))
                .Where(x => x.CreatedAt >= since)
                .GroupBy(x => x.CreatedVia)
                .Select(x => new { Via = x.Key, Count = x.LongCount() })
                .ToListAsync(cancellationToken);

            issuesCreatedInWindow.AddRange(Enum.GetValues<IssueCreatedVia>().Select(via => new IssuesCreatedCount(
                label,
                via.ToString().ToLowerInvariant(),
                counts.SingleOrDefault(c => c.Via == via)?.Count ?? 0)));
        }

        var botMessagesInWindow = await CountBotMessages(context, now, internalUserIds, cancellationToken);

        var funnelUsers = await GetFunnelUsers(context, internalUserIds, cancellationToken);
        var funnel = CountFunnel(funnelUsers, now);
        var funnelBySource = CountFunnelBySource(funnelUsers, now);
        var funnelBySignUpVia = CountFunnelBySignUpVia(funnelUsers, now);
        var onboardingHints = await CountOnboardingHints(context, now, internalUserIds, cancellationToken);
        var onboardingTours = await CountOnboardingTours(context, now, internalUserIds, cancellationToken);

        _snapshot = new Snapshot(
            deletedIssues,
            new Dictionary<string, long>
            {
                ["active"] = issues.SingleOrDefault(x => !x.IsCompleted)?.Count ?? 0,
                ["completed"] = issues.SingleOrDefault(x => x.IsCompleted)?.Count ?? 0,
            },
            Enum.GetValues<EpicStatus>().ToDictionary(
                x => x.ToString().ToLowerInvariant(),
                x => epics.SingleOrDefault(e => e.Status == x)?.Count ?? 0),
            Enum.GetValues<OrganizationType>().ToDictionary(
                BoardsMetrics.OrganizationTypeLabel,
                x => organizations.SingleOrDefault(o => o.Type == x)?.Count ?? 0),
            new Dictionary<string, long>
            {
                ["running"] = retros.SingleOrDefault(x => !x.IsFinished)?.Count ?? 0,
                ["finished"] = retros.SingleOrDefault(x => x.IsFinished)?.Count ?? 0,
            },
            activeUsers,
            issuesCreatedInWindow,
            botMessagesInWindow,
            funnel,
            funnelBySource,
            funnelBySignUpVia,
            onboardingHints,
            onboardingTours);
    }

    public const string OutcomeFailed = "failed";
    public const string OutcomeCardWithin24H = "card_within_24h";
    public const string OutcomeNoCard = "no_card";

    private static async Task<List<BotMessagesCount>> CountBotMessages(
        DatabaseContext context,
        DateTime now,
        Guid[] internalUserIds,
        CancellationToken cancellationToken)
    {
        var since = now - ActiveUserWindows.Max(x => x.Window);

        var messages = await context.UserBotMessages
            .Where(m => !internalUserIds.Contains(m.User!.GlobalUserId))
            .Where(m => m.SentAt >= since)
            .Select(m => new
            {
                m.Kind,
                m.SentAt,
                Outcome = m.Status == BotMessageStatus.Failed
                    ? OutcomeFailed
                    : context.Issues.Any(i => i.OwnerId == m.UserId
                        && i.CreatedVia == IssueCreatedVia.Telegram
                        && i.CreatedAt >= m.SentAt
                        && i.CreatedAt < m.SentAt.AddDays(1))
                        ? OutcomeCardWithin24H
                        : OutcomeNoCard,
            })
            .ToListAsync(cancellationToken);

        var counts = new List<BotMessagesCount>();
        foreach (var (window, length) in ActiveUserWindows)
        {
            foreach (var kind in Enum.GetValues<BotMessageKind>())
            {
                foreach (var outcome in new[] { OutcomeFailed, OutcomeCardWithin24H, OutcomeNoCard })
                {
                    counts.Add(new BotMessagesCount(
                        window,
                        kind.ToString().ToLowerInvariant(),
                        outcome,
                        messages.LongCount(m => m.Kind == kind && m.Outcome == outcome && m.SentAt >= now - length)));
                }
            }
        }

        return counts;
    }

    /// <summary>
    /// One row per user with the steps they reached. A row per user rather than a count per step and cohort: the
    /// cohorts and methods are then split in memory from a single query.
    /// </summary>
    private static Task<List<FunnelUser>> GetFunnelUsers(
        DatabaseContext context,
        Guid[] internalUserIds,
        CancellationToken cancellationToken)
    {
        return context.ActiveUsers()
            .Where(u => !internalUserIds.Contains(u.GlobalUserId))
            .Select(u => new FunnelUser(
                u.CreatedAt,
                u.TelegramId != null,
                u.GoogleSubject != null,
                // The old setup window (until BRD-398) added its demo issues through the web API right before it
                // completed, so web issues created up to the completion are the demo's. Hint cards (Onboarding) are
                // never the user's own; Telegram, MCP and agent issues always are.
                context.Issues
                    .Any(i => i.OwnerId == u.Id
                        && i.CreatedVia != IssueCreatedVia.Onboarding
                        && (i.CreatedVia != IssueCreatedVia.Web
                            || i.Status!.Epic!.Space!.Organization!.SetupCompletedAt == null
                            || i.CreatedAt > i.Status!.Epic!.Space!.Organization!.SetupCompletedAt)),
                context.Issues
                    .Any(i => i.OwnerId == u.Id && i.CreatedVia == IssueCreatedVia.Telegram),
                // The same issues of their own, now in a Completed status.
                context.ActiveIssues()
                    .Any(i => i.OwnerId == u.Id
                        && i.Status!.Category == StatusCategory.Completed
                        && i.CreatedVia != IssueCreatedVia.Onboarding
                        && (i.CreatedVia != IssueCreatedVia.Web
                            || i.Status!.Epic!.Space!.Organization!.SetupCompletedAt == null
                            || i.CreatedAt > i.Status!.Epic!.Space!.Organization!.SetupCompletedAt)),
                context.Organizations
                    .Any(o => o.OwnerId == u.Id && o.Type == OrganizationType.Organization),
                context.ActiveOrganizations()
                    .Any(o => o.OwnerId == u.Id
                        && o.Type == OrganizationType.Organization
                        && context.ActiveOrganizationUsers().Count(m => m.OrganizationId == o.Id) > 1),
                u.LastSeenAt != null && u.LastSeenAt >= u.CreatedAt.AddDays(1),
                u.LastSeenAt != null && u.LastSeenAt >= u.CreatedAt.AddDays(7),
                u.SignUpSource,
                u.SignUpVia))
            .ToListAsync(cancellationToken);
    }

    private static List<FunnelCount> CountFunnel(IReadOnlyList<FunnelUser> users, DateTime now)
    {
        var counts = new List<FunnelCount>();

        foreach (var (cohort, window) in FunnelCohorts)
        {
            var since = window is null ? DateTime.MinValue : now - window.Value;

            foreach (var method in FunnelMethods)
            {
                var inCohort = users
                    .Where(x => x.CreatedAt >= since && x.Method == method)
                    .ToList();

                foreach (var step in FunnelSteps)
                {
                    counts.Add(new FunnelCount(cohort, method, step, inCohort.LongCount(x => x.HasReached(step, now))));
                }
            }
        }

        return counts;
    }

    private sealed record FunnelUser(
        DateTime CreatedAt,
        bool HasTelegram,
        bool HasGoogle,
        bool FirstIssue,
        bool FirstBotIssue,
        bool FirstIssueCompleted,
        bool OrgCreated,
        bool TeammateJoined,
        bool ReturnedD1,
        bool ReturnedW1,
        string? SignUpSource,
        SignUpVia? SignUpVia)
    {
        public string SignUpViaLabel => SignUpVia is { } via ? Label(via) : SignUpViaUnknown;

        public string Method => (HasTelegram, HasGoogle) switch
        {
            (true, true) => MethodBoth,
            (false, true) => MethodGoogle,
            _ => MethodTelegram,
        };

        public bool HasReached(string step, DateTime now) => step switch
        {
            "registered" => true,
            "telegram_linked" => HasTelegram,
            "first_issue" => FirstIssue,
            "first_bot_issue" => FirstBotIssue,
            "first_issue_completed" => FirstIssueCompleted,
            "org_created" => OrgCreated,
            "teammate_joined" => TeammateJoined,
            "returned_d1" => ReturnedD1,
            "returned_w1" => ReturnedW1,
            "eligible_d1" => CreatedAt <= now.AddDays(-1),
            "eligible_w1" => CreatedAt <= now.AddDays(-7),
            _ => throw new ArgumentOutOfRangeException(nameof(step), step, null),
        };
    }

    private sealed record FunnelCount(string Cohort, string Method, string Step, long Count);

    private sealed record FunnelBySourceCount(string Cohort, string Source, string Step, long Count);

    /// <summary>
    /// The same funnel by sign-up source, every known source with every step from the first scrape (zeros included),
    /// so a new source's series exists before its first user.
    /// </summary>
    private List<FunnelBySourceCount> CountFunnelBySource(IReadOnlyList<FunnelUser> users, DateTime now)
    {
        string Label(string? source) => source is null
            ? SourceDirect
            : _knownSignUpSources.Contains(source) ? source : SourceOther;

        var labels = _knownSignUpSources.Append(SourceOther).Append(SourceDirect).ToArray();
        var counts = new List<FunnelBySourceCount>();

        foreach (var (cohort, window) in FunnelCohorts)
        {
            var since = window is null ? DateTime.MinValue : now - window.Value;
            var inCohort = users
                .Where(x => x.CreatedAt >= since)
                .ToLookup(x => Label(x.SignUpSource));

            foreach (var source in labels)
            {
                foreach (var step in FunnelSteps)
                {
                    counts.Add(new FunnelBySourceCount(cohort, source, step, inCohort[source].LongCount(x => x.HasReached(step, now))));
                }
            }
        }

        return counts;
    }

    private sealed record FunnelBySignUpViaCount(string Cohort, string SignUpVia, string Step, long Count);

    /// <summary>
    /// The same funnel by how users signed up, every value with every step from the first scrape (zeros included).
    /// </summary>
    private static List<FunnelBySignUpViaCount> CountFunnelBySignUpVia(IReadOnlyList<FunnelUser> users, DateTime now)
    {
        var counts = new List<FunnelBySignUpViaCount>();

        foreach (var (cohort, window) in FunnelCohorts)
        {
            var since = window is null ? DateTime.MinValue : now - window.Value;
            var inCohort = users
                .Where(x => x.CreatedAt >= since)
                .ToLookup(x => x.SignUpViaLabel);

            foreach (var via in SignUpViaLabels)
            {
                foreach (var step in FunnelSteps)
                {
                    counts.Add(new FunnelBySignUpViaCount(cohort, via, step, inCohort[via].LongCount(x => x.HasReached(step, now))));
                }
            }
        }

        return counts;
    }

    private sealed record OnboardingHintCount(string Cohort, string Hint, string State, long Count);

    /// <summary>
    /// Every hint card of a user who signed up in the cohort, by its state now. A deleted card counts as deleted even
    /// if it was done first. Every hint and state from the first scrape (zeros included).
    /// </summary>
    private static async Task<List<OnboardingHintCount>> CountOnboardingHints(
        DatabaseContext context,
        DateTime now,
        Guid[] internalUserIds,
        CancellationToken cancellationToken)
    {
        var hints = await context.IssueOnboardingHints
            .Where(x => x.Issue!.Owner!.DeletedAt == null)
            .Where(x => !internalUserIds.Contains(x.Issue!.Owner!.GlobalUserId))
            .Select(x => new
            {
                x.Hint,
                SignedUpAt = x.Issue!.Owner!.CreatedAt,
                State = x.Issue.DeletedAt != null
                    ? HintDeleted
                    : x.Issue.Status!.Category == StatusCategory.Completed
                        ? HintDone
                        : HintOpen,
            })
            .ToListAsync(cancellationToken);

        var counts = new List<OnboardingHintCount>();
        foreach (var (cohort, window) in FunnelCohorts)
        {
            var since = window is null ? DateTime.MinValue : now - window.Value;
            foreach (var hint in Enum.GetValues<OnboardingHint>())
            {
                foreach (var state in HintStates)
                {
                    counts.Add(new OnboardingHintCount(
                        cohort,
                        Label(hint),
                        state,
                        hints.LongCount(x => x.SignedUpAt >= since && x.Hint == hint && x.State == state)));
                }
            }
        }

        return counts;
    }

    private sealed record OnboardingTourCount(string Cohort, string Tour, string Status, long Count);

    /// <summary>
    /// Users who signed up in the cohort, by how they finished each tour. Every tour and status from the first scrape
    /// (zeros included).
    /// </summary>
    private static async Task<List<OnboardingTourCount>> CountOnboardingTours(
        DatabaseContext context,
        DateTime now,
        Guid[] internalUserIds,
        CancellationToken cancellationToken)
    {
        var tours = await context.UserOnboardings
            .Where(x => x.User!.DeletedAt == null)
            .Where(x => !internalUserIds.Contains(x.User!.GlobalUserId))
            .Select(x => new { x.OnboardingId, x.Status, SignedUpAt = x.User!.CreatedAt })
            .ToListAsync(cancellationToken);

        var counts = new List<OnboardingTourCount>();
        foreach (var (cohort, window) in FunnelCohorts)
        {
            var since = window is null ? DateTime.MinValue : now - window.Value;
            foreach (var tour in Enum.GetValues<OnboardingId>())
            {
                foreach (var status in Enum.GetValues<OnboardingStatus>())
                {
                    counts.Add(new OnboardingTourCount(
                        cohort,
                        Label(tour),
                        Label(status),
                        tours.LongCount(x => x.SignedUpAt >= since && x.OnboardingId == tour && x.Status == status)));
                }
            }
        }

        return counts;
    }

    private sealed record IssuesCreatedCount(string Window, string Via, long Count);

    private sealed record BotMessagesCount(string Window, string Kind, string Outcome, long Count);

    private sealed record Snapshot(
        long? DeletedIssues,
        IReadOnlyDictionary<string, long> Issues,
        IReadOnlyDictionary<string, long> Epics,
        IReadOnlyDictionary<string, long> Organizations,
        IReadOnlyDictionary<string, long> Retros,
        IReadOnlyDictionary<string, long> ActiveUsers,
        IReadOnlyList<IssuesCreatedCount> IssuesCreatedInWindow,
        IReadOnlyList<BotMessagesCount> BotMessagesInWindow,
        IReadOnlyList<FunnelCount> Funnel,
        IReadOnlyList<FunnelBySourceCount> FunnelBySource,
        IReadOnlyList<FunnelBySignUpViaCount> FunnelBySignUpVia,
        IReadOnlyList<OnboardingHintCount> OnboardingHints,
        IReadOnlyList<OnboardingTourCount> OnboardingTours)
    {
        public static readonly Snapshot Empty = new(
            null,
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            new Dictionary<string, long>(),
            [],
            [],
            [],
            [],
            [],
            [],
            []);
    }
}
