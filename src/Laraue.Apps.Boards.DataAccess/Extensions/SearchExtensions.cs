namespace Laraue.Apps.Boards.DataAccess.Extensions;

public static class SearchExtensions
{
    /// <summary>
    /// The escape character of <see cref="AsSearchable"/> patterns - PostgreSQL's default for LIKE/ILIKE, so a plain
    /// <c>ILIKE</c> needs no <c>ESCAPE</c> clause; pass it to <c>EF.Functions.ILike</c> explicitly.
    /// </summary>
    public const string EscapeCharacter = "\\";

    /// <summary>
    /// A LIKE/ILIKE pattern that finds <paramref name="searchText"/> anywhere. <c>%</c>, <c>_</c> and the escape
    /// character itself are matched literally (BRD-350): a search for "%" mustn't match every row.
    /// </summary>
    public static string AsSearchable(this string searchText)
    {
        var escaped = searchText
            .Replace(EscapeCharacter, EscapeCharacter + EscapeCharacter)
            .Replace("%", EscapeCharacter + "%")
            .Replace("_", EscapeCharacter + "_");

        return $"%{escaped}%";
    }
}
