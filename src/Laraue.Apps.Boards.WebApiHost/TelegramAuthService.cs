using Laraue.Apps.Boards.DataAccess.Enums;
using System.Collections.Specialized;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.WebApiServices;
using Laraue.Core.Exceptions.Web;
using LinqToDB.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Telegram.Bot;

namespace Laraue.Apps.Boards.WebApiHost;

public interface ITelegramAuthService
{
    Task<string> Authenticate(
        AuthenticateViaStringInitDataRequest request,
        CancellationToken cancellationToken);
    
    Task<string> Authenticate(
        TelegramWidgetAuthRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Verifies Telegram login widget data exactly as <see cref="Authenticate(TelegramWidgetAuthRequest, CancellationToken)"/>
    /// does, then connects that Telegram account to the signed-in user.
    /// </summary>
    Task<ConnectAccountResponse> ConnectTelegram(
        Guid userId,
        TelegramWidgetAuthRequest request,
        CancellationToken cancellationToken);

    Task<Guid> RegisterUser(
        MiniAppUser user,
        SignUpOrigin? signUp,
        CancellationToken cancellationToken);

    string BuildHash(NameValueCollection collection);
}
    
public class TelegramAuthService(
    IOptions<TelegramOptions> options,
    DatabaseContext context,
    IAuthService authService,
    ICoreUserService coreUserService,
    IConnectedAccountsService connectedAccountsService,
    IBotWelcomeService botWelcomeService)
    : ITelegramAuthService
{
    public Task<string> Authenticate(
        AuthenticateViaStringInitDataRequest request,
        CancellationToken cancellationToken)
    {
        var (userData, startParam) = ValidateInitData(request.InitData);
        var origin = SignUpOrigin.FromWeb(request.SignUpLandingUrl, request.SignUpReferrer);
        // A Mini App opened by a link with a start parameter: Telegram signs it, and it's the most explicit source.
        if (!string.IsNullOrWhiteSpace(startParam))
            origin = origin with { Source = startParam };

        return CreateBearerToken(userData, origin, cancellationToken);
    }

    public Task<string> Authenticate(
        TelegramWidgetAuthRequest request,
        CancellationToken cancellationToken)
    {
        var userData = ValidateWidgetData(request);
        return CreateBearerToken(
            userData,
            SignUpOrigin.FromWeb(request.SignUpLandingUrl, request.SignUpReferrer),
            cancellationToken);
    }

    public Task<ConnectAccountResponse> ConnectTelegram(
        Guid userId,
        TelegramWidgetAuthRequest request,
        CancellationToken cancellationToken)
    {
        var user = ValidateWidgetData(request);

        return connectedAccountsService.ConnectTelegram(
            userId,
            new TelegramUserProfile(user.Id, user.Username, user.FirstName, user.LastName, user.LanguageCode),
            cancellationToken);
    }

    /// <param name="signUp">What was seen about where the user came from (BRD-295); used only when the user is new.</param>
    private async Task<string> CreateBearerToken(
        MiniAppUser userData,
        SignUpOrigin? signUp,
        CancellationToken cancellationToken)
    {
        var data = await context.Users
            .Where(x => x.TelegramId == userData.Id)
            .Select(x => new
            {
                x.Id,
                x.TokenVersion,
            })
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (data is not null)
            return authService.CreateUserToken(data.Id, data.TokenVersion);

        var newUserId = await RegisterUser(userData, signUp, cancellationToken);

        // A web or Mini App sign-up never wrote to the bot, so the bot tells them what it does (BRD-354).
        await botWelcomeService.SendWelcome(newUserId, userData.Id, userData.LanguageCode, cancellationToken);

        return authService.CreateUserToken(newUserId, tokenVersion: 0);
    }

    /// <summary>
    /// How long Telegram auth data (Mini App init data or login widget data) is accepted after
    /// Telegram has created it.
    /// </summary>
    private static readonly TimeSpan MaxAuthAge = TimeSpan.FromHours(24);

    /// <summary>
    /// Rejects stale auth data — replay attack protection.
    /// </summary>
    /// <param name="authDate">The Unix time in seconds from the <c>auth_date</c> field.</param>
    private static void EnsureAuthIsFresh(long authDate)
    {
        var authAge = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(authDate);
        if (authAge > MaxAuthAge)
            throw new ForbiddenException("Auth is expired");
    }

    private MiniAppUser ValidateWidgetData(TelegramWidgetAuthRequest request)
    {
        EnsureAuthIsFresh(request.AuthDate);

        // Build data-check-string: all the fields Telegram sent, sorted alphabetically (ordinal, like
        // Telegram does), joined with \n, hash excluded
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_date"] = request.AuthDate.ToString(),
            ["first_name"] = request.FirstName,
            ["id"] = request.Id.ToString(),
        };

        if (request.LastName is not null)  
            fields["last_name"] = request.LastName;
        if (request.Username is not null)  
            fields["username"]  = request.Username;
        if (request.PhotoUrl is not null)  
            fields["photo_url"] = request.PhotoUrl;

        // The fields this version does not know are signed too: Telegram may add new ones
        foreach (var (name, value) in request.AdditionalFields ?? [])
            fields[name] = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

        var dataCheckString = string.Join("\n",
            fields.Select(kv => $"{kv.Key}={kv.Value}"));

        // Secret key = SHA256(botToken) — plain hash, not HMAC
        var secretKey = SHA256.HashData(Encoding.UTF8.GetBytes(options.Value.Token));

        // Signature = HMAC-SHA256(dataCheckString, secretKey)
        var computedHash = Convert.ToHexString(
            HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(dataCheckString))).ToLower();

