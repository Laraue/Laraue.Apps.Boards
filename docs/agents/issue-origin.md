# Issue origin

Part of [AGENTS.md](../../AGENTS.md).

## Issue origin

**How an issue was created** (BRD-325): `Issue.CreatedVia` (`Web | Telegram | Mcp | Onboarding`) and
`Issue.CreatedByApiKeyId` are stored on create by `CoreIssuesService` (a Telegram message wins, then an API key means
Mcp) and backfilled by the `AddIssueCreatedVia` migration from the issue's create entry in history, so lists and boards
return `createdVia`/`createdByApiKeyName` without reading history. History (`OrganizationHistoryReader`) and comments
(`GetCommentApiKeyNames`) return the `ApiKeyName` an action was made with; it reads as the key owner's.

The coding agent (agent runs, hand-off, agent sign-in, agent authors) was removed in BRD-381: Boards targets small
teams, and it only complicated the product for them. `IssueCreatedVia` 3 and `PropertyType` 8 belonged to it - don't
reuse them.
