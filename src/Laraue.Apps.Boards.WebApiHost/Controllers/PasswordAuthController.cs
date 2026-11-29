using Laraue.Apps.Boards.WebApiServices;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Laraue.Apps.Boards.WebApiHost.Controllers;

/// <summary>
/// Email/password sign-in for the configured app review accounts (BRD-383). There's no sign-up here.
/// </summary>
[ApiController]
[Route("/api/user")]
public class PasswordAuthController(
    IPasswordAuthService authService,
    IWebHostEnvironment environment)
    : ControllerBase
{
    public const string RateLimitPolicy = "password-sign-in";

    [HttpPost("auth-via-password")]
    [EnableRateLimiting(RateLimitPolicy)]
    public async Task<string> Authenticate(
        [FromBody] PasswordAuthRequest request,
        CancellationToken cancellationToken)
    {
        var token = await authService.Authenticate(request, cancellationToken);
        AuthCookies.Append(Response, AuthCookies.User, token, environment);
        return token;
    }
}
