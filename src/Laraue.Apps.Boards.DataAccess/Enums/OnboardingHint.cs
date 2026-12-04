namespace Laraue.Apps.Boards.DataAccess.Enums;

/// <summary>
/// Which hint card of the "Getting started" board an issue is (BRD-398), so the onboarding metrics can tell the cards
/// apart after the user edits their titles. The values are stored in the database, so an existing value never changes
/// its number.
/// </summary>
public enum OnboardingHint
{
    /// <summary>
    /// "Drag this card to Done": how every hint is completed.
    /// </summary>
    Drag = 0,

    /// <summary>
    /// "Forward a message to the bot": link Telegram if needed, then save a message as an issue.
    /// </summary>
    Telegram = 1,

    /// <summary>
    /// "Open this issue and leave a comment".
    /// </summary>
    OpenIssue = 2,

    /// <summary>
    /// "Add your first issue".
    /// </summary>
    CreateIssue = 3,

    /// <summary>
    /// "Invite a colleague": create a team organization and share its invite link.
    /// </summary>
    Invite = 4,
}
