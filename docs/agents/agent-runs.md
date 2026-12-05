# Agent runs

Part of [AGENTS.md](../../AGENTS.md).

## Issue origin and agent runs

**How an issue was created and agent authors** (BRD-325): `Issue.CreatedVia` (`Web | Telegram | Mcp | Agent`) and
`Issue.CreatedByApiKeyId` are stored on create by `CoreIssuesService` (a Telegram message wins; a key issued by agent
sign-in - one with an `AgentSignInRequest` - is Agent, any other key Mcp) and backfilled by the `AddIssueCreatedVia`
migration from the issue's create entry in history, so lists and boards return `createdVia`/`createdByApiKeyName` without
reading history. Comments and history (`OrganizationHistoryReader`, `GetCommentApiKeys`) return `AuthorKind` (`User |
Agent`) and the agent's client/machine (`AgentDetails`) next to `ApiKeyName`: actions made with an agent sign-in key read as
the agent's, on behalf of the key's owner; keys made by hand stay `User`.

**Agent runs** (BRD-305, `IssueAgentRun`, `ICoreAgentRunsService`, `AgentRunMcpService`/`AgentRunTools`, REST
`AgentRunsController`) - handing an issue to a coding agent on the user's machine:

- One row per hand-off: Ready → Working → Done/Failed, or Cancelled by a person; a retry is a new row. A partial unique
  index (`Constraints.OpenAgentRunIndexName`, `state IN (0, 1)`) allows one open run per issue; a second hand-off is
  detected by the violation (400).
- Every transition is one conditional `UPDATE ... WHERE State = expected` (`ExecuteUpdateAsync`), returning false to
  the loser - two claims get exactly one `true`, no row lock. The runner moves the issue itself after claiming.
- Each transition is an `OrganizationLog` item (`PropertyType.AgentRun`, run id in `ParentId`, states in the value
  ids), so history shows the runner's API key. Actions need `CanUpdateIssue` (reads `CanRead`). `get_issue` and the
  web card/detail return the latest run.
- A run belongs to the assignee: only they hand off, and only their key can claim (`AgentRunMcpService.EnsureIsAssignee`,
  `AgentRunsService.Create`; 403 otherwise).
- While a run is open the issue is locked: `ICoreIssuesService.Update` throws `IssueLockedByAgentRunException` (409)
  before writing (Telegram's edit sync calls it without a transaction), so every surface refuses field edits and the
  assignee stays fixed - the lock guards what the agent was handed. Status changes, comments, cancel and deletion stay
  open to editors; cancelling unlocks. Deleting the issue, or its epic or space, cancels its open run
  (`ICoreAgentRunsService.CancelOpenRuns`, BRD-376), so a runner working on it sees the run cancelled.
- A hand-off needs the issue in a Created status and its epic to have Created, InProgress and Review statuses
  (`AgentRunBoardRequirements`), else 400. The web hand-off (`POST /api/agent-runs`) also needs an active API key in the
  organization (400 otherwise); MCP callers always have one. `IAgentRunsService.GetHandOff` decides once - available,
  or `NotAllowed`, `RunOpen`, `NoApiKey`, `BoardNotReady` (with the missing categories), `IssueStarted` - returned on
  the issue detail as `AgentHandOff` and re-checked by the endpoint. Since the issue can still move, the claim
  re-checks the board and fails the run if it no longer qualifies.
- Started runs (BRD-320, `start_agent_run`, `ICoreAgentRunsService.Start`): `lba continue` - the person working with
  the agent directly - opens a run already Working, claimed by the caller's key, in one step. No status or board
  requirements and no status change (nothing is handed off), but otherwise a claim's rules: assignee only, one open run
  (400), the issue locked, a `none -> Working` history item with the API key. It ends like any run. Only `lba continue`
  calls it (from its own code, not the model).
- Only the agent runner claims, starts and finishes runs (BRD-363, `AgentRunMcpService.EnsureIsAgentRunner`): the
  caller's key must be from agent sign-in (one with an `AgentSignInRequest`, the `CreatedVia.Agent` rule), else 403.
  The runner passes that key to the coding agent it spawns, so the agent's `finish_agent_run` passes too. A Claude chat
  with the connector (a key made by hand or through OAuth) used to open and finish runs for issues it worked on, which
  showed agent plates on issues never handed off. Hand-off (`create_agent_run`), cancel and listing stay open to any key.
- Send back (BRD-315, `POST /api/agent-runs/send-back`, `IAgentRunsService.SendBack`): for an issue the agent already
  worked on, one transaction posts the assignee's comment (`ICoreIssuesService.AddComment`), moves the issue to its
  board's first Created status and creates a new run. `AgentHandOff.CanSendBack` says when it's offered - the same checks
  as a hand-off except the status, which send back changes itself.
- Issue links (BRD-308): a run is `isBlocked` while a readable issue that blocks it isn't Completed (same rule as
  `excludeBlocked` and the web "blocked" mark). Blocked issues can be handed off; `list_agent_runs(excludeBlocked: true)`
  hides the run and `claim_agent_run` returns false (checked in `AgentRunMcpService` via `IIssueLinksReader`, since
  "readable" is a permission question), so the run becomes claimable once blockers complete.
