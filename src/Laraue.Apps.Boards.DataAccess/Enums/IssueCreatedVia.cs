namespace Laraue.Apps.Boards.DataAccess.Enums;

/// <summary>
/// How an issue was created. The values are stored in the database, so an existing value never changes its number.
/// </summary>
public enum IssueCreatedVia
{
    /// <summary>
    /// In the web app (or Mini App) by a person.
    /// </summary>
    Web = 0,

    /// <summary>
    /// From a Telegram message (the issue has a <c>TelegramMessageId</c>).
    /// </summary>
    Telegram = 1,

    /// <summary>
    /// Through MCP with an API key.
    /// </summary>
    Mcp = 2,

    // 3 was Agent (removed in BRD-381): don't reuse it.

    /// <summary>
    /// A hint card added at sign-up to the personal organization's "Getting started" board (BRD-398). Which hint it
    /// is: <see cref="Models.IssueOnboardingHint"/>.
    /// </summary>
    Onboarding = 4,
}
