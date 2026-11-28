using System.Net;
using System.Net.Http.Json;
using Grpc.Core;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.WebApiHost.Controllers;
using Laraue.Apps.Boards.WebApiServices;
using Laraue.Apps.Identity.Internal.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Laraue.Apps.Boards.IntegrationTests;

[Collection("IntegrationTest")]
public class PasswordAuthControllerTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    // The account configured in the tests' appsettings.json.
    private const string Email = "review@laraue.test";
    private const string Password = "test-review-password";

    private readonly Proxy<PasswordAuthController> _controller = host.Controller<PasswordAuthController>();

    [Fact]
    public async Task SetUpConfiguredAccounts_ShouldCreateUserWithPersonalOrganization_WhenAccountIsNew()
    {
        using var testScope = host.CreateTestScope();

        await SetUpConfiguredAccounts();

        var user = await testScope.Database.Users.SingleAsync();
        Assert.Equal(host.PasswordAccountUserIds[Email], user.GlobalUserId);
        Assert.Null(user.TelegramId);
        Assert.Null(user.GoogleSubject);
        Assert.True(await testScope.Database.Organizations.AnyAsync(
            x => x.OwnerId == user.Id && x.Type == OrganizationType.Personal));
        IdentityClientMock.Verify(x => x.SetPasswordAccountAsync(
            It.Is<SetPasswordAccountRequest>(r => r.Email == Email && r.Password == Password),
            It.IsAny<Metadata>(),
            It.IsAny<DateTime?>(),
            It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task SetUpConfiguredAccounts_ShouldNotCreateUserAgain_WhenAccountIsAlreadySetUp()
    {
        using var testScope = host.CreateTestScope();

        await SetUpConfiguredAccounts();
        await SetUpConfiguredAccounts();

        Assert.Equal(1, await testScope.Database.Users.CountAsync());
        Assert.Equal(1, await testScope.Database.Organizations.CountAsync());
    }

    [Fact]
    public async Task Authenticate_ShouldReturnUserToken_WhenIdentityAcceptsPassword()
    {
        using var testScope = host.CreateTestScope();
        await SetUpConfiguredAccounts();
        AcceptPassword();

        var token = await _controller.Execute(x => x.Authenticate(
            new PasswordAuthRequest { Email = Email, Password = Password },
            default));

        Assert.False(string.IsNullOrEmpty(token));
    }

    [Fact]
    public async Task Authenticate_ShouldReturnUnauthorized_WhenIdentityRejectsPassword()
    {
        using var testScope = host.CreateTestScope();
        await SetUpConfiguredAccounts();
        AcceptPassword();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _controller.Execute(x => x.Authenticate(
            new PasswordAuthRequest { Email = Email, Password = "wrong-password" },
            default)));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
    }

    [Fact]
    public async Task Authenticate_ShouldReturnUnauthorizedWithoutAskingIdentity_WhenEmailIsNotConfigured()
    {
        using var testScope = host.CreateTestScope();
        IdentityClientMock.Invocations.Clear();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _controller.Execute(x => x.Authenticate(
            new PasswordAuthRequest { Email = "someone@laraue.test", Password = Password },
            default)));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
        IdentityClientMock.Verify(
            x => x.AuthenticateByPasswordAsync(
                It.IsAny<AuthenticateByPasswordRequest>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Authenticate_ShouldReturnUnauthorized_WhenAccountHasNoBoardsUserYet()
    {
        using var testScope = host.CreateTestScope();
        AcceptPassword();

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => _controller.Execute(x => x.Authenticate(
            new PasswordAuthRequest { Email = Email, Password = Password },
            default)));

        Assert.Equal(HttpStatusCode.Unauthorized, exception.StatusCode);
    }

    [Fact]
    public async Task Authenticate_ShouldReturnTooManyRequests_WhenLimitIsReached()
    {
        using var testScope = host.CreateTestScope();
        using var limitedHost = host.WithWebHostBuilder(
            builder => builder.ConfigureAppConfiguration(config => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["PasswordAccounts:SignInPermitsPerMinute"] = "1" })));
        using var client = limitedHost.CreateClient();
        var request = new PasswordAuthRequest { Email = "someone@laraue.test", Password = Password };

        var first = await client.PostAsJsonAsync("/api/user/auth-via-password", request);
        var second = await client.PostAsJsonAsync("/api/user/auth-via-password", request);

        Assert.Equal(HttpStatusCode.Unauthorized, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    private Mock<UserIdentityService.UserIdentityServiceClient> IdentityClientMock =>
        Mock.Get(host.Services.GetRequiredService<UserIdentityService.UserIdentityServiceClient>());

    private async Task SetUpConfiguredAccounts()
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider
            .GetRequiredService<IPasswordAuthService>()
            .SetUpConfiguredAccounts(default);
    }

    /// <summary>
    /// Identity accepts the configured account's password (and only that one) from now on.
    /// </summary>
    private void AcceptPassword()
    {
        IdentityClientMock
            .Setup(x => x.AuthenticateByPasswordAsync(
                It.Is<AuthenticateByPasswordRequest>(r => r.Email == Email && r.Password == Password),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => GrpcTestHelpers.AsyncUnaryCallOf(new AuthenticateByPasswordResponse
            {
                UserId = host.PasswordAccountUserIds.GetOrAdd(Email, _ => Guid.NewGuid()).ToString(),
            }));
    }
}
