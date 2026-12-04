using Laraue.Apps.Boards.DataAccess.Enums;

namespace Laraue.Apps.Boards.DataAccess.Models;

/// <summary>
/// Marks an issue as one of the hint cards that sign-up adds to the personal organization's "Getting started" board
/// (BRD-398), and which one, so the onboarding metrics can tell the cards apart after the user edits their titles.
/// Kept apart from <see cref="Issue"/> because only these few issues have it. The issue itself is created as
/// <see cref="IssueCreatedVia.Onboarding"/>. Issues are soft-deleted, so the row stays when the user deletes a card,
/// and the metrics read that as the card being rejected.
/// </summary>
public class IssueOnboardingHint
{
    public long IssueId { get; set; }
    public Issue? Issue { get; set; }

    public OnboardingHint Hint { get; set; }
}
