namespace Laraue.Apps.Boards.DataAccess.Models;

public class UserOnboarding
{
    public Guid UserId { get; set; }

    public OnboardingId OnboardingId { get; set; }

    public OnboardingStatus Status { get; set; }
    public User? User { get; set; }
}

public enum OnboardingId
{
    OrganizationsV1 = 1,
    /// <summary>
    /// The workspace tour before BRD-398 split it by capability. A user who finished it counts as having seen
    /// <see cref="BasicsV1"/>, <see cref="CreateSpacesV1"/> and <see cref="AdminV1"/> (the web app reads it as such).
    /// </summary>
    AppLayoutV1 = 2,

    // BRD-398: each runs the first time the user can do what it shows, in whichever organization that is.

    /// <summary>
    /// Organization switcher, spaces and all issues: the first time the user sees a space.
    /// </summary>
    BasicsV1 = 3,

    /// <summary>
    /// Creating spaces: the first time the user may create one.
    /// </summary>
    CreateSpacesV1 = 4,

    /// <summary>
    /// The admin section: the first time the user has any admin right.
    /// </summary>
    AdminV1 = 5,
}

public enum OnboardingStatus
{
    Completed,
    Dismissed,
}
