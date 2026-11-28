using Laraue.Apps.Boards.Services.Storage;
using StorageService = Laraue.Apps.Storage.Internal.Contracts.StorageService;
using Grpc.Core;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Ai;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.Services.OAuth;
using Laraue.Apps.Boards.WebApiHost;
using Laraue.Apps.Boards.WebApiServices;
using Laraue.Apps.Feedback.Internal.Contracts;
using Laraue.Apps.Identity.Internal.Contracts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using OpenTelemetry.Exporter;
using User = Laraue.Apps.Boards.DataAccess.Models.User;

namespace Laraue.Apps.Boards.IntegrationTests.Infrastructure;

public class WebApiTestHost
    : WebApplicationFactory<Program>
{
    /// <summary>
    /// Shared for the whole test collection (see <see cref="WebApiTestHostScope"/>/IClassFixture
    /// usage) - re-<c>Setup</c> it at the start of each test rather than relying on state left by
    /// a previous test.
    /// </summary>
    public Mock<IAiContentSummarizer> AiContentSummarizerMock { get; } = new();

    /// <summary>
    /// Overrides the real gRPC-backed implementation, which would otherwise try to reach a live
    /// Billing service. Defaults to a random successful reservation - tests that care about the
    /// reserve/commit/cancel calls made should re-<c>Setup</c>/<c>Verify</c> it themselves.
    /// </summary>
    public Mock<IBillingTokenClient> BillingTokenClientMock { get; } = new();

    /// <summary>
    /// Same rationale as <see cref="BillingTokenClientMock"/> - overrides the real gRPC-backed
    /// implementation. Defaults to an unlimited subscription (both limits null) so existing tests
    /// that don't care about plan limits aren't tripped up by <see cref="IUsageLimitService"/>;
    /// tests asserting on plan/limit details should re-<c>Setup</c> it themselves.
    /// </summary>
    public Mock<IBillingSubscriptionClient> BillingSubscriptionClientMock { get; } = CreateDefaultSubscriptionClientMock();

    /// <summary>
    /// Same rationale as <see cref="BillingTokenClientMock"/> - overrides the real gRPC-backed
    /// implementation. No default setup: checkout tests <c>Setup</c> the address they expect.
    /// </summary>
    public Mock<IBillingPaymentClient> BillingPaymentClientMock { get; } = new();

    /// <summary>
    /// Overrides the real validator, which would check the token's signature against Google's
    /// public keys - tests can't mint a Google-signed token. No default setup: Google sign-in tests
    /// <c>Setup</c> it with the payload they need. <see cref="GoogleIdTokenValidator"/> itself is
    /// covered separately, constructed directly.
    /// </summary>
    public Mock<IGoogleIdTokenValidator> GoogleIdTokenValidatorMock { get; } = new();

    /// <summary>
    /// The global user id the Identity mock gives each password account (by lower-cased email).
    /// </summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, Guid> PasswordAccountUserIds { get; } = new();

    /// <summary>
    /// Overrides the real gRPC-backed client, which would otherwise try to reach a live
    /// Laraue.Apps.Feedback instance. Defaults to accepting every submission with id 1 - tests that
    /// check what was sent or how a failure is reported re-<c>Setup</c> it themselves.
    /// </summary>
    public Mock<FeedbackService.FeedbackServiceClient> FeedbackClientMock { get; } = CreateDefaultFeedbackClientMock();

    /// <summary>
    /// Stands in for Laraue.Apps.Storage: uploads are kept in memory, and their public URLs are served from it.
    /// </summary>
    public FakeStorageServiceClient StorageClient { get; } = new();

    /// <summary>
    /// The client documents OAuth fetches. Defaults to ChatGPT's (<see cref="OAuthTestClient"/>) and
    /// <see cref="OAuthClientMetadataError.UnknownClient"/> for anything else - tests of other answers re-<c>Setup</c>
    /// it themselves.
    /// </summary>
    public Mock<IOAuthClientMetadataFetcher> OAuthClientMetadataFetcherMock { get; } = CreateDefaultOAuthClientMetadataFetcherMock();

    private static Mock<IOAuthClientMetadataFetcher> CreateDefaultOAuthClientMetadataFetcherMock()
    {
        var mock = new Mock<IOAuthClientMetadataFetcher>();
        mock.Setup(x => x.Fetch(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OAuthClientMetadataResult.Fail(OAuthClientMetadataError.UnknownClient));
        mock.Setup(x => x.Fetch(OAuthTestClient.ClientId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(OAuthClientMetadataResult.Ok(OAuthTestClient.Metadata));

        return mock;
    }

    private static Mock<FeedbackService.FeedbackServiceClient> CreateDefaultFeedbackClientMock()
    {
        var mock = new Mock<FeedbackService.FeedbackServiceClient>();
        mock
            .Setup(x => x.SubmitFeedbackAsync(
                It.IsAny<SubmitFeedbackRequest>(),
                It.IsAny<Metadata>(),
                It.IsAny<DateTime?>(),
                It.IsAny<CancellationToken>()))
            .Returns(GrpcTestHelpers.AsyncUnaryCallOf(new SubmitFeedbackResponse { FeedbackId = 1 }));

        return mock;
    }

    private static Mock<IBillingSubscriptionClient> CreateDefaultSubscriptionClientMock()
    {
        var mock = new Mock<IBillingSubscriptionClient>();
        var unlimited = new ActiveSubscriptionInfo { Code = "test", IsPersonal = true, StorageQuotaBytes = 1L << 40, IncludedTokensCount = 2_500_000, LimitPeriodStartedAt = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) };

        mock.Setup(x => x.GetActiveSubscriptionAsync(It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unlimited);
        mock.Setup(x => x.GetActivePersonalSubscriptionAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unlimited);
        mock.Setup(x => x.GetTariffNameAsync(It.IsAny<long>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(unlimited.Code);

        return mock;
    }

    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureHostConfiguration(config =>
        {
            config.AddJsonFile("appsettings.json", optional: true);
        });

        builder.ConfigureServices(services =>
        {
            services.AddSingleton(TelegramBotClientMockFactory.GetInstance());

            // It would create users while tests clean the database; tests that need the accounts set them up
            // themselves (PasswordAuthControllerTests).
            services.Remove(services.Single(x => x.ImplementationType == typeof(PasswordAccountsSetUpService)));
            services.AddSingleton(AiContentSummarizerMock.Object);

            // Overrides the real gRPC-backed client, which would otherwise try to reach a live
            // Laraue.Apps.Identity instance. Always resolves to a fresh global id - tests that care
            // about the returned id should re-Setup it (via Mock.Get on the resolved instance).
            var identityClientMock = new Mock<UserIdentityService.UserIdentityServiceClient>();
            identityClientMock
                .Setup(x => x.GetUserProfileAsync(
                    It.IsAny<GetUserProfileRequest>(),
                    It.IsAny<Metadata>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((GetUserProfileRequest request, Metadata? _, DateTime? _, CancellationToken _) =>
                    GrpcTestHelpers.AsyncUnaryCallOf(TestUsers.GetIdentityProfile(request.UserId)));
            identityClientMock
                .Setup(x => x.UpdateUserProfileAsync(
                    It.IsAny<UpdateUserProfileRequest>(),
                    It.IsAny<Metadata>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((UpdateUserProfileRequest request, Metadata? _, DateTime? _, CancellationToken _) =>
                    GrpcTestHelpers.AsyncUnaryCallOf(TestUsers.UpdateIdentityProfile(request)));
            identityClientMock
                .Setup(x => x.CreateUserIfNotExistsAsync(
                    It.IsAny<CreateUserIfNotExistsRequest>(),
                    It.IsAny<Metadata>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((CreateUserIfNotExistsRequest request, Metadata? _, DateTime? _, CancellationToken _) =>
                    GrpcTestHelpers.CreatedUser(request.HasSource ? request.Source : null));
            identityClientMock
                .Setup(x => x.CreateUserIfNotExistsByGoogleAsync(
                    It.IsAny<CreateUserIfNotExistsByGoogleRequest>(),
                    It.IsAny<Metadata>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((CreateUserIfNotExistsByGoogleRequest request, Metadata? _, DateTime? _, CancellationToken _) =>
                    GrpcTestHelpers.CreatedUser(request.HasSource ? request.Source : null));
            identityClientMock
                .Setup(x => x.LinkTelegramAccountAsync(
                    It.IsAny<LinkTelegramAccountRequest>(),
                    It.IsAny<Metadata>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((LinkTelegramAccountRequest _, Metadata? _, DateTime? _, CancellationToken _) =>
                    GrpcTestHelpers.AsyncUnaryCallOf(new LinkAccountResponse { Result = LinkAccountResult.Linked }));
            identityClientMock
                .Setup(x => x.LinkGoogleAccountAsync(
                    It.IsAny<LinkGoogleAccountRequest>(),
                    It.IsAny<Metadata>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((LinkGoogleAccountRequest _, Metadata? _, DateTime? _, CancellationToken _) =>
                    GrpcTestHelpers.AsyncUnaryCallOf(new LinkAccountResponse { Result = LinkAccountResult.Linked }));
            // Password accounts: one global id per email, so setting the same account twice finds the same user.
            // Sign-in fails by default; tests that sign in set it up (PasswordAuthControllerTests).
            identityClientMock
                .Setup(x => x.SetPasswordAccountAsync(
                    It.IsAny<SetPasswordAccountRequest>(),
                    It.IsAny<Metadata>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((SetPasswordAccountRequest request, Metadata? _, DateTime? _, CancellationToken _) =>
                    GrpcTestHelpers.AsyncUnaryCallOf(new CreateUserIfNotExistsResponse
                    {
                        UserId = PasswordAccountUserIds.GetOrAdd(request.Email.ToLowerInvariant(), _ => Guid.NewGuid()).ToString(),
                    }));
            identityClientMock
                .Setup(x => x.AuthenticateByPasswordAsync(
                    It.IsAny<AuthenticateByPasswordRequest>(),
                    It.IsAny<Metadata>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<CancellationToken>()))
                .Throws(new RpcException(new global::Grpc.Core.Status(StatusCode.Unauthenticated, "Invalid email or password.")));
            services.AddSingleton(identityClientMock.Object);

            services.AddSingleton(BillingTokenClientMock.Object);
            services.AddSingleton(BillingSubscriptionClientMock.Object);
            services.AddSingleton(BillingPaymentClientMock.Object);
            services.AddSingleton(FeedbackClientMock.Object);
            services.AddSingleton(GoogleIdTokenValidatorMock.Object);
            services.AddSingleton(OAuthClientMetadataFetcherMock.Object);

            // Overrides the default (unnamed) IHttpClientFactory client's primary handler, so
            // CoreFilesService.GetFileContent's Telegram-download fallback (a raw, unnamed
            // httpClientFactory.CreateClient().GetByteArrayAsync(...) call - not something the
            // ITelegramBotClient mock above can intercept) returns fixed bytes instead of making
            // a real network request in tests.
            services.AddHttpClient(Options.DefaultName)
                .ConfigurePrimaryHttpMessageHandler(() => new FakeTelegramFileHttpMessageHandler());

            services.AddSingleton<StorageService.StorageServiceClient>(StorageClient);
            services.AddHttpClient(StorageFilesService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new FakeStorageHttpHandler(StorageClient));
        });

        // The exporter serves a cached scrape for 300 ms by default; a test scraping right after another
        // would read stale numbers.
        builder.ConfigureServices(services => services.Configure<PrometheusAspNetCoreOptions>(
            options => options.ScrapeResponseCacheDurationMilliseconds = 0));

        return base.CreateHost(builder);
    }

    public Proxy<TController> Controller<TController>() where TController : ControllerBase
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
        
        return new Proxy<TController>(client, Services);
    }

    public WebApiTestHostScope CreateTestScope()
    {
        var scope = Services.CreateScope();
        
        return new WebApiTestHostScope(scope);
    }
}

public class WebApiTestHostScope : IDisposable
{
    private readonly IServiceScope _scope;
    public DatabaseContext Database => _scope.ServiceProvider.GetRequiredService<DatabaseContext>();
    private long _lastTelegramId;
    
    public IServiceProvider Services => _scope.ServiceProvider;

    public WebApiTestHostScope(IServiceScope scope)
    {
        _scope = scope;
        Database.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        Database.CleanDatabase();
    }

    public void Dispose()
    {
        _scope.Dispose();
    }
    
    public async Task<Guid> CreateUser(Action<TestUser>? setupUser = null)
    {
        var testUser = new TestUser
        {
            TelegramId = ++_lastTelegramId,
        };

        setupUser?.Invoke(testUser);

        var user = new User
        {
            TelegramId = testUser.TelegramId,
            GlobalUserId = Guid.NewGuid(),
        };

        Database.Users.Add(user);
        TestUsers.Register(user.Id, user.GlobalUserId, testUser);

        await Database.SaveChangesAsync();
        
        return user.Id;
    }

    public Task<Organization> InitializePersonalOrganization(Guid userId, Action<OrganizationInitializer>? setupInitializer = null)
    {
        return InitializeOrganization(userId, (initializer) =>
        {
            initializer.SetIsPersonal(true);
            setupInitializer?.Invoke(initializer);
        });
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
}