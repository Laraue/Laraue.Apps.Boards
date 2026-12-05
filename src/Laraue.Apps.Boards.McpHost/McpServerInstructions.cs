namespace Laraue.Apps.Boards.McpHost;

/// <summary>
/// Text sent to every MCP client at connect time (<c>McpServerOptions.ServerInstructions</c>, set in
/// <c>Program.cs</c>). An overview of how the tools fit together - per-tool details (parameters, flags,
/// limits) belong in each tool's own description, not here. Some clients cut it off, so it must stay
/// within <see cref="MaxLength"/>.
/// </summary>
public static class McpServerInstructions
{
    public const int MaxLength = 2048;

    public const string Text =
        """
        Laraue Boards: read and update issues in the caller's organization. Issues live in spaces (keyed like
        'BRD'); an issue key looks like 'BRD-42'.

        - Fetch a mentioned issue with get_issue instead of asking the user to paste it; list_issue_comments has
          the discussion. When you mention an issue to the user, link it with its url.
        - get_space says what a space is about and links its repositories and docs.
        - Statuses are per epic and named freely; each has a category: Created, InProgress, Review (done,
          waiting to be checked) or Completed.
        - Keep an issue's status in step with your work on it. When you start working on it (not just reading or
          discussing it) and it isn't InProgress, ask the user whether to move it there; if its epic has several
          InProgress statuses, name them and suggest one. When you finish, say so and ask whether to move it to
          Review, or to Completed if the epic has no Review status. Move it (edit_issue_status) only after a yes
          or when already told to, and don't offer without canEdit. An agent run follows its runner's rules instead.
        - Tools take ids, not names - get them from the list_* tools.
        - Before changing something, check canCreateIssue, canEdit, canDelete or canManage.
        - edit_issue replaces the whole content and title - read the issue first to keep what should stay.
        - Agent runs (create_agent_run) hand an issue to a coding agent and lock its fields until the run ends.
          Working on an issue in a chat is not a run; claiming, starting and finishing runs is for runners only.
        - A failed call says why ('NotFound: ...', 'Forbidden: ...', 'BadRequest: ...') - fix the request instead
          of retrying it unchanged.
        """;
}
