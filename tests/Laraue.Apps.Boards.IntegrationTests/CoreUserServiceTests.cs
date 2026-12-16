using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.IntegrationTests.Infrastructure;
using Laraue.Apps.Boards.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Laraue.Apps.Boards.IntegrationTests;

[Collection("IntegrationTest")]
public class CoreUserServiceTests(WebApiTestHost host) : IClassFixture<WebApiTestHost>
{
    [Fact]
    public async Task CreateIfTelegramIdNotExists_ShouldCreateOneUser_WhenCalledConcurrentlyForOneTelegramId()
    {
        // Its own scope each, as two chats of one new user processed at once: separate connections.
        var scopes = Enumerable.Range(0, 5).Select(_ => host.CreateTestScope()).ToList();
        var profile = new TelegramUserProfile(7_000_001, "parallel", "Parallel", null, "en");

        try
        {
            var userIds = await Task.WhenAll(scopes.Select(scope => Task.Run(() => scope.Services
                .GetRequiredService<ICoreUserService>()
                .SignUpAsync(scope.Database, profile, SignUpVia.Bot))));

            var userId = Assert.Single(userIds.Distinct());
            Assert.Equal(1, await scopes[0].Database.Users.CountAsync(x => x.TelegramId == 7_000_001));
            Assert.Equal(1, await scopes[0].Database.Organizations.CountAsync(x => x.OwnerId == userId));
        }
        finally
        {
            scopes.ForEach(scope => scope.Dispose());
        }
    }

    [Fact]
    public async Task CreateIfGoogleSubjectNotExists_ShouldCreateGoogleOnlyUser_WhenGoogleSubjectIsNew()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();

        var userId = await service.SignUpAsync(
            testScope.Database,
            new GoogleUserProfile("google-1", "john.smith@example.com", "John Smith", "John", "Smith", "en"));

        var user = await testScope.Database.Users.SingleAsync(x => x.Id == userId);
        Assert.Equal("google-1", user.GoogleSubject);
        Assert.Null(user.TelegramId);
        Assert.NotEqual(Guid.Empty, user.GlobalUserId);
    }

    [Fact]
    public async Task CreateIfGoogleSubjectNotExists_ShouldCreatePersonalOrganizationFromEmail_WhenGoogleSubjectIsNew()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();

        var userId = await service.SignUpAsync(
            testScope.Database,
            new GoogleUserProfile("google-2", "John.Smith+boards@example.com", "John Smith", "John", "Smith", "ru"));

        var organization = await testScope.Database.Organizations.SingleAsync(x => x.OwnerId == userId);
        Assert.Equal(OrganizationType.Personal, organization.Type);
        Assert.Equal("johnsmithboards", organization.Slug);
        Assert.Equal("Личное", organization.Name);
    }

    [Fact]
    public async Task CreateIfGoogleSubjectNotExists_ShouldNotLinkTelegramChat_WhenUserIsGoogleOnly()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();

        var userId = await service.SignUpAsync(
            testScope.Database,
            new GoogleUserProfile("google-4", "user@example.com", "User", "User", null, "en"));

        Assert.False(await testScope.Database.LinkedTelegramChats.AnyAsync(x => x.OwnerId == userId));
    }

    [Fact]
    public async Task CreateIfGoogleSubjectNotExists_ShouldShowOwnerByIdentityProfile_WhenGoogleSubjectIsNew()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();

        var userId = await service.SignUpAsync(
            testScope.Database,
            new GoogleUserProfile("google-5", "jane@example.com", null, null, null, null));

        // The name comes from Laraue.Apps.Identity (mocked: an unregistered user is "Test User").
        var member = await testScope.Database.OrganizationUsers.SingleAsync(x => x.UserId == userId);
        Assert.Equal("Test User", member.DisplayName);
        Assert.Equal("TU", member.Initials);
        Assert.Contains(member.Color, Palette.Colors);
    }

    [Fact]
    public async Task CreateIfGoogleSubjectNotExists_ShouldReturnExistingUser_WhenCalledTwiceForSameGoogleSubject()
    {
        using var testScope = host.CreateTestScope();
        var service = testScope.Services.GetRequiredService<ICoreUserService>();
        var profile = new GoogleUserProfile("google-6", "user@example.com", "User", "User", null, "en");

        var firstId = await service.SignUpAsync(testScope.Database, profile);
        var secondId = await service.SignUpAsync(testScope.Database, profile);

        Assert.Equal(firstId, secondId);
        Assert.Equal(1, await testScope.Database.Users.CountAsync(x => x.GoogleSubject == "google-6"));
        Assert.Equal(1, await testScope.Database.Organizations.CountAsync(x => x.OwnerId == firstId));
    }
}
