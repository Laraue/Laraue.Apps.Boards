namespace Laraue.Apps.Boards.DataAccess.Enums;

/// <summary>
/// Where a user's account was created (BRD-398): the two paths onboard differently. The values are stored in the
/// database, so an existing value never changes its number.
/// </summary>
public enum SignUpVia
{
    /// <summary>
    /// Signing in on the web or in the Mini App: Telegram widget, Google or email.
    /// </summary>
    Web = 0,

    /// <summary>
    /// Writing to the bot: the first update from an unknown Telegram user creates the account.
    /// </summary>
    Bot = 1,
}
