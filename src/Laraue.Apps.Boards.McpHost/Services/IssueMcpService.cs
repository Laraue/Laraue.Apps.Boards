using Laraue.Apps.Boards.Common;
using Laraue.Apps.Boards.DataAccess;
using Laraue.Apps.Boards.DataAccess.Enums;
using Laraue.Apps.Boards.DataAccess.Models;
using Laraue.Apps.Boards.McpHost.Resources;
using Laraue.Apps.Boards.Services;
using Laraue.Apps.Boards.Services.Storage;
using Laraue.Apps.Boards.Services.Attributes;
using Laraue.Apps.Boards.Services.Backlog;
using Laraue.Apps.Boards.Services.Members;
using Laraue.Apps.Boards.Services.AttributeRequests;
using Laraue.Apps.Boards.Services.History;
using Laraue.Apps.Boards.Services.Links;
using Laraue.Apps.Boards.Services.Sources;
using Laraue.Core.DataAccess.Contracts;
using Laraue.Core.DataAccess.EFCore.Extensions;
using Laraue.Core.DateTime.Services.Abstractions;
using Laraue.Core.Exceptions.Web;
using LinqToDB.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Laraue.Apps.Boards.McpHost.Services;

/// <summary>
/// Backs <see cref="Laraue.Apps.Boards.McpHost.Tools.IssueTools"/> - the tool type is a thin MCP
/// adapter (attributes + parameter descriptions only), this is where the actual query/permission/
/// mutation logic lives. Goes through the exact same <see cref="IAccessService"/> checks and
/// <see cref="ICoreIssuesService"/> calls the REST API uses - no new permission or mutation logic.
/// </summary>
public interface IIssueMcpService
{
    Task<IssueListPage> ListIssues(
        OrganizationAuthData authData,
        string? spaceKey,
        long? epicId,
        long? statusId,
        int? statusCategoryId,
        Guid? assigneeId,
        bool excludeBlocked,
        int? page,
        int? count,
        CancellationToken cancellationToken);

    /// <summary>
    /// One page of an issue's comments, oldest first. Kept out of <see cref="GetIssue"/> (which only
    /// returns a count), so a long discussion doesn't bloat every issue read.
    /// </summary>
    Task<IssueCommentPage> ListIssueComments(
        OrganizationAuthData authData,
        string issueKey,
        int? page,
        int? count,
        CancellationToken cancellationToken);

    /// <summary>
    /// One page of an issue's change history (the issue and its comments), newest first - read through
    /// the same <see cref="IOrganizationHistoryReader"/> as REST's issue history, flattened into
    /// readable change lines.
    /// </summary>
    Task<IssueHistoryPage> GetIssueHistory(
        OrganizationAuthData authData,
        string issueKey,
        int? page,
        int? count,
        CancellationToken cancellationToken);

