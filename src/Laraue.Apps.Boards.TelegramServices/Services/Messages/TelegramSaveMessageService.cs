using System.Text;
using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Ai;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.Services.Storage;
using Laraue.Apps.Boards.TelegramServices.Services.GroupChats;
using Laraue.Core.DateTime.Services.Abstractions;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using File = Laraue.Apps.Boards.Services.File;

namespace Laraue.Apps.Boards.TelegramServices.Services.Messages;

public interface ITelegramSaveMessageService
{
    Task<GetOrCreateMessageResult> Save(
        SaveMessageTelegramRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Manually turns an already-recorded message into a card, in response to /save. Only
    /// meaningful in <see cref="SaveMode.BotMentionedMessages"/> - <see cref="Save"/> already
    /// creates cards immediately in <see cref="SaveMode.EachMessage"/>.
    /// </summary>
    Task<SaveByReplyResult> SaveByReply(
        SaveByReplyRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// The last step of picking where a message goes (BRD-365): creates its card in <c>StatusId</c> from what's
    /// recorded by now, with the same rules as /save (or auto-save's generated title). Returns
    /// <see cref="SaveByReplyOutcome.AlreadySaved"/> when the message got its card meanwhile.
    /// </summary>
    Task<SaveByReplyResult> SaveToStatus(
        SaveToStatusRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Read-only lookup for /info: returns the card already linked to a replied-to message (or
    /// its whole album), if any - without creating or changing anything. Works regardless of
    /// save mode.
    /// </summary>
    Task<InfoByReplyResult> GetInfoByReply(
        InfoByReplyRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Read-only lookup for /delete: same card resolution as <see cref="GetInfoByReply"/>, but
    /// the <see cref="InfoByReplyOutcome.Forbidden"/> check is against <c>CanDeleteIssue</c>
    /// rather than <c>CanRead</c>. Doesn't delete anything by itself - see
    /// <see cref="DeleteIssue"/>.
    /// </summary>
    Task<InfoByReplyResult> GetDeleteConfirmation(
        InfoByReplyRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the card after re-checking <c>CanDeleteIssue</c> (permissions can change between
    /// the /delete prompt and the confirm tap). Returns false instead of deleting when the check
    /// fails.
    /// </summary>
    Task<bool> DeleteIssue(long issueId, Guid userId, CancellationToken cancellationToken);
}

public class TelegramSaveMessageService(
    DatabaseContext context,
    ICoreFilesService coreFilesService,
    ICoreIssuesService coreIssuesService,
    IAccessService accessService,
    IIssuePreviewBuilder issuePreviewBuilder,
    IDateTimeProvider dateTimeProvider,
    IAiContentSummarizer aiContentSummarizer,
    IBillingTokenClient billingTokenClient,
    ITokenEstimate tokenEstimate,
    IUsageLimitService usageLimitService,
    ILinkDestinationReader destinationReader,
    IStorageReferenceOutbox storageReferenceOutbox)
    : ITelegramSaveMessageService
{
    // The web app crops previews into 64 px tiles (`object-fit: cover`), so a 90 px size is blurry on a 2-3x screen.
    private const int PreviewMinLongSide = 320;

    public Task<GetOrCreateMessageResult> Save(
        SaveMessageTelegramRequest request,
        CancellationToken cancellationToken)
    {
        return request switch
        {
            SaveImageMessageTelegramRequest saveImageRequest =>
                SaveImageEntity(saveImageRequest, cancellationToken),
            SaveTextMessageTelegramRequest saveTextRequest =>
                SaveMessageEntity(saveTextRequest, null, null, cancellationToken),
            SaveVideoMessageTelegramRequest saveVideoRequest =>
                SaveVideoEntity(saveVideoRequest, cancellationToken),
            SaveDocumentMessageTelegramRequest saveDocumentRequest =>
                SaveDocumentEntity(saveDocumentRequest, cancellationToken),
            _ => throw new NotImplementedException(request.GetType().Name)
        };
    }

    public async Task<SaveByReplyResult> SaveByReply(
        SaveByReplyRequest request,
        CancellationToken cancellationToken)
    {
        var linkedChat = await GetLinkedChatToSaveMessage(request.ExternalChatId, cancellationToken);

        if (linkedChat.SaveMode == SaveMode.EachMessage)
            return new SaveByReplyResult { Outcome = SaveByReplyOutcome.NotNeededInAutoMode };

        var repliedMessageId = await context.TelegramMessages
            .Where(x => x.ExternalMessageId == request.RepliedExternalMessageId)
            .Where(x => x.ExternalChatId == request.ExternalChatId)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (repliedMessageId is null)
            return new SaveByReplyResult { Outcome = SaveByReplyOutcome.MessageNotTracked };

        var group = await LoadRecordedGroup(repliedMessageId.Value, cancellationToken);
        var cardMessage = group.CardMessage;

        if (cardMessage.IssueId is not null)
        {
            // An existing card already has its place: in a chat that asks where, the permission is checked on the
            // card's own epic.
            if (linkedChat.StatusId is not null)
            {
                await EnsureCanCreateIssue(linkedChat, request.UserId, request.ExternalChatId, cancellationToken);
            }
            else
            {
                EnsureTargetExists(linkedChat, request.ExternalChatId);
                var cardEpicId = await context.Issues
                    .Where(x => x.Id == cardMessage.IssueId.Value)
                    .Select(x => x.Status!.EpicId)
                    .FirstAsyncEF(cancellationToken);

                await EnsureCanCreateIssueInEpic(
                    linkedChat.OrganizationId,
                    cardEpicId,
                    request.UserId,
                    request.ExternalChatId,
                    cancellationToken);
            }

            return await UpdateCardByReply(request, linkedChat, group, cancellationToken);
        }

        if (linkedChat.StatusId is not null)
            await EnsureCanCreateIssue(linkedChat, request.UserId, request.ExternalChatId, cancellationToken);
        else
            EnsureTargetExists(linkedChat, request.ExternalChatId);

        if (group.HasNothingToSave)
            return new SaveByReplyResult { Outcome = SaveByReplyOutcome.NothingToSave, SkippedFiles = group.SkippedFiles };

        // Part of the destination is chosen each time: the card is created once the user picks where (BRD-365). The
        // checks that don't depend on the place run now, so nobody picks a place for a save that can't happen.
        if (linkedChat.StatusId is null)
        {
            if (request.Title is null && group.Content is null && group.DocumentTitle is null)
                return new SaveByReplyResult { Outcome = SaveByReplyOutcome.TitleRequired, SkippedFiles = group.SkippedFiles };

            return new SaveByReplyResult
            {
                Outcome = SaveByReplyOutcome.DestinationRequired,
                TelegramMessageId = cardMessage.Id,
                SkippedFiles = group.SkippedFiles,
            };
        }

        var created = await CreateCardFromRecorded(
            group,
            linkedChat.StatusId.Value,
            linkedChat.OrganizationId,
            request.UserId,
            new RecordedCardTitle(request.Title, request.Summarize, GenerateWhenMissing: false),
            request.ExternalChatId,
            linkedChat.ChatTitle,
            cancellationToken);

        return await ToSaveResult(created, group, linkedChat.ReplyMode, cancellationToken);
    }

    public async Task<SaveByReplyResult> SaveToStatus(SaveToStatusRequest request, CancellationToken cancellationToken)
    {
        var linkedChat = await GetLinkedChatToSaveMessage(request.ExternalChatId, cancellationToken);
        EnsureTargetExists(linkedChat, request.ExternalChatId);

        var group = await LoadRecordedGroup(request.TelegramMessageId, cancellationToken);
        if (group.CardMessage.IssueId is { } existingIssueId)
            return await ToSaveResult(new RecordedCardCreation(SaveByReplyOutcome.AlreadySaved, existingIssueId), group, linkedChat.ReplyMode, cancellationToken);

        var epicId = await context.ActiveStatuses()
            .Where(x => x.Id == request.StatusId)
            .Select(x => x.EpicId)
            .FirstAsyncEF(cancellationToken);

        await EnsureCanCreateIssueInEpic(
            linkedChat.OrganizationId,
            epicId,
            request.UserId,
            request.ExternalChatId,
            cancellationToken);

        var created = await CreateCardFromRecorded(
            group,
            request.StatusId,
            linkedChat.OrganizationId,
            request.UserId,
            // Auto-save never asks for a title: a caption-less photo gets a generated one, as when saved right away.
            new RecordedCardTitle(request.Title, request.Summarize, GenerateWhenMissing: linkedChat.SaveMode == SaveMode.EachMessage),
            request.ExternalChatId,
            linkedChat.ChatTitle,
            cancellationToken);

        return await ToSaveResult(created, group, linkedChat.ReplyMode, cancellationToken);
    }

    /// <summary>
    /// A repeat /save on a message that already has a card: manual mode never syncs edits into an existing card on
    /// its own (see Save), so this is the explicit trigger that pulls in whatever has changed since - both the text
    /// and any new attachments in the group.
    /// </summary>
    private async Task<SaveByReplyResult> UpdateCardByReply(
        SaveByReplyRequest request,
        LinkedChatToSaveMessage linkedChat,
        RecordedGroup group,
        CancellationToken cancellationToken)
    {
        var issueId = group.CardMessage.IssueId!.Value;
        var content = group.Content;
        var update = new IssueUpdateRequest().LinkExistingAttachments(group.AttachmentIds);

        // A bare /save adds no AI call here: the card already has a title, so only the first line follows a changed
        // text - unless the user gave a title, which wins. /aisave rewrites the text and brings its own title.
        if (content is not null)
        {
            string? aiTitle = null;
            if (request.Summarize)
            {
                var generated = await GenerateWithAi(
                    linkedChat.OrganizationId, request.UserId, content, needTitle: true, cancellationToken);
                (aiTitle, content) = (generated.Title, generated.Content);
            }

            update.SetContent(content);

            if (aiTitle is not null)
                update.SetSuggestedTitle(aiTitle);
            else
                update.SetSuggestedTitle(SplitText(
                    content,
                    "message",
                    dateTimeProvider.UtcNow,
                    request.ExternalChatId,
                    linkedChat.ChatTitle));
        }

        if (request.Title is not null)
            update.SetTitle(request.Title);

        await coreIssuesService.Update(issueId, request.UserId, update, cancellationToken);

        return await ToSaveResult(
            new RecordedCardCreation(SaveByReplyOutcome.AlreadySaved, issueId),
            group,
            linkedChat.ReplyMode,
            cancellationToken);
    }

    /// <summary>
    /// The message (or its whole album) as recorded now: card content and attachments always live on a group's first
    /// message, whichever member was replied to.
    /// </summary>
    private async Task<RecordedGroup> LoadRecordedGroup(long telegramMessageId, CancellationToken cancellationToken)
    {
        var mediaGroupId = await context.TelegramMessages
            .Where(x => x.Id == telegramMessageId)
            .Select(x => x.TelegramMediaGroupId)
            .FirstAsyncEF(cancellationToken);

        var groupQuery = mediaGroupId is null
            ? context.TelegramMessages.Where(x => x.Id == telegramMessageId)
            : context.TelegramMessages.Where(x => x.TelegramMediaGroupId == mediaGroupId);

        var messages = await groupQuery
            .OrderBy(x => x.Id)
            .Select(x => new RecordedMessage
            {
                Id = x.Id,
                ExternalMessageId = x.ExternalMessageId,
                Text = x.Text,
                AttachmentId = x.AttachmentId,
                AttachmentType = x.Attachment != null ? x.Attachment.Type : null,
                IssueId = x.Issue != null ? x.Issue.Id : null,
                SkippedFileName = x.SkippedFileName,
                SkippedFileReason = x.SkippedFileReason,
                SentAt = x.SentAt,

                // Photos have no file name, videos are named by their kind: only a file sent as a document gives a
                // title.
                DocumentName = x.Attachment != null && x.Attachment.Type != AttachmentType.Video
                    ? x.Attachment.File!.Name
                    : null,
            })
            .ToListAsyncEF(cancellationToken);

        return new RecordedGroup(messages);
    }

    /// <summary>
    /// Creates the card for a recorded message (or album) in <paramref name="statusId"/>. Everything runs under a lock
    /// on the message row: a request that finds the card already created (a double tap) returns it instead, and two
    /// simultaneous ones run one after another - so /aisave's AI is called, and paid for, once.
    /// </summary>
    /// <remarks>
    /// With /aisave the AI call (and Billing's) runs inside the transaction, holding the lock on one message row for
    /// those seconds. Nothing else waits on that row but another save of the same message.
    /// </remarks>
    private async Task<RecordedCardCreation> CreateCardFromRecorded(
        RecordedGroup group,
        long statusId,
        long organizationId,
        Guid userId,
        RecordedCardTitle titleSource,
        long externalChatId,
        string? chatTitle,
        CancellationToken cancellationToken)
    {
        if (group.HasNothingToSave)
            return new RecordedCardCreation(SaveByReplyOutcome.NothingToSave, null);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        await context.LockTelegramMessage(group.CardMessage.Id, cancellationToken);

        var existingIssueId = await context.Issues
            .Where(x => x.TelegramMessageId == group.CardMessage.Id)
            .Select(x => (long?)x.Id)
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (existingIssueId is not null)
            return new RecordedCardCreation(SaveByReplyOutcome.AlreadySaved, existingIssueId);

        // /save is deterministic, no AI: "/save Some title" sets the title, a bare /save takes the first line of the
        // text. /aisave always has the AI rewrite the text; a title given with it is kept as it is, without one the
        // AI writes the title as well.
        var content = group.Content;
        var isTitleSetExplicitly = titleSource.Title is not null;
        var title = titleSource.Title;

        if (content is not null && titleSource.Summarize)
        {
            var generated = await GenerateWithAi(organizationId, userId, content, needTitle: title is null, cancellationToken);
            title ??= generated.Title;
            content = generated.Content;
        }
        else if (title is null && IssueTitle.Split(content) is { Title.Length: > 0 } split)
        {
            // The description doesn't repeat the title taken from it.
            (title, content) = (split.Title, split.Content);
        }

        // No text to take a title from: a document is named after its file.
        title ??= group.DocumentTitle;

        // Only photos or videos, or a blank text: /save asks for a title, auto-save names it after
        // its kind, chat and time, as when it saves right away.
        if (title is null && titleSource.GenerateWhenMissing)
        {
            title = BuildTitle(
                null,
                group.Kind,
                group.CardMessage.SentAt ?? dateTimeProvider.UtcNow,
                externalChatId,
                chatTitle);
        }

        if (title is null)
            return new RecordedCardCreation(SaveByReplyOutcome.TitleRequired, null);

        var issueCreate = new IssueCreateRequest(statusId, dateTimeProvider.UtcNow, title, isTitleSetExplicitly)
            .SetContent(content)
            .SetTelegramMessageId(group.CardMessage.Id)
            .LinkExistingAttachments(group.AttachmentIds);

        var issueId = await coreIssuesService.Create(userId, issueCreate, cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new RecordedCardCreation(SaveByReplyOutcome.Saved, issueId);
    }

    private async Task<SaveByReplyResult> ToSaveResult(
        RecordedCardCreation created,
        RecordedGroup group,
        ReplyMode replyMode,
        CancellationToken cancellationToken)
    {
        if (created.IssueId is null)
            return new SaveByReplyResult { Outcome = created.Outcome, SkippedFiles = group.SkippedFiles };

        var preview = await issuePreviewBuilder.Build(created.IssueId.Value, cancellationToken);

        return new SaveByReplyResult
        {
            Outcome = created.Outcome,
            TelegramMessageId = group.CardMessage.Id,
            SavedExternalMessageId = group.CardMessage.ExternalMessageId,
            IssueUrl = preview.Url,
            IssuePreviewText = preview.Text,
            SkippedFiles = group.SkippedFiles,
            ReplyMode = replyMode,
        };
    }

    /// <param name="Title">The title the user gave ("/save Some title"), if any.</param>
    /// <param name="Summarize">/aisave: the AI rewrites the text, and writes the title when none was given.</param>
    /// <param name="GenerateWhenMissing">Auto-save: with nothing to take a title from, name the card after its kind,
    /// chat and time instead of asking for one.</param>
    private sealed record RecordedCardTitle(string? Title, bool Summarize, bool GenerateWhenMissing);

    private sealed record RecordedCardCreation(SaveByReplyOutcome Outcome, long? IssueId);

    private sealed class RecordedMessage
    {
        public required long Id { get; init; }
        public required int ExternalMessageId { get; init; }
        public required string? Text { get; init; }
        public required Guid? AttachmentId { get; init; }
        public required AttachmentType? AttachmentType { get; init; }
        public required long? IssueId { get; init; }
        public required string? SkippedFileName { get; init; }
        public required SkippedFileReason? SkippedFileReason { get; init; }
        public required DateTime? SentAt { get; init; }
        public required string? DocumentName { get; init; }
    }

    /// <summary>
    /// A recorded message, or all recorded members of its album, oldest first.
    /// </summary>
    private sealed class RecordedGroup(IReadOnlyList<RecordedMessage> messages)
    {
        /// <summary>
        /// The message the card belongs to: an album's first member.
        /// </summary>
        public RecordedMessage CardMessage { get; } = messages[0];

        public string? Content { get; } = string.IsNullOrWhiteSpace(messages[0].Text) ? null : messages[0].Text!.Trim();

        public Guid[] AttachmentIds { get; } = messages
            .Where(x => x.AttachmentId is not null)
            .Select(x => x.AttachmentId!.Value)
            .ToArray();

        public SkippedFile[] SkippedFiles { get; } = messages
            .Where(x => x.SkippedFileName is not null && x.SkippedFileReason is not null)
            .Select(x => new SkippedFile(x.SkippedFileName!, x.SkippedFileReason!.Value))
            .ToArray();

        /// <summary>
        /// The first document's file name, normalized as a title - what a text-less card is named after.
        /// </summary>
        public string? DocumentTitle { get; } = messages
            .Select(x => IssueTitle.Normalize(x.DocumentName))
            .FirstOrDefault(x => x.Length > 0);

        public bool HasNothingToSave => Content is null && AttachmentIds.Length == 0;

        /// <summary>
        /// What a generated title calls the card: "image-20260930-101500-Chat name".
        /// </summary>
        public string Kind { get; } = messages.Select(x => x.AttachmentType).FirstOrDefault(x => x is not null) switch
        {
            DataAccess.Models.AttachmentType.Image => "image",
            DataAccess.Models.AttachmentType.Video => "video",
            null => "message",
            _ => "file",
        };
    }

    public async Task<InfoByReplyResult> GetInfoByReply(
        InfoByReplyRequest request,
        CancellationToken cancellationToken)
    {
        var lookup = await ResolveCardLookup(
            request.ExternalChatId,
            request.RepliedExternalMessageId,
            cancellationToken);

        if (!lookup.Tracked)
            return new InfoByReplyResult { Outcome = InfoByReplyOutcome.MessageNotTracked };

        if (lookup.IssueId is null)
            return new InfoByReplyResult { Outcome = InfoByReplyOutcome.NoCardYet };

        // Permission is checked against the card's own epic, not the chat's current link state -
        // a chat can be unlinked/relinked later, but the card and its access rules don't change.
        var issueAccessData = await context.ActiveIssues()
            .Where(x => x.Id == lookup.IssueId)
            .Select(x => new { x.Status!.EpicId, OrganizationId = x.Status.Epic!.Space!.OrganizationId })
            .FirstAsyncEF(cancellationToken);

        var authData = new OrganizationAuthData { OrganizationId = issueAccessData.OrganizationId, UserId = request.UserId };
        var accessLevels = await accessService.GetAccessLevelsByEpicId(authData, issueAccessData.EpicId, includeDeleted: false, cancellationToken: cancellationToken);

        if (accessLevels?.CanRead != true)
            return new InfoByReplyResult { Outcome = InfoByReplyOutcome.Forbidden };

        var preview = await issuePreviewBuilder.Build(lookup.IssueId.Value, cancellationToken);

        return new InfoByReplyResult
        {
            Outcome = InfoByReplyOutcome.Found,
            IssueId = lookup.IssueId,
            IssueUrl = preview.Url,
            IssuePreviewText = preview.Text,
        };
    }

    public async Task<InfoByReplyResult> GetDeleteConfirmation(
        InfoByReplyRequest request,
        CancellationToken cancellationToken)
    {
        var lookup = await ResolveCardLookup(
            request.ExternalChatId,
            request.RepliedExternalMessageId,
            cancellationToken);

        if (!lookup.Tracked)
            return new InfoByReplyResult { Outcome = InfoByReplyOutcome.MessageNotTracked };

        if (lookup.IssueId is null)
            return new InfoByReplyResult { Outcome = InfoByReplyOutcome.NoCardYet };

        var issueId = lookup.IssueId.Value;

        if (!await CanDeleteIssue(issueId, request.UserId, cancellationToken))
            return new InfoByReplyResult { Outcome = InfoByReplyOutcome.Forbidden };

        var preview = await issuePreviewBuilder.Build(issueId, cancellationToken);

        return new InfoByReplyResult
        {
            Outcome = InfoByReplyOutcome.Found,
            IssueId = issueId,
            IssueUrl = preview.Url,
            IssuePreviewText = preview.Text,
        };
    }

    public async Task<bool> DeleteIssue(long issueId, Guid userId, CancellationToken cancellationToken)
    {
        if (!await CanDeleteIssue(issueId, userId, cancellationToken))
            return false;

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreIssuesService.Delete(issueId, userId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return true;
    }

    /// <summary>
    /// Resolves the card (if any) linked to a replied-to message or its whole media group -
    /// shared by <see cref="GetInfoByReply"/> and <see cref="GetDeleteConfirmation"/>, which only
    /// differ in which permission they check afterwards.
    /// </summary>
    private async Task<CardLookupResult> ResolveCardLookup(
        long externalChatId,
        int repliedExternalMessageId,
        CancellationToken cancellationToken)
    {
        var repliedMessage = await context.TelegramMessages
            .Where(x => x.ExternalMessageId == repliedExternalMessageId)
            .Where(x => x.ExternalChatId == externalChatId)
            .Select(x => new { x.Id, x.TelegramMediaGroupId })
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (repliedMessage is null)
            return new CardLookupResult { Tracked = false };

        // Card content and attachments always live on a group's first message - see SaveByReply.
        var groupQuery = repliedMessage.TelegramMediaGroupId is null
            ? context.TelegramMessages.Where(x => x.Id == repliedMessage.Id)
            : context.TelegramMessages.Where(x => x.TelegramMediaGroupId == repliedMessage.TelegramMediaGroupId);

        var cardMessage = await groupQuery
            .OrderBy(x => x.Id)
            .Select(x => new { x.Id, IssueId = x.Issue != null ? (long?)x.Issue.Id : null })
            .FirstAsyncEF(cancellationToken);

        return new CardLookupResult { Tracked = true, IssueId = cardMessage.IssueId };
    }

    private async Task<bool> CanDeleteIssue(long issueId, Guid userId, CancellationToken cancellationToken)
    {
        var issueAccessData = await context.ActiveIssues()
            .Where(x => x.Id == issueId)
            .Select(x => new { OrganizationId = x.Status!.Epic!.Space!.OrganizationId })
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (issueAccessData is null)
            return false;

        var authData = new OrganizationAuthData { OrganizationId = issueAccessData.OrganizationId, UserId = userId };
        var accessLevels = await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken: cancellationToken);

        return accessLevels?.CanDeleteIssue == true;
    }

    private class CardLookupResult
    {
        public required bool Tracked { get; init; }
        public long? IssueId { get; init; }
    }

    /// <summary>
    /// Reserves Billing tokens, runs <paramref name="content"/> through the AI summarizer, and commits
    /// the actual usage - or, if the AI fails, cancels the reservation. Returns the rewritten text and
    /// its title; when <paramref name="needTitle"/> a missing title counts as a failure. Throws
    /// <see cref="AiContentSummarizationException"/> when the provider fails or gives no title, and lets
    /// <see cref="InsufficientTokenBalanceException"/> from the reservation through - nothing to cancel
    /// yet. <c>SaveCommandService</c> turns both into a notice.
    /// </summary>
    private async Task<(string Title, string Content)> GenerateWithAi(
        long organizationId,
        Guid userId,
        string content,
        bool needTitle,
        CancellationToken cancellationToken)
    {
        var estimatedInputTokens = aiContentSummarizer.EstimateInputTokenCount(content, generateTitle: needTitle);

        var tokenTransactionId = await billingTokenClient.ReserveTokensAsync(
            organizationId,
            userId,
            estimatedInputTokens,
            aiContentSummarizer.MaxOutputTokensCount,
            cancellationToken);

        try
        {
            var result = await aiContentSummarizer.SummarizeAsync(content, generateTitle: needTitle, cancellationToken);
            tokenEstimate.LogIfEstimateDiverges(estimatedInputTokens, result.InputTokensCount);
            await billingTokenClient.CommitTokensSpentAsync(tokenTransactionId, result.OutputTokensCount, cancellationToken);

            if (needTitle && string.IsNullOrWhiteSpace(result.Title))
                throw new AiContentSummarizationException("The AI summarizer returned no title.");

            return (result.Title ?? string.Empty, result.Content);
        }
        catch (AiContentSummarizationException ex)
        {
            await billingTokenClient.CancelTokensReservationAsync(tokenTransactionId, ex.Message, cancellationToken);
            throw;
        }
    }

    private async Task<GetOrCreateMessageResult> SaveVideoEntity(
        SaveVideoMessageTelegramRequest request,
        CancellationToken cancellationToken)
    {
        Guid? previewFileId = null;
        if (request.Thumbnail is not null)
        {
            previewFileId = await CreateTelegramFileIfNotExists(request.Thumbnail, cancellationToken);
        }
        
        var fileId = await CreateTelegramFileIfNotExists(
            request.Video,
            cancellationToken);

        var mediaInfo = new MediaInfo
        {
            PreviewFileId = previewFileId,
            OriginalFileId = fileId,
            Type = AttachmentType.Video,
            FileName = request.Video.FileName,
        };

        return await SaveMessageEntity(request, mediaInfo, null, cancellationToken);
    }

    /// <summary>
    /// A file sent as a document is kept in Telegram by its file id, like photos, once it's checked to be one of
    /// <see cref="AttachmentFileTypes"/> within its size limit. Anything else is skipped: the message is saved
    /// without it and the file is recorded as skipped, for the notice.
    /// </summary>
    private async Task<GetOrCreateMessageResult> SaveDocumentEntity(
        SaveDocumentMessageTelegramRequest request,
        CancellationToken cancellationToken)
    {
        var document = request.Document;
        var check = await CheckDocumentType(document, cancellationToken);

        if (check.FileType is null)
        {
            var skippedFile = new SkippedFile(
                GetSkippedFileName(document.FileName),
                check.SkippedReason!.Value,
                document.FileUniqueId);
            return await SaveMessageEntity(request, null, skippedFile, cancellationToken);
        }

        var fileType = check.FileType;
        var fileName = AttachmentFileTypes.SanitizeFileName(document.FileName, fileType);
        var fileId = await CreateTelegramFileIfNotExists(
            new File
            {
                FileId = document.FileId,
                FileUniqueId = document.FileUniqueId,
                FileName = fileName,
                FileSize = document.FileSize,
                MimeType = fileType.MimeType,
            },
            cancellationToken);

        // A GIF or WebP (or a JPEG/PNG sent as a file) is small enough to be its own preview, as in
        // CoreFilesService.UploadDocumentFile.
        var mediaInfo = new MediaInfo
        {
            OriginalFileId = fileId,
            PreviewFileId = fileType.AttachmentType == AttachmentType.Image ? fileId : null,
            Type = fileType.AttachmentType,
            FileName = fileName,
        };

        return await SaveMessageEntity(request, mediaInfo, null, cancellationToken);
    }

    /// <summary>
    /// The document's type by its content, downloading it only when nothing cheaper decides: a file already
    /// stored or already skipped (the same document sent again, or an edit that only changed the caption) keeps
    /// its earlier verdict, and one whose size, name and declared type all rule it out is skipped unread. The
    /// name and declared type can't accept a file - the sender's client sets them - so a candidate is still
    /// downloaded once to check its content.
    /// </summary>
    private async Task<DocumentTypeCheck> CheckDocumentType(File document, CancellationToken cancellationToken)
    {
        var storedMimeType = await context.TelegramFiles
            .Where(x => x.ExternalFileUniqueId == document.FileUniqueId)
            .Select(x => x.File!.MimeType)
            .FirstOrDefaultAsync(cancellationToken);

        // The same file already moved to Storage (BRD-413) keeps its verdict too.
        storedMimeType ??= await context.StorageFiles
            .Where(x => x.TelegramFileUniqueId == document.FileUniqueId)
            .Select(x => x.File!.MimeType)
            .FirstOrDefaultAsync(cancellationToken);

        if (AttachmentFileTypes.FindByMimeType(storedMimeType) is { } storedType)
            return new DocumentTypeCheck(storedType, null);

        var skippedReason = await context.TelegramMessages
            .Where(x => x.SkippedFileUniqueId == document.FileUniqueId)
            .Select(x => x.SkippedFileReason)
            .FirstOrDefaultAsync(cancellationToken);

        if (skippedReason is not null)
            return new DocumentTypeCheck(null, skippedReason);

        if (document.FileSize > AttachmentFileTypes.MaxFileSizeBytes)
            return new DocumentTypeCheck(null, SkippedFileReason.TooLarge);

        if (!AttachmentFileTypes.MayBeSupported(document.FileName, document.MimeType))
            return new DocumentTypeCheck(null, SkippedFileReason.UnsupportedType);

        var content = await coreFilesService.DownloadFromTelegram(
            document.FileId,
            AttachmentFileTypes.MaxFileSizeBytes,
            cancellationToken);

        if (content is null)
            return new DocumentTypeCheck(null, SkippedFileReason.TooLarge);

        var fileType = AttachmentFileTypes.Detect(document.FileName ?? string.Empty, content);
        if (fileType is null)
            return new DocumentTypeCheck(null, SkippedFileReason.UnsupportedType);

        return content.Length > fileType.MaxSizeBytes
            ? new DocumentTypeCheck(null, SkippedFileReason.TooLarge)
            : new DocumentTypeCheck(fileType, null);
    }

    private sealed record DocumentTypeCheck(AttachmentFileType? FileType, SkippedFileReason? SkippedReason);

    /// <summary>
    /// The name to tell the user about - only shown, never stored as a file, so it just has to fit the column.
    /// </summary>
    private static string GetSkippedFileName(string? fileName)
    {
        const int maxLength = 255;

        var name = string.IsNullOrWhiteSpace(fileName) ? "file" : fileName.Trim();
        return name.Length > maxLength ? name[..maxLength] : name;
    }

    private async Task<Guid> CreateTelegramFileIfNotExists(File file, CancellationToken cancellationToken)
    {
        var oldFileData = await context.TelegramFiles
            .Where(x => x.ExternalFileUniqueId == file.FileUniqueId)
            .Select(x => new { x.FileId, x.Id })
            .FirstOrDefaultAsync(cancellationToken);

        if (oldFileData is not null)
            return oldFileData.FileId;
        
        var telegramFile = new TelegramFile
        {
            ExternalFileId = file.FileId,
            ExternalFileUniqueId = file.FileUniqueId,
            File = new DataAccess.Models.File
            {
                Name = file.FileName,
                Size = file.FileSize,
                MimeType = file.MimeType,
            }
        };
            
        context.Add(telegramFile);
        await context.SaveChangesAsync(cancellationToken);

        return telegramFile.FileId;
    }
    
    private async Task<GetOrCreateMessageResult> SaveImageEntity(
        SaveImageMessageTelegramRequest request,
        CancellationToken cancellationToken)
    {
        var thumbnailPhoto = GetPreviewPhoto(request.Photos);
        var originalPhoto = request.Photos.Last();
        
        var thumbnailPhotoFileId = await CreateTelegramFileIfNotExists(thumbnailPhoto, cancellationToken);
        var originalPhotoFileId = await CreateTelegramFileIfNotExists(originalPhoto, cancellationToken);

        var mediaInfo = new MediaInfo
        {
            PreviewFileId = thumbnailPhotoFileId,
            OriginalFileId = originalPhotoFileId,
            Type = AttachmentType.Image,
            FileName = originalPhoto.FileName,
        };

        return await SaveMessageEntity(request, mediaInfo, null, cancellationToken);
    }

    /// <summary>
    /// Telegram sends a photo in several sizes, smallest first, the original last (usually 90, 320, 800 and 1280 px on
    /// the long side). The preview is the smallest size below the original that is at least
    /// <see cref="PreviewMinLongSide"/> px, else the largest one below it, else the original itself.
    /// </summary>
    private static PhotoFile GetPreviewPhoto(PhotoFile[] photos)
    {
        var smallerPhotos = photos[..^1];
        if (smallerPhotos.Length == 0)
        {
            return photos[^1];
        }

        return smallerPhotos.FirstOrDefault(x => Math.Max(x.Width, x.Height) >= PreviewMinLongSide)
            ?? smallerPhotos[^1];
    }

    // New msg, old group
    // Old msg, old group
    // if first msg in group then update content
    private Task<GetOrCreateMessageResult> SaveMessageEntity(
        SaveMessageTelegramRequest request,
        MediaInfo? mediaInfo,
        SkippedFile? skippedFile,
        CancellationToken cancellationToken)
    {
        return request.MediaGroupId == null
            ? SaveSingleMessageEntity(request, mediaInfo, skippedFile, cancellationToken)
            : SaveGroupMessageEntity(request, mediaInfo, skippedFile, cancellationToken);
    }

    /// <summary>
    /// Nothing of the message is left to make a card from: no text and no attachment, e.g. only a skipped
    /// document.
    /// </summary>
    private static bool HasNothingToSave(SaveMessageTelegramRequest request, Guid? attachmentId)
    {
        return string.IsNullOrWhiteSpace(request.Text) && attachmentId is null;
    }

    /// <summary>
    /// A message recorded without a card because nothing of it could be saved. Carries the skipped file, if
    /// any, since nothing else tells the sender it was lost.
    /// </summary>
    /// <summary>
    /// A recorded message waiting for the sender to pick where it goes (BRD-365).
    /// </summary>
    private static GetOrCreateMessageResult DestinationRequired(long telegramMessageId) => new()
    {
        Result = null,
        TelegramMessageId = telegramMessageId,
        DestinationRequired = true,
    };

    private static GetOrCreateMessageResult NothingSaved(long telegramMessageId, SkippedFile? skippedFile) => new()
    {
        Result = null,
        TelegramMessageId = telegramMessageId,
        SkippedFile = skippedFile,
    };

    private Task UpdateMessageText(long telegramMessageId, string? text, SkippedFile? skippedFile, CancellationToken cancellationToken)
    {
        // Keep the stored text in sync with edits, even before any card exists - /save reads it later and the
        // Bot API won't give us a second chance at it. Same for a skipped file, which /save reports.
        return context.TelegramMessages
            .Where(x => x.Id == telegramMessageId)
            .ExecuteUpdateAsync(
                u => u
                    .SetProperty(p => p.Text, text != null ? text.Trim() : null)
                    .SetProperty(p => p.SkippedFileName, skippedFile != null ? skippedFile.FileName : null)
                    .SetProperty(p => p.SkippedFileReason, skippedFile != null ? skippedFile.Reason : null)
                    .SetProperty(p => p.SkippedFileUniqueId, skippedFile != null ? skippedFile.FileUniqueId : null),
                cancellationToken);
    }

    /// <summary>
    /// Difficult case. Message is one message of the group.
    /// </summary>
    private async Task<GetOrCreateMessageResult> SaveGroupMessageEntity(
        SaveMessageTelegramRequest request,
        MediaInfo? mediaInfo,
        SkippedFile? skippedFile,
        CancellationToken cancellationToken)
    {
        // Try to find the message
        var savedMessage = await context.TelegramMessages
            .Where(x => x.ExternalMessageId == request.ExternalMessageId)
            .Where(x => x.ExternalChatId == request.ExternalChatId)
            .FirstOrDefaultAsync(cancellationToken);
        
        // When group id already stored in message - remain it as is. It can't change
        // Otherwise, save it if it was presented.
        var groupId = savedMessage?.TelegramMediaGroupId;
        if (groupId is null && request.MediaGroupId is not null)
            groupId = await GetOrCreateTelegramMediaGroupId(
                request.MediaGroupId,
                cancellationToken);

        // When it is the message group, only the first message content is stored to card
        var firstGroupMessageData = await context.TelegramMessages
            .Where(x => x.TelegramMediaGroupId == groupId)
            .OrderBy(x => x.Id)
            .Select(x => new
            {
                x.Id,
                CardId = x.Issue == null ? (long?)null : x.Issue.Id
            })
            .FirstOrDefaultAsyncEF(cancellationToken);
        
        LinkedChatToSaveMessage? linkedChat = null;
        var isNewMessage = savedMessage is null;

        // Before this update - see the picker below.
        var hadSomethingToSave = savedMessage is not null
            && (!string.IsNullOrEmpty(savedMessage.Text) || savedMessage.AttachmentId is not null);

        if (savedMessage is null)
        {
            linkedChat = await GetLinkedChatToSaveMessage(request.ExternalChatId, cancellationToken);

            savedMessage = new TelegramMessage
            {
                ExternalMessageId = request.ExternalMessageId,
                ExternalChatId = request.ExternalChatId,
                TelegramMediaGroupId = groupId,
                LinkedTelegramChatId = linkedChat.LinkedTelegramChatId,
                Text = request.Text?.Trim(),
                SkippedFileName = skippedFile?.FileName,
                SkippedFileReason = skippedFile?.Reason,
                SkippedFileUniqueId = skippedFile?.FileUniqueId,
                SenderId = request.UserId,
                SentAt = request.SentAt,
            };

            context.Add(savedMessage);
            await context.SaveChangesAsync(cancellationToken);
        }
        else
        {
            await UpdateMessageText(savedMessage.Id, request.Text, skippedFile, cancellationToken);
        }

        // Record the attachment regardless of save mode - group members can arrive well before
        // any card exists for the group, e.g. waiting for /save in BotMentionedMessages mode.
        var attachmentUpsert = await UpsertAttachment(savedMessage.Id, request.UserId, mediaInfo, cancellationToken);
        var attachmentId = attachmentUpsert.AttachmentId;

        linkedChat ??= await GetLinkedChatToSaveMessage(request.ExternalChatId, cancellationToken);

        var cardForMessageIsCreated = (firstGroupMessageData?.CardId).HasValue;
        if (cardForMessageIsCreated)
        {
            // Auto-sync an edit into its card only in EachMessage mode - see the equivalent
            // comment in SaveSingleMessageEntity.
            if (linkedChat.SaveMode != SaveMode.EachMessage)
                return Recorded(savedMessage.Id);

            // The case when first message was deleted and text added to the second
            var contentChanged = request.Text is not null;

            if (contentChanged || attachmentId is not null || attachmentUpsert.RemovedCardAttachmentId is not null)
            {
                var update = new IssueUpdateRequest();

                if (contentChanged)
                {
                    // TODO - here we can detect and remove previous messages. But should we?
                    update.SetContent(request.Text).SetSuggestedTitle(SplitText(request, linkedChat));
                }

                if (attachmentId is not null)
                    update.LinkExistingAttachment(attachmentId.Value);

                if (attachmentUpsert.RemovedCardAttachmentId is { } removedAttachmentId)
                    update.UnlinkAttachment(removedAttachmentId);

                await coreIssuesService.Update(
                    firstGroupMessageData!.CardId!.Value,
                    request.UserId,
                    update,
                    cancellationToken);
            }

            return contentChanged
                ? new GetOrCreateMessageResult { Result = Result.MainMessageUpdated, TelegramMessageId = savedMessage.Id }
                : Recorded(savedMessage.Id);
        }

        // Auto-save only happens in EachMessage mode - in BotMentionedMessages mode the group
        // is recorded but stays card-less until the user replies to one of its messages with
        // /save.
        if (linkedChat.SaveMode != SaveMode.EachMessage)
            return Recorded(savedMessage.Id);

        // E.g. an album starting with a skipped document: a later member with something to save creates the card.
        // Edits are synced silently, so only a new message reports the file.
        if (HasNothingToSave(request, attachmentId))
            return NothingSaved(savedMessage.Id, isNewMessage ? skippedFile : null);

        // Part of the destination is chosen each time: the card waits for the sender's pick. One picker per album -
        // sent when its first member gets something to save (on arrival, or by an edit); the card is made from the
        // whole album once picked.
        if (linkedChat.StatusId is null)
        {
            EnsureTargetExists(linkedChat, request.ExternalChatId);

            var pickerAlreadySent = hadSomethingToSave || await context.TelegramMessages
                .Where(x => x.TelegramMediaGroupId == groupId && x.Id < savedMessage.Id)
                .AnyAsync(x => (x.Text != null && x.Text != "") || x.AttachmentId != null, cancellationToken);

            return pickerAlreadySent
                ? Recorded(savedMessage.Id)
                : DestinationRequired(firstGroupMessageData?.Id ?? savedMessage.Id);
        }

        await EnsureCanCreateIssue(linkedChat, request.UserId, request.ExternalChatId, cancellationToken);

        // The card always belongs to the group's first message, even when an earlier one had nothing to save.
        return await CreateCard(
            request,
            linkedChat,
            firstGroupMessageData?.Id ?? savedMessage.Id,
            attachmentId,
            Result.MainMessageUpdated,
            cancellationToken);
    }
    
    /// <summary>
    /// Simple case. One message without groups.
    /// </summary>
    private async Task<GetOrCreateMessageResult> SaveSingleMessageEntity(
        SaveMessageTelegramRequest request,
        MediaInfo? mediaInfo,
        SkippedFile? skippedFile,
        CancellationToken cancellationToken)
    {
        // Try to find the message
        var savedMessage = await context.TelegramMessages
            .Where(x => x.ExternalMessageId == request.ExternalMessageId)
            .Where(x => x.ExternalChatId == request.ExternalChatId)
            .Select(x => new
            {
                IssueId = x.Issue != null ? (long?)x.Issue.Id : null,
                x.Id,

                // Before this update: an edit that first gives the message something to save is asked about like a
                // new message (BRD-365).
                HadSomethingToSave = (x.Text != null && x.Text != "") || x.AttachmentId != null,
            })
            .FirstOrDefaultAsync(cancellationToken);

        LinkedChatToSaveMessage? linkedChat = null;
        long messageId;

        if (savedMessage is null)
        {
            linkedChat = await GetLinkedChatToSaveMessage(request.ExternalChatId, cancellationToken);

            var telegramMessage = new TelegramMessage
            {
                ExternalMessageId = request.ExternalMessageId,
                ExternalChatId = request.ExternalChatId,
                LinkedTelegramChatId = linkedChat.LinkedTelegramChatId,
                Text = request.Text?.Trim(),
                SkippedFileName = skippedFile?.FileName,
                SkippedFileReason = skippedFile?.Reason,
                SkippedFileUniqueId = skippedFile?.FileUniqueId,
                SenderId = request.UserId,
                SentAt = request.SentAt,
            };

            context.Add(telegramMessage);
            await context.SaveChangesAsync(cancellationToken);

            messageId = telegramMessage.Id;
        }
        else
        {
            messageId = savedMessage.Id;

            await UpdateMessageText(messageId, request.Text, skippedFile, cancellationToken);
        }

        // Record the attachment regardless of save mode - a message can exist (and be edited)
        // well before it becomes a card, e.g. waiting for /save in BotMentionedMessages mode.
        var attachmentUpsert = await UpsertAttachment(messageId, request.UserId, mediaInfo, cancellationToken);
        var attachmentId = attachmentUpsert.AttachmentId;

        linkedChat ??= await GetLinkedChatToSaveMessage(request.ExternalChatId, cancellationToken);

        if (savedMessage?.IssueId is not null)
        {
            // Auto-sync an edit into its card only in EachMessage mode. In BotMentionedMessages
            // mode the card was created deliberately via /save, so edits shouldn't silently
            // overwrite it - the user has to /save again to pull in changes.
            if (linkedChat.SaveMode != SaveMode.EachMessage)
                return Recorded(savedMessage.Id);

            var update = new IssueUpdateRequest()
                .SetContent(request.Text)
                .SetSuggestedTitle(SplitText(request, linkedChat));

            if (attachmentId is not null)
                update.LinkExistingAttachment(attachmentId.Value);

            if (attachmentUpsert.RemovedCardAttachmentId is { } removedAttachmentId)
                update.UnlinkAttachment(removedAttachmentId);

            await coreIssuesService.Update(
                savedMessage.IssueId.Value,
                request.UserId,
                update,
                cancellationToken);

            return new GetOrCreateMessageResult
            {
                Result = Result.MainMessageUpdated,
                TelegramMessageId = savedMessage.Id,
            };
        }

        // Auto-save only happens in EachMessage mode - in BotMentionedMessages mode the message
        // is recorded but stays card-less until the user replies with /save.
        if (linkedChat.SaveMode != SaveMode.EachMessage)
            return Recorded(messageId);

        // Only a skipped document: no empty card. An edit adding something to save creates it then. Edits are
        // synced silently, so only a new message reports the file.
        if (HasNothingToSave(request, attachmentId))
            return NothingSaved(messageId, savedMessage is null ? skippedFile : null);

        // Part of the destination is chosen each time: the card waits for the sender's pick. A message gets one
        // picker, when it first has something to save - usually when it's sent, or an edit adding text to e.g. an
        // unsupported file. Later edits wait for the same picker and are in the card when it's created.
        if (linkedChat.StatusId is null)
        {
            EnsureTargetExists(linkedChat, request.ExternalChatId);

            return savedMessage?.HadSomethingToSave == true ? Recorded(messageId) : DestinationRequired(messageId);
        }

        await EnsureCanCreateIssue(linkedChat, request.UserId, request.ExternalChatId, cancellationToken);

        return await CreateCard(
            request,
            linkedChat,
            messageId,
            attachmentId,
            Result.MainMessageCreated,
            cancellationToken);
    }

    /// <summary>
    /// Turns a recorded message into a card: creates the <see cref="Issue"/> and links its
    /// already-stored attachment (if any), atomically. Shared by the EachMessage auto-save
    /// path for both single and grouped messages.
    /// </summary>
    private async Task<GetOrCreateMessageResult> CreateCard(
        SaveMessageTelegramRequest request,
        LinkedChatToSaveMessage linkedChat,
        long telegramMessageId,
        Guid? attachmentId,
        Result result,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var split = SplitText(request, linkedChat);

        var issueCreate = new IssueCreateRequest(
                linkedChat.StatusId!.Value,
                request.SentAt,
                split.Title,
                isTitleSetExplicitly: false)
            .SetContent(split.Content)
            .SetTelegramMessageId(telegramMessageId);

        if (attachmentId is not null)
            issueCreate.LinkExistingAttachment(attachmentId.Value);

        var issueId = await coreIssuesService.Create(request.UserId, issueCreate, cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return new GetOrCreateMessageResult
        {
            Result = result,
            TelegramMessageId = telegramMessageId,
            LinkReplyIssueId = linkedChat.ReplyMode == ReplyMode.IssueLink ? issueId : null,
            CardCreated = true,
        };
    }

    /// <summary>
    /// The title for a message's card and its content without that title (<see cref="IssueTitle.Split"/>). A
    /// message with no text to take a title from keeps its text whole under a title made up by
    /// <see cref="BuildTitle(SaveMessageTelegramRequest, LinkedChatToSaveMessage)"/>.
    /// </summary>
    private static IssueTitleSplit SplitText(SaveMessageTelegramRequest request, LinkedChatToSaveMessage linkedChat)
    {
        return IssueTitle.Split(request.Text) is { Title.Length: > 0 } split
            ? split
            : new IssueTitleSplit(BuildTitle(request, linkedChat), request.Text);
    }

    /// <summary>
    /// <see cref="SplitText(SaveMessageTelegramRequest, LinkedChatToSaveMessage)"/> for a recorded text.
    /// </summary>
    private static IssueTitleSplit SplitText(
        string? text,
        string kind,
        DateTime sentAt,
        long externalChatId,
        string? chatTitle)
    {
        return IssueTitle.Split(text) is { Title.Length: > 0 } split
            ? split
            : new IssueTitleSplit(BuildTitle(text, kind, sentAt, externalChatId, chatTitle), text);
    }

    private static string BuildTitle(SaveMessageTelegramRequest request, LinkedChatToSaveMessage linkedChat)
    {
        // A document without a caption is named after its file.
        if (request is SaveDocumentMessageTelegramRequest { Document.FileName: { } fileName }
            && IssueTitle.Split(request.Text).Title.Length == 0
            && IssueTitle.Normalize(fileName) is { Length: > 0 } fileTitle)
        {
            return fileTitle;
        }

        var kind = request switch
        {
            SaveImageMessageTelegramRequest => "image",
            SaveVideoMessageTelegramRequest => "video",
            SaveDocumentMessageTelegramRequest => "file",
            _ => "message",
        };

        return BuildTitle(request.Text, kind, request.SentAt, request.ExternalChatId, linkedChat.ChatTitle);
    }

    /// <summary>
    /// The first line of <paramref name="text"/> - Telegram is the only place a title is derived from the
    /// content. A caption-less photo or video (or a blank text) has no first line, so it
    /// is called "image-20260930-101500-Chat name".
    /// </summary>
    private static string BuildTitle(string? text, string kind, DateTime sentAt, long externalChatId, string? chatTitle)
    {
        var title = IssueTitle.Split(text).Title;
        if (title.Length > 0)
            return title;

        var chat = string.IsNullOrWhiteSpace(chatTitle) ? $"chat-{externalChatId}" : chatTitle;

        return IssueTitle.Normalize($"{kind}-{sentAt:yyyyMMdd-HHmmss}-{chat}");
    }

    /// <summary>
    /// A message that's been persisted (and had its attachment recorded) but has no card yet -
    /// either it's still waiting on /save in BotMentionedMessages mode, or its card already
    /// exists and this update only touched the attachment.
    /// </summary>
    private static GetOrCreateMessageResult Recorded(long telegramMessageId) => new()
    {
        Result = null,
        TelegramMessageId = telegramMessageId,
    };

    /// <summary>
    /// Persists the raw <see cref="Attachment"/> for a message, independent of whether a card
    /// exists for it yet. In BotMentionedMessages mode messages are recorded before any card
    /// is created, so attachment storage can't be tied to issue creation the way it used to be.
    /// </summary>
    private async Task<AttachmentUpsertResult> UpsertAttachment(
        long telegramMessageId,
        Guid ownerId,
        MediaInfo? mediaInfo,
        CancellationToken cancellationToken)
    {
        // Media info is deleted from the message, e.g. an edit replaced a document with one that isn't saved
        if (mediaInfo is null)
            return new AttachmentUpsertResult(null, await DetachAttachment(telegramMessageId, cancellationToken));

        var attachmentData = await context.TelegramMessages
            .Where(x => x.Id == telegramMessageId)
            .Select(x => new
            {
                AttachmentId = x.Attachment != null ? x.Attachment.Id : (Guid?)null,
                MovedFromTelegramFileUniqueId = x.Attachment != null && x.Attachment.File!.StorageFile != null
                    ? x.Attachment.File.StorageFile.TelegramFileUniqueId
                    : null,
                IsInStorage = x.Attachment != null && x.Attachment.File!.StorageFile != null,
            })
            .FirstAsyncEF(cancellationToken);

        // Media info is updated in the message
        if (attachmentData.AttachmentId is not null)
        {
            // The attachment's file was already moved to Storage and the message still has that file (e.g. only its
            // caption was edited): nothing to update, the Storage file is kept.
            if (attachmentData.MovedFromTelegramFileUniqueId is { } movedFrom
                && await context.TelegramFiles.AnyAsync(
                    x => x.FileId == mediaInfo.OriginalFileId && x.ExternalFileUniqueId == movedFrom,
                    cancellationToken))
            {
                return new AttachmentUpsertResult(attachmentData.AttachmentId, null);
            }

            // The message got another file: the one in Storage is replaced, so its reference is deleted. The new file
            // is moved to Storage by the backfill.
            if (attachmentData.IsInStorage)
            {
                await storageReferenceOutbox.QueueDelete(
                    context.Attachments.Where(x => x.Id == attachmentData.AttachmentId),
                    cancellationToken);
            }

            await context.Attachments
                .Where(x => x.Id == attachmentData.AttachmentId)
                .ExecuteUpdateAsync(upd => upd
                    .SetProperty(x => x.PreviewFileId, mediaInfo.PreviewFileId)
                    .SetProperty(x => x.FileId, mediaInfo.OriginalFileId)
                    .SetProperty(x => x.Type, mediaInfo.Type)
                    .SetProperty(x => x.CreatedAt, dateTimeProvider.UtcNow),
                    cancellationToken);

            return new AttachmentUpsertResult(attachmentData.AttachmentId, null);
        }

        // Media info is created for the message
        var attachment = new Attachment
        {
            FileId = mediaInfo.OriginalFileId,
            Type = mediaInfo.Type,
            PreviewFileId = mediaInfo.PreviewFileId,
            CreatedAt = dateTimeProvider.UtcNow,
            OwnerId = ownerId,
        };

        context.Add(attachment);
        await context.SaveChangesAsync(cancellationToken);

        await context.TelegramMessages
            .Where(x => x.Id == telegramMessageId)
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.AttachmentId, attachment.Id),
                cancellationToken);

        return new AttachmentUpsertResult(attachment.Id, null);
    }

    /// <summary>
    /// Takes the message's attachment off it. One already on a card is left for the caller to unlink through the
    /// card (so its history shows the removal) and returned; any other is deleted here.
    /// </summary>
    private async Task<Guid?> DetachAttachment(long telegramMessageId, CancellationToken cancellationToken)
    {
        var attachment = await context.TelegramMessages
            .Where(x => x.Id == telegramMessageId)
            .Where(x => x.AttachmentId != null)
            .Select(x => new { Id = x.AttachmentId!.Value, IsOnCard = x.Attachment!.IssueAttachment != null })
            .FirstOrDefaultAsyncEF(cancellationToken);

        if (attachment is null)
            return null;

        await context.TelegramMessages
            .Where(x => x.Id == telegramMessageId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.AttachmentId, (Guid?)null), cancellationToken);

        if (attachment.IsOnCard)
            return attachment.Id;

        await context.Attachments
            .Where(x => x.Id == attachment.Id)
            .ExecuteDeleteAsync(cancellationToken);

        return null;
    }

    /// <param name="AttachmentId">The message's attachment, if it has one now.</param>
    /// <param name="RemovedCardAttachmentId">An attachment the message no longer has that is still on its card.</param>
    private sealed record AttachmentUpsertResult(Guid? AttachmentId, Guid? RemovedCardAttachmentId);

    private async Task<LinkedChatToSaveMessage> GetLinkedChatToSaveMessage(long externalChatId, CancellationToken cancellationToken)
    {
        var chat = await context.LinkedTelegramChats
            .Where(x => x.ExternalChatId == externalChatId && x.UnlinkedAt == null)
            .Select(x => new
            {
                x.Id,
                x.OrganizationId,
                x.DestinationType,
                x.DestinationId,
                x.SaveMode,
                x.ReplyMode,
                x.Title,
            })
            .FirstOrDefaultAsyncEF(cancellationToken)
            ?? throw new ChatNotLinkedException(externalChatId);

        var destination = await destinationReader.Load(
            chat.DestinationType,
            chat.DestinationId,
            includeDeleted: true,
            cancellationToken);

        var isFixed = chat.DestinationType == LinkDestinationType.Status;

        return new LinkedChatToSaveMessage
        {
            LinkedTelegramChatId = chat.Id,
            StatusId = isFixed ? chat.DestinationId : null,
            EpicId = isFixed ? destination?.EpicId : null,
            DestinationType = chat.DestinationType,
            DestinationId = chat.DestinationId,
            OrganizationId = chat.OrganizationId,
            SaveMode = chat.SaveMode,
            ReplyMode = chat.ReplyMode,
            ChatTitle = chat.Title,
            IsTargetDeleted = destination is null || destination.IsDeleted,
        };
    }

    /// <summary>
    /// Guards issue creation: the chat's target must still exist (deleting a space, board or status leaves the link
    /// pointing at it), and the chat being linked to an organization doesn't by itself grant the person typing in it
    /// permission to create cards there.
    /// </summary>
    private Task EnsureCanCreateIssue(
        LinkedChatToSaveMessage linkedChat,
        Guid userId,
        long externalChatId,
        CancellationToken cancellationToken)
    {
        EnsureTargetExists(linkedChat, externalChatId);

        return EnsureCanCreateIssueInEpic(
            linkedChat.OrganizationId,
            linkedChat.EpicId!.Value,
            userId,
            externalChatId,
            cancellationToken);
    }

    private static void EnsureTargetExists(LinkedChatToSaveMessage linkedChat, long externalChatId)
    {
        if (linkedChat.IsTargetDeleted)
            throw new LinkTargetDeletedException(externalChatId);
    }

    /// <summary>
    /// The chat being linked to an organization doesn't by itself grant the person typing in it permission to create
    /// cards there: they need it on the epic the card goes to, within the plan's limit.
    /// </summary>
    private async Task EnsureCanCreateIssueInEpic(
        long organizationId,
        long epicId,
        Guid userId,
        long externalChatId,
        CancellationToken cancellationToken)
    {
        var authData = new OrganizationAuthData { OrganizationId = organizationId, UserId = userId };
        var accessLevels = await accessService.GetAccessLevelsByEpicId(authData, epicId, includeDeleted: false, cancellationToken: cancellationToken);

        if (accessLevels?.CanCreateIssue != true)
            throw new IssueCreationForbiddenException(externalChatId);

        await usageLimitService.EnsureCanCreateIssueAsync(organizationId, userId, cancellationToken);
    }
    
    private async Task<long> GetOrCreateTelegramMediaGroupId(
        string groupId,
        CancellationToken cancellationToken)
    {
        var data = await context.TelegramMediaGroups
            .Where(x => x.ExternalId == groupId)
            .Select(x => new { x.Id })
            .FirstOrDefaultAsync(cancellationToken);

        if (data is not null)
            return data.Id;

        var group = new TelegramMediaGroup
        {
            ExternalId = groupId,
        };
        
        context.Add(group);
        await context.SaveChangesAsync(cancellationToken);
        
        return group.Id;
    }
}

public class GetOrCreateMessageResult
{
    public required long TelegramMessageId { get; set; }
    public required Result? Result { get; set; }

    /// <summary>
    /// Set when a new message got no card because its only content was a document that wasn't saved - the
    /// sender should hear about it, since nothing else shows the file was lost.
    /// </summary>
    public SkippedFile? SkippedFile { get; init; }

    /// <summary>
    /// The card this request created in a chat with <see cref="ReplyMode.IssueLink"/>: the bot replies with its link
    /// instead of a reaction.
    /// </summary>
    public long? LinkReplyIssueId { get; init; }

    /// <summary>
    /// The chat chooses part of its destination each time (BRD-365): no card yet, the bot asks where
    /// <see cref="TelegramMessageId"/> (the card's message - an album's first) should go.
    /// </summary>
    public bool DestinationRequired { get; init; }

    /// <summary>
    /// This request created the message's card (an edit or another album member that only updates it doesn't).
    /// </summary>
    public bool CardCreated { get; init; }
}

public enum Result
{
    MainMessageCreated,
    MainMessageUpdated,
}

internal class LinkedChatToSaveMessage
{
    public required long LinkedTelegramChatId { get; init; }

    /// <summary>
    /// The status cards go to, when the chat is fixed down to one. Null when part of the destination is chosen each
    /// time (BRD-365): the bot asks where before creating the card.
    /// </summary>
    public required long? StatusId { get; init; }

    /// <summary>
    /// The epic of <see cref="StatusId"/>, for the permission check.
    /// </summary>
    public required long? EpicId { get; init; }

    public required LinkDestinationType DestinationType { get; init; }
    public required long DestinationId { get; init; }
    public required long OrganizationId { get; init; }
    public required SaveMode SaveMode { get; init; }
    public required ReplyMode ReplyMode { get; init; }
    public required string? ChatTitle { get; init; }

    /// <summary>
    /// The chat's destination (an organization, space, epic or status) was soft-deleted after the chat was linked.
    /// </summary>
    public required bool IsTargetDeleted { get; init; }
}

public class SaveByReplyRequest
{
    public required long ExternalChatId { get; init; }
    public required int RepliedExternalMessageId { get; init; }
    public required Guid UserId { get; init; }

    /// <summary>
    /// The title typed after /save, e.g. "/save Fix login bug" -&gt; "Fix login bug". Null when the
    /// command was sent bare - the title is then generated from the message text.
    /// </summary>
    public required string? Title { get; init; }

    /// <summary>
    /// Set by /aisave: the AI also rewrites the text (title and description both come from
    /// <see cref="IAiContentSummarizer"/>) instead of it being stored as written.
    /// </summary>
    public bool Summarize { get; init; }
}

public class SaveToStatusRequest
{
    public required long ExternalChatId { get; init; }

    /// <summary>
    /// The recorded message (any member of an album) to save.
    /// </summary>
    public required long TelegramMessageId { get; init; }

    public required long StatusId { get; init; }
    public required Guid UserId { get; init; }

    /// <summary>
    /// The title given with /save, if any.
    /// </summary>
    public string? Title { get; init; }

    /// <summary>
    /// /aisave: the AI rewrites the text.
    /// </summary>
    public bool Summarize { get; init; }
}

public class SaveByReplyResult
{
    public required SaveByReplyOutcome Outcome { get; init; }
    public long? TelegramMessageId { get; init; }

    /// <summary>
    /// The Telegram id of the message the card belongs to (an album's first member) - where a reaction goes.
    /// </summary>
    public int? SavedExternalMessageId { get; init; }

    /// <summary>
    /// Set when <see cref="Outcome"/> is <see cref="SaveByReplyOutcome.Saved"/> or
    /// <see cref="SaveByReplyOutcome.AlreadySaved"/> - both have a card to link to.
    /// </summary>
    public string? IssueUrl { get; init; }

    /// <summary>
    /// MarkdownV2 "📋 KEY · Org\n{content preview}" text, matching the inline search result
    /// format. Set alongside <see cref="IssueUrl"/>.
    /// </summary>
    public string? IssuePreviewText { get; init; }

    /// <summary>
    /// Documents of the replied-to message (or its album) that weren't saved, to report with whatever the
    /// outcome is.
    /// </summary>
    public IReadOnlyList<SkippedFile> SkippedFiles { get; init; } = [];

    /// <summary>
    /// How the chat confirms a save. Set alongside <see cref="IssueUrl"/>.
    /// </summary>
    public ReplyMode? ReplyMode { get; init; }
}

public enum SaveByReplyOutcome
{
    Saved,

    /// <summary>The chat is in EachMessage mode, where /save has nothing to do.</summary>
    NotNeededInAutoMode,

    /// <summary>The replied-to message was never recorded by the bot.</summary>
    MessageNotTracked,

    /// <summary>
    /// The replied-to message (or its group) already has a card - its content and any new
    /// attachments were just re-synced from the current message state.
    /// </summary>
    AlreadySaved,

    /// <summary>The replied-to message has neither text nor attachments.</summary>
    NothingToSave,

    /// <summary>
    /// A bare /save on a message without text (only attachments): there is nothing to generate the title
    /// from, so the user has to give one.
    /// </summary>
    TitleRequired,

    /// <summary>
    /// The chat chooses part of its destination each time (BRD-365): the user picks where before the card is
    /// created. <see cref="SaveByReplyResult.TelegramMessageId"/> is the message to save.
    /// </summary>
    DestinationRequired,
}

public class InfoByReplyRequest
{
    public required long ExternalChatId { get; init; }
    public required int RepliedExternalMessageId { get; init; }
    public required Guid UserId { get; init; }
}

public class InfoByReplyResult
{
    public required InfoByReplyOutcome Outcome { get; init; }

    /// <summary>Set when <see cref="Outcome"/> is <see cref="InfoByReplyOutcome.Found"/>.</summary>
    public long? IssueId { get; init; }

    /// <summary>Set when <see cref="Outcome"/> is <see cref="InfoByReplyOutcome.Found"/>.</summary>
    public string? IssueUrl { get; init; }

    /// <summary>
    /// MarkdownV2 "📋 KEY · Org\n{content preview}" text, matching the inline search result
    /// format. Set alongside <see cref="IssueUrl"/>.
    /// </summary>
    public string? IssuePreviewText { get; init; }
}

public enum InfoByReplyOutcome
{
    /// <summary>The replied-to message (or its group) already has a card.</summary>
    Found,

    /// <summary>The replied-to message is tracked but hasn't been turned into a card yet.</summary>
    NoCardYet,

    /// <summary>The replied-to message was never recorded by the bot.</summary>
    MessageNotTracked,

    /// <summary>The user doesn't have read access to the card's space.</summary>
    Forbidden,
}
