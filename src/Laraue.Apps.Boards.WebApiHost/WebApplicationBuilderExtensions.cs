using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.WebApiServices;
using Laraue.Apps.Boards.WebApiServices.Metrics;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.DateTime.Services.Impl;
using Laraue.Core.Exceptions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Laraue.Apps.Boards.WebApiHost.Controllers;
using Microsoft.AspNetCore.RateLimiting;
using Telegram.Bot;
using Laraue.Apps.Boards.Services.History;
using Laraue.Apps.Boards.Services.Backlog;
using Laraue.Apps.Boards.Services.Links;
using Laraue.Apps.Boards.Services.Sources;

using Laraue.Apps.Boards.WebApiServices.OAuth;

namespace Laraue.Apps.Boards.WebApiHost;

public static class WebApplicationBuilderExtensions
{
    extension(WebApplicationBuilder builder)
    {
        public WebApplicationBuilder AddApplicationServices()
        {
            builder
                .AddCoreServices()
                .AddAiContentSummarizer()
                .AddFeedbackClient()
                .AddStorageClient();
            builder.AddValidatedOptions<AgentSignInOptions>(nameof(AgentSignInOptions));
            // OAuth for MCP clients (BRD-362): the client allowlist and the server's own addresses share one section.
            builder.AddOAuthClientMetadataFetcher();
            builder.AddValidatedOptions<OAuthServerOptions>("OAuth");
            // The web app URL, for the "Open board" button of the bot's welcome; the same section as in
            // TelegramHost and McpHost.
            builder.AddValidatedOptions<WebAppOptions>("AppOptions");
            builder.AddValidatedOptions<BoardsMetricsOptions>(
                "BoardsMetrics",
                o => o.IsValid(),
                "BoardsMetrics:InternalGlobalUserIds must be comma-separated global user ids (Guids).");
            builder.Services.AddHttpClient();

            // App review accounts that sign in with a password (BRD-383). The limit is for the whole host: behind the
            // proxy every request comes from the same address.
            builder.AddValidatedOptions<DemoAccountsOptions>("DemoAccounts");
            builder.Services.AddRateLimiter(options => options.RejectionStatusCode = StatusCodes.Status429TooManyRequests);
            builder.Services
                .AddOptions<RateLimiterOptions>()
                .Configure<IOptions<DemoAccountsOptions>>((options, demoAccounts) => options.AddFixedWindowLimiter(
                    PasswordAuthController.RateLimitPolicy,
                    limiter =>
                    {
                        limiter.PermitLimit = demoAccounts.Value.SignInPermitsPerMinute;
                        limiter.Window = TimeSpan.FromMinutes(1);
                        limiter.QueueLimit = 0;
                    }));

            builder.Services
                .AddScoped<ITelegramAuthService, TelegramAuthService>()
                .AddScoped<IGoogleAuthService, GoogleAuthService>()
                .AddScoped<IPasswordAuthService, PasswordAuthService>()
                .AddHostedService<DemoAccountsSetUpService>()
                .AddScoped<IConnectedAccountsService, ConnectedAccountsService>()
                .AddScoped<IBotWelcomeService, BotWelcomeService>()
                .AddSingleton<IGoogleIdTokenValidator, GoogleIdTokenValidator>()
                .AddSingleton<ITelegramBotClient, TelegramBotClient>(
                    sp => new TelegramBotClient(sp.GetRequiredService<IOptions<TelegramOptions>>().Value.GetRequiredToken()));

            // The database-backed gauges (issues, epics, organizations, retros, active users) come from this host only.
            builder.Services.AddBoardsStateMetrics();

            // Confirms and deletes queued for Laraue.Apps.Storage are sent from this host only.
            builder.Services
                .AddSingleton<Laraue.Apps.Boards.WebApiServices.Storage.StorageReferenceOperationsSender>()
                .AddHostedService(sp => sp.GetRequiredService<Laraue.Apps.Boards.WebApiServices.Storage.StorageReferenceOperationsSender>());

            builder.Services
                .AddScoped<IIssuesService, IssuesService>()
                .AddScoped<IIssueLinksService, IssueLinksService>()
                .AddScoped<IIssueLinksReader, IssueLinksReader>()
                .AddScoped<IIssueSourceReader, IssueSourceReader>()
                .AddScoped<IBacklogStatusReader, BacklogStatusReader>()
                .AddScoped<IOrganizationHistoryService, OrganizationHistoryService>()
                .AddScoped<IOrganizationHistoryReader, OrganizationHistoryReader>()
                .AddScoped<IEpicsService, EpicsService>()
                .AddScoped<IStatusesService, StatusesService>()
                .AddScoped<IUserService, UserService>()
                .AddScoped<IUserOnboardingService, UserOnboardingService>()
                .AddScoped<ISpacesService, SpacesService>()
                .AddScoped<IAttributeSettingsService, AttributeSettingsService>()
                .AddScoped<IOrganizationsService, OrganizationsService>()
                .AddScoped<IAdminOrganizationsService, AdminOrganizationsService>()
                .AddScoped<IBillingService, BillingService>()
                .AddScoped<IMovementService, MovementService>()
                .AddScoped<IApiKeysService, ApiKeysService>()
                .AddScoped<IAgentSignInService, AgentSignInService>()
                .AddScoped<IOAuthService, OAuthService>()
                .AddScoped<IAgentRunsService, AgentRunsService>()
                .AddScoped<IUserFeedbackService, UserFeedbackService>();

            builder.Services
                .AddSingleton<IDateTimeProvider, DateTimeProvider>()
                .AddScoped<ExceptionHandleMiddleware>();
            
            builder.Services
                .AddControllers(options => options.Filters.Add<PaginationLimitsFilter>())
                .AddJsonOptions(options =>
                {
                    options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
                    // Numbers only as numbers, so OpenAPI describes them as numbers, not "integer | string".
                    options.JsonSerializerOptions.NumberHandling = JsonNumberHandling.Strict;
                });
            builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options =>
            {
                options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
                options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
            });

            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddOpenApi();

