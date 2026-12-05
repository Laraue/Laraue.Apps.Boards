using System.Text.RegularExpressions;

namespace Laraue.Apps.Boards.Services;

/// <summary>
/// The rule for a space's key, the prefix of its issue keys (<c>TSK-12</c>): three Latin letters, stored uppercase
/// (BRD-398). The bot finds issue keys in messages and search by Latin letters only, so a key in another alphabet
/// would make its issues unreachable there.
/// </summary>
public static partial class SpaceKey
{
    public const int Length = 3;

    /// <summary>
    /// Unanchored, as the HTML <c>pattern</c> attribute matches the whole value; <see cref="IsValid"/> anchors it.
    /// Either case: the key is uppercased when saved.
    /// </summary>
    public const string Pattern = "[A-Za-z]{3}";

    public static bool IsValid(string? key)
    {
        return key is not null && KeyRegex().IsMatch(key);
    }

    /// <summary>
    /// The key a name suggests: its first three Latin letters, uppercased ("Acme Studio" → <c>ACM</c>, "3D Studio" →
    /// <c>DST</c>). Null when the name has fewer ("Ромашка", "AI"): then the key has to be typed.
    /// </summary>
    public static string? Suggest(string? name)
    {
        var letters = (name ?? string.Empty)
            .Where(char.IsAsciiLetter)
            .Take(Length)
            .ToArray();

        return letters.Length == Length
            ? new string(letters).ToUpperInvariant()
            : null;
    }

    [GeneratedRegex($"^{Pattern}$")]
    private static partial Regex KeyRegex();
}
