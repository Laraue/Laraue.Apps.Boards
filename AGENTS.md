# AGENTS.md

Conventions and gotchas for AI agents in this repo that aren't obvious from the code.

## What this project is

Backend for "Boards", a Jira-like tracker: organizations contain spaces, spaces contain epics/statuses, epics contain
issues ("cards"). Two surfaces:

- A web API for the separate frontend (Mini App / web board UI): organizations, spaces, epics, statuses, issues,
  attachments, entity-level and administrative permissions.
- A Telegram bot that links a chat to an organization/epic/status so messages become issues. Its behaviour (save and
  reply modes, destinations, `/link`, `/info`, inline search) is in [docs/agents/telegram.md](docs/agents/telegram.md).

See [README.md](README.md) for the human overview, local run and permissions model.

## Feature docs

**Before changing one of these areas, read its file** - the rules and gotchas there aren't repeated here. A reference to
a section by name (see "Uploaded files") may point into one of them.

| Read | Before touching | Sections |
|---|---|---|
| [telegram.md](docs/agents/telegram.md) | the bot: chat linking, saving messages, inline search, replies | Chat linking, saving and search; Title and description of a card from Telegram; Bot welcome; Bot tips |
| [mcp.md](docs/agents/mcp.md) | `Boards.McpHost`, MCP tools, API keys, space description and links | API keys and MCP access |
| [issue-origin.md](docs/agents/issue-origin.md) | `CreatedVia`, the API key behind an issue, comment or change | Issue origin |
| [files.md](docs/agents/files.md) | attachments, uploads, storage quota, file serving | Attachments (types, "Uploaded files") |
| [auth.md](docs/agents/auth.md) | JWTs, sign-up, last seen, OAuth | Session tokens; Last seen; Sign-up source; OAuth ("OAuth for MCP clients") |
| [external-services.md](docs/agents/external-services.md) | Identity, Billing, Feedback, Storage clients, local mocks, account linking, Google and password sign-in, AI summarization | External services; AI content summarization |
| [metrics.md](docs/agents/metrics.md) | counters, gauges, funnel, `/_metrics` | Metrics |

Keep a feature's notes in its file; add to this one only what applies to any change. A new entry point (host or auth
scheme) must call `ICoreUserLastSeenService.Touch` (auth.md, "Last seen").

## Issue hierarchy

`Organization` → `Space` (short `Key`, e.g. `UNC`) → `Epic` → `Status` → `Issue`. `IssueNumber` is a per-space
sequential number; with the space key it forms the `IssueKey` shown everywhere (`UNC-24`). Every space has an
undeletable `IsDefault` epic (the backlog). Spaces have no default one (BRD-293): the first space of a new organization is
a regular one, which can be renamed, moved and deleted like any other. Sign-up names it "My tasks" (`TSK`) with the
"Getting started" board (`OnboardingWorkspace`); a team organization's is named after the organization, keyed by
`SpaceKey.Suggest` - the name's first three Latin letters ("Acme Studio" → `ACM`) - or, when it has fewer
("Ромашка"), by the `SpaceKey` the create request must then give (BRD-398). A key is three Latin letters (`SpaceKey`,
`[SpaceKey]` on create and rename): the bot matches issue keys by Latin letters only.

