using System.Security.Cryptography;

namespace Laraue.Apps.Boards.Services;

public static class StringGenerator
{
    private const string Chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    public static string GenerateJoinCode()
    {
        return GenerateRandomString(8);
    }
    
    public static string GenerateOrganizationPostfix()
    {
        return GenerateRandomString(4);
    }

    /// <summary>
    /// A raw API key secret - a static, greppable prefix (so a leaked key is easy to recognize in
    /// logs/scans, same convention as e.g. GitHub's <c>ghp_</c>) plus 32 random characters.
    /// </summary>
    public static string GenerateApiKey()
    {
        return "brdk_" + GenerateRandomString(32);
    }

    /// <summary>
    /// An OAuth authorization code, handed to the client in its redirect and exchanged once for its key - longer than an
    /// API key's random part. Letters and digits only, so it needs no escaping in a URL.
    /// </summary>
    public static string GenerateOAuthAuthorizationCode()
    {
        return GenerateRandomString(43);
    }

    private static string GenerateRandomString(int length, string chars = Chars)
    {
        return string.Create(length, (chars, length), (span, state) =>
        {
            var charsArr = state.chars;
            for (var i = 0; i < state.length; i++)
                span[i] = charsArr[RandomNumberGenerator.GetInt32(charsArr.Length)];
        });
    }
}