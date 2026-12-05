using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.McpHost.Services;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Auth;
using Laraue.Apps.Boards.Services.History;
using Laraue.Apps.Boards.Services.Backlog;
using Laraue.Apps.Boards.Services.Links;
using Laraue.Apps.Boards.Services.Sources;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Protocol;
using Laraue.Apps.Boards.Services.Metrics;
using OpenTelemetry.Metrics;
using Telegram.Bot;

namespace Laraue.Apps.Boards.McpHost;

public sealed class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        const string dbConnectionStringName = "Postgre";

        // No JWT scheme here - this host is machine-to-machine only (an MCP client authenticates
        // with a long-lived API key, never a browser session), so ApiKey authenticates every request.
        // A refused request is challenged by the SDK's MCP scheme instead (BRD-362): a 401 whose
        // WWW-Authenticate points at this server's protected resource metadata, which the same scheme
        // serves, so an OAuth client finds the authorization server and signs in.
        builder.Services
            .AddAuthentication(options =>
            {
                options.DefaultScheme = AuthSchemas.ApiKey;
                options.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
            })
            .AddApiKeyAuthentication()
            .AddMcp();
        builder.AddValidatedOptions<McpOAuthOptions>("OAuth");
        builder.Services
            .AddOptions<McpAuthenticationOptions>(McpAuthenticationDefaults.AuthenticationScheme)
            .Configure<IOptions<ServerCardOptions>, IOptions<McpOAuthOptions>>(McpOAuthOptions.Configure);
        builder.Services.AddAuthorization();

        // AddCoreServices() registers ICoreFilesService, which depends on ITelegramBotClient (file
        // attachments are downloaded through Telegram regardless of which host asks for them) - the
        // client is built from TelegramOptions, which AddCoreServices() binds and validates. Same
        // registration WebApiHost's own AddApplicationServices() already does.
        builder.Services.AddSingleton<ITelegramBotClient, TelegramBotClient>(
            sp => new TelegramBotClient(sp.GetRequiredService<IOptions<TelegramOptions>>().Value.GetRequiredToken()));

        builder
            .AddCoreServices()
            .AddStorageClient()
            .AddDatabaseServices(dbConnectionStringName);

        builder.Services.AddScoped<IIssueMcpService, IssueMcpService>();

        // For each issue's web app link (get_issue/list_issues' url).
        builder.AddValidatedOptions<WebAppOptions>("AppOptions");
        builder.Services.AddSingleton<IIssueUrlBuilder, IssueUrlBuilder>();
        builder.Services.AddScoped<IOrganizationHistoryReader, OrganizationHistoryReader>();
        builder.Services.AddScoped<IIssueLinksReader, IssueLinksReader>();
        builder.Services.AddScoped<IIssueSourceReader, IssueSourceReader>();
        builder.Services.AddScoped<IBacklogStatusReader, BacklogStatusReader>();

        builder.Services.AddControllers();
        builder.AddValidatedOptions<ServerCardOptions>("ServerCard");

        // There are no resources here. Clients such as Codex list them without checking the server's capabilities, and
        // without these handlers every such call is refused and logged as a failed request (BRD-406).
        builder.Services
            .AddMcpServer(options => options.ServerInstructions = McpServerInstructions.Text)
            .WithHttpTransport()
            .WithToolsFromAssembly()
            .WithListResourcesHandler((_, _) => ValueTask.FromResult(new ListResourcesResult()))
            .WithListResourceTemplatesHandler((_, _) => ValueTask.FromResult(new ListResourceTemplatesResult()))
            .WithRequestFilters(filters => filters.AddCallToolFilter(McpToolCallFilter.Create));
        builder.Services.AddSingleton<McpToolMetrics>();

        // Tools resolve the caller's OrganizationAuthData off the current request's
        // ClaimsPrincipal (see IssueTools.GetAuthData) the same way a controller does.
        builder.Services.AddHttpContextAccessor();

        builder.Services.AddHealthChecks();

        // nginx terminates TLS and passes X-Forwarded-Proto. The SDK's MCP scheme serves the protected resource
        // metadata only to a request whose scheme matches its https URL, so the original scheme must be restored.
        // Only the scheme is taken, and from any address: this host is reachable only through nginx, inside the
        // Docker network.
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
        });

        builder.Services
            .AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddMeter(McpToolMetrics.SdkMeterName, McpToolMetrics.MeterName, BoardsMetrics.MeterName)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddPrometheusExporter());

        var app = builder.Build();

        app.UseForwardedHeaders();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapMcp("/mcp").RequireAuthorization();
        app.MapPrometheusScrapingEndpoint("/_metrics");
        app.MapControllers();

        using (var scope = app.Services.CreateScope())
        {
            await using var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            await db.Database.MigrateAsync();
        }

        app.MapHealthChecks("/_health");

        await app.RunAsync();
    }
}