    Task<IssueDetail> GetIssue(
        OrganizationAuthData authData,
        string issueKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// Links two issues: "<paramref name="issueKey"/> [<paramref name="relation"/>] <paramref name="otherIssueKey"/>",
    /// <paramref name="relation"/> being an <see cref="IssueLinkRelation"/> name. Needs CanUpdateIssue on the
    /// issue and CanRead on the other one - the same checks as REST's <c>IssueLinksService.AddLink</c>.
    /// </summary>
    Task CreateIssueLink(
        OrganizationAuthData authData,
        string issueKey,
        string relation,
        string otherIssueKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// Removes the link between two issues, whatever its type, with the same checks as
    /// <see cref="CreateIssueLink"/>.
    /// </summary>
    Task DeleteIssueLink(
        OrganizationAuthData authData,
        string issueKey,
        string otherIssueKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves the issue to <paramref name="statusId"/> - any status the caller can move issues to
    /// (via <see cref="IAccessService.CanMoveToStatus"/>), not necessarily one in the issue's
    /// current epic; moving to a different epic's status is the REST API's own behavior too,
    /// nothing MCP-specific. Call <see cref="ListStatuses"/> first to find a valid id. A backlog's status
    /// is reported as not found (BRD-395): <see cref="MoveToBacklog"/> moves an issue there.
    /// <paramref name="comment"/>, when given, is posted as a new comment on the issue in the same
    /// call - omit it to just move the status with no comment.
    /// </summary>
    Task<IssueReference> EditIssueStatus(
        OrganizationAuthData authData,
        string issueKey,
        long statusId,
        string? comment,
        CancellationToken cancellationToken);

    /// <summary>
    /// Moves the issue to the backlog of <paramref name="spaceKey"/> (BRD-395) - the backlog has a single status,
    /// never picked by id. Same permissions as <see cref="EditIssueStatus"/>.
    /// </summary>
    Task<IssueReference> MoveToBacklog(
        OrganizationAuthData authData,
        string issueKey,
        string spaceKey,
        string? comment,
        CancellationToken cancellationToken);

    /// <summary>
    /// Creates an issue in the space <paramref name="statusId"/> belongs to - call
    /// <see cref="ListStatuses"/> first to find one; the destination space is derived entirely
    /// from it, same as the REST API's own <c>IssuesService.Create</c> (no separate space
    /// parameter to cross-validate against). <paramref name="assigneeId"/> must belong to the
    /// caller's organization (same check REST's <c>IssuesService.Create</c> runs) - omit it to
    /// assign the issue to the caller, same default <c>ICoreIssuesService.Create</c> itself falls
    /// back to when nothing is set. <paramref name="attributes"/> maps attribute id to a
    /// plain-text value (see <see cref="ListAttributes"/> for the ids/types/expected format per
    /// attribute) - omit or pass null/empty to leave every attribute unset. <paramref name="files"/>
    /// are attached in addition to any already on the issue (there are none yet, for a new issue).
    /// <paramref name="title"/> is required (max 256 characters) - only Telegram derives a title from the content.
    /// A backlog's status is reported as not found (BRD-395): <see cref="CreateBacklogIssue"/> creates an issue there.
    /// Returns the new issue's key.
    /// </summary>
    Task<string> CreateIssue(
        OrganizationAuthData authData,
        string content,
        string title,
        long statusId,
        Guid? assigneeId,
        IReadOnlyDictionary<long, string>? attributes,
        IReadOnlyList<FileAttachment>? files,
        CancellationToken cancellationToken);

    /// <summary>
    /// Creates an issue in the backlog of <paramref name="spaceKey"/> (BRD-395) - the backlog has a single status,
    /// never picked by id. Otherwise the same as <see cref="CreateIssue"/>. Returns the new issue's key.
    /// </summary>
    Task<string> CreateBacklogIssue(
        OrganizationAuthData authData,
        string content,
        string title,
        string spaceKey,
        Guid? assigneeId,
        IReadOnlyDictionary<long, string>? attributes,
        IReadOnlyList<FileAttachment>? files,
        CancellationToken cancellationToken);

    /// <summary>
    /// <paramref name="assigneeId"/> must belong to the caller's organization (same check REST's
    /// <c>IssuesService.Update</c> runs) - omit it to leave the current assignee untouched.
    /// <paramref name="attributes"/> maps attribute id to a plain-text value, same as
    /// <see cref="CreateIssue"/> - a <c>null</c> (omitted) dictionary leaves every attribute
    /// untouched, while an empty (but non-null) one clears every attribute the issue currently
    /// has. <paramref name="files"/> are attached in addition to the issue's existing
    /// attachments. <paramref name="removeAttachmentIds"/> removes existing attachments by id
    /// (see <see cref="GetIssue"/>'s <c>Attachments</c>) - both can be given in the same call to
    /// replace one attachment with another. <paramref name="title"/> is required, like the content (the
    /// caller re-sends the current title to keep it).
    /// </summary>
    Task EditIssue(
        OrganizationAuthData authData,
        string issueKey,
        string content,
        string title,
        Guid? assigneeId,
        IReadOnlyDictionary<long, string>? attributes,
        IReadOnlyList<FileAttachment>? files,
        IReadOnlyList<Guid>? removeAttachmentIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Soft-deletes an issue - same <c>CanDeleteIssue</c> permission check and
    /// <c>ICoreIssuesService.Delete</c> call REST's own <c>IssuesService.Delete</c> uses. The
    /// issue stops appearing anywhere except its own audit trail, matching the soft-delete
    /// convention documented in AGENTS.md.
    /// </summary>
    Task DeleteIssue(
        OrganizationAuthData authData,
        string issueKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// Who the API key acts as: the user and the organization.
    /// </summary>
    Task<MeInfo> GetMe(
        OrganizationAuthData authData,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists the spaces available to the caller (same set the REST API's own
    /// <c>SpacesController.GetAll</c> returns) - the keys <see cref="ListIssues"/>'s
    /// <c>spaceKey</c> filter and <see cref="ListStatuses"/> take. Not paginated, same as the
    /// REST endpoint - an organization's space count is naturally small.
    /// </summary>
    /// <summary>
    /// A space's description and links (BRD-312) - context on what the space is and where its repositories, docs and
    /// designs live. 404 when the space doesn't exist or the caller can't read it.
    /// </summary>
    Task<SpaceDetail> GetSpace(
        OrganizationAuthData authData,
        string spaceKey,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<SpaceSummary>> ListSpaces(
        OrganizationAuthData authData,
        CancellationToken cancellationToken);

    /// <summary>
    /// One page of epics - of the one space <paramref name="spaceKey"/> names (404 when it doesn't
    /// exist or isn't readable), or of every space the caller can read when it's omitted, where
    /// unreadable spaces are just left out. Paginated, unlike <see cref="ListSpaces"/>: epics keep
    /// accumulating (one per sprint), and without a space they span the whole organization.
    /// </summary>
    Task<EpicListPage> ListEpics(
        OrganizationAuthData authData,
        string? spaceKey,
        int? page,
        int? count,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists the statuses available in a space, grouped by epic - the ids a caller can pass to
    /// <see cref="CreateIssue"/>/<see cref="EditIssueStatus"/>. The backlog isn't listed: its single status is
    /// technical and never picked by id (BRD-395).
    /// </summary>
    Task<IReadOnlyList<EpicStatusSummary>> ListStatuses(
        OrganizationAuthData authData,
        string spaceKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists the custom attributes of the caller's organization, in its order - the ids/types a caller can pass to
    /// <see cref="CreateIssue"/>/<see cref="EditIssue"/>'s <c>attributes</c> map, and for list-typed attributes, the
    /// allowed values (each with its own id, to pass as the value). With <paramref name="epicId"/>, only those used in
    /// that epic (BRD-179): an issue there can't get a value for the others. A space's backlog is an epic too, following
    /// the space's settings.
    /// </summary>
    Task<IReadOnlyList<AttributeSummary>> ListAttributes(
        OrganizationAuthData authData,
        long? epicId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Lists organization members visible to the caller (same set the REST API's
    /// <c>OrganizationsController.GetMembers</c> returns) - the ids <see cref="ListIssues"/>'s
    /// <c>assigneeId</c> filter takes. Not paginated, same as the REST endpoint - organization
    /// membership is naturally small. <paramref name="spaceKey"/> narrows the result to members
    /// visible in that one space (same resolution/permission check <see cref="ListStatuses"/>
    /// runs) - useful when picking an <c>assigneeId</c> for <see cref="CreateIssue"/>/
    /// <see cref="EditIssue"/> in that space, since an assignee needs to actually be able to see
    /// the issue there. Omit it to list every member visible anywhere, same as before.
    /// </summary>
    Task<IReadOnlyList<MemberSummary>> ListMembers(
        OrganizationAuthData authData,
        string? spaceKey,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads an attachment's original file content (an issue's or a comment's), by the id
    /// <see cref="GetIssue"/>/<see cref="ListIssueComments"/> expose - not a separate file id, so there's
    /// only ever one id per attachment for a caller to track. No permission check, same as REST's file
    /// endpoint: the id is an unguessable GUID the caller could only have got from something they can read.
    /// </summary>
    Task<FileContent> GetAttachmentContent(
        Guid attachmentId,
        CancellationToken cancellationToken);

    /// <summary>Returns the new comment's id. <paramref name="files"/> become the comment's attachments.</summary>
    Task<long> CreateComment(
        OrganizationAuthData authData,
        string issueKey,
        string text,
        IReadOnlyList<FileAttachment>? files,
        CancellationToken cancellationToken);

    /// <summary>
    /// Throws <see cref="NotFoundException"/> if the comment (or its issue) doesn't exist or
    /// isn't readable, <see cref="ForbiddenException"/> if it's readable but this caller isn't
    /// its author - only the comment's own owner may edit it, same rule the REST API enforces
    /// (<c>IssuesService.UpdateIssueComment</c>), not gated by <c>CanUpdateIssue</c>.
    /// <paramref name="files"/> are added to the comment's attachments, <paramref name="removeAttachmentIds"/>
    /// removed from them.
    /// </summary>
    Task EditComment(
        OrganizationAuthData authData,
        long commentId,
        string text,
        IReadOnlyList<FileAttachment>? files,
        IReadOnlyList<Guid>? removeAttachmentIds,
        CancellationToken cancellationToken);

    /// <summary>
    /// Same existence/ownership rules as <see cref="EditComment"/> - only the comment's own
    /// owner may delete it.
    /// </summary>
    Task DeleteComment(
        OrganizationAuthData authData,
        long commentId,
        CancellationToken cancellationToken);

    /// <summary>
    /// The issue's key and web app link. Doesn't check that the issue exists or can be read: call it only for a key
    /// an operation has just succeeded on.
    /// </summary>
    Task<IssueReference> GetIssueReference(
        OrganizationAuthData authData,
        string issueKey,
        CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="CanEdit"/>/<see cref="CanDelete"/> mirror the REST API's own per-item
/// <c>CanEdit</c> exposure (<c>IssuesService</c>'s search results) - so a caller can tell whether
/// <see cref="IIssueMcpService.EditIssue"/>/<see cref="IIssueMcpService.DeleteIssue"/> will
/// actually succeed before calling them, rather than discovering it via a thrown
/// <see cref="ForbiddenException"/>.
/// </summary>
/// <see cref="Url"/> is the issue's page in the web app, for handing the user a clickable link.
/// <see cref="StatusCategory"/>/<see cref="StatusCategoryId"/> are what the status means, same as
/// <see cref="StatusSummary"/>'s category.
public sealed record IssueSummary(
    string Key,
    string Url,
    string Title,
    string? Status,
    int StatusCategoryId,
    string StatusCategory,
    string Assignee,
    bool CanEdit,
    bool CanDelete);

/// <summary>
/// One page of <see cref="IssueSummary"/> results - same page/perPage/hasNextPage shape the REST
/// API's own paginated endpoints use (<c>ShortPaginatedResult{T}</c>), so callers page through
/// results the same way rather than being limited to a single fixed-size batch.
/// </summary>
public sealed record IssueListPage(IReadOnlyList<IssueSummary> Issues, long Page, bool HasNextPage);

/// <summary>
/// <see cref="CanManage"/> is true only for the comment's own author - the single rule
/// <see cref="IIssueMcpService.EditComment"/>/<see cref="IIssueMcpService.DeleteComment"/> both
/// enforce (not gated by <c>CanUpdateIssue</c>) - so a caller can tell upfront whether either will
/// succeed, rather than discovering it via a thrown <see cref="ForbiddenException"/>.
/// <see cref="ApiKeyName"/> is set when the comment was written through an API key (e.g. by an agent).
/// <see cref="Attachments"/>' ids are what <see cref="IIssueMcpService.GetAttachmentContent"/> takes,
/// same as the issue's own attachments.
/// </summary>
public sealed record IssueCommentSummary(
    long Id,
    string Author,
    string? ApiKeyName,
    string Text,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    IReadOnlyList<IssueAttachmentSummary> Attachments,
    bool CanManage);

/// <summary>
/// One page of <see cref="IssueCommentSummary"/> results - same page/hasNextPage shape as
/// <see cref="IssueListPage"/>.
/// </summary>
public sealed record IssueCommentPage(IReadOnlyList<IssueCommentSummary> Comments, long Page, bool HasNextPage);

/// <summary>
/// One change set, as returned by <see cref="IIssueMcpService.GetIssueHistory"/>. <see cref="Entity"/> is
/// "issue" or "comment", <see cref="Action"/> "create", "update" or "delete". <see cref="ApiKeyName"/> is
/// set when the change was made through an API key (e.g. by an agent). Each of <see cref="Changes"/> is one
/// readable line, e.g. "status: To Do -> Done".
/// </summary>
public sealed record IssueHistoryEntry(
    DateTime At,
    string Author,
    string? ApiKeyName,
    string Entity,
    string Action,
    IReadOnlyList<string> Changes);

public sealed record IssueHistoryPage(IReadOnlyList<IssueHistoryEntry> Entries, long Page, bool HasNextPage);

/// <summary>An issue's attachment, as returned by <see cref="IIssueMcpService.GetIssue"/> - its
/// <see cref="Id"/> is what <see cref="IIssueMcpService.EditIssue"/>'s <c>removeAttachmentIds</c>
/// takes to remove it. <see cref="Type"/> is <see cref="AttachmentType"/>'s name (Image, Video,
/// Document), <see cref="MimeType"/>/<see cref="FileSize"/> the original file's.</summary>
public sealed record IssueAttachmentSummary(Guid Id, string? FileName, string Type, string? MimeType, long? FileSize);

/// <summary>An issue a tool created or changed.</summary>
public sealed record IssueReference(string IssueKey, string Url);

/// <summary>
/// <see cref="CanEdit"/>/<see cref="CanDelete"/> mirror the REST API's own <c>IssueDetailDto.
/// CanEdit</c> exposure - so a caller can tell whether <see cref="IIssueMcpService.EditIssue"/>/
/// <see cref="IIssueMcpService.DeleteIssue"/> will actually succeed before calling them, rather
/// than discovering it via a thrown <see cref="ForbiddenException"/>.
/// <see cref="StatusCategory"/>/<see cref="StatusCategoryId"/> are what the status means, same as
/// <see cref="StatusSummary"/>'s category. <see cref="Links"/> are the issue's links to issues the caller can
/// read. <see cref="Source"/> is the Telegram message the issue was
/// created from, null for an issue not created from Telegram.
/// </summary>
public sealed record IssueDetail(
    string Key,
    string Url,
    string Title,
    string? Description,
    string? Status,
    long? StatusId,
    long EpicId,
    int StatusCategoryId,
    string StatusCategory,
    string Assignee,
    bool CanEdit,
    bool CanDelete,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    int CommentCount,
    IReadOnlyList<IssueAttachmentSummary> Attachments,
    IReadOnlyList<IssueLinkSummary> Links,
    IssueSourceSummary? Source);

/// <summary>
/// The Telegram message an issue was created from. <see cref="MessageUrl"/> is a t.me link opening it, null where
/// Telegram has none (basic groups, the private chat with the bot).
/// </summary>
public sealed record IssueSourceSummary(string? Chat, string? Sender, DateTime? SentAt, string? MessageUrl);

/// <summary>
/// A link of an issue, from that issue's side: "this issue [<see cref="Relation"/>] <see cref="Key"/>".
/// <see cref="Relation"/> is an <see cref="IssueLinkRelation"/> name - Blocks, BlockedBy, RelatesTo, Duplicates
/// or DuplicatedBy. <see cref="Status"/> is null for an issue in its space's backlog.
/// </summary>
public sealed record IssueLinkSummary(
    string Relation,
    string Key,
    string Title,
    string? Status,
    int StatusCategoryId,
    string StatusCategory);

/// <summary>A space, as returned by <see cref="IIssueMcpService.ListSpaces"/> - its
/// <see cref="Key"/> is what <see cref="IIssueMcpService.ListIssues"/>'s <c>spaceKey</c> and
/// <see cref="IIssueMcpService.ListStatuses"/> take.</summary>
/// <summary>
/// <see cref="CanCreateIssue"/> tells a caller upfront whether <see cref="IIssueMcpService.
/// CreateIssue"/> will actually succeed for a status in this space - <c>create_issue</c>'s real
/// permission check resolves the target status's epic down to its space (no separate epic-level
/// permission table), so it's the same flag regardless of which status within the space is
/// eventually chosen.
/// </summary>
public sealed record SpaceSummary(string Key, string Name, string Icon, bool CanCreateIssue);

/// <summary>A space with its description and links, as returned by <see cref="IIssueMcpService.GetSpace"/>.</summary>
public sealed record SpaceDetail(string Key, string Name, string Icon, string? Description, IReadOnlyList<SpaceLinkSummary> Links);

/// <summary>One of a space's links to something outside Boards, with what it is.</summary>
public sealed record SpaceLinkSummary(string Url, string Description);

/// <summary>An epic, as returned by <see cref="IIssueMcpService.ListEpics"/>. <see cref="IsDefault"/>
/// marks the space's backlog-equivalent epic, which can't be deleted.</summary>
public sealed record EpicSummary(long Id, string Name, string SpaceKey, bool IsDefault, string Status);

public sealed record EpicListPage(IReadOnlyList<EpicSummary> Epics, long Page, bool HasNextPage);

/// <summary>A status, as returned by <see cref="IIssueMcpService.ListStatuses"/>. <see cref="Category"/>
/// is what the status means regardless of its name - Created, InProgress, Review or Completed;
/// <see cref="CategoryId"/> is its id, what <see cref="IIssueMcpService.ListIssues"/>'
/// <c>statusCategoryId</c> filter takes.</summary>
public sealed record StatusSummary(long Id, string Name, int CategoryId, string Category);

public sealed record EpicStatusSummary(long EpicId, string EpicName, IReadOnlyList<StatusSummary> Statuses);

/// <summary>
/// The caller, as returned by <see cref="IIssueMcpService.GetMe"/>. <see cref="MeUser.Id"/> is the same id
/// <see cref="IIssueMcpService.ListIssues"/>'s <c>assigneeId</c> takes, so a caller can filter by its own issues
/// without <see cref="IIssueMcpService.ListMembers"/>.
/// </summary>
public sealed record MeInfo(MeUser User, MeOrganization Organization);

public sealed record MeUser(Guid Id, string DisplayName);

public sealed record MeOrganization(long Id, string Name, bool IsPersonal);

/// <summary>An organization member, as returned by <see cref="IIssueMcpService.ListMembers"/> -
/// its <see cref="Id"/> is what <see cref="IIssueMcpService.ListIssues"/>'s <c>assigneeId</c> and
/// <see cref="IIssueMcpService.CreateIssue"/>'s implicit self-assign both deal in.</summary>
public sealed record MemberSummary(Guid Id, string DisplayName);

/// <summary>
/// <see cref="Type"/> is <see cref="AttributeType"/>'s name (e.g. "Text", "Integer", "Date") -
/// the expected format for the plain-text value <see cref="IIssueMcpService.CreateIssue"/>/
/// <see cref="IIssueMcpService.EditIssue"/> take per attribute, keyed by <see cref="Id"/>.
/// <see cref="ListValues"/> is only populated for <see cref="AttributeType.List"/> - null
/// otherwise; a List value is set by passing one of its <see cref="AttributeListValueSummary.Id"/>s
/// as plain text (e.g. "42"), not its display value.
/// </summary>
public sealed record AttributeSummary(long Id, string Name, string Type, string Icon, IReadOnlyList<AttributeListValueSummary>? ListValues);

public sealed record AttributeListValueSummary(long Id, string Value);

/// <summary>
/// A file to attach, base64-encoded - the only shape an MCP tool call can practically carry a
/// file in, since there's no multipart upload channel here the way the REST API's
/// <c>IFormFile[]</c> gets one. The type is recognized from the content
/// (<see cref="AttachmentFileTypes.Detect"/>, same as the REST API); <see cref="ContentType"/> is
/// informational only.
/// </summary>
public sealed record FileAttachment(string FileName, string ContentType, string Base64Content);

public class IssueMcpService(
    DatabaseContext context,
    IAccessService accessService,
    ICoreIssuesService coreIssuesService,
    ICoreSpacesService coreSpacesService,
    ICoreIssueAttributesService coreIssueAttributesService,
    ICoreFilesService coreFilesService,
    IStorageFilesService storageFilesService,
    IStorageReferenceOutbox storageReferenceOutbox,
    IDateTimeProvider dateTimeProvider,
    IIssueUrlBuilder issueUrlBuilder,
    IOrganizationHistoryReader historyReader,
    IIssueLinksReader issueLinksReader,
    IIssueSourceReader issueSourceReader,
    ICoreIssueLinksService coreIssueLinksService,
    IMemberProfileReader memberProfileReader,
    IAttributeSettingsReader attributeSettingsReader,
    IBacklogStatusReader backlogStatusReader)
    : IIssueMcpService
{
    private const int MaxResults = 50;

    public Task<IssueListPage> ListIssues(
        OrganizationAuthData authData,
        string? spaceKey,
        long? epicId,
        long? statusId,
        int? statusCategoryId,
        Guid? assigneeId,
        bool excludeBlocked,
        int? page,
        int? count,
        CancellationToken cancellationToken)
    {
        var perPage = Math.Clamp(count ?? MaxResults, 1, MaxResults);
        var pagination = new PaginationData { Page = page ?? 0, PerPage = perPage };

        if (statusCategoryId is not null && !Enum.IsDefined((StatusCategory)statusCategoryId))
            throw new BadRequestException(
                nameof(statusCategoryId),
                string.Format(ErrorMessages.EntityNotFound, "Status category", statusCategoryId));

        return accessService.GetAvailableIssues<IssueListPage>(authData, async issues =>
        {
            var query = issues;

            if (!string.IsNullOrWhiteSpace(spaceKey))
                query = query.Where(i => i.Status!.Epic!.Space!.Key == spaceKey);

            if (epicId is not null)
                query = query.Where(i => i.Status!.EpicId == epicId);

            // A backlog's status is never picked by id (BRD-395), so it doesn't match - epicId finds backlog issues.
            if (statusId is not null)
                query = query.Where(i => i.StatusId == statusId && !i.Status!.Epic!.IsDefault);

            if (statusCategoryId is not null)
                query = query.Where(i => i.Status!.Category == (StatusCategory)statusCategoryId);

            if (assigneeId is not null)
                query = query.Where(i => i.AssigneeId == assigneeId);

            if (excludeBlocked)
            {
                // Blocked = an issue the caller can read (issues is already the readable, active ones) blocks it
                // and isn't Completed - the same rule as the web app's "blocked" mark.
                query = query.Where(i => !context.IssueLinks.Any(l =>
                    l.Type == IssueLinkType.Blocks
                    && l.TargetIssueId == i.Id
                    && issues.Any(b => b.Id == l.SourceIssueId && b.Status!.Category != StatusCategory.Completed)));
            }

            var result = await query
                .OrderByDescending(i => i.UpdatedAt)
                .Select(i => new
                {
                    SpaceKey = i.IssueNumber!.Space!.Key,
                    i.IssueNumber.Number,
                    i.Title,
                    Status = i.Status!.Epic!.IsDefault ? null : i.Status.Name,
                    StatusCategory = i.Status.Category,
                    Assignee = new UserDetails { UserId = i.AssigneeId },
                })
                .ShortPaginateEFAsync(pagination, cancellationToken);

            await memberProfileReader.EnrichUsers(
                authData.OrganizationId,
                result.Data
                    .Select(x => x.Assignee),
                cancellationToken);

            // Permissions are space-scoped (see IAccessService), so every issue in the same space
            // shares the same CanEdit/CanDelete - one batched query per permission across just the
            // spaces present on this page, not a per-issue check, same optimization REST's own
            // IssuesService.Search uses for CanEdit.
            var pageSpaceKeys = result.Data.Select(x => x.SpaceKey).Distinct().ToArray();

            var spaceKeysWithUpdate = pageSpaceKeys.Length == 0
                ? []
                : (await accessService.GetSpacesWithAllowedIssuesUpdate(
                    authData,
                    q => q
                        .Where(s => pageSpaceKeys.Contains(s.Key))
                        .Select(s => s.Key)
                        .ToArrayAsyncEF(cancellationToken),
                    cancellationToken)).ToHashSet();

            var spaceKeysWithDelete = pageSpaceKeys.Length == 0
                ? []
                : (await accessService.GetSpacesWithAllowedIssuesDelete(
                    authData,
                    q => q
                        .Where(s => pageSpaceKeys.Contains(s.Key))
                        .Select(s => s.Key)
                        .ToArrayAsyncEF(cancellationToken),
                    cancellationToken)).ToHashSet();

            var organization = await GetOrganizationSlugAsync(authData.OrganizationId, cancellationToken);

            var summaries = result.Data
                .Select(x => new IssueSummary(
                    new IssueKey(x.SpaceKey, x.Number).ToString(),
                    issueUrlBuilder.Build(organization.Slug, organization.SlugPostfix, new IssueKey(x.SpaceKey, x.Number)),
                    x.Title,
                    x.Status,
                    (int)x.StatusCategory,
                    x.StatusCategory.ToString(),
                    x.Assignee.DisplayName,
                    spaceKeysWithUpdate.Contains(x.SpaceKey),
                    spaceKeysWithDelete.Contains(x.SpaceKey)))
                .ToList();

            return new IssueListPage(summaries, result.Page, result.HasNextPage);
        }, cancellationToken);
    }

    public async Task<IssueDetail> GetIssue(
        OrganizationAuthData authData,
        string issueKey,
        CancellationToken cancellationToken)
    {
        var key = new IssueKey(issueKey);

        var issueId = await GetIssueIdByIssueKey(authData.OrganizationId, key, cancellationToken);

        var accessLevels = await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", key))
            .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Issue", key, "read"));

        var issue = await context.ActiveIssues()
            .Where(i => i.Id == issueId)
            .Select(i => new
            {
                i.Title,
                i.Content,
                StatusName = i.Status!.Epic!.IsDefault ? null : i.Status.Name,
                StatusId = i.Status.Epic.IsDefault ? null : (long?)i.StatusId,
                i.Status.EpicId,
                StatusCategory = i.Status.Category,
                Assignee = new UserDetails { UserId = i.AssigneeId },
                i.CreatedAt,
                i.UpdatedAt,
            })
            .SingleAsync(cancellationToken);

        var commentCount = await context.ActiveIssueComments()
            .CountAsync(c => c.IssueId == issueId, cancellationToken);

        var attachments = await context.IssueAttachments
            .Where(a => a.IssueId == issueId)
            .Select(a => new IssueAttachmentSummary(
                a.AttachmentId,
                a.Attachment!.File!.Name,
                a.Attachment.Type.ToString(),
                a.Attachment.File.MimeType,
                a.Attachment.File.Size))
            .ToListAsyncEF(cancellationToken);

        var links = await issueLinksReader.GetLinks(
            issueId,
            await GetReadableSpaceIds(authData, cancellationToken),
            cancellationToken);

        var organization = await GetOrganizationSlugAsync(authData.OrganizationId, cancellationToken);
        await memberProfileReader.EnrichUsers(
            authData.OrganizationId,
            [issue.Assignee],
            cancellationToken);

        var source = await issueSourceReader.GetSource(issueId, authData.OrganizationId, cancellationToken);

        return new IssueDetail(
            key.ToString(),
            issueUrlBuilder.Build(organization.Slug, organization.SlugPostfix, key),
            issue.Title,
            issue.Content,
            issue.StatusName,
            issue.StatusId,
            issue.EpicId,
            (int)issue.StatusCategory,
            issue.StatusCategory.ToString(),
            issue.Assignee.DisplayName,
            accessLevels.CanUpdateIssue,
            accessLevels.CanDeleteIssue,
            issue.CreatedAt,
            issue.UpdatedAt,
            commentCount,
            attachments,
            links
                .Select(x => new IssueLinkSummary(
                    x.Relation.ToString(),
                    x.Key,
                    x.Title,
                    x.StatusName,
                    (int)x.StatusCategory,
                    x.StatusCategory.ToString()))
                .ToList(),
            source is null
                ? null
                : new IssueSourceSummary(
                    source.IsPrivateChat ? "private chat with the bot" : source.ChatTitle,
                    source.Sender?.DisplayName,
                    source.SentAt,
                    source.MessageUrl));
    }

    public async Task CreateIssueLink(
        OrganizationAuthData authData,
        string issueKey,
        string relation,
        string otherIssueKey,
        CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<IssueLinkRelation>(relation, ignoreCase: true, out var parsedRelation)
            || !Enum.IsDefined(parsedRelation))
            throw new BadRequestException(
                nameof(relation),
                string.Format(ErrorMessages.UnknownIssueLinkRelation, relation, string.Join(", ", Enum.GetNames<IssueLinkRelation>())));

        var issueIds = await GetLinkedIssueIds(authData, issueKey, otherIssueKey, cancellationToken);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreIssueLinksService.AddLink(
            issueIds.IssueId,
            parsedRelation,
            issueIds.OtherIssueId,
            authData.ToActor(),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteIssueLink(
        OrganizationAuthData authData,
        string issueKey,
        string otherIssueKey,
        CancellationToken cancellationToken)
    {
        var issueIds = await GetLinkedIssueIds(authData, issueKey, otherIssueKey, cancellationToken);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreIssueLinksService.RemoveLink(
            issueIds.IssueId,
            issueIds.OtherIssueId,
            authData.ToActor(),
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private sealed record LinkedIssueIds(long IssueId, long OtherIssueId);

    /// <summary>
    /// Resolves both keys, checking CanUpdateIssue on the issue and CanRead on the other one. An issue the
    /// caller can't read is reported as not found, not forbidden, so nobody learns it exists.
    /// </summary>
    private async Task<LinkedIssueIds> GetLinkedIssueIds(
        OrganizationAuthData authData,
        string issueKey,
        string otherIssueKey,
        CancellationToken cancellationToken)
    {
        var key = new IssueKey(issueKey);
        var issueId = await GetIssueIdByIssueKey(authData.OrganizationId, key, cancellationToken);
        await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", key))
            .EnsureOrThrowNotFound(a => a.CanRead, string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", key))
            .EnsureOrThrowForbidden(a => a.CanUpdateIssue, string.Format(ErrorMessages.EntityActionForbidden, "Issue", key, "update"));

        var otherKey = new IssueKey(otherIssueKey);
        var otherIssueId = await GetIssueIdByIssueKey(authData.OrganizationId, otherKey, cancellationToken);
        await accessService.GetAccessLevelsByIssueId(authData, otherIssueId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", otherKey))
            .EnsureOrThrowNotFound(a => a.CanRead, string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", otherKey));

        return new LinkedIssueIds(issueId, otherIssueId);
    }

    private Task<long[]> GetReadableSpaceIds(OrganizationAuthData authData, CancellationToken cancellationToken)
    {
        return accessService.GetAvailableSpaces(
            authData,
            query => query
                .Select(x => x.Id)
                .ToArrayAsyncEF(cancellationToken),
            includeDeleted: false,
            cancellationToken);
    }

    public async Task<IssueHistoryPage> GetIssueHistory(
        OrganizationAuthData authData,
        string issueKey,
        int? page,
        int? count,
        CancellationToken cancellationToken)
    {
        var key = new IssueKey(issueKey);

        var issueId = await GetIssueIdByIssueKey(authData.OrganizationId, key, cancellationToken);

        await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", key))
            .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Issue", key, "read"));

        var pagination = new PaginationData
        {
            Page = page ?? 0,
            PerPage = Math.Clamp(count ?? MaxResults, 1, MaxResults),
        };

        var history = await historyReader.GetIssueHistory(authData.OrganizationId, issueId, key.ToString(), pagination, cancellationToken);

        var entries = history.Data
            .Select(x => new IssueHistoryEntry(
                x.CreatedAt,
                x.Owner.DisplayName,
                x.ApiKeyName,
                x.EntityType.ToString().ToLowerInvariant(),
                x.Action.ToString().ToLowerInvariant(),
                x.Changes.Select(DescribeChange).ToList()))
            .ToList();

        return new IssueHistoryPage(entries, history.Page, history.HasNextPage);
    }

    private const int HistoryContentSnippetLength = 200;

    private static string DescribeChange(HistoryItemChange change)
    {
        return change switch
        {
            IssueHistoryContentChange c => c.OldContent is null
                ? $"content: \"{HistorySnippet(c.NewContent)}\""
                : $"content: \"{HistorySnippet(c.OldContent)}\" -> \"{HistorySnippet(c.NewContent)}\"",
            IssueHistoryTitleChange c => $"title: \"{c.OldTitle}\" -> \"{c.NewTitle}\"",
            IssueHistoryAssigneeChange c => $"assignee: {c.OldAssigneeDisplayName ?? "none"} -> {c.NewAssigneeDisplayName ?? "none"}",
            IssueHistoryStatusChange c => $"status: {c.OldStatusName ?? "none"} -> {c.NewStatusName ?? "none"}",
            IssueHistoryPropertyChange c => $"attribute {c.PropertyName}: {c.OldValueName ?? "empty"} -> {c.NewValueName ?? "empty"}",
            IssueHistoryAttachmentChange c => c.Action == AttachmentAction.Created
                ? $"attachment added: {c.FileName}"
                : $"attachment removed: {c.FileName}",
            IssueHistoryEpicChange c => $"epic: {c.OldEpicName ?? "none"} -> {c.NewEpicName ?? "none"}",
            IssueHistorySpaceChange c => $"space: {c.OldSpaceName ?? "none"} -> {c.NewSpaceName ?? "none"}",
            IssueHistoryLinkChange c => c.Action == IssueLinkAction.Added
                ? $"link added: {DescribeRelation(c.Relation)} {c.IssueKey}"
                : $"link removed: {DescribeRelation(c.Relation)} {c.IssueKey}",
            _ => change.GetType().Name,
        };
    }

    /// <summary>
    /// The relation as it reads between two issue keys, e.g. "BRD-1 is blocked by BRD-2".
    /// </summary>
    private static string DescribeRelation(IssueLinkRelation relation)
    {
        return relation switch
        {
            IssueLinkRelation.Blocks => "blocks",
            IssueLinkRelation.BlockedBy => "is blocked by",
            IssueLinkRelation.RelatesTo => "relates to",
            IssueLinkRelation.Duplicates => "duplicates",
            IssueLinkRelation.DuplicatedBy => "is duplicated by",
            _ => throw new ArgumentOutOfRangeException(nameof(relation), relation, null),
        };
    }

    private static string HistorySnippet(string? content)
    {
        return content is null ? string.Empty : TextTruncation.Truncate(content, HistoryContentSnippetLength);
    }

    public async Task<IssueCommentPage> ListIssueComments(
        OrganizationAuthData authData,
        string issueKey,
        int? page,
        int? count,
        CancellationToken cancellationToken)
    {
        var key = new IssueKey(issueKey);

        var issueId = await GetIssueIdByIssueKey(authData.OrganizationId, key, cancellationToken);

        await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", key))
            .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Issue", key, "read"));

        var pagination = new PaginationData
        {
            Page = page ?? 0,
            PerPage = Math.Clamp(count ?? MaxResults, 1, MaxResults),
        };

        var result = await context.ActiveIssueComments()
            .Where(c => c.IssueId == issueId)
            .OrderBy(c => c.Id)
            .Select(c => new
            {
                c.Id,
                c.OwnerId,
                Author = new UserDetails { UserId = c.OwnerId },
                c.Text,
                c.CreatedAt,
                c.UpdatedAt,
            })
            .ShortPaginateEFAsync(pagination, cancellationToken);

        var commentIds = result.Data
            .Select(c => c.Id)
            .ToArray();

        var attachments = (await context.IssueCommentsAttachments
            .Where(a => commentIds.Contains(a.CommentId))
            .OrderBy(a => a.AttachmentId)
            .Select(a => new
            {
                a.CommentId,
                a.AttachmentId,
                FileName = a.Attachment!.File!.Name,
                a.Attachment.Type,
                a.Attachment.File.MimeType,
                a.Attachment.File.Size,
            })
            .ToArrayAsyncEF(cancellationToken))
            .ToLookup(
                a => a.CommentId,
                a => new IssueAttachmentSummary(a.AttachmentId, a.FileName, a.Type.ToString(), a.MimeType, a.Size));

        await memberProfileReader.EnrichUsers(
            authData.OrganizationId,
            result.Data
                .Select(c => c.Author),
            cancellationToken);

        var apiKeys = await historyReader.GetCommentApiKeyNames(
            commentIds,
            cancellationToken);

        var comments = result.Data
            .Select(c => new IssueCommentSummary(
                c.Id,
                c.Author.DisplayName,
                apiKeys.GetValueOrDefault(c.Id),
                c.Text,
                c.CreatedAt,
                c.UpdatedAt,
                attachments[c.Id].ToList(),
                c.OwnerId == authData.UserId))
            .ToList();

        return new IssueCommentPage(comments, result.Page, result.HasNextPage);
    }

    public async Task<IssueReference> EditIssueStatus(
        OrganizationAuthData authData,
        string issueKey,
        long statusId,
        string? comment,
        CancellationToken cancellationToken)
    {
        var issueId = await GetIssueIdToUpdate(authData, issueKey, cancellationToken);

        // A backlog's status isn't picked by id (BRD-395): it's reported as not found, as list_statuses doesn't list it.
        var canMove = await accessService.CanMoveToStatus(authData, statusId, cancellationToken)
            && !await context.ActiveStatuses().AnyAsyncEF(s => s.Id == statusId && s.Epic!.IsDefault, cancellationToken);
        if (!canMove)
            throw new NotFoundException(string.Format(ErrorMessages.EntityNotFound, "Status", statusId));

        return await MoveToStatus(authData, issueId, statusId, comment, cancellationToken);
    }

    public async Task<IssueReference> MoveToBacklog(
        OrganizationAuthData authData,
        string issueKey,
        string spaceKey,
        string? comment,
        CancellationToken cancellationToken)
    {
        var issueId = await GetIssueIdToUpdate(authData, issueKey, cancellationToken);
        var statusId = await GetBacklogStatusId(authData, spaceKey, cancellationToken);

        return await MoveToStatus(authData, issueId, statusId, comment, cancellationToken);
    }

    public async Task<IssueReference> GetIssueReference(
        OrganizationAuthData authData,
        string issueKey,
        CancellationToken cancellationToken)
    {
        var key = new IssueKey(issueKey);
        var organization = await GetOrganizationSlugAsync(authData.OrganizationId, cancellationToken);

        return new IssueReference(key.ToString(), issueUrlBuilder.Build(organization.Slug, organization.SlugPostfix, key));
    }

    /// <summary>
    /// The id of the issue, when the user can update it.
    /// </summary>
    private async Task<long> GetIssueIdToUpdate(
        OrganizationAuthData authData,
        string issueKey,
        CancellationToken cancellationToken)
    {
        var key = new IssueKey(issueKey);

        var issueId = await GetIssueIdByIssueKey(authData.OrganizationId, key, cancellationToken);

        await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", key))
            .EnsureOrThrowForbidden(a => a.CanUpdateIssue, string.Format(ErrorMessages.EntityActionForbidden, "Issue", key, "update"));

        return issueId;
    }

    /// <summary>
    /// The backlog status of the space, when the user can create issues there - creating and moving issues into a
    /// status take the same permission (<see cref="IAccessService.CanMoveToStatus"/>).
    /// </summary>
    private async Task<long> GetBacklogStatusId(
        OrganizationAuthData authData,
        string spaceKey,
        CancellationToken cancellationToken)
    {
        var statusId = await backlogStatusReader.GetStatusIdBySpaceKey(authData.OrganizationId, spaceKey, cancellationToken);
        if (statusId is null || !await accessService.CanMoveToStatus(authData, statusId.Value, cancellationToken))
            throw new NotFoundException(string.Format(ErrorMessages.EntityNotFound, "Space", spaceKey));

        return statusId.Value;
    }

    /// <summary>
    /// Moves the issue to a status the caller has already checked access to.
    /// </summary>
    private async Task<IssueReference> MoveToStatus(
        OrganizationAuthData authData,
        long issueId,
        long statusId,
        string? comment,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreIssuesService.UpdateIssuesStatus(
            [issueId],
            statusId,
            authData.ToActor(),
            comment,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        // A move to another space gives the issue a new key.
        var number = await context.ActiveIssues()
            .Where(i => i.Id == issueId)
            .Select(i => new { SpaceKey = i.IssueNumber!.Space!.Key, i.IssueNumber.Number })
            .SingleAsync(cancellationToken);

        return await GetIssueReference(authData, new IssueKey(number.SpaceKey, number.Number).ToString(), cancellationToken);
    }

    public async Task<string> CreateIssue(
        OrganizationAuthData authData,
        string content,
        string title,
        long statusId,
        Guid? assigneeId,
        IReadOnlyDictionary<long, string>? attributes,
        IReadOnlyList<FileAttachment>? files,
        CancellationToken cancellationToken)
    {
        EnsureTitleIsFilled(title);

        // Same shape as the REST API's own IssuesService.Create - permission is derived entirely
        // from statusId's own epic, no separate space parameter to cross-validate against.
        // A backlog's status isn't picked by id (BRD-395): it's reported as not found, as list_statuses doesn't list it.
        var validationData = await context.ActiveStatuses()
            .Where(s => s.Id == statusId)
            .Where(s => !s.Epic!.IsDefault)
            .Select(x => new { x.EpicId })
            .FirstOrThrowNotFoundEFAsync(string.Format(ErrorMessages.EntityNotFound, "Status", statusId), cancellationToken);

        await accessService.GetAccessLevelsByEpicId(authData, validationData.EpicId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFound, "Status", statusId))
            .EnsureOrThrowNotFound(a => a.CanCreateIssue, string.Format(ErrorMessages.EntityActionForbidden, "Status", statusId, "issue creation"));

        return await CreateInStatus(authData, content, title, statusId, assigneeId, attributes, files, cancellationToken);
    }

    public async Task<string> CreateBacklogIssue(
        OrganizationAuthData authData,
        string content,
        string title,
        string spaceKey,
        Guid? assigneeId,
        IReadOnlyDictionary<long, string>? attributes,
        IReadOnlyList<FileAttachment>? files,
        CancellationToken cancellationToken)
    {
        EnsureTitleIsFilled(title);

        var statusId = await GetBacklogStatusId(authData, spaceKey, cancellationToken);

        return await CreateInStatus(authData, content, title, statusId, assigneeId, attributes, files, cancellationToken);
    }

    /// <summary>
    /// Creates the issue in a status the caller has already checked access to.
    /// </summary>
    private async Task<string> CreateInStatus(
        OrganizationAuthData authData,
        string content,
        string title,
        long statusId,
        Guid? assigneeId,
        IReadOnlyDictionary<long, string>? attributes,
        IReadOnlyList<FileAttachment>? files,
        CancellationToken cancellationToken)
    {
        if (assigneeId is not null)
            await EnsureUserBelongsToOrganization(authData.OrganizationId, assigneeId.Value, cancellationToken);

        var attributeRequests = await ResolveAttributeRequests(authData.OrganizationId, attributes, cancellationToken);
        var uploadedFiles = await UploadFiles(authData.OrganizationId, files, cancellationToken);

        var issueCreate = new IssueCreateRequest(statusId, dateTimeProvider.UtcNow, title, isTitleSetExplicitly: true)
            .SetContent(content)
            .LinkNewAttachments(uploadedFiles);
        if (assigneeId is not null)
            issueCreate = issueCreate.SetAssignee(assigneeId.Value);
        if (attributes is not null)
            issueCreate = issueCreate.SetAttributes(attributeRequests);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var issueId = await coreIssuesService.Create(authData.ToActor(), issueCreate, cancellationToken);

        await storageReferenceOutbox.QueueConfirm(uploadedFiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return await context.ActiveIssues()
            .Where(i => i.Id == issueId)
            .Select(i => new IssueKey(i.IssueNumber!.Space!.Key, i.IssueNumber.Number).ToString())
            .FirstAsyncEF(cancellationToken);
    }

    public async Task EditIssue(
        OrganizationAuthData authData,
        string issueKey,
        string content,
        string title,
        Guid? assigneeId,
        IReadOnlyDictionary<long, string>? attributes,
        IReadOnlyList<FileAttachment>? files,
        IReadOnlyList<Guid>? removeAttachmentIds,
        CancellationToken cancellationToken)
    {
        EnsureTitleIsFilled(title);

        var key = new IssueKey(issueKey);

        var issueId = await GetIssueIdByIssueKey(authData.OrganizationId, key, cancellationToken);

        await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", key))
            .EnsureOrThrowForbidden(a => a.CanUpdateIssue, string.Format(ErrorMessages.EntityActionForbidden, "Issue", key, "update"));

        if (assigneeId is not null)
            await EnsureUserBelongsToOrganization(authData.OrganizationId, assigneeId.Value, cancellationToken);

        var attributeRequests = await ResolveAttributeRequests(authData.OrganizationId, attributes, cancellationToken);
        var uploadedFiles = await UploadFiles(authData.OrganizationId, files, cancellationToken);

        var issueUpdate = new IssueUpdateRequest()
            .SetContent(content)
            .SetTitle(title)
            .LinkNewAttachments(uploadedFiles)
            .UnlinkAttachments(removeAttachmentIds ?? []);
        if (assigneeId is not null)
            issueUpdate = issueUpdate.SetAssignee(assigneeId.Value);
        if (attributes is not null)
            issueUpdate = issueUpdate.SetAttributes(attributeRequests);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreIssuesService.Update(issueId, authData.ToActor(), issueUpdate, cancellationToken);
        await storageReferenceOutbox.QueueConfirm(uploadedFiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static void EnsureTitleIsFilled(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            throw new BadRequestException(nameof(title), "Title is required.");
    }

    public async Task DeleteIssue(
        OrganizationAuthData authData,
        string issueKey,
        CancellationToken cancellationToken)
    {
        var key = new IssueKey(issueKey);

        var issueId = await GetIssueIdByIssueKey(authData.OrganizationId, key, cancellationToken);

        await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFound, "Issue", key))
            .EnsureOrThrowForbidden(a => a.CanDeleteIssue, string.Format(ErrorMessages.EntityActionForbidden, "Issue", key, "delete"));

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreIssuesService.Delete(issueId, authData.ToActor(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Same check REST's <c>IssuesService.EnsureUserBelongsToOrganization</c> runs before
    /// accepting an <c>AssigneeId</c> - an MCP caller has no UI stopping them from typing an
    /// arbitrary Guid, so this has to be enforced here too rather than trusted.
    /// </summary>
    private async Task EnsureUserBelongsToOrganization(
        long organizationId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var userExists = await accessService.GetOrganizationMembers(
            organizationId,
            members => members.Where(x => x.UserId == userId).AnyAsyncEF(cancellationToken));

        if (!userExists)
            throw new NotFoundException(string.Format(ErrorMessages.UserNotBelongsToOrganization, userId));
    }

    public Task<MeInfo> GetMe(
        OrganizationAuthData authData,
        CancellationToken cancellationToken)
    {
        return accessService.GetOrganizations(authData.UserId, organizationUsers => organizationUsers
            .Where(x => x.OrganizationId == authData.OrganizationId)
            .Select(x => new MeInfo(
                new MeUser(x.UserId, x.DisplayName),
                new MeOrganization(
                    x.Organization!.Id,
                    x.Organization.Name,
                    x.Organization.Type == OrganizationType.Personal)))
            .FirstOrThrowNotFoundEFAsync(
                string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Organization", authData.OrganizationId),
                cancellationToken));
    }

    public async Task<SpaceDetail> GetSpace(
        OrganizationAuthData authData,
        string spaceKey,
        CancellationToken cancellationToken)
    {
        var spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(authData.OrganizationId, spaceKey, cancellationToken);

        await accessService.GetAccessLevelsBySpaceId(authData, spaceId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Space", spaceKey))
            .EnsureOrThrowNotFound(a => a.CanRead, string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Space", spaceKey));

        var space = await context.Spaces
            .Where(x => x.Id == spaceId)
            .Select(x => new { x.Key, x.Name, x.Icon, x.Description })
            .FirstAsyncEF(cancellationToken);

        var links = await context.SpaceLinks
            .Where(x => x.SpaceId == spaceId)
            .OrderBy(x => x.Id)
            .Select(x => new SpaceLinkSummary(x.Url, x.Description))
            .ToListAsyncEF(cancellationToken);

        return new SpaceDetail(space.Key, space.Name, space.Icon.ToString(), space.Description, links);
    }

    public async Task<IReadOnlyList<SpaceSummary>> ListSpaces(
        OrganizationAuthData authData,
        CancellationToken cancellationToken)
    {
        var spaces = await accessService.GetAvailableSpaces(
            authData,
            items => items
                .Select(x => new { x.Key, x.Name, x.Icon })
                .ToListAsyncEF(cancellationToken),
            includeDeleted: false,
            cancellationToken);

        var spaceKeysWithCreate = (await accessService.GetSpacesWithAllowedIssueCreation(
            authData,
            q => q.Select(s => s.Key).ToArrayAsyncEF(cancellationToken),
            cancellationToken)).ToHashSet();

        return spaces
            .Select(x => new SpaceSummary(x.Key, x.Name, x.Icon.ToString(), spaceKeysWithCreate.Contains(x.Key)))
            .ToList();
    }

    public async Task<EpicListPage> ListEpics(
        OrganizationAuthData authData,
        string? spaceKey,
        int? page,
        int? count,
        CancellationToken cancellationToken)
    {
        long? spaceId = null;
        if (!string.IsNullOrWhiteSpace(spaceKey))
        {
            spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(authData.OrganizationId, spaceKey, cancellationToken);

            await accessService.GetAccessLevelsBySpaceId(authData, spaceId.Value, includeDeleted: false, cancellationToken)
                .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Space", spaceKey))
                .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Space", spaceKey, "read"));
        }

        var perPage = Math.Clamp(count ?? MaxResults, 1, MaxResults);
        var pagination = new PaginationData { Page = page ?? 0, PerPage = perPage };

        var result = await accessService.GetAvailableEpics(
            authData,
            epics =>
            {
                if (spaceId is not null)
                    epics = epics.Where(e => e.SpaceId == spaceId);

                return epics
                    .OrderBy(e => e.Space!.Key)
                    .ThenBy(e => e.Id)
                    .Select(e => new EpicSummary(e.Id, e.Name, e.Space!.Key, e.IsDefault, e.Status.ToString()))
                    .ShortPaginateEFAsync(pagination, cancellationToken);
            },
            cancellationToken);

        return new EpicListPage(result.Data.ToList(), result.Page, result.HasNextPage);
    }

    public async Task<IReadOnlyList<EpicStatusSummary>> ListStatuses(
        OrganizationAuthData authData,
        string spaceKey,
        CancellationToken cancellationToken)
    {
        var spaceId = await coreSpacesService.GetSpaceIdBySpaceKey(authData.OrganizationId, spaceKey, cancellationToken);

        await accessService.GetAccessLevelsBySpaceId(authData, spaceId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Space", spaceKey))
            .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Space", spaceKey, "read"));

        return await context.ActiveEpics()
            .Where(e => e.SpaceId == spaceId)
            .Where(e => !e.IsDefault)
            .OrderBy(e => e.Id)
            .Select(e => new EpicStatusSummary(
                e.Id,
                e.Name,
                e.Statuses!
                    .Where(s => s.DeletedAt == null)
                    .OrderBy(s => s.SortOrder)
                    .Select(s => new StatusSummary(s.Id, s.Name, (int)s.Category, s.Category.ToString()))
                    .ToList()))
            .ToListAsyncEF(cancellationToken);
    }

    public async Task<IReadOnlyList<AttributeSummary>> ListAttributes(
        OrganizationAuthData authData,
        long? epicId,
        CancellationToken cancellationToken)
    {
        long[]? usedAttributeIds = null;
        if (epicId is not null)
        {
            await accessService.GetAccessLevelsByEpicId(authData, epicId.Value, includeDeleted: false, cancellationToken)
                .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Epic", epicId))
                .EnsureOrThrowNotFound(a => a.CanRead, string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Epic", epicId));
            usedAttributeIds = GetEnabledIds(await attributeSettingsReader.GetForEpic(epicId.Value, cancellationToken));
        }

        var query = context.Attributes
            .Where(a => a.OrganizationId == authData.OrganizationId);
        if (usedAttributeIds is not null)
        {
            query = query.Where(a => usedAttributeIds.Contains(a.Id));
        }

        return await query
            .OrderBy(a => a.SortOrder)
            .ThenBy(a => a.Id)
            .Select(a => new AttributeSummary(
                a.Id,
                a.Name,
                a.AttributeType.ToString(),
                a.Icon.ToString(),
                a.AttributeType == AttributeType.List
                    ? a.AttributeListValues!.Select(v => new AttributeListValueSummary(v.Id, v.Value)).ToList()
                    : null))
            .ToListAsyncEF(cancellationToken);
    }

    private static long[] GetEnabledIds(AttributeSettingsDto settings)
    {
        return settings.Attributes
            .Where(x => x.IsEnabled)
            .Select(x => x.AttributeId)
            .ToArray();
    }

    public async Task<IReadOnlyList<MemberSummary>> ListMembers(
        OrganizationAuthData authData,
        string? spaceKey,
        CancellationToken cancellationToken)
    {
        long[] spaceIds;
        if (spaceKey is not null)
        {
            var spaceId = await coreSpacesService
                .GetSpaceIdBySpaceKey(authData.OrganizationId, spaceKey, cancellationToken);

            await accessService.GetAccessLevelsBySpaceId(authData, spaceId, includeDeleted: false, cancellationToken)
                .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Space", spaceKey))
                .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Space", spaceKey, "read"));

            spaceIds = [spaceId];
        }
        else
        {
            spaceIds = await accessService.GetAvailableSpaces(
                authData,
                query => query
                    .Select(s => s.Id)
                    .ToArrayAsyncEF(cancellationToken),
                includeDeleted: false,
                cancellationToken);
        }

        return await accessService.GetVisibleUsers(
            spaceIds,
            query => query
                .Select(x => new MemberSummary(x.UserId, x.DisplayName))
                .ToListAsyncEF(cancellationToken));
    }

    private async Task<IReadOnlyList<SetIssueAttributeRequest>> ResolveAttributeRequests(
        long organizationId,
        IReadOnlyDictionary<long, string>? attributes,
        CancellationToken cancellationToken)
    {
        if (attributes is null || attributes.Count == 0)
            return [];

        var ids = attributes.Keys.ToArray();

        var attributeTypeById = await context.Attributes
            .Where(a => a.OrganizationId == organizationId && ids.Contains(a.Id))
            .ToDictionaryAsyncEF(a => a.Id, a => a.AttributeType, cancellationToken);

        var errors = new List<string?>();
        var attributeValues = new List<AttributeValue>();

        foreach (var (attributeId, rawValue) in attributes)
        {
            if (!attributeTypeById.TryGetValue(attributeId, out var attributeType))
            {
                errors.Add(string.Format(ErrorMessages.EntityNotFound, "Attribute", attributeId));
                continue;
            }

            var (value, error) = ParseAttributeValue(attributeId, attributeType, rawValue);
            if (error is not null)
                errors.Add(error);
            else
                attributeValues.Add(value!);
        }

        // Still run the shared batched validation (list value existence, etc.) on whatever
        // parsed successfully, rather than bailing out here on the first parse error - otherwise
        // a bad value on one attribute would hide a genuine core-side error on another, the same
        // fail-fast problem already fixed on the REST side. Both layers' errors are merged into
        // one exception below.
        IReadOnlyList<SetIssueAttributeRequest> requests = [];
        if (attributeValues.Count > 0)
        {
            try
            {
                requests = await coreIssueAttributesService.BuildSetRequests(
                    organizationId, attributeValues.ToArray(), cancellationToken);
            }
            catch (BadRequestException ex)
            {
                errors.AddRange(ex.Errors["attributeValues"]);
            }
        }

        if (errors.Count > 0)
            throw new BadRequestException(new Dictionary<string, string?[]>
            {
                [nameof(attributes)] = errors.ToArray(),
            });

        return requests;
    }

    /// <summary>
    /// Parses an MCP caller's plain-text value into the correctly-typed <see cref="AttributeValue"/>
    /// for <paramref name="attributeType"/> - the one piece of this flow that can't be shared with
    /// the REST API, which never parses text (its client already sends an already-typed value).
    /// For <see cref="AttributeType.List"/>, the caller passes one of list_attributes' list value
    /// ids as plain text (e.g. "42"), not the option's display text.
    /// </summary>
    private static (AttributeValue? Value, string? Error) ParseAttributeValue(
        long attributeId,
        AttributeType attributeType,
        string rawValue)
    {
        switch (attributeType)
        {
            case AttributeType.Text:
                return (new StringAttributeValue { AttributeId = attributeId, Value = rawValue }, null);

            case AttributeType.Integer:
                if (!long.TryParse(rawValue, out var integerValue))
                    return (null, string.Format(ErrorMessages.AttributeValueInvalid, attributeId, "integer"));
                return (new IntegerAttributeValue { AttributeId = attributeId, Value = integerValue }, null);

            case AttributeType.Decimal:
                if (!decimal.TryParse(rawValue, out var decimalValue))
                    return (null, string.Format(ErrorMessages.AttributeValueInvalid, attributeId, "decimal"));
                return (new DecimalAttributeValue { AttributeId = attributeId, Value = decimalValue }, null);

            case AttributeType.Date:
                if (!DateOnly.TryParse(rawValue, out var dateValue))
                    return (null, string.Format(ErrorMessages.AttributeValueInvalid, attributeId, "date (e.g. 2026-01-01)"));
                return (new DateAttributeValue { AttributeId = attributeId, Value = dateValue }, null);

            case AttributeType.DateTime:
                if (!DateTime.TryParse(rawValue, out var dateTimeValue))
                    return (null, string.Format(ErrorMessages.AttributeValueInvalid, attributeId, "date-time (e.g. 2026-01-01 12:00)"));
                return (new DateTimeAttributeValue { AttributeId = attributeId, Value = dateTimeValue }, null);

            case AttributeType.List:
                if (!long.TryParse(rawValue, out var listValueId))
                    return (null, string.Format(ErrorMessages.AttributeValueInvalid, attributeId, "list value id, from list_attributes"));
                return (new EnumAttributeValue { AttributeId = attributeId, ValueId = listValueId }, null);

            default:
                throw new ArgumentOutOfRangeException(nameof(attributeType), attributeType, null);
        }
    }

    /// <summary>
    /// Decodes and uploads every <paramref name="files"/> entry via the same
    /// <see cref="ICoreFilesService"/> the REST API's own <c>IssuesService.UploadFiles</c> uses -
    /// each attachment ends up stored identically regardless of which host created it. Collects
    /// every problem across every file (unsupported type, bad base64, too large) into one
    /// <see cref="BadRequestException"/> rather than failing on the first bad file.
    /// </summary>
    private async Task<IReadOnlyList<MediaInfo>> UploadFiles(
        long organizationId,
        IReadOnlyList<FileAttachment>? files,
        CancellationToken cancellationToken)
    {
        if (files is null || files.Count == 0)
            return [];

        var errors = new List<string?>();
        var decoded = new List<(FileAttachment File, AttachmentFileType FileType, byte[] Bytes)>();

        foreach (var file in files)
        {
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(file.Base64Content);
            }
            catch (FormatException)
            {
                errors.Add(string.Format(ErrorMessages.FileInvalidBase64, file.FileName));
                continue;
            }

            if (bytes.Length > AttachmentFileTypes.MaxFileSizeBytes)
            {
                errors.Add(FileTooLargeError(file.FileName));
                continue;
            }

            // The declared ContentType isn't trusted: the type is what the content says it is.
            var fileType = AttachmentFileTypes.Detect(file.FileName, bytes);
            if (fileType is null)
            {
                errors.Add(string.Format(
                    ErrorMessages.FileUnsupportedType,
                    file.FileName,
                    AttachmentFileTypes.ImageNames,
                    AttachmentFileTypes.DocumentNames));
                continue;
            }

            if (bytes.Length > fileType.MaxSizeBytes)
            {
                errors.Add(FileTooLargeError(file.FileName));
                continue;
            }

            decoded.Add((file, fileType, bytes));
        }

        if (errors.Count > 0)
            throw new BadRequestException(new Dictionary<string, string?[]>
            {
                [nameof(files)] = errors.ToArray(),
            });

        var uploaded = new List<MediaInfo>();
        foreach (var (file, fileType, bytes) in decoded)
        {
            uploaded.Add(await storageFilesService.Upload(organizationId, file.FileName, fileType, bytes, cancellationToken));
        }

        return uploaded;
    }

    private static string FileTooLargeError(string fileName)
    {
        return string.Format(
            ErrorMessages.FileTooLarge,
            fileName,
            AttachmentFileTypes.MaxImageSizeMegabytes,
            AttachmentFileTypes.MaxDocumentSizeMegabytes);
    }

    public async Task<FileContent> GetAttachmentContent(
        Guid attachmentId,
        CancellationToken cancellationToken)
    {
        // No permission check, same as REST's GET /api/files/{id}: the id is an unguessable GUID that a
        // caller only learns from get_issue/list_issue_comments, i.e. from something they could already read.
        var attachmentData = await context.Attachments
            .Where(x => x.Id == attachmentId)
            .Select(x => new { x.FileId, FileSize = x.File!.Size })
            .FirstOrThrowNotFoundEFAsync(string.Format(ErrorMessages.EntityNotFound, "Attachment", attachmentId), cancellationToken);

        // Uploads are already capped at AttachmentFileTypes.MaxFileSizeBytes (see UploadFiles above),
        // but this guards against a file that didn't come through them (e.g. a video from Telegram) -
        // reject it before ever opening a stream over it, rather than relying solely on
        // GetAttachment's own runtime cap on the copy itself.
        if (attachmentData.FileSize > AttachmentFileTypes.MaxFileSizeBytes)
            throw new BadRequestException(
                nameof(attachmentId),
                string.Format(ErrorMessages.AttachmentTooLargeToDownload, attachmentId, AttachmentFileTypes.MaxDocumentSizeMegabytes));

        // Uploads since BRD-339 are in Storage; older ones and files from Telegram messages are read from Telegram.
        return await storageFilesService.OpenContent(attachmentData.FileId, cancellationToken)
            ?? await coreFilesService.GetFileContent(attachmentData.FileId, cancellationToken);
    }

    public async Task<long> CreateComment(
        OrganizationAuthData authData,
        string issueKey,
        string text,
        IReadOnlyList<FileAttachment>? files,
        CancellationToken cancellationToken)
    {
        var key = new IssueKey(issueKey);

        var issueId = await GetIssueIdByIssueKey(authData.OrganizationId, key, cancellationToken);

        await accessService.GetAccessLevelsByIssueId(authData, issueId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Issue", key))
            .EnsureOrThrowForbidden(a => a.CanUpdateIssue, string.Format(ErrorMessages.EntityActionForbidden, "Issue", key, "update"));

        var uploadedFiles = await UploadFiles(authData.OrganizationId, files, cancellationToken);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var commentId = await coreIssuesService.AddComment(issueId, authData.ToActor(), text, uploadedFiles, cancellationToken);
        await storageReferenceOutbox.QueueConfirm(uploadedFiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return commentId;
    }

    public async Task EditComment(
        OrganizationAuthData authData,
        long commentId,
        string text,
        IReadOnlyList<FileAttachment>? files,
        IReadOnlyList<Guid>? removeAttachmentIds,
        CancellationToken cancellationToken)
    {
        // Two distinct failure modes: the comment/its issue doesn't exist or isn't readable
        // (404), vs. it's readable but this caller isn't its author (403) - same rule the REST
        // API's UpdateIssueComment enforces for the second case (owner-only, not CanUpdateIssue).
        await accessService.GetAccessLevelsByCommentId(authData, commentId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Comment", commentId))
            .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Comment", commentId, "read"));

        var comment = await context.ActiveIssueComments()
            .Where(x => x.Id == commentId)
            .Select(x => new { x.Id, x.OwnerId })
            .SingleAsync(cancellationToken);

        if (comment.OwnerId != authData.UserId)
            throw new ForbiddenException(string.Format(ErrorMessages.EntityActionForbidden, "Comment", commentId, "edit"));

        var uploadedFiles = await UploadFiles(authData.OrganizationId, files, cancellationToken);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreIssuesService.UpdateComment(
            comment.Id,
            new Actor(comment.OwnerId, authData.ApiKeyId),
            text,
            uploadedFiles.ToArray(),
            removeAttachmentIds?.ToArray() ?? [],
            cancellationToken);
        await storageReferenceOutbox.QueueConfirm(uploadedFiles, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task DeleteComment(
        OrganizationAuthData authData,
        long commentId,
        CancellationToken cancellationToken)
    {
        await accessService.GetAccessLevelsByCommentId(authData, commentId, includeDeleted: false, cancellationToken)
            .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Comment", commentId))
            .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Comment", commentId, "read"));

        var comment = await context.ActiveIssueComments()
            .Where(x => x.Id == commentId)
            .Select(x => new { x.Id, x.OwnerId })
            .SingleAsync(cancellationToken);

        if (comment.OwnerId != authData.UserId)
            throw new ForbiddenException(string.Format(ErrorMessages.EntityActionForbidden, "Comment", commentId, "delete"));

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await coreIssuesService.DeleteComment(comment.Id, authData.ToActor(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private Task<OrganizationSlug> GetOrganizationSlugAsync(long organizationId, CancellationToken cancellationToken)
    {
        return context.ActiveOrganizations()
            .Where(o => o.Id == organizationId)
            .Select(o => new OrganizationSlug(o.Slug, o.SlugPostfix))
            .SingleAsync(cancellationToken);
    }

    private sealed record OrganizationSlug(string Slug, string SlugPostfix);

    private Task<long> GetIssueIdByIssueKey(long organizationId, IssueKey issueKey, CancellationToken cancellationToken)
    {
        return context.IssueNumbers
            .Where(x => x.Number == issueKey.Number)
            .Where(x => x.Space!.Key == issueKey.SpaceKey)
            .Where(x => x.Space!.OrganizationId == organizationId)
            .Where(x => x.Issue!.DeletedAt == null)
            .Select(x => x.IssueId)
            .FirstOrThrowNotFoundEFAsync(string.Format(ErrorMessages.IssueNotFoundInOrganization, issueKey), cancellationToken);
    }
}
