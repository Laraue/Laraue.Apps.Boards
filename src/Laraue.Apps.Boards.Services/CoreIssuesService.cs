using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.Services.Storage;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.Services.Billing;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.Services.Metrics;
using Laraue.Apps.Boards.Services.Sorting;
using Laraue.Core.DataAccess.EFCore.Extensions;
using Laraue.Core.DateTime.Services.Abstractions;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

using Laraue.Apps.Boards.Services.Members;

namespace Laraue.Apps.Boards.Services;

public interface ICoreIssuesService
{
    /// <summary>
    /// Creates an issue owned by <paramref name="actor"/> from an <see cref="IssueCreateRequest"/>:
    /// only status and creation time are mandatory on it, everything else (content, assignee,
    /// attributes, attachments) is optional and applied via the shared
    /// <see cref="IssueChange{TSelf}"/> setters - same shape as <see cref="Update"/>.
    /// <paramref name="actor"/>'s <see cref="Actor.ApiKeyId"/> (if any) is recorded on the
    /// resulting history entry, so a change made on the owner's behalf by a program (e.g. an MCP
    /// client) is distinguishable from one they made directly.
    /// </summary>
    Task<long> Create(
        Actor actor,
        IssueCreateRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Applies a partial <see cref="IssueUpdateRequest"/> to an issue: only the properties that were
    /// actually set on it are touched and logged to history. One method regardless of whether
    /// the caller is doing a full Web API edit (content + assignee + attributes + attachments
    /// all at once) or a narrow Telegram sync (content only, or linking one already-stored
    /// attachment).
    /// </summary>
    Task Update(
        long issueId,
        Actor actor,
        IssueUpdateRequest request,
        CancellationToken cancellationToken);

    /// <summary>
    /// Soft-deletes the issue, records it in history. Requires a transaction (the epic's status is recalculated
    /// under a lock).
    /// </summary>
    Task Delete(
        long id,
        Actor actor,
        CancellationToken cancellationToken);

    /// <summary>
    /// The issue part of an epic or space delete: soft-deletes the active issues in <paramref name="statusIds"/>,
    /// writes a delete entry to each one's history. Issues deleted earlier keep their own deletion. Doesn't recalculate epic statuses - the epics are being deleted too. Requires a
    /// transaction.
    /// </summary>
    Task DeleteInStatuses(
        IQueryable<long?> statusIds,
        Actor actor,
        DateTime deletedAt,
        CancellationToken cancellationToken);

    /// <summary>
    /// Add issue comment.
    /// </summary>
    Task<long> AddComment(
        long issueId,
        Actor actor,
        string comment,
        IEnumerable<MediaInfo> mediaInfos,
        CancellationToken cancellationToken);

    Task UpdateComment(
        long commentId,
        Actor actor,
        string comment,
        MediaInfo[] newFiles,
        Guid[] deleteAttachmentIds,
        CancellationToken cancellationToken);

    Task DeleteComment(
        long id,
        Actor actor,
        CancellationToken cancellationToken);

    Task UpdateIssuesOrder(
        long[] issueIds,
        long targetIssueId,
        OrderTargetType targetType,
        CancellationToken ct);
    
    /// <summary>
    /// Moves issues to a new status. <paramref name="comment"/>, when given, is posted as a new
    /// comment on every issue actually moved (not on one already at <paramref name="newStatusId"/>)
    /// - the same effect as calling <see cref="AddComment"/> once per moved issue, batched here so
    /// callers get transition-with-comment in one round trip. An issue moving to another epic keeps all its
    /// attribute values, also of attributes switched off there (BRD-179).
    /// </summary>
    Task<Dictionary<string, string>> UpdateIssuesStatus(
        long[] issueIds,
        long newStatusId,
        Actor actor,
        string? comment,
        CancellationToken ct);
}

public class CoreIssuesService(
    DatabaseContext context,
    IDateTimeProvider dateTimeProvider,
    ISpaceCounterService spaceCounterService,
    IIssuePeriodCountService issuePeriodCountService,
    IBillingSubscriptionClient subscriptionClient,
    IOrganizationConcurrencyControlService organizationConcurrencyControlService,
    IIssueNumbersService issueNumbersService,
    IIssueHistoryService historyService,
    IOrganizationLogItemFactory logItemFactory,
    ICoreIssueAttributesService issueAttributesService,
    IMemberProfileReader memberProfileReader,
    ICoreEpicStateService epicStateService,
    BoardsMetrics metrics,
    IStorageReferenceOutbox storageReferenceOutbox)
    : ICoreIssuesService
{
    /// <summary>
    /// A Telegram message wins (the bot creates with the sender's user, no key); otherwise an API key means MCP and
    /// no key means the web app.
    /// </summary>
    private static IssueCreatedVia GetCreatedVia(Actor actor, IssueCreateRequest request)
    {
        if (request.TelegramMessageId is not null)
            return IssueCreatedVia.Telegram;

        return actor.ApiKeyId is null ? IssueCreatedVia.Web : IssueCreatedVia.Mcp;
    }

    public async Task<long> Create(
        Actor actor,
        IssueCreateRequest request,
        CancellationToken cancellationToken)
    {
        var assigneeId = request.AssigneeId.GetValueOrDefault(actor.UserId);

        var issueData = await context.ActiveStatuses()
            .Where(x => x.Id == request.StatusId)
            .Select(x => new
            {
                x.Epic!.SpaceId,
                x.Epic.Space!.OrganizationId,
                x.Epic.Space.Key,
                x.EpicId,
                StatusName = x.Name,
                x.Color,
                SpaceName = x.Epic.Space.Name,
                EpicName = x.Epic.Name,
                EpicIsDefault = x.Epic.IsDefault,
            })
            .FirstOrThrowNotFoundEFAsync("Space was not found", cancellationToken);

        LexoRank? issueLexoRank = null;
        await organizationConcurrencyControlService.ExecuteIssueRankRelatedOperation(
            issueData.OrganizationId,
            async () =>
            {
                var lastLexoRankString = await context.ActiveIssues()
                    .Where(x => x.Status!.Epic!.Space!.OrganizationId == issueData.OrganizationId)
                    .OrderByDescending(x => x.LexoRank)
                    .Select(x => x.LexoRank)
                    .FirstOrDefaultAsync(cancellationToken);

                LexoRank.TryParse(lastLexoRankString, out var lastLexoRank);
                issueLexoRank = lastLexoRank is null ? LexoRank.Middle() : lastLexoRank.GenNext();
            },
            cancellationToken);

        if (issueLexoRank == null)
            throw new InvalidOperationException("Lexo rank should be set here");

        var content = request.Content.GetValueOrDefault();
        var createdVia = GetCreatedVia(actor, request);
        var issue = new Issue
        {
            Content = content,
            Title = request.Title,
            IsTitleSetExplicitly = request.IsTitleSetExplicitly,
            OwnerId = actor.UserId,
            CreatedAt = request.CreatedAt,
            UpdatedAt = request.CreatedAt,
            TelegramMessageId = request.TelegramMessageId,
            CreatedVia = createdVia,
            CreatedByApiKeyId = createdVia is IssueCreatedVia.Mcp ? actor.ApiKeyId : null,
            StatusId = request.StatusId,
            AssigneeId = assigneeId,
            LexoRank = issueLexoRank.ToString(),
        };

        var issueNumber = new IssueNumber
        {
            Number = await spaceCounterService.GetNextNumber(issueData.SpaceId, cancellationToken),
            Issue = issue,
            SpaceId = issueData.SpaceId,
        };

        context.Add(issue);
        context.Add(issueNumber);

        await context.SaveChangesAsync(cancellationToken);

        // Kept in sync with the issue insert above rather than derived by counting Issues on
        // every read - UsageLimitService checks this on every issue creation. Counted in the period
        // Billing says the plan is in now (the rolling month of a Free plan), the same one the limit
        // is checked against.
        var subscription = await subscriptionClient.GetActiveSubscriptionAsync(
            issueData.OrganizationId, actor.UserId, cancellationToken);
        await issuePeriodCountService.Increment(
            issueData.OrganizationId, subscription.LimitPeriodStartedAt, cancellationToken);

        var items = new List<OrganizationLogItem>
        {
            logItemFactory.SpaceChanged(
                oldValue: null,
                new IdName<long>(issueData.SpaceId, issueData.SpaceName)),
            logItemFactory.EpicChanged(
                oldValue: null,
                new IdName<long>(issueData.EpicId, issueData.EpicName)),
        };

        // An issue created in the backlog (the space's default epic) lands in its technical status -
        // not a choice anyone made, so it isn't shown, same as when an issue is moved to the backlog.
        if (!issueData.EpicIsDefault)
        {
            items.Add(
                logItemFactory.StatusChanged(
                    oldValue: null,
                    new IdName<long>(request.StatusId, issueData.StatusName)));
        }

        if (!string.IsNullOrEmpty(content))
            items.Add(logItemFactory.ContentChanged(oldValue: null, newValue: content));

        var assignee = new UserDetails { UserId = assigneeId };
        await memberProfileReader.EnrichUsers(
            issueData.OrganizationId,
            [assignee],
            cancellationToken);

        items.Add(
            logItemFactory.AssigneeChanged(
                oldValue: null,
                new IdName<Guid>(assigneeId, assignee.DisplayName)));

        if (request.Attributes.IsSet)
        {
            items.AddRange(await issueAttributesService.UpdateAttributes(
                issue.Id,
                issueData.OrganizationId,
                request.Attributes.Value.ToArray(),
                cancellationToken));
        }

        if (request.NewAttachments.Count != 0)
        {
            items.AddRange(await AttachIssueFiles(
                issue.Id,
                actor.UserId,
                request.NewAttachments.ToArray(),
                cancellationToken));
        }

        if (request.AttachmentIdsToLink.Count != 0)
        {
            items.AddRange(await LinkExistingAttachments(
                issue.Id,
                request.AttachmentIdsToLink,
                cancellationToken));
        }

        await historyService.Record(
            issue.Id,
            LogEntityType.Issue,
            LogAction.Create,
            issueData.OrganizationId,
            actor,
            request.CreatedAt,
            items,
            cancellationToken);

        await epicStateService.Touch([issueData.EpicId], request.CreatedAt, cancellationToken);
        await epicStateService.RecalculateStatuses([issueData.EpicId], cancellationToken);

        metrics.RecordIssueCreated(request.TelegramMessageId, actor.ApiKeyId);

        return issue.Id;
    }

    /// <summary>
    /// Picks the title after an update. A title from the request wins; it only counts as set by hand
    /// when it differs from the current one, so a client that always re-sends the title (the web app)
    /// doesn't pin a title that Telegram derives. A hand-set title stays; otherwise a system-suggested
    /// one (Telegram's first line or AI summary) applies, and without either the title is unchanged.
    /// <c>IsChosen</c> is true when a client changed the title - only that is worth a history entry, a
    /// suggested title just follows the content change the history already shows. <c>IsSuggested</c> is true when
    /// the suggested title is the one picked.
    /// </summary>
    private static (string Title, bool IsSetExplicitly, bool IsChosen, bool IsSuggested) ResolveTitle(
        IssueUpdateRequest request,
        string currentTitle,
        bool isCurrentExplicit)
    {
        if (request.Title is { IsSet: true, Value: { Length: > 0 } requestedTitle })
        {
            var isChanged = requestedTitle != currentTitle;

            return (requestedTitle, isCurrentExplicit || isChanged, isChanged, false);
        }

        if (isCurrentExplicit)
            return (currentTitle, true, false, false);

        if (request.SuggestedTitle is { } suggestedTitle)
            return (suggestedTitle, false, false, true);

        return (currentTitle, false, false, false);
    }

    public async Task Update(
        long issueId,
        Actor actor,
        IssueUpdateRequest request,
        CancellationToken cancellationToken)
    {
        var date = dateTimeProvider.UtcNow;

        var issueData = await context.ActiveIssues()
            .Where(x => x.Id == issueId)
            .Select(x => new
            {
                x.Status!.EpicId,
                x.Status.Epic!.Space!.OrganizationId,
                x.Content,
                x.Title,
                x.IsTitleSetExplicitly,
                x.AssigneeId,
            })
            .FirstAsyncEF(cancellationToken);

        var items = new List<OrganizationLogItem>();

        Action<UpdateSettersBuilder<Issue>> settersBuilder = builder
            => builder.SetProperty(x => x.UpdatedAt, date);

        var (newTitle, isTitleSetExplicitly, isTitleChosen, isTitleSuggested) = ResolveTitle(
            request, issueData.Title, issueData.IsTitleSetExplicitly);

        // A suggested title taken from the content comes with the content left without it.
        var content = isTitleSuggested && request.ContentWithSuggestedTitle.IsSet
            ? request.ContentWithSuggestedTitle
            : request.Content;

        if (content.IsSet && issueData.Content != content.Value)
        {
            var newContent = content.Value;
            settersBuilder += builder => builder.SetProperty(x => x.Content, newContent);
            items.Add(logItemFactory.ContentChanged(issueData.Content, newContent));
        }

        if (isTitleSetExplicitly != issueData.IsTitleSetExplicitly)
            settersBuilder += builder => builder.SetProperty(x => x.IsTitleSetExplicitly, isTitleSetExplicitly);

        if (newTitle != issueData.Title)
        {
            settersBuilder += builder => builder.SetProperty(x => x.Title, newTitle);

            // A suggested title usually just follows the content change the history shows, but a title split off
            // the content isn't in it any more - so its change is recorded too.
            if (isTitleChosen || (isTitleSuggested && request.ContentWithSuggestedTitle.IsSet))
                items.Add(logItemFactory.TitleChanged(issueData.Title, newTitle));
        }

        if (request.AssigneeId.IsSet && issueData.AssigneeId != request.AssigneeId.Value)
        {
            var assigneeId = request.AssigneeId.Value;
            var oldAssigneeId = issueData.AssigneeId;

            var oldAssignee = new UserDetails { UserId = oldAssigneeId };
            var newAssignee = new UserDetails { UserId = assigneeId };
            await memberProfileReader.EnrichUsers(
                issueData.OrganizationId,
                [oldAssignee, newAssignee],
                cancellationToken);

            settersBuilder += builder => builder.SetProperty(x => x.AssigneeId, assigneeId);

            items.Add(logItemFactory.AssigneeChanged(
                new IdName<Guid>(oldAssigneeId, oldAssignee.DisplayName),
                new IdName<Guid>(assigneeId, newAssignee.DisplayName)));
        }

        await context.ActiveIssues()
            .Where(x => x.Id == issueId)
            .ExecuteUpdateAsync(settersBuilder, cancellationToken);

        if (request.NewAttachments.Count != 0)
        {
            items.AddRange(await AttachIssueFiles(
                issueId,
                actor.UserId,
                request.NewAttachments.ToArray(),
                cancellationToken));
        }

        if (request.AttachmentIdsToLink.Count != 0)
        {
            items.AddRange(await LinkExistingAttachments(
                issueId,
                request.AttachmentIdsToLink,
                cancellationToken));
        }

        if (request.AttachmentIdsToUnlink.Count != 0)
        {
            items.AddRange(await DetachIssueAttachments(
                issueId,
                request.AttachmentIdsToUnlink,
                cancellationToken));
        }

        if (request.Attributes.IsSet)
        {
            items.AddRange(await issueAttributesService.UpdateAttributes(
                issueId,
                issueData.OrganizationId,
                request.Attributes.Value.ToArray(),
                cancellationToken));
        }

        var recorded = await historyService.RecordIfChanged(
            issueId,
            LogEntityType.Issue,
            LogAction.Update,
            issueData.OrganizationId,
            actor,
            date,
            items,
            cancellationToken);

        if (recorded)
            await epicStateService.Touch([issueData.EpicId], date, cancellationToken);
    }

    /// <summary>
    /// Links any number of already-persisted attachments to an issue in one round trip - ids
    /// already linked to any issue are silently skipped. Batched so a Telegram media group with
    /// several attachments doesn't cost a query+insert per attachment.
    /// </summary>
    private async Task<OrganizationLogItem[]> LinkExistingAttachments(
        long issueId,
        IReadOnlyCollection<Guid> attachmentIds,
        CancellationToken cancellationToken)
    {
        var alreadyLinkedIds = await context.IssueAttachments
            .Where(x => attachmentIds.Contains(x.AttachmentId))
            .Select(x => x.AttachmentId)
            .ToArrayAsyncEF(cancellationToken);

        var idsToLink = attachmentIds.Except(alreadyLinkedIds).ToArray();

        if (idsToLink.Length == 0)
            return [];

        var attachmentsData = await context.Attachments
            .Where(x => idsToLink.Contains(x.Id))
            .Select(x => new { x.Id, x.PreviewFileId, x.File!.Name })
            .ToArrayAsyncEF(cancellationToken);

        context.AddRange(
            attachmentsData.Select(x => new IssueAttachment { IssueId = issueId, AttachmentId = x.Id }));

        await context.SaveChangesAsync(cancellationToken);

        return attachmentsData
            .Select(x => logItemFactory.AttachmentAdded(x.PreviewFileId, x.Name))
            .ToArray();
    }

    public async Task Delete(
        long id,
        Actor actor,
        CancellationToken cancellationToken)
    {
        var issueData = await context.ActiveIssues()
            .Where(x => x.Id == id)
            .Select(x => new
            {
                Key = new IssueKey(x.Status!.Epic!.Space!.Key, x.IssueNumber!.Number),
                x.Status.Epic.Space.OrganizationId,
                x.Status.EpicId,
            })
            .FirstAsyncEF(cancellationToken);

        await historyService.Record(
            id,
            LogEntityType.Issue,
            LogAction.Delete,
            issueData.OrganizationId,
            actor,
            dateTimeProvider.UtcNow,
            items: null,
            cancellationToken);

        var deletedAt = dateTimeProvider.UtcNow;

        await context.ActiveIssues()
            .Where(x => x.Id == id)
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.DeletedAt, deletedAt)
                .SetProperty(p => p.DeletedByUserId, actor.UserId),
                cancellationToken);

