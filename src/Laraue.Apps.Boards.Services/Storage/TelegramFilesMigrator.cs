using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Core.DataAccess.EFCore.Extensions;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Laraue.Apps.Boards.Services.Storage;

/// <summary>
/// Moves attachments whose files are only kept in Telegram into Laraue.Apps.Storage (BRD-413), the same place web and
/// MCP uploads go to: counted in the organization's quota, served by Storage, freed when the attachment is deleted.
/// Used when a Telegram attachment gets onto a card, and to move the ones saved before.
/// </summary>
public interface ITelegramFilesMigrator
{
    /// <summary>
    /// Downloads the attachments' files from Telegram, uploads them to Storage for <paramref name="organizationId"/> and
    /// points the attachments to the new files. Attachments already in Storage are skipped. Throws
    /// <see cref="StorageQuotaExceededException"/> when a file doesn't fit the quota. Call it in a transaction.
    /// </summary>
    /// <returns>The attachments that could not be moved because Telegram no longer gives their file.</returns>
    Task<IReadOnlyCollection<Guid>> MoveToStorage(
        long organizationId,
        IReadOnlyCollection<Guid> attachmentIds,
        CancellationToken cancellationToken);
}

public class TelegramFilesMigrator(
    DatabaseContext context,
    ICoreFilesService coreFilesService,
    IStorageFilesService storageFilesService,
    IStorageReferenceOutbox storageReferenceOutbox,
    ILogger<TelegramFilesMigrator> logger)
    : ITelegramFilesMigrator
{
    /// <summary>
    /// What a bot may download from Telegram.
    /// </summary>
    private const int MaxTelegramFileSizeBytes = 20_000_000;

    private static readonly AttachmentFileType Video = new(
        "Video",
        "video/mp4",
        ".mp4",
        AttachmentType.Video,
        false);

    public async Task<IReadOnlyCollection<Guid>> MoveToStorage(
        long organizationId,
        IReadOnlyCollection<Guid> attachmentIds,
        CancellationToken cancellationToken)
    {
        var attachments = await context.Attachments
            .Where(x => attachmentIds.Contains(x.Id))
            .Where(x => x.File!.TelegramFile != null)
            .Select(x => new TelegramAttachment
            {
                Id = x.Id,
                Type = x.Type,
                FileId = x.FileId,
                PreviewFileId = x.PreviewFileId,
                FileName = x.File!.Name,
                MimeType = x.File.MimeType,
                ExternalFileId = x.File.TelegramFile!.ExternalFileId,
                ExternalFileUniqueId = x.File.TelegramFile.ExternalFileUniqueId,
                PreviewExternalFileId = x.PreviewFile != null && x.PreviewFile.TelegramFile != null
                    ? x.PreviewFile.TelegramFile.ExternalFileId
                    : null,
            })
            .ToListAsyncEF(cancellationToken);

        var failed = new List<Guid>();
        var oldFileIds = new HashSet<Guid>();

        foreach (var attachment in attachments)
        {
            var moved = await TryMove(organizationId, attachment, cancellationToken);
            if (moved is null)
            {
                failed.Add(attachment.Id);
                continue;
            }

            await context.Attachments
                .Where(x => x.Id == attachment.Id)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(p => p.FileId, moved.OriginalFileId)
                    .SetProperty(p => p.PreviewFileId, moved.PreviewFileId),
                    cancellationToken);

            oldFileIds.Add(attachment.FileId);
            if (attachment.PreviewFileId is { } oldPreviewId)
                oldFileIds.Add(oldPreviewId);
        }

        await DeleteUnusedTelegramFiles(oldFileIds, cancellationToken);

        return failed;
    }

    private async Task<MediaInfo?> TryMove(
        long organizationId,
        TelegramAttachment attachment,
        CancellationToken cancellationToken)
    {
        var content = await TryDownload(attachment.ExternalFileId, cancellationToken);

        var fileType = content is null ? null : GetFileType(attachment, content);
        if (content is null || fileType is null)
        {
            logger.LogWarning(
                "Attachment {AttachmentId} stays in Telegram: its file is {Reason}",
                attachment.Id,
                content is null ? "unavailable" : "of an unknown type");
            return null;
        }

        var upload = await storageFilesService.Upload(
            organizationId,
            attachment.FileName ?? "file",
            fileType,
            content,
            cancellationToken);

        await context.StorageFiles
            .Where(x => x.FileId == upload.OriginalFileId)
            .ExecuteUpdateAsync(
                u => u.SetProperty(p => p.TelegramFileUniqueId, attachment.ExternalFileUniqueId),
                cancellationToken);

        var referenceIds = new List<Guid>();
        if (upload.StorageReferenceId is { } referenceId)
            referenceIds.Add(referenceId);

        var previewFileId = upload.PreviewFileId;

        // Storage only makes previews of images: a video keeps the thumbnail Telegram gave, as a file of its own.
        if (attachment.Type == AttachmentType.Video)
        {
            previewFileId = null;
            if (attachment.PreviewExternalFileId is not null)
            {
                var thumbnail = await UploadThumbnail(organizationId, attachment, cancellationToken);
                previewFileId = thumbnail?.OriginalFileId;
                if (thumbnail?.StorageReferenceId is { } thumbnailReferenceId)
                    referenceIds.Add(thumbnailReferenceId);
            }
        }
        else if (previewFileId is null && attachment.Type == AttachmentType.Image)
        {
            // Small images (GIF...) are their own preview.
            previewFileId = upload.OriginalFileId;
        }

        await storageReferenceOutbox.QueueConfirm(referenceIds, cancellationToken);

        return upload with { PreviewFileId = previewFileId };
    }

    private async Task<MediaInfo?> UploadThumbnail(
        long organizationId,
        TelegramAttachment attachment,
        CancellationToken cancellationToken)
    {
        var content = await TryDownload(attachment.PreviewExternalFileId!, cancellationToken);

        var fileType = content is null ? null : AttachmentFileTypes.Detect("preview.jpg", content);
        if (content is null || fileType is null)
            return null;

        var thumbnail = await storageFilesService.Upload(
            organizationId,
            "preview" + fileType.Extension,
            fileType,
            content,
            cancellationToken);

        // The thumbnail is used as it is: the preview Storage made of it isn't needed.
        if (thumbnail.PreviewFileId is { } unusedPreviewId)
        {
            await context.Files
                .Where(x => x.Id == unusedPreviewId)
                .ExecuteDeleteAsync(cancellationToken);
        }

        return thumbnail;
    }

    /// <summary>
    /// The file's content, or null when Telegram doesn't give it (it's gone, or too large): the attachment then stays in
    /// Telegram and the backfill tries it again later.
    /// </summary>
    private async Task<byte[]?> TryDownload(string externalFileId, CancellationToken cancellationToken)
    {
        try
        {
            return await coreFilesService.DownloadFromTelegram(
                externalFileId,
                MaxTelegramFileSizeBytes,
                cancellationToken);
        }
        catch (HttpRequestException e)
        {
            logger.LogWarning(e, "Telegram didn't give the file {ExternalFileId}", externalFileId);
            return null;
        }
    }

    private static AttachmentFileType? GetFileType(TelegramAttachment attachment, byte[] content)
    {
        if (attachment.Type == AttachmentType.Video)
            return Video;

        return AttachmentFileTypes.Detect(attachment.FileName ?? string.Empty, content)
            ?? AttachmentFileTypes.FindByMimeType(attachment.MimeType);
    }

    /// <summary>
    /// The old Telegram-only file rows nobody uses any more. Telegram files are shared by attachments of the same
    /// file, so only those left without an attachment are deleted.
    /// </summary>
    private async Task DeleteUnusedTelegramFiles(HashSet<Guid> fileIds, CancellationToken cancellationToken)
    {
        if (fileIds.Count == 0)
            return;

        var unusedFileIds = await context.Files
            .Where(x => fileIds.Contains(x.Id))
            .Where(x => !context.Attachments.Any(a => a.FileId == x.Id || a.PreviewFileId == x.Id))
            .Select(x => x.Id)
            .ToArrayAsyncEF(cancellationToken);

        await context.TelegramFiles
            .Where(x => unusedFileIds.Contains(x.FileId))
            .ExecuteDeleteAsync(cancellationToken);

        await context.Files
            .Where(x => unusedFileIds.Contains(x.Id))
            .ExecuteDeleteAsync(cancellationToken);
    }

    private sealed class TelegramAttachment
    {
        public required Guid Id { get; init; }
        public required AttachmentType Type { get; init; }
        public required Guid FileId { get; init; }
        public required Guid? PreviewFileId { get; init; }
        public required string? FileName { get; init; }
        public required string? MimeType { get; init; }
        public required string ExternalFileId { get; init; }
        public required string ExternalFileUniqueId { get; init; }
        public required string? PreviewExternalFileId { get; init; }
    }
}
