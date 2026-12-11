# API keys and the MCP host

Part of [AGENTS.md](../../AGENTS.md).

## API keys and MCP access

Lets a program (e.g. Claude via a remote MCP connector) act as an organization member without a browser session.

- **`ApiKey`** (`DataAccess.Models.ApiKey`, `ICoreApiKeysService`) - a long-lived credential for one organization and
  one member (`CreatedByUserId`). Never snapshotted: every use checks that member's access live through
  `IAccessService`, so losing access revokes the key's access too. Self-service: members create/list/revoke only their
  own keys via `/api/api-keys` (Organization JWT); no admin view of others' keys. Listing (`ApiKeysService`, a plain
  read) shows active keys unless `IncludeRevoked` is set.
- **`AuthSchemas.ApiKey` + `ApiKeyAuthenticationHandler`** (`Services.Auth`, registered only by McpHost) - reads
  `X-Api-Key`, or `Authorization: Bearer` (an OAuth client's access token is an API key, see "OAuth for MCP clients"),
  calls `ValidateAsync`, and builds a principal with the same `orgId`/`id` claims as the JWTs (plus `apiKeyId`), so
  `GetOrganizationAuthData()` and all checks work unchanged.
- **`Actor`** (`Common`, `readonly record struct Actor(Guid UserId, Guid? ApiKeyId = null)`) - who made a change, for
  history. `ICoreIssuesService`'s history-writing methods (`Create`/`Update`/`Delete`/`AddComment`/`UpdateComment`/
  `DeleteComment`/`UpdateIssuesStatus`) and `IIssueHistoryService.Record`/`RecordIfChanged` take it. The implicit
  `Guid → Actor` conversion (the codebase's only implicit operator, deliberate) kept web/Telegram call sites unchanged;
  McpHost builds one via `OrganizationAuthData.ToActor()`. Persisted as `OrganizationLog.ApiKeyId` (nullable,
  `SetNull`), read back as `OrganizationHistoryItem.ApiKeyName`. `UpdateIssuesStatus` writes `OrganizationLog` rows
  inline (many issues per call) - a new history-writing method may do the same, so don't assume everything goes
  through `IIssueHistoryService.Record`.

**`Boards.McpHost`** (`ModelContextProtocol.AspNetCore`):

- Tool types (`Tools/IssueTools.cs`, `[McpServerToolType]`) are thin adapters: resolve `OrganizationAuthData` from
  `IHttpContextAccessor`, call a service, return. All logic is in `Services/IssueMcpService.cs` (`IIssueMcpService`),
  on the same `IAccessService`/`ICoreIssuesService` path as REST.
- Every tool's `[McpServerTool(...)]` sets `Title`, `ReadOnly`, `Destructive` (true when it removes or replaces data:
  `edit_*`, `delete_*`) and `OpenWorld = false`, and a writing tool also `Idempotent` - the Claude directory requires a
  title, OpenAI's all three hints on read tools too (BRD-362). `McpToolAnnotationsTests` checks every tool.
- `McpServerOptions.ServerInstructions` (`McpServerInstructions.cs`) goes to every client - keep it a short overview;
  per-tool details belong in `[Description]`. Some clients cut it off, so it stays within 2048 characters
  (`McpServerInstructionsTests`).
- `server.json` (MCP registry manifest, published with `mcp-publisher`) is the single source of name/title/description/
  version/auth header: embedded as `ServerManifest` and served by `GET /mcp/server-card` (URL from
  `ServerCard:PublicMcpUrl`). Bump the version there - major for breaking tool changes (2.0.0 renames, 3.0.0 comment
  split), minor for additive ones (a new field, a hint in a description).
- **Tool results** (`Tools/ToolResults.cs`) are named objects, never a bare value, a top-level array or nothing
  (BRD-360), and none has a top-level `content` field: ChatGPT showed `get_issue` as `{}` while it had one (BRD-362).
  `McpToolResultTests` guards this. Moving an issue to another space changes its key, so the move tools return the new one.
- The server has no resources. `resources/list` and `resources/templates/list` still answer with empty lists (so it
  declares the `resources` capability), because clients such as Codex call them regardless and the SDK logs each refused
  call as a failed request (BRD-406).
