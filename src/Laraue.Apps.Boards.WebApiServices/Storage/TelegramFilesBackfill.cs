using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.Services.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Laraue.Apps.Boards.WebApiServices.Storage;

/// <summary>
/// Brings the attachments saved before BRD-413 to the standard flow, a batch at a time, every <see cref="Interval"/>:
/// first deletes the attachments of issues that were deleted without it (so their quota is returned), then moves the
/// files that are still only in Telegram to Laraue.Apps.Storage (<see cref="ITelegramFilesMigrator"/>). An attachment
/// that can't be moved (Telegram no longer gives its file, or its organization's storage is full) is left and not
/// tried again until the host restarts. Idle once nothing is left. WebApiHost only, one instance.
/// </summary>
public sealed class TelegramFilesBackfill(
    IServiceScopeFactory scopeFactory,
    ILogger<TelegramFilesBackfill> logger)
    : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    public const int BatchSize = 20;

    private readonly HashSet<Guid> _skipped = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);

        do
        {
            try
            {
                while (await RunOnceAsync(stoppingToken) > 0)
                {
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Moving Telegram files to Storage failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>
    /// Handles one batch and returns how many attachments it deleted or moved.
    /// </summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        var deleted = await DeleteAttachmentsOfDeletedIssues(cancellationToken);
        if (deleted > 0)
            return deleted;

        return await MoveToStorage(cancellationToken);
    }

    private async Task<int> DeleteAttachmentsOfDeletedIssues(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        var cleaner = scope.ServiceProvider.GetRequiredService<IIssueAttachmentsCleaner>();

        var issueIds = await context.Issues
            .Where(x => x.DeletedAt != null)
            .Where(x => context.IssueAttachments.Any(a => a.IssueId == x.Id)
                || context.IssueCommentsAttachments.Any(a => a.Comment!.IssueId == x.Id))
            .OrderBy(x => x.Id)
            .Select(x => x.Id)
            .Take(BatchSize)
            .ToArrayAsync(cancellationToken);

        if (issueIds.Length == 0)
            return 0;

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await cleaner.DeleteForIssues(issueIds.AsQueryable(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Deleted the attachments of {Count} deleted issues", issueIds.Length);

        return issueIds.Length;
    }

    private async Task<int> MoveToStorage(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();

        var skipped = _skipped.ToArray();
        var issueAttachments = await context.IssueAttachments
            .Where(x => x.Issue!.DeletedAt == null)
            .Where(x => x.Attachment!.File!.TelegramFile != null)
            .Where(x => !skipped.Contains(x.AttachmentId))
            .Select(x => new
            {
                x.AttachmentId,
                x.Issue!.Status!.Epic!.Space!.OrganizationId,
            })
            .Take(BatchSize)
            .ToArrayAsync(cancellationToken);

        var commentAttachments = await context.IssueCommentsAttachments
            .Where(x => x.Comment!.DeletedAt == null && x.Comment.Issue!.DeletedAt == null)
            .Where(x => x.Attachment!.File!.TelegramFile != null)
            .Where(x => !skipped.Contains(x.AttachmentId))
            .Select(x => new
            {
                x.AttachmentId,
                x.Comment!.Issue!.Status!.Epic!.Space!.OrganizationId,
            })
            .Take(BatchSize)
            .ToArrayAsync(cancellationToken);

        var batch = issueAttachments.Concat(commentAttachments).Take(BatchSize).ToArray();

        var moved = 0;
        foreach (var attachment in batch)
        {
            // One attachment at a time: a refused or failed upload then rolls back nothing else.
            await using var attachmentScope = scopeFactory.CreateAsyncScope();
            var attachmentContext = attachmentScope.ServiceProvider.GetRequiredService<DatabaseContext>();
            var migrator = attachmentScope.ServiceProvider.GetRequiredService<ITelegramFilesMigrator>();

            try
            {
                await using var transaction = await attachmentContext.Database.BeginTransactionAsync(cancellationToken);
                var failed = await migrator.MoveToStorage(
                    attachment.OrganizationId,
                    [attachment.AttachmentId],
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);

                if (failed.Count == 0)
                    moved++;
                else
                    _skipped.Add(attachment.AttachmentId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "Attachment {AttachmentId} of organization {OrganizationId} was not moved to Storage",
                    attachment.AttachmentId,
                    attachment.OrganizationId);
                _skipped.Add(attachment.AttachmentId);
            }
        }

        return moved;
    }
}
