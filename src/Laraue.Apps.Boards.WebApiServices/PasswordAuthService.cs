using System.ComponentModel.DataAnnotations;
using Grpc.Core;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.WebApiServices.Resources;
using Laraue.Apps.Identity.Internal.Contracts;
using Laraue.Core.Exceptions.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Laraue.Apps.Boards.WebApiServices;

/// <summary>
/// Accounts that sign in with an email and a password (BRD-383) - only app review accounts, for directory
/// reviewers who can't use Telegram or Google. Nobody can sign up this way: an account exists only while it's in
/// this list. Section <c>PasswordAccounts</c>.
/// </summary>
public class PasswordAccountsOptions
{
    public List<PasswordAccountOptions> Accounts { get; set; } = [];

    /// <summary>
    /// Sign-in attempts the whole host accepts per minute on <c>/api/user/auth-via-password</c>, across every
    /// caller (the host doesn't know the client's IP behind the proxy).
    /// </summary>
    [Range(1, 10_000)]
    public int SignInPermitsPerMinute { get; set; } = 10;

    public bool Contains(string? email)
    {
        return Accounts.Any(x => string.Equals(x.Email, email?.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}

public class PasswordAccountOptions
{
    [Required]
    public required string Email { get; set; }

    /// <summary>
    /// Plain text here; Laraue.Apps.Identity keeps only its hash. Changing it here and restarting WebApiHost
    /// changes the password.
    /// </summary>
    [Required]
    public required string Password { get; set; }
}

public sealed class PasswordAuthRequest
{
    [Required]
    public required string Email { get; set; }

    [Required]
    public required string Password { get; set; }
}

public interface IPasswordAuthService
{
    /// <summary>
    /// Signs a configured account in and returns the user token. An unknown email, a wrong password and an account
    /// not set up yet are all the same <see cref="UnauthorizedException"/>.
    /// </summary>
    Task<string> Authenticate(PasswordAuthRequest request, CancellationToken cancellationToken);

    /// <summary>
    /// Sets each configured account's password in Laraue.Apps.Identity and creates its Boards user (with a
    /// personal organization) if it's missing. Run on WebApiHost start; safe to repeat.
    /// </summary>
    Task SetUpConfiguredAccounts(CancellationToken cancellationToken);
}

public class PasswordAuthService(
    IOptions<PasswordAccountsOptions> options,
    DatabaseContext context,
    ICoreUserService coreUserService,
    UserIdentityService.UserIdentityServiceClient identityClient,
    IAuthService authService,
    ILogger<PasswordAuthService> logger)
    : IPasswordAuthService
{
    public async Task<string> Authenticate(PasswordAuthRequest request, CancellationToken cancellationToken)
    {
        // An account removed from config can't sign in any more, though Identity still knows its password.
        if (!options.Value.Contains(request.Email))
        {
            logger.LogWarning("Password sign-in refused for {Email}: not a configured account", request.Email);
            throw InvalidCredentials();
        }

        Guid globalUserId;
        try
        {
            var response = await identityClient.AuthenticateByPasswordAsync(
                new AuthenticateByPasswordRequest { Email = request.Email, Password = request.Password },
                cancellationToken: cancellationToken);
            globalUserId = Guid.Parse(response.UserId);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.Unauthenticated)
        {
            throw InvalidCredentials();
        }

        var user = await context.ActiveUsers()
            .Where(x => x.GlobalUserId == globalUserId)
            .Select(x => new { x.Id, x.TokenVersion })
            .FirstOrDefaultAsync(cancellationToken);

        if (user is null)
        {
            logger.LogWarning("Password sign-in refused for {Email}: no Boards user yet", request.Email);
            throw InvalidCredentials();
        }

        return authService.CreateUserToken(user.Id, user.TokenVersion);
    }

    public async Task SetUpConfiguredAccounts(CancellationToken cancellationToken)
    {
        foreach (var account in options.Value.Accounts)
        {
            var identity = await coreUserService.ResolvePasswordIdentity(
                account.Email,
                account.Password,
                cancellationToken);

            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            await coreUserService.CreateIfGlobalUserNotExists(account.Email, identity, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    private static UnauthorizedException InvalidCredentials() => new(ErrorMessages.InvalidEmailOrPassword);
}