`Epic.Status` (New/Active/Done) is derived from the epic's active issues and never set by hand (BRD-323): New with none
or all Created, Done with all Completed, Active otherwise. It's a stored column, so every write that can change it
(issue create/move/delete, a status's category edit or deletion) calls `ICoreEpicStateService.RecalculateStatuses` in the
same transaction - do the same in any new such write. It locks the epics in id order (`LockEpics`) before computing, so
concurrent writes to one epic recalculate one after another.

## Permissions

Two layers, both scoped by `OrganizationAuthData` (organization + user):

- **Organization-level** (`OrganizationUser`): `CanRead`, `Can{Create,Update,Delete}{Spaces,Epics,Issues}`, plus a
  separate `AdminAccessLevel` for administrative actions (e.g. renaming the organization).
- **Space-level** (`DirectSpacePermission`): the same flags for one space (no `CanCreateSpace`).

`IAccessService.GetAccessLevelsBySpaceId` merges both with a boolean OR (`AccessLevels.Merge`). Epic and issue checks
(`GetAccessLevelsByEpicId`/`ByIssueId`) resolve to the owning space - there's no epic/issue permission table. Always go
through `IAccessService`, never read `OrganizationUser`/`DirectSpacePermission` directly. From an issue key use
`IAccessService.GetIssueAccessByKey` (issue id + `AccessLevels`, null only when the key doesn't exist) rather than an
`IssueNumbers` lookup plus `GetAccessLevelsByIssueId` (older services still have their own copies).

Permission checks belong at the **host level** (WebApiHost controllers, TelegramHost/TelegramServices handlers), before
calling a core service. Core services (`Boards.Services`) trust the ids they're given and never call `IAccessService`.

## Choosing 404 vs 403

`IAccessService.GetAccessLevelsBy*` returns null only when the entity doesn't exist; zero access is a real all-false
`AccessLevels`. Map them so existence never leaks:

- **Missing, or exists but not readable → 404 `NotFoundException`.** A 403 would tell a member with no access that the
  entity exists.
- **Readable, but this action is denied → 403 `ForbiddenException`.**

So always two checks, in this order:
```csharp
var accessLevels = await accessService.GetAccessLevelsByXxxId(authData, id, includeDeleted: false, ct)
    .OrThrowNotFound(string.Format(ErrorMessages.EntityNotFoundOrNotAccessible, "Xxx", id))
    .EnsureOrThrowForbidden(a => a.CanRead, string.Format(ErrorMessages.EntityActionForbidden, "Xxx", id, "read"));
```
then a separate check for the action (`CanUpdateIssue`, comment ownership, ...) - see `IssueMcpService.EditComment`
(McpHost), and `IAccessService.GetAccessLevelsByCommentId`, which resolves a comment through its issue for this reason.
Never go straight to `EnsureOrThrowForbidden(a => a.CanUpdateIssue, ...)`.

## Project layout

Solution: `Laraue.Apps.Boards.sln`.

- `Boards.DataAccess` - EF Core `DatabaseContext`, entities, migrations.
- `Boards.Common` - minimal, dependency-free identity types: `OrganizationAuthData`, `AuthSchemas`,
  `ClaimsPrincipalExtensions`, `Actor`. Referenced (transitively) by every host, so keep it small: a type belongs here
  only if it's dependency-free (or needs only `Laraue.Core.Exceptions`-style base packages) and every consumer would
  plausibly need it, and has real logic to share. A plain DTO shape is duplicated instead - `VisibleUser`
  (`WebApiServices`) and `RetroUser` (`Retro.WebApiServices`) are separate copies on purpose. `IAuthService`/
  `AuthService`/`AuthOptions` (JWT) stay in `Boards.WebApiServices`; `Retro.WebApiHost` references that project for
  them (a separate `Boards.Auth` project was tried and reverted). Revisit if this becomes a shared package.
- `Boards.Services` - shared host-agnostic Boards services: DI extensions, the `IAccessService` permission engine, file
  storage, etc.
- `Boards.TelegramHost` / `Boards.TelegramServices` - the bot webhook host, and its logic (chat linking, `/save`, inline
  search, preview formatting).
- `Boards.WebApiHost` / `Boards.WebApiServices` - the web/Mini App REST host and its logic.
- `Boards.McpHost` - an independently deployable MCP server over HTTP (`/mcp`) for machine callers authenticated by API
  key. See "API keys and MCP access". **Any change to what an MCP tool accepts or returns (a new field included) bumps
  `version` in `Boards.McpHost/server.json`** in the same PR: major when it breaks clients, minor when it only adds.
- `Retro.Services`, `Retro.WebApiServices`, `Retro.WebApiHost` - the retro board as its **own deployable** (own
  `Program.cs`, port, `appsettings`, DI wiring - nothing shared with Boards' `AddCoreServices()`/
  `AddDatabaseServices()`). It's the only SignalR/WebSocket feature (`RetroHub`, `/hubs/retro`), kept apart so nginx
  doesn't proxy WebSockets for everything and a retro incident can't take Boards down. Keep retro work here.
  - Shares `Boards.DataAccess` (`Retro`, `RetroSection`, `RetroCard`, `RetroCardVote`, `RetroParticipant`); no
    `Retro.DataAccess`.
  - `Retro.Services` references only `Boards.DataAccess`/`Boards.Common`. `Retro.WebApiServices` references
    `Boards.Services` for `IAccessService.CanManageRetros` (org grant OR a space grant on any space); the
    membership/owner-bypass check before it is an inline `OrganizationUsers` query, since `IAccessService` doesn't model
    owner bypass. `Retro.WebApiHost`'s `AddDatabaseServices()`/`AddApplicationServices()`/`AddAuthentication()` are its
    own copies, registering only `ICoreRetrosService`/`IRetrosService`/`IAccessService`/`DatabaseContext`/JWT auth.
  - The organization JWT is minted by Boards and validated by both hosts, so `Auth:Key` must match in both.
- `StructuredMessages.DataAccess`, `StructuredMessages.Services` - an unrelated app in the same solution.
- `tests/Laraue.Apps.Boards.IntegrationTests` - the only test project. `Laraue.Telegram.NET.Testing`
  (`AppTelegramTestHost`) for Telegram flows, an in-process host for the web API. `RetroControllerTests` runs
  `WebApiTestHost` (seeding via `WebApiTestHostScope`/`OrganizationInitializer`) and `RetroWebApiTestHost` side by side
  on one test database; `RetroWebApiTestHost.Controller<T>()` takes the Boards host's `Services` as `authServices` to
  mint the JWT, since Retro has no `IAuthService`.

## Service layering

- `Boards.Services` holds **core** logic shared by the hosts (`CoreIssuesService`, `CoreFilesService`,
  `CoreMassMovementService`, ...). `WebApiServices`/`TelegramServices` hold surface-specific logic (request/response
  shaping, Telegram formatting, surface permission checks) and call core rather than duplicating it. Telegram concerns
  stay out of core; shared business logic doesn't live in a host's services.
- **Core services are for mutations, not reads.** A `Core*Service` exposes only data-changing methods (or
  validate-and-touch like `ICoreApiKeysService.ValidateAsync`). Plain reads inject `DatabaseContext` directly in the
  host service - e.g. `WebApiServices.IssuesService` uses `ICoreIssuesService` for writes and `DatabaseContext` for
  `GetIssues`. Exceptions, for a non-trivial read mapping that two hosts must share exactly: `Services.History.
  OrganizationHistoryReader` (WebApiHost history and McpHost `get_issue_history`; its DTOs `OrganizationHistoryItem`,
  `HistoryItemChange`, `UserDetails` moved with it), `Services.Links.IssueLinksReader` and
  `Services.Sources.IssueSourceReader`. They're named `*Reader`, do no
  permission checks, and take the ids/spaces the caller already checked (`WebApiServices.OrganizationHistoryService`,
  `IssueMcpService.GetIssueHistory`).
- Core services never open/commit/roll back transactions - the caller owns the scope. A core method may require one
  (`EnsureTransactionStarted()`).
- **Thin controllers**: parse the request, call a service, shape the response.
- **Route segments are kebab-case** (`/api/api-keys`).
- **Extension methods take no DI dependencies** beyond the extended type. Needing a logger/DbContext/service means a
  real DI service (e.g. `EphemeralReplySender`); `IssuePreviewReplySender.SendIssuePreviewReply` stays an extension.
- **No tuples in public signatures** - use a named record (`ApiKeyCreationResult(Guid Id, string RawKey)`). Tuples are
  fine as locals.
- **Wrapping calls**: when a call doesn't fit on one line or an argument is a LINQ chain, one argument per line and one
  LINQ call per line:
  ```csharp
  await memberProfileReader.EnrichUsers(
      authData.OrganizationId,
      result.Data
          .Select(x => x.Assignee),
      cancellationToken);
  ```

## Workflow for new features

Build step by step from the data model up (entities/migration, services, wiring, UI/bot text, tests), stopping after
each step for the user's review instead of one big diff.

## Writing tests

- Telegram: `GetTelegramTestHost()` → `host.SendUpdateAsync(new Update { Message = ... })`, then inspect
  `host.Requests().OfType<SendMessageRequest>()` (or `.Single<T>()`). `host.CreateTestScope()`/`CreateScope()` give a
  `DatabaseContext`.
- **Stale change tracker**: reading an entity, mutating it through another scope (e.g. another `SendUpdateAsync`), then
  re-reading on the same context returns cached data. Use `.AsNoTracking()` for reads before a later mutation, e.g.
  `db.Issues.AsNoTracking().ToListAsyncLinqToDB()`.
- Assert on user-visible output (sent text, buttons) over DB shape where both matter.
- Naming: `{Handler}_Should{ExpectedBehavior}_When{Condition}`, e.g.
  `HandleSave_ShouldReplyWithExistingLink_WhenMessageWasAlreadySaved`.
- One `[Fact]` per case, unless the setup is long and the cases are a sequence of actions on it.
- Don't assert on logging (`Mock<ILogger>.Verify`) - assert observable behavior.
- Test hosts don't watch their config files: `Infrastructure/TestEnvironment` sets
  `DOTNET_hostBuilder__reloadConfigOnChange=false` before any test runs (guarded by `TestEnvironmentTests`). Each watcher
  costs an inotify instance on Linux, and the CI runner's limit of 128 was hit once the suite built that many hosts.

## Database safety

- Migrations apply on startup in every host and the test host (no need for `dotnet ef database update` by hand); tests
  use their own database.
- **Never run `dotnet ef database drop`** - `--startup-project` decides the connection string and may be the dev DB.
- Before any destructive DB operation confirm which database it targets, and ask the user if unsure.

## Build-lock protocol

`MSB3026`/`MSB3027` file-lock errors mean a host is running and holding the DLLs. Don't kill it - ask the user to stop it,
then retry.

## Options and configuration

- Bind every options class with `builder.AddValidatedOptions<TOptions>("Section")`
  (`Boards.Services.WebApplicationBuilderExtensions`), not `Configure<T>(GetSection(...))`. It always binds; **only in
  Production** it validates data annotations and `ValidateOnStart()`s, so a missing setting stops the deployed host
  while local development needn't configure everything. Mark required values `[Required]` (`[Url]` for URLs). Checks
  annotations can't express go in the helper's `validation`/`failureMessage` parameters, not a chained `.Validate(...)`
  (that would run outside Production) - e.g. `Telegram:FilesChatId != 0`, or `TelegramNetOptions`, which has no
  annotations. Nested objects aren't validated automatically - see `AppOptions.Validate`.
- Register an options class only in hosts that use it. Core-service options go in `AddCoreServices()`
  (`TelegramOptions`, `FileStorageOptions`, `IdentityOptions`, `BillingOptions`); `StorageOptions` only in the hosts
  that call `AddStorageClient()` (WebApiHost, McpHost, TelegramHost); the AI summarizer is opt-in via
  `AddAiContentSummarizer()` (WebApiHost, TelegramHost). `WebAppOptions` (web app URL for `IIssueUrlBuilder`) is
  registered by TelegramHost and McpHost from their `AppOptions` section, so `AppOptions:Url` is configured once.
- The integration tests' `appsettings.json` must satisfy validation - add every new required setting there.
  `WebApplicationFactory` hosts run as Development (no validation), but `TelegramIntegrationTest` uses a bare
  `WebApplication.CreateBuilder()` (Production). `OptionsValidationTests` covers both.

## Logging

Always `ILogger<T>`, never bare `ILogger` - including generic helpers (`SendEphemeralNotice<T>(..., ILogger<T> logger)`).

## EF Core vs LinqToDB

Default to EF Core (`ToListAsync`, `FirstOrDefaultAsync`). Use LinqToDB (`ToListAsyncLinqToDB`, ...) only where EF can't
translate the query or translates it badly.

## Per-organization names

A person is shown per organization (BRD-220): `OrganizationUser.DisplayName`/`Initials`/`Color`, copied from their
Identity profile on joining (Identity is the source of truth; `User` has no name), then editable by the member. The row
stays after they leave (`LeftAt`, permissions cleared) so their name keeps showing; rejoining revives it. Use
`ActiveOrganizationUsers()`, never raw `OrganizationUsers`, for membership/permission checks.

Don't join the membership table to get a name. Project the user id onto a DTO implementing `IEnrichableUser`
(`Boards.Services.Members`: `UserId` + settable `DisplayName`/`Initials`/`Color`; map other property names with an
explicit implementation) and fill the page in one query with `IMemberProfileReader.EnrichUsers`:

```csharp
var issue = new IssueDetailDto { Owner = new UserDetails { UserId = ownerId }, ... };
await memberProfileReader.EnrichUsers(
    organizationId,
    [issue.Owner],
    ct);
```

`UserDetails` is the general implementation: for a person in a response, a person property on a row
(`IssueListDtoData.Assignee = new UserDetails { UserId = x.AssigneeId }`), or with no row (a name in history, an MCP
record). Implement the interface on another DTO only when it must keep its own shape (`RetroUser`,
`AdminBillingTransaction`). Use the organization the shown thing belongs to; cross-organization reads (Telegram search)
pass organization/user selectors. Queries already over `OrganizationUser` read its fields directly. A user with no row
gets `MemberProfile.Unknown`.

## Soft delete

`Organization`, `Space`, `Epic`, `Status`, `Issue`, `IssueComment` and `User` have nullable `DeletedAt`/
`DeletedByUserId`; deleting sets them and cascades the flag down that list (a space soft-deletes its epics, statuses,
issues). An epic, space or column (status) delete soft-deletes its issues through `ICoreIssuesService.DeleteInStatuses`,
which writes a delete entry to each issue's history like a single delete and leaves issues deleted earlier as they were
(BRD-376; columns, both `ReplaceForEpic` and `DELETE /api/statuses/{id}`, since BRD-388). `GET /api/epics/{id}` returns
each column's active `IssueCount` so the web app can warn before a save removes columns with issues.
`User` isn't in that cascade: it's soft-deleted only when account linking moves its last sign-in method away
(BRD-218), leaving its personal organization unreachable. `OrganizationUser` uses `LeftAt` instead. Everything else is
hard-deleted.

There's deliberately **no global query filter** - every query chooses:

- Normal reads: `context.ActiveIssues()`/`ActiveSpaces()`/`ActiveEpics()`/`ActiveStatuses()`/`ActiveOrganizations()`/
  `ActiveIssueComments()`/`ActiveUsers()` (`DatabaseContextActiveEntityExtensions`). Older `context.Users` queries
  weren't switched (a merged user has no sign-in id or memberships to be found by); use `ActiveUsers()` in new user
  queries where a deleted user could appear (`UserService.GetUser` does). A merged user's tokens are revoked anyway
  (see "Session tokens").
- Audit/history reads (e.g. `OrganizationHistoryService`): the raw DbSet.
- `IAccessService.GetAccessLevelsBy{Space,Epic,Issue}Id`/`GetAvailableSpaces` take an explicit `includeDeleted` (no
  default): `true` only from audit/history callers.

Why: it was never verified that LinqToDB's bridge honors `HasQueryFilter`, while an explicit `Where(x => x.DeletedAt ==
null)` works under both providers.

## No unpaginated list endpoints

Any collection sized by user data is paginated, never a bare `.ToListAsync()`: the request implements
`IPaginatedRequest` (`Pagination`), the endpoint is `[HttpPost("search")]` with the request as body, and the query ends
in `.ShortPaginateEFAsync(request.Pagination, ct)` (or `ShortPaginateLinq2DbAsync`) returning `ShortPaginatedResult<T>`
(`Laraue.Core.DataAccess.Contracts`) - see `IssuesController.Search`, `BillingController.GetTransactions`,
`EpicsController.SearchEpicsWithStatuses`, `ApiKeysController.GetAll`.

## Query shape: project, don't load-then-map

- Don't `Include` a graph to read a few fields: `.Select(...)` the needed columns (no `AsSplitQuery()` needed - that's
  for `Include` graphs).
- No `AsNoTracking()` on queries projecting to a non-entity type - it's a no-op there.
- Project straight into the response DTO, not an anonymous type mapped afterwards.
- For a response combining several collections of one aggregate (a retro's sections, cards, participants), run one
  focused query per collection and assemble, rather than nested `Select`s off the root. Scalars from an earlier query
  (e.g. the retro's `Phase`) can be used in a later `Select` - EF parameterizes them. See
  `RetrosService.Get(long, OrganizationAuthData, CancellationToken)`.
- Core services checking a scalar (existence, a flag, a count) query just that scalar - e.g.
  `CoreRetrosService.SetVote` selects `Phase`/`VoteEndsAt`/`VotesPerUser` and looks up the caller's vote directly.

## User-facing text

- No string literals in `throw new SomeException("...")` or ephemeral notices. Each surface has its **own**
  `Resources/ErrorMessages.resx` (`WebApiServices`, `McpHost`) or `Phrases.resx`/`Phrases.ru.resx` (`TelegramServices`)
  - no cross-project resx. Reuse an existing template shape verbatim (copy key and value) when it fits:
  `EntityNotFound = "{0}: {1} is not found"`, `EntityNotFoundOrNotAccessible = "{0}: {1} is not found or not
  accessible"`, `EntityActionForbidden = "{0}: {1} {2} is forbidden"`. Add a key only for a genuinely different shape
  (e.g. McpHost's `StatusNotFoundInIssueEpic`).
- **`.Designer.cs` isn't regenerated by `dotnet build`** here (a Visual Studio generator). After adding a `<data>`
  entry, hand-add `internal static string Foo { get { return ResourceManager.GetString("Foo", resourceCulture); } }`
  to the `.Designer.cs`. A new resx also needs its `.csproj` `ItemGroup`s (`EmbeddedResource` with `Generator`/
  `LastGenOutput`, `Compile` with `DesignTime`/`AutoGen`/`DependentUpon`) - copy them from `WebApiServices.csproj`.

## Task flow

- Branch per task: `feature/<task-number>-<description>`, e.g. `feature/BRD-120-add-assignee-api`.
