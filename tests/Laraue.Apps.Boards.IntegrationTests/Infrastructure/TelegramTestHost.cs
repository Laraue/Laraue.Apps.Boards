using System.Collections.Concurrent;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services;
using Laraue.Core.DataAccess.Linq2DB.Extensions;
using Laraue.Telegram.NET.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Telegram.Bot.Requests;
using Telegram.Bot.Types;
using TelegramUser = Telegram.Bot.Types.User;

namespace Laraue.Apps.Boards.IntegrationTests.Infrastructure;

/// <param name="fileContents">
/// What downloading a Telegram file gives, by its file id - shared with the services' fake download handler
/// (<see cref="FakeTelegramFileContentHttpMessageHandler"/>).
/// </param>
/// <param name="downloadedFileIds">The file ids the fake download handler was asked for, in order.</param>
public class AppTelegramTestHost(
    IServiceCollection serviceCollection,
    Dictionary<string, byte[]> fileContents,
    ConcurrentQueue<string> downloadedFileIds)
    : TelegramTestHost<Guid>(serviceCollection, TelegramBotClientMockFactory.GetInstance(fileContents))
{
    /// <summary>
    /// What downloading a Telegram file gives, by its file id - add a document's content before sending it.
    /// </summary>
    public Dictionary<string, byte[]> FileContents { get; } = fileContents;

    /// <summary>
    /// The Telegram file ids whose content was downloaded, in order - e.g. to check a document's type.
    /// </summary>
    public IReadOnlyCollection<string> DownloadedFileIds => downloadedFileIds;

    // Tests take scopes for a look at the database and rarely dispose them; each keeps its DbContext's connection
    // checked out, and the suite ran Postgres out of connections. The host disposes them with itself.
    private readonly ConcurrentBag<IDisposable> _scopes = [];

    /// <summary>
    /// A scope of the host's services, disposed together with the host.
    /// </summary>
    public new IServiceScope CreateScope()
    {
        var scope = base.CreateScope();
        _scopes.Add(scope);

        return scope;
    }

    protected override void BeforeFirstRequest()
    {
        TestServer.Services.UseLinq2Db();

        using var scope = CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        dbContext.Database.Migrate();

        dbContext.CleanDatabase();
    }

    /// <summary>
    /// Sends a callback-query update simulating a button tap and returns the resulting
    /// message edit, so multi-step callback flows (e.g. the /link wizard) can be driven
    /// call-by-call in a test.
    /// </summary>
    public async Task<EditMessageTextRequest> SendCallbackAsync(
        TelegramUser user,
        Chat chat,
        int messageId,
        string data)
    {
        await SendUpdateAsync(new Update
        {
            CallbackQuery = new CallbackQuery
            {
                Id = Guid.NewGuid().ToString(),
                From = user,
                Message = new Message { Id = messageId, Chat = chat },
                Data = data,
            }
        });

        return Requests().Last<EditMessageTextRequest>();
    }

    public AppTelegramTestHostScope CreateTestScope()
    {
        var scope = new AppTelegramTestHostScope(base.CreateScope());
        _scopes.Add(scope);

        return scope;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var scope in _scopes)
                scope.Dispose();
        }

        base.Dispose(disposing);
    }

    public class AppTelegramTestHostScope : IDisposable
    {
        private readonly IServiceScope _scope;
        private long _lastTelegramId;
        public DatabaseContext Database => _scope.ServiceProvider.GetRequiredService<DatabaseContext>();

        public IServiceProvider Services => _scope.ServiceProvider;

        public AppTelegramTestHostScope(IServiceScope scope)
        {
            _scope = scope;
            Database.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            Database.CleanDatabase();
        }
        
        public async Task<Guid> CreateUser(Action<TestUser>? setupUser = null)
        {
            var testUser = new TestUser
            {
                TelegramId = ++_lastTelegramId,
            };

            setupUser?.Invoke(testUser);

            var user = new DataAccess.Models.User
            {
                TelegramId = testUser.TelegramId,
                GlobalUserId = Guid.NewGuid(),
            };

            Database.Users.Add(user);
            TestUsers.Register(user.Id, user.GlobalUserId, testUser);
        
            await Database.SaveChangesAsync();
        
            return user.Id;
        }
        
        public Task<Organization> InitializeOrganization(Guid userId, Action<OrganizationInitializer>? setupInitializer = null)
        {
            var initializer = ActivatorUtilities.CreateInstance<OrganizationInitializer>(_scope.ServiceProvider, userId);
        
            initializer
                .WithName("New Org")
                .SetIsPersonal(false)
                .WithTimestamp(DateTime.UtcNow);

            setupInitializer?.Invoke(initializer);
        
            return initializer.Initialize();
        }

        public void Dispose()
        {
            _scope.Dispose();
        }
    }
}