using System.Text.RegularExpressions;

namespace Laraue.Apps.Boards.Services;

/// <summary>
/// The rule for an organization's slug, the readable part of its key <c>{slug}-{postfix}</c> (BRD-391): lowercase
/// letters and digits in groups joined by single hyphens, e.g. <c>acme-studio</c>. The web form's <c>pattern</c> uses
/// the same <see cref="Pattern"/>.
/// </summary>
public static partial class OrganizationSlug
{
    public const int MinLength = 3;
    public const int MaxLength = 64;

    /// <summary>
    /// Unanchored, as the HTML <c>pattern</c> attribute matches the whole value; <see cref="IsValid"/> anchors it.
    /// </summary>
    public const string Pattern = "[a-z0-9]+(-[a-z0-9]+)*";

    private const string DefaultSlug = "user";

    public static bool IsValid(string slug)
    {
        return slug.Length is >= MinLength and <= MaxLength && SlugRegex().IsMatch(slug);
    }

    /// <summary>
    /// A valid slug made from a Telegram username or an email's local part: its ASCII letters and digits, lowercased
    /// and cut to 32 characters, or <c>user</c> when that leaves fewer than <see cref="MinLength"/>.
    /// </summary>
    public static string FromName(string? name)
    {
        if (name is null)
            return DefaultSlug;

        var slug = new string(name
            .Where(char.IsAsciiLetterOrDigit)
            .Select(char.ToLowerInvariant)
            .Take(32)
            .ToArray());

        return slug.Length >= MinLength ? slug : DefaultSlug;
    }

    [GeneratedRegex($"^{Pattern}$")]
    private static partial Regex SlugRegex();
}
