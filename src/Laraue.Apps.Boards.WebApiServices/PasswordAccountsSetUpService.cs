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
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Wait until every hosted service has started, the meter provider included: BoardsMetrics (created on the way)
        // records its zero series only once, when created, and they'd be lost before the provider listens.
        if (!await WaitForStartAsync(stoppingToken))
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(Timeout);

        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider
                .GetRequiredService<IPasswordAuthService>()
                .SetUpConfiguredAccounts(timeout.Token);
        }
        catch (Exception e) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogError(e, "Couldn't set up the password accounts");
        }
    }

    private async Task<bool> WaitForStartAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var onStarted = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await using var onStopping = stoppingToken.Register(() => started.TrySetCanceled(stoppingToken));

        try
        {
            await started.Task;
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
