using System.Globalization;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services.Resources;
using StatusEntity = Laraue.Apps.Boards.DataAccess.Models.Status;

namespace Laraue.Apps.Boards.Services.Onboarding;

/// <summary>
/// Which text the "forward a message to the bot" hint gets (BRD-398), by how the user signed up.
/// </summary>
public enum TelegramHintVariant
{
    /// <summary>
    /// Google or email: Telegram isn't connected, so the hint starts by connecting it.
    /// </summary>
    ConnectTelegram,

    /// <summary>
    /// Telegram on the web or in the Mini App: connected, but the user never wrote to the bot.
    /// </summary>
    TelegramConnected,

    /// <summary>
    /// Writing to the bot: the user already uses it, so the hint is created done.
    /// </summary>
    SignedUpViaBot,
}

/// <summary>
/// The hint cards of a new personal organization, to add to the context once the organization is in it.
/// </summary>
/// <param name="Hints">One per card, each pointing at its issue.</param>
/// <param name="IssueCount">How many issues the default space got, for its <see cref="SpaceCounter"/>.</param>
public sealed record OnboardingContent(IReadOnlyList<IssueOnboardingHint> Hints, int IssueCount);

/// <summary>
/// What sign-up puts in a new personal organization instead of the setup window (BRD-398): its space named
/// "My tasks" (key <see cref="SpaceKey"/>) with a localized backlog, and a "Getting started" board whose five hint
/// cards teach Boards by being done. Builds entities only: the caller adds and saves them in its transaction. The
/// cards are built here rather than through <c>ICoreIssuesService.Create</c>, which asks Billing over gRPC (sign-up
/// runs no gRPC inside its transaction) and counts each issue toward the plan's monthly limit (hints shouldn't use up
/// a Free plan). They get no history entry for their creation, like the organization itself.
/// </summary>
public static class OnboardingWorkspace
{
    public const string SpaceKey = "TSK";

    // The web app's status colors (laraue-boards STATUS_COLORS), so the board looks like one made in the app.
    private const string BoardColor = "#4774d4";
    private const string ToDoColor = "#98a2b3";
    private const string InProgressColor = "#4774d4";
    private const string DoneColor = "#489c61";

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru");

    /// <summary>
    /// Renames the organization's only space and its backlog in the sign-in language, and adds the "Getting started"
    /// board with the hint cards to it.
    /// </summary>
    public static OnboardingContent AddTo(
        Organization organization,
        Guid userId,
        string? languageCode,
        TelegramHintVariant telegramHint,
        DateTime timestamp)
    {
        // The same rule as OrganizationDefaults.GetPersonalOrganizationName.
        var culture = languageCode == "ru" ? Russian : CultureInfo.InvariantCulture;
        string Text(string name) => OnboardingTexts.ResourceManager.GetString(name, culture)!;

        var space = organization.Spaces!.Single();
        space.Name = Text(nameof(OnboardingTexts.SpaceName));
        space.Key = SpaceKey;
        space.Epics!.Single(x => x.IsDefault).Name = Text(nameof(OnboardingTexts.BacklogName));

        var toDo = NewStatus(Text(nameof(OnboardingTexts.StatusToDo)), ToDoColor, StatusCategory.Created, 0);
        var done = NewStatus(Text(nameof(OnboardingTexts.StatusDone)), DoneColor, StatusCategory.Completed, 2);
        // Three columns, no Review: with four, Done is past the right edge on a laptop screen, and the first card
        // asks to drag it there.
        var statuses = new List<StatusEntity>
        {
            toDo,
            NewStatus(Text(nameof(OnboardingTexts.StatusInProgress)), InProgressColor, StatusCategory.InProgress, 1),
            done,
        };

        var telegramContent = telegramHint switch
        {
            TelegramHintVariant.ConnectTelegram => nameof(OnboardingTexts.HintTelegramLinkContent),
            TelegramHintVariant.TelegramConnected => nameof(OnboardingTexts.HintTelegramLinkedContent),
            _ => nameof(OnboardingTexts.HintTelegramBotContent),
        };
        var telegramDone = telegramHint == TelegramHintVariant.SignedUpViaBot;

        // Someone who signed up by writing to the bot has added issues already, or is about to: their card is about
        // adding one in the app rather than a first one.
        var createIssueTitle = telegramDone
            ? nameof(OnboardingTexts.HintCreateIssueBotTitle)
            : nameof(OnboardingTexts.HintCreateIssueTitle);
        var createIssueContent = telegramDone
            ? nameof(OnboardingTexts.HintCreateIssueBotContent)
            : nameof(OnboardingTexts.HintCreateIssueContent);

        // Where forwarded messages land, linked from the Telegram hint. The organization's slug can change later, but
        // the hints are for the first days.
        var backlogPath = WebAppPaths.SpaceBacklog(organization.Slug, organization.SlugPostfix, SpaceKey);

        var cards = new[]
        {
            new HintCard(OnboardingHint.Drag, nameof(OnboardingTexts.HintDragTitle), nameof(OnboardingTexts.HintDragContent), toDo),
            new HintCard(OnboardingHint.Telegram, nameof(OnboardingTexts.HintTelegramTitle), telegramContent, telegramDone ? done : toDo),
            new HintCard(OnboardingHint.OpenIssue, nameof(OnboardingTexts.HintOpenIssueTitle), nameof(OnboardingTexts.HintOpenIssueContent), toDo),
            new HintCard(OnboardingHint.CreateIssue, createIssueTitle, createIssueContent, toDo),
            new HintCard(OnboardingHint.Invite, nameof(OnboardingTexts.HintInviteTitle), nameof(OnboardingTexts.HintInviteContent), toDo),
        };

        // A board lists its issues by rank, so the cards get rising ranks in the order above. The organization is
        // new, so nothing else has a rank yet.
        var rank = LexoRank.Middle();
        var hints = new List<IssueOnboardingHint>();

        foreach (var (card, index) in cards.Select((card, index) => (card, index)))
        {
            var issue = new Issue
            {
                Title = Text(card.TitleName),
                IsTitleSetExplicitly = true,
                Content = card.Hint == OnboardingHint.Telegram
                    ? string.Format(culture, Text(card.ContentName), backlogPath)
                    : Text(card.ContentName),
                OwnerId = userId,
                AssigneeId = userId,
                CreatedAt = timestamp,
                UpdatedAt = timestamp,
                CreatedVia = IssueCreatedVia.Onboarding,
                LexoRank = rank.ToString(),
                IssueNumber = new IssueNumber { Space = space, Number = index + 1 },
            };
            rank = rank.GenNext();

            card.Status.Issues!.Add(issue);
            hints.Add(new IssueOnboardingHint { Issue = issue, Hint = card.Hint });
        }

        space.Epics!.Add(new Epic
        {
            Name = Text(nameof(OnboardingTexts.BoardName)),
            Color = BoardColor,
            UserId = userId,
            CreatedAt = timestamp,
            UpdatedAt = timestamp,
            TouchedAt = timestamp,
            // Derived from the cards like ICoreEpicStateService does: all in a Created status is New, some done is
            // Active.
            Status = telegramDone ? EpicStatus.Active : EpicStatus.New,
            Statuses = statuses,
        });

        return new OnboardingContent(hints, cards.Length);
    }

    private static StatusEntity NewStatus(string name, string color, StatusCategory category, int sortOrder) => new()
    {
        Name = name,
        Color = color,
        Category = category,
        SortOrder = sortOrder,
        Issues = [],
    };

    private sealed record HintCard(OnboardingHint Hint, string TitleName, string ContentName, StatusEntity Status);
}
