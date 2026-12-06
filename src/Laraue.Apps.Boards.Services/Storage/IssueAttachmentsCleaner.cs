using Laraue.Apps.Boards.DataAccess;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.Services.Storage;

/// <summary>
/// Deletes the attachments of issues that are being deleted (BRD-413). Issues are only marked deleted, so nothing else
/// would ever free their files: they'd keep counting toward the organization's storage quota forever.
/// </summary>
public interface IIssueAttachmentsCleaner
{
    /// <summary>
    /// Queues deleting the Storage references of the issues' attachments and of their comments' attachments, then
    /// deletes the attachments. Call it in the transaction that deletes the issues.
    /// </summary>
    Task DeleteForIssues(IQueryable<long> issueIds, CancellationToken cancellationToken);
}

public class IssueAttachmentsCleaner(DatabaseContext context, IStorageReferenceOutbox storageReferenceOutbox)
    : IIssueAttachmentsCleaner
{
    public async Task DeleteForIssues(IQueryable<long> issueIds, CancellationToken cancellationToken)
    {
        var attachmentIds = await context.IssueAttachments
            .Where(x => issueIds.Contains(x.IssueId))
            .Select(x => x.AttachmentId)
            .Concat(context.IssueCommentsAttachments
                .Where(x => issueIds.Contains(x.Comment!.IssueId))
                .Select(x => x.AttachmentId))
            .Distinct()
            .ToArrayAsync(cancellationToken);

        if (attachmentIds.Length == 0)
            return;

        var attachments = context.Attachments.Where(x => attachmentIds.Contains(x.Id));
        await storageReferenceOutbox.QueueDelete(attachments, cancellationToken);
        await attachments.ExecuteDeleteAsync(cancellationToken);
    }
}
