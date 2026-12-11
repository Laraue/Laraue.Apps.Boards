namespace Laraue.Apps.Boards.DataAccess.Enums;

/// <summary>
/// The icon of an attribute (BRD-423), picked from this predefined set. The values are stored in the database, so an
/// existing value never changes its number. New icons go to the end. The set was reworked once (all attributes were
/// reset to <see cref="Tag"/>) so that it fits typical attributes such as priority, issue type or context.
/// </summary>
public enum AttributeIcon
{
    /// <summary>
    /// The icon every attribute has by default.
    /// </summary>
    Tag = 0,
    Flag = 1,
    /// <summary>
    /// Raised priority, urgency levels.
    /// </summary>
    PriorityUp = 2,
    /// <summary>
    /// Severity, risk.
    /// </summary>
    Warning = 3,
    Bug = 4,
    /// <summary>
    /// Task, to-do.
    /// </summary>
    Checklist = 5,
    /// <summary>
    /// Issue type, kind.
    /// </summary>
    Category = 6,
    /// <summary>
    /// Component, layer.
    /// </summary>
    Stack = 7,
    /// <summary>
    /// Feature, module.
    /// </summary>
    Puzzle = 8,
    /// <summary>
    /// Product, package.
    /// </summary>
    Box = 9,
    Folder = 10,
    /// <summary>
    /// Context, direction.
    /// </summary>
    Compass = 11,
    /// <summary>
    /// Location, place.
    /// </summary>
    MapPin = 12,
    /// <summary>
    /// Environment.
    /// </summary>
    Cloud = 13,
    /// <summary>
    /// Platform, device.
    /// </summary>
    Devices = 14,
    Code = 15,
    /// <summary>
    /// Branch.
    /// </summary>
    Branch = 16,
    /// <summary>
    /// Version.
    /// </summary>
    Versions = 17,
    Calendar = 18,
    Clock = 19,
    /// <summary>
    /// Estimate, remaining time.
    /// </summary>
    Hourglass = 20,
    /// <summary>
    /// Size.
    /// </summary>
    Ruler = 21,
    /// <summary>
    /// Effort, load.
    /// </summary>
    Gauge = 22,
    Target = 23,
    Rocket = 24,
    Bulb = 25,
    Star = 26,
    /// <summary>
    /// Security.
    /// </summary>
    Shield = 27,
    Users = 28,
    User = 29,
    Message = 30,
    Link = 31,
    /// <summary>
    /// Locale, language.
    /// </summary>
    Language = 32,
    Coin = 33,
    ChartBar = 34,
    Briefcase = 35,
    /// <summary>
    /// Design.
    /// </summary>
    Palette = 36,
    /// <summary>
    /// QA, experiment.
    /// </summary>
    Flask = 37,
    Tool = 38,
    Bolt = 39,
    /// <summary>
    /// Status, progress.
    /// </summary>
    Progress = 40,
    Heart = 41
}
