using System.Text;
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

    /// <summary>
    /// The key a name without Latin or Cyrillic letters gets, the same as <see cref="OrganizationDefaults"/>' space.
    /// </summary>
    private const string DefaultKey = "DEF";

    private const char Filler = 'X';

    private static readonly Dictionary<char, string> Cyrillic = new()
    {
        ['а'] = "a", ['б'] = "b", ['в'] = "v", ['г'] = "g", ['д'] = "d", ['е'] = "e", ['ё'] = "e", ['ж'] = "zh",
        ['з'] = "z", ['и'] = "i", ['й'] = "y", ['к'] = "k", ['л'] = "l", ['м'] = "m", ['н'] = "n", ['о'] = "o",
        ['п'] = "p", ['р'] = "r", ['с'] = "s", ['т'] = "t", ['у'] = "u", ['ф'] = "f", ['х'] = "kh", ['ц'] = "ts",
        ['ч'] = "ch", ['ш'] = "sh", ['щ'] = "sch", ['ъ'] = "", ['ы'] = "y", ['ь'] = "", ['э'] = "e", ['ю'] = "yu",
        ['я'] = "ya", ['і'] = "i", ['ї'] = "yi", ['є'] = "ye", ['ґ'] = "g",
    };

    public static bool IsValid(string? key)
    {
        return key is not null && KeyRegex().IsMatch(key);
    }

    /// <summary>
    /// A valid key made from a name: its first three letters in Latin, uppercased. Cyrillic is transliterated
    /// ("Ромашка" → <c>ROM</c>) and accents dropped ("École" → <c>ECO</c>); other characters are skipped
    /// ("3D Studio" → <c>DST</c>). One or two letters are padded with <c>X</c> ("AI" → <c>AIX</c>), none give
    /// <c>DEF</c>.
    /// </summary>
    public static string FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return DefaultKey;

        var letters = new StringBuilder();

        foreach (var character in name)
        {
            if (letters.Length >= Length)
                break;

            var lower = char.ToLowerInvariant(character);

            // Before decomposing: it would turn "й" into "и" and a breve.
            if (Cyrillic.TryGetValue(lower, out var latin))
            {
                letters.Append(latin);
                continue;
            }

            // "é" decomposes into "e" and a combining accent, which isn't an ASCII letter.
            letters.Append(lower
                .ToString()
                .Normalize(NormalizationForm.FormD)
                .Where(char.IsAsciiLetterLower)
                .ToArray());
        }

        if (letters.Length == 0)
            return DefaultKey;

        var key = letters.ToString().ToUpperInvariant();

        return key.Length >= Length
            ? key[..Length]
            : key.PadRight(Length, Filler);
    }

    [GeneratedRegex($"^{Pattern}$")]
    private static partial Regex KeyRegex();
}
