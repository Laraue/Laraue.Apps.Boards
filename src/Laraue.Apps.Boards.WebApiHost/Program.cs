using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.Services;
using Laraue.Core.DataAccess.Linq2DB.Extensions;
using Laraue.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Laraue.Apps.Boards.Services.Metrics;
using OpenTelemetry.Metrics;
using Scalar.AspNetCore;

namespace Laraue.Apps.Boards.WebApiHost;

public sealed class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        const string dbConnectionStringName = "Postgre";

        builder.Services.AddAuthorization();

        builder
            .AddAuthentication()
            .AddApplicationServices()
            .AddDatabaseServices(dbConnectionStringName);

        builder.Services.AddHealthChecks();

        builder.Services
            .AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddMeter(BoardsMetrics.MeterName)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddPrometheusExporter());

        var app = builder.Build();

        var origins = builder
            .Configuration
            .GetSection("Cors:Hosts")
            .Get<string[]>();

        if (origins is not null)
        {
            app.UseCors(corsPolicyBuilder =>
                corsPolicyBuilder.WithOrigins(origins)
                    .AllowCredentials()
                    .AllowAnyMethod()
                    .AllowAnyHeader());
        }

        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapControllers();
        app.Services.UseLinq2Db();
        app.UseMiddleware<ExceptionHandleMiddleware>();

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
            app.MapScalarApiReference(options =>
            {
                options
                    .WithTitle("Laraue Boards API")
                    .WithTheme(ScalarTheme.Purple)
                    .WithDefaultHttpClient(ScalarTarget.JavaScript, ScalarClient.Axios);
            });
        }

        using (var scope = app.Services.CreateScope())
        {
            await using var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            await db.Database.MigrateAsync();
        }

        await SetUpPasswordAccounts(app);

        app.MapHealthChecks("/_health");
        app.MapPrometheusScrapingEndpoint("/_metrics");
        await app.RunAsync();
    }

    /// <summary>
    /// Sets the configured app review accounts' passwords in Laraue.Apps.Identity (BRD-383). A failure is logged, not
    /// thrown: Boards starts without them, and the next start tries again.
    /// </summary>
    private static async Task SetUpPasswordAccounts(WebApplication app)
    {
        // This runs before the host starts its meter provider, and BoardsMetrics (created on the way) records its zero
        // series only once, when created - so build the provider first, or those series are lost.
        app.Services.GetService<MeterProvider>();

        using var scope = app.Services.CreateScope();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        try
        {
            await scope.ServiceProvider
                .GetRequiredService<Laraue.Apps.Boards.WebApiServices.IPasswordAuthService>()
                .SetUpConfiguredAccounts(timeout.Token);
        }
        catch (Exception e)
        {
            app.Logger.LogError(e, "Couldn't set up the password accounts");
        }
    }
}