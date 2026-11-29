using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Laraue.Apps.Boards.WebApiServices;

/// <summary>
/// Sets up the configured app review accounts once per start (BRD-383, see
/// <see cref="IPasswordAuthService.SetUpConfiguredAccounts"/>). WebApiHost only. A failure is logged, not retried:
/// the host keeps running without the accounts, and the next start tries again.
/// </summary>
public sealed class PasswordAccountsSetUpService(
    IServiceScopeFactory scopeFactory,
    IHostApplicationLifetime lifetime,
    ILogger<PasswordAccountsSetUpService> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // After every hosted service has started, so the meter provider listens before BoardsMetrics is created
        // (it records its zero series once, when created).
        var started = new TaskCompletionSource();
        using var _ = lifetime.ApplicationStarted.Register(started.SetResult);

        try
        {
            await started.Task.WaitAsync(stoppingToken);

            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider
                .GetRequiredService<IPasswordAuthService>()
                .SetUpConfiguredAccounts(stoppingToken);
        }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(e, "Couldn't set up the password accounts");
        }
    }
}
