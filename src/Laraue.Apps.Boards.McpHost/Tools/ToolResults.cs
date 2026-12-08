using Laraue.Apps.Boards.McpHost.Services;

namespace Laraue.Apps.Boards.McpHost.Tools;

// Every tool answers with a named object (BRD-360): a bare value such as a comment id reads like an error code, and an
// empty result says nothing. None has a top-level "content" field: ChatGPT shows such a result as {} (BRD-362).

public sealed record SpaceList(IReadOnlyList<SpaceSummary> Spaces);

public sealed record StatusList(IReadOnlyList<EpicStatusSummary> Statuses);

public sealed record AttributeList(IReadOnlyList<AttributeSummary> Attributes);

public sealed record MemberList(IReadOnlyList<MemberSummary> Members);

public sealed record IssueDeleted(string IssueKey, bool Deleted);

public sealed record IssueLinkCreated(string IssueKey, string Relation, string OtherIssueKey);

public sealed record IssueLinkDeleted(string IssueKey, string OtherIssueKey, bool Deleted);

public sealed record CommentCreated(long CommentId, string IssueKey);

public sealed record CommentEdited(long CommentId, bool Edited);

public sealed record CommentDeleted(long CommentId, bool Deleted);