        await epicStateService.RecalculateStatuses([issueData.EpicId], cancellationToken);

        metrics.RecordIssueDeleted();
    }

    public async Task DeleteInStatuses(
        IQueryable<long?> statusIds,
        Actor actor,
        DateTime deletedAt,
        CancellationToken cancellationToken)
    {
        var issues = await context.ActiveIssues()
            .Where(x => statusIds.Contains(x.StatusId))
            .Select(x => new
            {
                x.Id,
                x.Status!.Epic!.Space!.OrganizationId,
            })
            .ToArrayAsyncEF(cancellationToken);

        if (issues.Length == 0)
            return;

        var issueIds = issues
            .Select(x => x.Id)
            .ToArray();

        foreach (var organizationIssues in issues.GroupBy(x => x.OrganizationId))
        {
            await historyService.RecordMany(
                organizationIssues
                    .Select(x => x.Id)
                    .ToArray(),
                LogEntityType.Issue,
                LogAction.Delete,
                organizationIssues.Key,
                actor,
                deletedAt,
                cancellationToken);
        }

        await context.ActiveIssues()
            .Where(x => issueIds.Contains(x.Id))
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.DeletedAt, deletedAt)
                .SetProperty(p => p.DeletedByUserId, actor.UserId),
                cancellationToken);
    }

    public async Task<long> AddComment(
        long issueId,
        Actor actor,
        string comment,
        IEnumerable<MediaInfo> mediaInfos,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var issueData = await context.ActiveIssues()
            .Where(x => x.Id == issueId)
            .Select(x => new
            {
                x.Status!.Epic!.Space!.OrganizationId,
            })
            .FirstAsyncEF(cancellationToken);

        var issueComment = new IssueComment
        {
            Text = comment,
            IssueId = issueId,
            OwnerId = actor.UserId,
            CreatedAt = dateTimeProvider.UtcNow,
            UpdatedAt = dateTimeProvider.UtcNow,
        };

        context.Add(issueComment);

        var attachments = new List<IssueCommentAttachment>();

        foreach (var mediaInfo in mediaInfos)
        {
            var attachment = new IssueCommentAttachment
            {
                Comment = issueComment,
                Attachment = GetAttachmentEntity(actor.UserId, mediaInfo),
            };
        
            attachments.Add(attachment);
        }
        
        context.AddRange(attachments);
        await context.SaveChangesAsync(cancellationToken);

        var items = new List<OrganizationLogItem>
        {
            logItemFactory.ContentChanged(oldValue: null, newValue: comment),
        };

        foreach (var attachment in attachments)
        {
            items.Add(
                logItemFactory.AttachmentAdded(
                    attachment.Attachment!.PreviewFileId,
                    attachment.Attachment.File!.Name));
        }

        await historyService.Record(
            issueComment.Id,
            LogEntityType.Comment,
            LogAction.Create,
            issueData.OrganizationId,
            actor,
            dateTimeProvider.UtcNow,
            items,
            cancellationToken);

        return issueComment.Id;
    }

    public async Task UpdateComment(
        long commentId,
        Actor actor,
        string comment,
        MediaInfo[] newFiles,
        Guid[] deleteAttachmentIds,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();

        var commentData = await context.ActiveIssueComments()
            .Where(x => x.Id == commentId)
            .Select(x => new
            {
                x.IssueId,
                x.Issue!.Status!.Epic!.Space!.OrganizationId,
                x.Text,
            })
            .FirstAsyncEF(cancellationToken);

        var items = new List<OrganizationLogItem>();

        if (commentData.Text != comment)
        {
            await context.ActiveIssueComments()
                .Where(x => x.Id == commentId)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(p => p.Text, _ => comment),
                    cancellationToken);

            items.Add(logItemFactory.ContentChanged(commentData.Text, comment));
        }

        var commentAttachments = new List<IssueCommentAttachment>();
        
        foreach (var mediaInfo in newFiles)
        {
            var attachment = new IssueCommentAttachment
            {
                CommentId = commentId,
                Attachment = GetAttachmentEntity(actor.UserId, mediaInfo),
            };
        
            commentAttachments.Add(attachment);
        }

        if (commentAttachments.Count > 0)
        {
            context.AddRange(commentAttachments);
            await context.SaveChangesAsync(cancellationToken);

            foreach (var commentAttachment in commentAttachments)
            {
                items.Add(
                    logItemFactory.AttachmentAdded(
                        commentAttachment.Attachment!.PreviewFileId,
                        commentAttachment.Attachment.File!.Name));
            }
        }

        if (deleteAttachmentIds.Length != 0)
        {
            var deletableAttachments = await context.IssueCommentsAttachments
                .Where(x => x.CommentId == commentId)
                .Where(x => deleteAttachmentIds.Contains(x.AttachmentId))
                .Select(x => new
                {
                    x.AttachmentId,
                    x.Attachment!.PreviewFileId,
                    x.Attachment.File!.Name,
                })
                .ToListAsyncEF(cancellationToken);

            var removedAttachments = context.Attachments
                .Where(x => deletableAttachments.Select(a => a.AttachmentId).Contains(x.Id));
            await storageReferenceOutbox.QueueDelete(removedAttachments, cancellationToken);
            await removedAttachments.ExecuteDeleteAsync(cancellationToken);

            foreach (var attachment in deletableAttachments)
            {
                items.Add(
                    logItemFactory.AttachmentRemoved(
                        attachment.PreviewFileId,
                        attachment.Name));
            }
        }

        await historyService.RecordIfChanged(
            commentId,
            LogEntityType.Comment,
            LogAction.Update,
            commentData.OrganizationId,
            actor,
            dateTimeProvider.UtcNow,
            items,
            cancellationToken);
    }

    public async Task DeleteComment(
        long id,
        Actor actor,
        CancellationToken cancellationToken)
    {
        context.Database.EnsureTransactionStarted();
        
        var commentData = await context.ActiveIssueComments()
            .Where(x => x.Id == id)
            .Select(x => new
            {
                x.IssueId,
                x.Issue!.Status!.Epic!.Space!.OrganizationId,
                x.Text,
            })
            .FirstAsyncEF(cancellationToken);

        var commentAttachments = context.IssueCommentsAttachments
            .Where(x => x.CommentId == id)
            .Select(x => x.Attachment!);
        await storageReferenceOutbox.QueueDelete(commentAttachments, cancellationToken);
        await commentAttachments.ExecuteDeleteAsync(cancellationToken);

        var deletedAt = dateTimeProvider.UtcNow;

        await context.ActiveIssueComments()
            .Where(x => x.Id == id)
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.DeletedAt, deletedAt)
                .SetProperty(p => p.DeletedByUserId, actor.UserId),
                cancellationToken);

        await historyService.Record(
            id,
            LogEntityType.Comment,
            LogAction.Delete,
            commentData.OrganizationId,
            actor,
            dateTimeProvider.UtcNow,
            items: null,
            cancellationToken);
    }

    public async Task UpdateIssuesOrder(
        long[] issueIds,
        long targetIssueId,
        OrderTargetType targetType,
        CancellationToken ct)
    {
        var organizationData = await context.ActiveIssues()
            .Where(x => x.Id == targetIssueId)
            .Select(x => new { x.Status!.Epic!.Space!.OrganizationId })
            .FirstAsyncEF(ct);

        var organizationId = organizationData.OrganizationId;
        await organizationConcurrencyControlService.ExecuteIssueRankRelatedOperation(
            organizationId,
            () => ChangesIssuesOrderInternal(organizationId, issueIds, targetIssueId, targetType, ct),
            ct);
    }
    
    public async Task<Dictionary<string, string>> UpdateIssuesStatus(
        long[] issueIds,
        long newStatusId,
        Actor actor,
        string? comment,
        CancellationToken ct)
    {
        context.Database.EnsureTransactionStarted();
        
        var issuesToUpdate = await context.ActiveIssues()
            .Where(i => ((IEnumerable<long>)issueIds).Contains(i.Id))
            .Where(i => i.StatusId != newStatusId)
            .Select(i => new
            {
                i.Id,
                i.Status!.Epic!.SpaceId,
                i.Status!.Epic!.Space!.OrganizationId,
                StatusName = i.Status.Name,
                i.StatusId,
                WasCompleted = i.Status.Category == StatusCategory.Completed,
                i.Status.Color,
                i.Status.EpicId,
                EpicName = i.Status.Epic.Name,
                SpaceName = i.Status.Epic.Space.Name,
                SpaceKey = i.Status.Epic.Space.Key,
                i.IssueNumber!.Number,
            })
            .ToListAsyncEF(ct);
        
        var newStatusData = await context.ActiveStatuses()
            .Where(i => i.Id == newStatusId)
            .Select(i => new
            {
                i.Epic!.SpaceId,
                i.Epic!.Space!.OrganizationId,
                StatusName = i.Name,
                IsCompleted = i.Category == StatusCategory.Completed,
                i.Color,
                i.EpicId,
                EpicName = i.Epic.Name,
                EpicIsDefault = i.Epic.IsDefault,
                SpaceName = i.Epic.Space.Name,
            })
            .FirstOrThrowNotFoundEFAsync($"Status: {newStatusId} is not found", ct);

        // TODO - If organization can be changed, is it possible to pass issues from different orgs? Or we will leave that limit?
        if (issuesToUpdate.Any(x => x.OrganizationId != newStatusData.OrganizationId))
            throw new InvalidOperationException("Change issue status works only inside the organization");
        
        await context.ActiveIssues()
            .Where(i => ((IEnumerable<long>)issueIds).Contains(i.Id))
            .ExecuteUpdateAsync(
                upd =>
                {
                    upd
                        .SetProperty(x => x.StatusId, newStatusId)
                        .SetProperty(x => x.UpdatedAt, dateTimeProvider.UtcNow);
                },
                ct);

        // A moved issue goes to the top of its new column, otherwise it keeps its old place among the
        // older issues and the user has to scroll to find it (BRD-412).
        var movedIssueIds = issuesToUpdate.Select(x => x.Id).ToArray();
        if (movedIssueIds.Length > 0)
        {
            await organizationConcurrencyControlService.ExecuteIssueRankRelatedOperation(
                newStatusData.OrganizationId,
                () => MoveIssuesToTopAsync(newStatusData.OrganizationId, movedIssueIds, ct),
                ct);
        }

        // A status can belong to another epic, so the epics the issues left change too.
        await epicStateService.RecalculateStatuses(
            issuesToUpdate
                .Select(x => x.EpicId)
                .Append(newStatusData.EpicId)
                .Distinct()
                .ToArray(),
            ct);

        foreach (var issue in issuesToUpdate)
        {
            var logEntry = new OrganizationLog
            {
                CreatedAt = dateTimeProvider.UtcNow,
                EntityId = issue.Id,
                EntityType = LogEntityType.Issue,
                Action = LogAction.Update,
                OrganizationId = issue.OrganizationId,
                OwnerId = actor.UserId,
                ApiKeyId = actor.ApiKeyId,
                Items = [],
            };

            if (issue.SpaceId != newStatusData.SpaceId)
            {
                logEntry.Items.Add(
                    logItemFactory.SpaceChanged(
                        new IdName<long>(issue.SpaceId, issue.SpaceName),
                        new IdName<long>(newStatusData.SpaceId, newStatusData.SpaceName)));
            }

            if (issue.EpicId != newStatusData.EpicId)
            {
                logEntry.Items.Add(
                    logItemFactory.EpicChanged(
                        new IdName<long>(issue.EpicId, issue.EpicName),
                        new IdName<long>(newStatusData.EpicId, newStatusData.EpicName)));
            }

            // Moving an issue to the backlog (the space's default epic) is shown as the epic change
            // alone - the backlog status it lands in is a technical detail, as when creating an issue.
            var isMovedToBacklog = issue.EpicId != newStatusData.EpicId && newStatusData.EpicIsDefault;
            if (!isMovedToBacklog)
            {
                logEntry.Items.Add(
                    logItemFactory.StatusChanged(
                        new IdName<long>(issue.StatusId, issue.StatusName),
                        new IdName<long>(newStatusId, newStatusData.StatusName)));
            }

            context.OrganizationLogs.Add(logEntry);
        }
        
        await context.SaveChangesAsync(ct);

        if (newStatusData.IsCompleted)
        {
            metrics.RecordIssuesCompleted(issuesToUpdate.Count(x => !x.WasCompleted));
        }

        if (!string.IsNullOrWhiteSpace(comment))
        {
            foreach (var issue in issuesToUpdate)
            {
                await AddComment(issue.Id, actor, comment, [], ct);
            }
        }

        var issuesWithUpdatedSpace = issuesToUpdate
            .Where(i => i.SpaceId != newStatusData.SpaceId)
            .ToArray();
        
        // Issue with non updated space
        var oldToNewKeyMap = issuesToUpdate
            .Except(issuesWithUpdatedSpace)
            .Select(x => new IssueKey(x.SpaceKey, x.Number).ToString())
            .ToDictionary(x => x, x => x);

        if (issuesWithUpdatedSpace.Length == 0)
            return oldToNewKeyMap;
        
        var affectedIssueNumbers = context.IssueNumbers
            .Where(i => issuesWithUpdatedSpace.Select(x => x.Id).Contains(i.IssueId));
        
        await issueNumbersService.UpdateIssueNumbers(affectedIssueNumbers, newStatusData.SpaceId, ct);

        var updatedIssueKeyByIssueId = await context.ActiveIssues()
            .Where(x => issuesWithUpdatedSpace.Select(y => y.Id).Contains(x.Id))
            .Select(x => new
            {
                Key = new IssueKey(x.Status!.Epic!.Space!.Key, x.IssueNumber!.Number),
                x.Id
            })
            .ToDictionaryAsyncEF(x => x.Id, x => x.Key, ct);
        
        foreach (var issueWithUpdatedSpace in issuesWithUpdatedSpace)
        {
            var key = updatedIssueKeyByIssueId[issueWithUpdatedSpace.Id];
            
            oldToNewKeyMap.Add(
                new IssueKey(issueWithUpdatedSpace.SpaceKey, issueWithUpdatedSpace.Number).ToString(),
                key.ToString());
        }
        
        return oldToNewKeyMap;
    }

    /// <summary>
    /// Gives the issues ranks lower than any other issue of the organization, keeping their relative order.
    /// </summary>
    private async Task MoveIssuesToTopAsync(long organizationId, long[] issueIds, CancellationToken ct)
    {
        var lowestRankString = await context.ActiveIssues()
            .Where(x => x.Status!.Epic!.Space!.OrganizationId == organizationId)
            .Where(x => !((IEnumerable<long>)issueIds).Contains(x.Id))
            .OrderBy(x => x.LexoRank)
            .Select(x => x.LexoRank)
            .FirstOrDefaultAsyncEF(ct);

        var orderedIssueIds = await context.ActiveIssues()
            .Where(x => ((IEnumerable<long>)issueIds).Contains(x.Id))
            .OrderBy(x => x.LexoRank)
            .Select(x => x.Id)
            .ToArrayAsyncEF(ct);

        // Compute every rank before writing anything, the caller may retry after a rebalance.
        // Going from the last issue to the first keeps each one below the next.
        var next = lowestRankString is null ? null : LexoRank.Parse(lowestRankString);
        var newRanks = new string[orderedIssueIds.Length];
        for (var i = orderedIssueIds.Length - 1; i >= 0; i--)
        {
            var rank = LexoRank.Between(null, next);
            newRanks[i] = rank.ToString();
            next = rank;
        }

        for (var i = 0; i < orderedIssueIds.Length; i++)
        {
            var issueId = orderedIssueIds[i];
            var newRank = newRanks[i];
            await context.ActiveIssues()
                .Where(x => x.Id == issueId)
                .ExecuteUpdateAsync(upd => upd.SetProperty(x => x.LexoRank, newRank), ct);
        }
    }

    private async Task ChangesIssuesOrderInternal(
        long organizationId,
        long[] issueIds,
        long targetIssueId,
        OrderTargetType targetType,
        CancellationToken ct)
    {
        var allIds = issueIds
            .Concat([targetIssueId])
            .ToArray();
        
        var targetRank = await context.ActiveIssues()
            .Where(x => x.Id == targetIssueId)
            .Select(x => x.LexoRank)
            .FirstOrDefaultAsyncEF(ct);

        var closestRank = await context.ActiveIssues()
            .Where(x => x.Status!.Epic!.Space!.OrganizationId == organizationId)
            .Where(x => !((IEnumerable<long>)allIds).Contains(x.Id))
            .Where(x => targetType == OrderTargetType.After
                ? x.LexoRank.CompareTo(targetRank) > 0
                : x.LexoRank.CompareTo(targetRank) < 0)
            .ApplySorting(
                x => x.LexoRank,
                targetType == OrderTargetType.After ? SortingDirection.Ascending : SortingDirection.Descending)
            .Select(x => x.LexoRank)
            .FirstOrDefaultAsync(ct);
        
        var targetLexoRank = targetRank is not null ? LexoRank.Parse(targetRank) : null;
        var closestLexoRank = closestRank is not null ? LexoRank.Parse(closestRank) : null;

        var (previous, next) = targetType == OrderTargetType.After
            ? (targetLexoRank, closestLexoRank)
            : (closestLexoRank, targetLexoRank);
        
        // Compute every rank before attaching anything: when the space runs out on a later issue,
        // the caller rebalances and retries, and an issue attached by this attempt would be
        // attached twice (BRD-389).
        var newRanks = new LexoRank[issueIds.Length];
        for (var i = 0; i < issueIds.Length; i++)
        {
            newRanks[i] = LexoRank.Between(previous, next);
            previous = newRanks[i];
        }

        for (var i = 0; i < issueIds.Length; i++)
        {
            var entity = new Issue
            {
                Id = issueIds[i],
                LexoRank = newRanks[i].ToString(),
            };

            context.Attach(entity);
            context.Entry(entity).Property(x => x.LexoRank).IsModified = true;
        }
        
        await context.SaveChangesAsync(ct);
    }

    private async Task<OrganizationLogItem[]> AttachIssueFiles(
        long issueId,
        Guid ownerId,
        MediaInfo[] mediaInfos,
        CancellationToken cancellationToken)
    {
        foreach (var mediaInfo in mediaInfos)
        {
            var attachment = new IssueAttachment
            {
                IssueId = issueId,
                Attachment = GetAttachmentEntity(ownerId, mediaInfo),
            };
        
            context.Add(attachment);
        }
        
        await context.SaveChangesAsync(cancellationToken);

        return mediaInfos
            .Select(x => logItemFactory.AttachmentAdded(x.OriginalFileId, x.FileName))
            .ToArray();
    }

    private async Task<OrganizationLogItem[]> DetachIssueAttachments(long issueId, IEnumerable<Guid> attachmentIds, CancellationToken cancellationToken)
    {
        var attachments = await context.IssueAttachments
            .Where(x => x.IssueId == issueId)
            .Where(x => attachmentIds.Contains(x.AttachmentId))
            .Select(x => x.Attachment!)
            .Select(x => new { x.Id, x.File!.Name, x.PreviewFileId })
            .ToListAsyncEF(cancellationToken);

        var removedAttachments = context.Attachments
            .Where(x => attachments.Select(a => a.Id).Contains(x.Id));
        await storageReferenceOutbox.QueueDelete(removedAttachments, cancellationToken);
        await removedAttachments.ExecuteDeleteAsync(cancellationToken);

        return attachments
            .Select(x => logItemFactory.AttachmentRemoved(x.PreviewFileId, x.Name))
            .ToArray();
    }

    private Attachment GetAttachmentEntity(Guid ownerId, MediaInfo mediaInfo)
    {
        return new Attachment
        {
            CreatedAt = dateTimeProvider.UtcNow,
            OwnerId = ownerId,
            PreviewFileId = mediaInfo.PreviewFileId,
            FileId = mediaInfo.OriginalFileId,
            Type = mediaInfo.Type,
        };
    }
}

public enum OrderTargetType
{
    After,
    Before,
}
