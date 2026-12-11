namespace Laraue.Apps.Boards.DataAccess.Enums;

/// <summary>
/// The icon of an attribute (BRD-423), picked from this predefined set. The values are stored in the database, so an
/// existing value never changes its number. New icons go to the end.
/// </summary>
public enum AttributeIcon
{
    /// <summary>
    /// The icon every attribute had before the icon could be chosen.
    /// </summary>
    Tag = 0,
    Flag = 1,
    Star = 2,
    Bookmark = 3,
    Heart = 4,
    Flame = 5,
    Bolt = 6,
    Bulb = 7,
    Rocket = 8,
    Target = 9,
    Bug = 10,
    Tool = 11,
    Calendar = 12,
    Clock = 13,
    Hash = 14,
    Coin = 15,
    ChartBar = 16,
    Briefcase = 17,
    Folder = 18,
    Link = 19,
    Mail = 20,
    Message = 21,
    User = 22,
    Users = 23,
    Globe = 24,
}