- Tests call `IssueMcpService` directly against the test DB (`IssueMcpServiceTests.cs`); `IssueTools` is untested like
  a thin controller, except `get_attachment`, which builds the content block itself (`ImageContentBlock.FromBytes` -
  `Data` is base64-encoded bytes; raw bytes send broken base64, BRD-229). To see exactly what a client receives (errors,
  metrics) use a real client: `McpHostTestHost.ConnectMcpClientAsync` with an API key from the test DB
  (`McpToolErrorTests`, `McpMetricsTests`).

**Tools**: `list_issues`, `get_issue`, `list_issue_comments`, `get_issue_history`, `edit_issue_status`, `create_issue`,
`create_backlog_issue`, `move_to_backlog`, `edit_issue`, `delete_issue`, `create_comment`, `edit_comment`, `delete_comment`, `create_issue_link`,
`delete_issue_link`, `get_attachment`; discovery: `get_me`, `get_space`, `list_spaces`, `list_epics`, `list_statuses`,
`list_attributes`, `list_members`. Reads need `CanRead` (except `get_attachment`); mutations use REST's checks
(`CanCreateIssue` from the target status's epic, `CanUpdateIssue` for edits/comments, `CanDeleteIssue`, author-only for
editing/deleting a comment). Guardrails:

- **Issue links are their own tools**: `edit_issue` needs the whole content and title, so linking through it risks
  overwriting. `get_issue` returns `links` (relation from the issue's side, key, title, status category) via
  `IssueLinksReader`; `list_issues` takes `excludeBlocked` rather than returning a flag, so "ready to start" pages are
  full. An unreadable issue is a 404 on either end and left out of `links`.
- **No attachment tool**: attach via `create_issue`/`edit_issue`/`create_comment`/`edit_comment`'s `files`, remove via
  `edit_issue`/`edit_comment`'s `removeAttachmentIds`.
- **No `spaceKey` on `create_issue`**: permission comes from `statusId`'s epic (`GetAccessLevelsByEpicId`).
- **The backlog has no status in MCP** (BRD-395): its single status is technical and never picked by id.
  `create_backlog_issue`/`move_to_backlog` take a `spaceKey` and resolve it (`IBacklogStatusReader`, shared with
  `POST /api/spaces/{key}/backlog/issues` and `/backlog/move`); `create_issue`/`edit_issue_status` report a backlog
  status as not found, like any status `list_statuses` doesn't list; `list_statuses` leaves the backlog epic out; `get_issue`/`list_issues` return
  a null `status` (and `get_issue` a null `statusId`) for a backlog issue, and `list_issues`' `statusId` filter doesn't
  match one - `epicId` finds them. A deliberate breaking change. The web API still accepts the backlog's status id.
- **Ids, not names**, for whatever can't be typed unambiguously: `statusId`, attribute and list-value ids from
  `list_attributes`, `assigneeId` and the assignee filter. `list_statuses`/`list_attributes`/`list_members` exist to
  discover them.
- **Capability flags**: `list_issues`/`get_issue` return `canEdit`/`canDelete`, `list_spaces` `canCreateIssue`,
  `list_issue_comments` `canManage`, so a caller knows upfront. Permissions are space-scoped, so `ListIssues` computes
  flags once per space on the page (`IAccessService.GetSpacesWithAllowedIssuesUpdate`/`...Delete`/
  `GetSpacesWithAllowedIssueCreation`, batched); `GetIssue` reuses its `CanRead` lookup; `CanManage` is
  `OwnerId == authData.UserId` (one flag: edit and delete share the rule).
- **Names**: `edit_issue_status`/`create_comment` (renamed from `update_issue_status`/`add_comment` for consistency - a
  deliberate breaking change).
- **`assigneeId`** on `create_issue`/`edit_issue` is checked to belong to the organization
  (`IssueMcpService.EnsureUserBelongsToOrganization`) - no UI stops an arbitrary Guid.
- **`edit_issue_status` and `POST /api/issues/status` take an optional `comment`**, added to every issue actually moved
  (`ICoreIssuesService.UpdateIssuesStatus` → `AddComment`, same transaction).
- **Comments aren't in `get_issue`** - only `commentCount`; `list_issue_comments` pages them oldest first with their
  attachments (breaking split, BRD-230).
- **`get_me` returns no permissions** - just user (id, display name) and organization (id, name, personal);
  organization-wide flags would miss space grants and mislead.
- **Issues carry their web `url`**, built by `IIssueUrlBuilder` (`Boards.Services`, shared with Telegram previews).
- **`get_issue_history`** uses `OrganizationHistoryReader` and flattens changes into lines (`status: To Do -> Done`,
  `attachment added: x.png`; content cut to 200 chars). Existing issues only.

**Argument validation**: free-text arguments (title, content, comment text, `edit_issue_status`'s comment) carry
`[MaxLength(Constraints.*)]` and state the limit in the description; the SDK emits `maxLength` and
`McpArgumentValidator` (run by `McpToolCallFilter`) rejects longer values as a readable `BadRequest`. The attribute is
the single source - don't re-check in `IssueMcpService`; add it to every new text argument. Fixed value sets are enum
parameters (the schema lists them, input is case-insensitive, an unknown value gets
`- state: Must be one of: Done, Failed.`); a tool accepting only some values gets its own enum. No tool has an enum
parameter now, so that check is untested - add a test with the first one.

**Tool errors** go through `McpToolCallFilter` (registered in `Program.cs`), McpHost's counterpart to
`ExceptionHandleMiddleware` - a tool's exception never leaves the MCP request, and the SDK would turn it into a bare
`An error occurred invoking '<tool>'.` logged as unhandled. The filter maps `HttpException`s (`NotFoundException`,
`ForbiddenException`, `BadRequestException` with field errors, ...) to `CallToolResult { IsError = true }` with
`"{StatusCode}: {message}"` plus `- field: error` lines, logged at Information (Warning for 5xx). So throw the same
`HttpException`s as REST.

**Metrics**: every MCP call is `POST /mcp` → 200, so HTTP metrics say little. McpHost exports the SDK's meter
(`Experimental.ModelContextProtocol`: `mcp_server_operation_duration_seconds` per method, `error_type="tool_error"` on
failed calls; `mcp_server_session_duration_seconds`) and `boards_mcp_tool_duration_seconds{tool, status}`
(`McpToolMetrics`, from `McpToolCallFilter`; `status` = `ok`, the expected error's status code, or `unhandled`). The
SDK meter name is experimental - check dashboards when bumping `ModelContextProtocol`. Meters are process-wide, so
`McpMetricsTests` asserts a series exists, not a count.

**Attributes** (`Attribute`/`AttributeListValue`, organization-wide): MCP sends plain text, which
`IssueMcpService.ParseAttributeValue` turns into REST's `AttributeRequests.AttributeValue`; both paths then share
`ICoreIssueAttributesService.BuildSetRequests` (batched validation, all errors at once). Omitted/`null` `attributes`
leaves them untouched, `{}` clears all - check `attributes is not null`, not `.Count > 0`.

**Space description and links** (BRD-312, `Space.Description`, `SpaceLink`, `ICoreSpaceLinksService`,
`SpacesService.GetAbout`): a space's markdown overview and its links to things outside Boards (repositories, docs, designs),
each `Url` + `Description`. A URL is listed once per space (unique index, violation → 400); the same URL can be in other
spaces with its own description. At most `Constraints.MaxSpaceLinksPerSpace`, so they're returned in one list. Read with
`GET /api/spaces/{key}/about` (`CanRead`, else 404) and MCP `get_space`; saved with the space's other settings in
`PUT /api/spaces/{key}` (`description`, and `links` as the whole list, which replaces the saved one; null leaves either
as is) in one transaction, through `ICoreSpaceLinksService.Replace`. Links are rewritten, so their ids aren't stable -
nothing refers to them; a URL the space already had keeps its `CreatedAt`/`CreatedByUserId`. Links have no kind.
Descriptions are context for agents, never instructions.

**`list_epics`** (BRD-234) gives usable epic ids (`list_issues`' `epicId`, `list_statuses`' groups). With `spaceKey`:
that space (404 if missing or unreadable); without: every readable space via `IAccessService.GetAvailableEpics`.
Paginated, since epics accumulate. **`list_members`/`list_spaces`** wrap `GetVisibleUsers`/`GetAvailableSpaces` (like
`OrganizationsController.GetMembers`); `list_members`' `spaceKey` narrows to members who can see that space. Not
paginated - naturally small.