            return builder;
        }
        
        public WebApplicationBuilder AddAuthentication()
        {
            var stringKey = builder.Configuration["Auth:Key"] ?? throw new InvalidOperationException("Auth:Key is required.");
            var symmetricSecurityKey = AuthService.GetSymmetricSecurityKey(stringKey);

            builder.AddValidatedOptions<AuthOptions>("Auth");
            builder.AddValidatedOptions<GoogleAuthOptions>("GoogleAuth");
            
            builder.Services.AddSingleton<IAuthService, AuthService>();
            builder.Services.AddScoped<ITokenVersionService, TokenVersionService>();
            builder.Services.AddSingleton<ITokenVersionCache, MemoryTokenVersionCache>();
            builder.Services
                .AddAuthentication()
                .AddJwtBearer(AuthSchemas.User, options =>
                {
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = AuthService.Issuer,
                        ValidateAudience = true,
                        ValidAudience = AuthService.UserAudience,
                        IssuerSigningKey = symmetricSecurityKey,
                        ValidateIssuerSigningKey = true,
                        ValidateLifetime = false,
                    };
                    ConfigureEvents(options, AuthCookies.User);
                })
                .AddJwtBearer(AuthSchemas.Organization, options =>
                {
                    options.TokenValidationParameters = new TokenValidationParameters
                    {
                        ValidateIssuer = true,
                        ValidIssuer = AuthService.Issuer,
                        ValidateAudience = true,
                        ValidAudience = AuthService.OrganizationAudience,
                        IssuerSigningKey = symmetricSecurityKey,
                        ValidateIssuerSigningKey = true,
                        ValidateLifetime = false,
                    };
                    ConfigureEvents(options, AuthCookies.Organization);
                });

            return builder;
        }
    }

    /// <summary>
    /// Reads the token from <paramref name="cookie"/> when there's no Authorization header, and rejects a
    /// token whose version is stale (<see cref="TokenVersionValidation"/>).
    /// </summary>
    private static void ConfigureEvents(Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions options, string cookie)
    {
        options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                if (!context.Request.Headers.ContainsKey("Authorization"))
                {
                    context.Token = context.Request.Cookies[cookie];
                }

                return Task.CompletedTask;
            },
            OnTokenValidated = TokenVersionValidation.OnTokenValidated,
        };
    }
}