        if (computedHash != request.Hash)
            throw new ForbiddenException("Authorization Failed");

        return new MiniAppUser
        {
            FirstName = request.FirstName,
            LastName = request.LastName,
            Id = request.Id,
            Username = request.Username,
            LanguageCode = null,
        };
    }

    /// <returns>The user, and the Mini App's <c>start_param</c> if it was opened with one (signed like the rest).</returns>
    private (MiniAppUser User, string? StartParam) ValidateInitData(string initData)
    {
        var parsedData = HttpUtility.ParseQueryString(initData);
        var receivedHash = parsedData["hash"];
        parsedData.Remove("hash");
        
        if (string.IsNullOrEmpty(receivedHash))
            throw new ForbiddenException("Hash is missing");
        
        var generatedHash = BuildHash(parsedData);
        var result = generatedHash.Equals(receivedHash, StringComparison.OrdinalIgnoreCase);
        if (!result)
            throw new ForbiddenException("Hash mismatch");

        // The hash covers auth_date, so it can be trusted here. Telegram recommends rejecting outdated data.
        if (!long.TryParse(parsedData["auth_date"], out var authDate))
            throw new ForbiddenException("Auth date is missing");

        EnsureAuthIsFresh(authDate);
        
        var user = parsedData["user"];
        return (JsonSerializer.Deserialize<MiniAppUser>(user!, JsonBotAPI.Options)!, parsedData["start_param"]);
    }

    public string BuildHash(NameValueCollection collection)
    {
        var sortedKeys = collection.AllKeys.OrderBy(key => key, StringComparer.Ordinal).ToList();
        var dataCheckStrings = sortedKeys.Select(key => $"{key}={collection[key]}");
        var dataCheckString = string.Join("\n", dataCheckStrings);
        
        var secretKey = HMACSHA256.HashData(
            "WebAppData"u8.ToArray(),
            Encoding.UTF8.GetBytes(options.Value.Token));
        
        var generatedHashBytes = HMACSHA256.HashData(
            secretKey,
            Encoding.UTF8.GetBytes(dataCheckString));
        
        var generatedHash = Convert.ToHexString(generatedHashBytes).ToLower();

        return generatedHash;
    }
    
    public async Task<Guid> RegisterUser(
        MiniAppUser user,
        SignUpOrigin? signUp,
        CancellationToken cancellationToken)
    {
        var profile = new TelegramUserProfile(
            user.Id,
            user.Username,
            user.FirstName,
            user.LastName,
            user.LanguageCode,
            signUp);
        var identity = await coreUserService.ResolveTelegramIdentity(profile, cancellationToken);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var userId = await coreUserService.CreateIfTelegramIdNotExists(profile, identity, SignUpVia.Web, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return userId;
    }
}

public class MiniAppUser
{
    public long Id { get; set; }
    public string? Username { get; set; }
    public string? LanguageCode { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
}