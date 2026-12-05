# AGENTS.md

Conventions and gotchas for AI agents in this repo that aren't obvious from the code.

## What this project is

Backend for "Boards", a Jira-like tracker: organizations contain spaces, spaces contain epics/statuses, epics contain
issues ("cards"). Two surfaces:

- A web API for the separate frontend (Mini App / web board UI): organizations, spaces, epics, statuses, issues,
  attachments, entity-level and administrative permissions.
- A Telegram bot that links a chat to an organization/epic/status so messages become issues:
  - `SaveMode.EachMessage` - every message in a linked chat is saved as a card (an edit updates it). For personal chats.
  - `SaveMode.BotMentionedMessages` - nothing is saved automatically; replying `/save` (optionally with a note) turns
    a message into a card. For busy group chats.
  - `ReplyMode` (BRD-361) - how the bot confirms a saved card, for auto-save and `/save` alike: `IssueLink` replies
    with the issue preview card, `Reaction` puts 👍 on the message (❤ when an edit or a repeated `/save` updates it).
    The personal chat linked at sign-up starts with `IssueLink`; chats linked before BRD-361 kept what they did.
  - `/link` is also the chat's settings (BRD-364): in a linked chat it shows the destination, save mode and reply mode,
    with a button per setting that sets the other value (`/link/settings/...` - a value, not a toggle, so a double tap
    can't flip it back) and "Change destination", which reruns the picker. Linking asks status → save mode → reply mode.
    Each step and the menu have a "📖 Which to choose?" URL button to the web app's chat settings docs (BRD-377,
    `IChatSettingsDocs`): `AppOptions:Url` + the docs path, a phrase so it's `/ru/...` for Russian users, + a fixed
    anchor (`ChatSettingsDocs.Anchors`, the docs' explicit heading ids).
  - Destination (BRD-365): a chat always fixes its organization (`LinkedTelegramChat.OrganizationId`, one chat = one
    organization) and is fixed down to `DestinationType` (`Organization`/`Space`/`Epic`/`Status`) + `DestinationId`
    (no FK - it points to one of four tables; `ILinkDestinationReader` resolves it). Below a non-`Status` destination
    the sender picks each time: `SaveDestinationPicker` replies with space → epic → status buttons
    (`/save/where/{messageId}/{type}/{id}` - to the saved message in auto mode, to the `/save` command otherwise, whose
    text gives the title and `/aisave` on the last tap) and creates the card from what's recorded then
    (`ITelegramSaveMessageService.SaveToStatus`, under a row lock on the message). Only the sender / `/save` issuer
    can pick; a backlog epic needs no status step.
  - Card creation is gated by `IAccessService`, not just by the chat being linked.
  - `/info` - reply to a tracked message to get its card's preview/link without changing anything
    (`TelegramSaveMessageService.GetInfoByReply`, `InfoCommandService`); mostly for `EachMessage` mode, where saving is
    silent.
  - Inline search (`@bot query`) searches issues across every readable space (`SearchService`,
    `TelegramServices/Services/Search`): `key:value` tokens (assignee, organization, space, updated date, direct issue
    key - the `*TokenFilter` classes, `TokenFilterRegistry`) plus free text matched against content with a highlighted
    snippet (`ContentFragment`). Free text that is a key ("BRD-250") or a bare number ("250", any space) also finds
    the issue with that number, listed first (BRD-370; the web `IssuesService.ApplySearch` does the same).
  - Search results and `/save` replies share one "issue preview card" (key · org · snippet, plus "💬 chat · sender ·
    date" for issues from Telegram): `IssuePreviewFormatter`.
  - An issue's source (BRD-324): the web issue and MCP `get_issue` return the Telegram message it was created from
    (`IssueSourceReader`), with a t.me link built only by `TelegramMessageUrlBuilder` from the message's own chat id
    and `LinkedTelegramChat.Username` (set on link, refreshed from every group message by `GroupChatService`):
    public supergroup `t.me/{username}/{id}`, private `t.me/c/{id without -100}/{id}`, none for basic groups and the
    private chat with the bot. A basic group → supergroup upgrade (`ChatMigrationService`) moves only the link:
    the supergroup numbers messages anew, so earlier messages keep the old chat id and get no link.

See [README.md](README.md) for the human overview, local run and permissions model.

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
  key. See "API keys and MCP access".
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
  that call `AddStorageClient()` (WebApiHost, McpHost); the AI summarizer is opt-in via
  `AddAiContentSummarizer()` (WebApiHost, TelegramHost). `WebAppOptions` (web app URL for `IIssueUrlBuilder`) is
  registered by TelegramHost and McpHost from their `AppOptions` section, so `AppOptions:Url` is configured once.
- The integration tests' `appsettings.json` must satisfy validation - add every new required setting there.
  `WebApplicationFactory` hosts run as Development (no validation), but `TelegramIntegrationTest` uses a bare
  `WebApplication.CreateBuilder()` (Production). `OptionsValidationTests` covers both.

## Metrics

Prometheus on every host's `/_metrics` (`System.Diagnostics.Metrics`, meter `Laraue.Apps.Boards`; McpHost also has
`McpToolMetrics`). Same conventions as Billing and Identity.

- **Naming**: `boards.<noun>.<verb or state>`, exported as `boards_<noun>_<verb>_total`. New counters go in
  `BoardsMetrics` (`Services/Metrics`) with a typed `Record...` method. `Retro.Services` can't reference it, so its one
  counter is in `RetroMetrics` on the same meter name (keep them equal).
- **Counters are events**, recorded after the save by the host handling the event (each `AddMeter`s it):
  `boards_issues_created_total{source}` (`telegram` with a Telegram message, `mcp` with an API key, else `web`),
  `boards_issues_completed_total` (moved into a `Completed` status), `boards_organizations_created_total{type}`
  (`organization`, or `personal` at sign-up), `boards_retros_started_total`, `boards_issues_deleted_total` (single
  deletes; cascaded ones only show in the gauge). Every counter records zero for each known label value at start
  (`BoardsMetrics`, `RetroMetrics`) so `increase()` sees the first event - do the same for new counters/labels.
- **Gauges are state**, read from the database every 60 s (`BoardsStateMetrics`, WebApiServices, WebApiHost only):
  `boards_issues{state}` (active, completed), `boards_issues_soft_deleted`, `boards_epics{status}`,
  `boards_organizations{type}`, `boards_retros{state}` (running, finished), `boards_active_users{window}` (1d, 7d, 30d:
  users whose `LastSeenAt` is in the window, see "Last seen"), `boards_issues_created_in_window{window, via}` (issues
  created in the last 1d/7d/30d by `Issue.CreatedVia`: web, telegram, mcp, agent - deleted ones included, it counts
  creations; use it rather than `increase(boards_issues_created_total)`, which loses events on restart),
  `boards_bot_messages_in_window{window, kind, outcome}` (the bot's unprompted messages, see "Bot welcome", by outcome:
  `failed`, `card_within_24h` - a card from Telegram within a day of the message - or `no_card`). Soft-deleted
  rows aren't counted elsewhere. Query with `max()`.
- **Funnel** (BRD-348): `boards_funnel_users{cohort, method, step}` - users who signed up in the cohort window (`7d`,
  `30d`, `all`, by `User.CreatedAt`) and reached each step, by their sign-in methods now (`telegram`, `google`, `both`).
  Steps (`BoardsStateMetrics.FunnelSteps`), each counted on its own: `registered`, `telegram_linked` (has Telegram:
  signed in with it or connected it), `first_issue` (an issue they created - not a hint card (`CreatedVia.Onboarding`),
  and not a web issue created up to their organization's setup completion, the old setup window's demo data),
  `first_bot_issue` (an issue they created from Telegram), `first_issue_completed` (such an issue of their own, not
  deleted, in a Completed status), `org_created` (a team organization, deleted ones too), `teammate_joined` (a team
  organization they own has another current member), `returned_d1`/`returned_w1` (`LastSeenAt` at least 1/7 days
  after sign-up - "still coming back", since only the latest visit is kept), `eligible_d1`/`eligible_w1` (signed up at
  least 1/7 days ago: the base for the two returned steps, so a 7d/30d cohort's retention leaves out users too new to
  have come back, BRD-356). `setup_completed` and `boards_funnel_users_by_demo_data` were retired with the setup window
  (BRD-398); `Organization.SetupCompletedAt`/`SetupDemoDataAdded` stay for history. One query loads a row of flags per
  user; cohorts and methods are split in memory.
  `boards_funnel_users_by_sign_up_via{cohort, sign_up_via, step}` splits it by `User.SignUpVia`: `web`, `bot`, or
  `unknown` for users from before BRD-398.
- **Onboarding** (BRD-398): `boards_onboarding_hints{cohort, hint, state}` - the Getting started board's hint cards
  (`IssueOnboardingHint`) of users who signed up in the cohort, by hint and state: `deleted`, else `done` (a Completed
  status), else `open`. `boards_onboarding_tours{cohort, tour, status}` - `UserOnboarding` rows by tour
  (`basics_v1`, ...) and status (`completed`, `dismissed`); a tour not seen has no row, and the table has no
  timestamps, so the cohort is the user's sign-up. Enum values become snake_case labels.
  Also in WebApiHost: `boards_storage_operations_pending` and `boards_storage_operations_oldest_age_seconds`, the
  Storage outbox (`StorageReferenceOperationsSender`, see "Uploaded files").
- **Telegram**: TelegramHost also exports the `Laraue.Telegram.NET` meter (`LaraueTelegramTelemetry.SourceName`):
  `telegram_requests_started_total{telegram_update_type}`, `telegram_requests_failed_total{telegram_status}`,
  `telegram_request_duration_milliseconds` - the same for every bot host, so one dashboard covers them.
- **Internal users** (BRD-358): `BoardsMetrics:InternalGlobalUserIds` (WebApiHost) lists the team's own accounts as
  comma-separated **global** user ids (`User.GlobalUserId`, Laraue.Apps.Identity), so one list serves every service:
  production sets it from `INTERNAL_GLOBAL_USER_IDS` in the server's `.env` (mapped in Infra's `boards-web-api-host`
  compose), and adding an id changes only `.env`. Empty in `appsettings.json`; production validates it on start. The user metrics - `boards_active_users`, `boards_issues_created_in_window`,
  `boards_bot_messages_in_window`, `boards_funnel_users`, `boards_onboarding_*` - leave them out, with what their API keys and agents do.
  So do the content gauges (BRD-393): `boards_issues`, `boards_issues_soft_deleted`, `boards_organizations` and
  `boards_retros` by their owner, `boards_epics` by its organization's owner. Only the event counters count everyone.
- **Labels are low-cardinality** (source, type, state, status, window) - never a user/organization/issue id.
- **Tests** scrape `/_metrics` (`BoardsMetricsTests`) and assert a series exists, not its count; test hosts disable the
  exporter's scrape cache.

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

## Title and description of a card from Telegram

`Issue.Title` is plain text (a title shows no markdown); `Issue.Content` is markdown. A card from Telegram takes its
title from the message and doesn't repeat it in the description (BRD-385). One rule, `IssueTitle.Split`, does it -
change it there, not per call site.

**The split** - the message text as typed, **not parsed as markdown** (`[Sim] Magti` stays `[Sim] Magti`):
1. The title line is the first line with any text (blank lines above it are dropped). No such line: no title, text
   kept as is.
2. The title is that line with whitespace collapsed, cut to its first sentence when it has several (a sentence ends at
   a period followed by whitespace and more text, so `1.2` and `example.com` don't end one; the split-off sentence
   loses its period, a lone sentence keeps it).
3. A title longer than `Constraints.MaxTitleLength` is cut on a word boundary with `…`, and the description keeps the
   **whole text** - the title doesn't hold it.
4. Otherwise the description is the rest: what follows the first sentence on the title line (as typed), then the lines
   after it (blank lines right under a whole-line title dropped), trailing whitespace trimmed; empty means none.

**Where it applies** - the description drops the title only while the title comes from the text:
- From the split: auto-save (`EachMessage`) create and edit sync, bare `/save`, a repeated bare `/save` on a card,
  the destination picker after either.
- Whole text kept: `/save Some title` (`IsTitleSetExplicitly`), a title renamed by hand (an edit sync or repeated
  `/save` keeps the title and stores the whole text), `/aisave` (the AI writes both; its title goes through
  `IssueTitle.FromContent`, which does strip markdown a model may add), messages with no text (a document is named
  after its file, other media `image-<date>-<chat>` on auto-save, `/save` asks for a title).
- Web and MCP never split: they store the title and content as given.

**Mechanics**: on create the Telegram service passes the split's title and description. On update it sets the whole
text with `SetContent` and the split with `IssueUpdateRequest.SetSuggestedTitle(IssueTitleSplit)`;
`CoreIssuesService.Update` stores the split's description only if it applies the suggested title (`ResolveTitle`), so
a hand-set title keeps the whole text - a new Telegram path must go through these, not build the content itself. A
suggested title is recorded in history when it changes the title in this case, since the description no longer shows
it. Existing cards aren't backfilled; an old card is split on its next edit sync.

## AI content summarization

`Services.Ai` (core): `IAiContentSummarizer`/`OpenAiCompatibleContentSummarizer` calls any OpenAI-compatible
`POST {BaseUrl}chat/completions` to rewrite notes into `title\n---\ncontent` markdown without inventing content (see its
system prompt for the "beautify, don't invent" and title rules).

- **Config, not code, picks the provider**: `AiSummarizerOptions` (`ApiKey`, `BaseUrl`, `Model`, `Thinking`) has no code
  defaults; base `appsettings.json` points at local Ollama (`http://localhost:11434/v1/`), production overrides it (e.g.
  DeepSeek). `Thinking` defaults to `false` (`"thinking": {"type": "disabled"}`) - reasoning isn't needed and is slow.
- **Failures** only ever throw `AiContentSummarizationException`; each host catches it, logs a warning and translates
  it: `IssuesService.SummarizeContent` throws `AiSummarizationUnavailableException` (a `HttpException` subclass → 503;
  its constructor is protected but subclassable), `SaveCommandService` sends `Phrases.AiSummarizationUnavailable`.
- **Tests** override `IAiContentSummarizer` with a `Mock` in `WebApiTestHost`/`TelegramIntegrationTest`
  (last-registered-wins) and configure it per case.
- `/save` and `/aisave` are one command with a `Summarize` flag (`SaveCommandService` →
  `SaveByReplyRequest.Summarize`), routed from one `SaveController`. Don't give a "same flow plus one step" variant its
  own command service (tried and reverted).

## Session tokens

`AuthService` mints user and organization JWTs with **no expiry** (`ValidateLifetime = false`, 365-day cookie), so
sessions end only by revocation (BRD-222): each token has a `tv` claim (`AuthService.TokenVersionClaim`) = the user's
`User.TokenVersion` at issue, checked by every JWT scheme of WebApiHost and Retro.WebApiHost in `OnTokenValidated`
(`TokenVersionValidation` → `ITokenVersionService`); a lower version or missing user is 401. No claim counts as 0.

- Revoke all of a user's sessions by incrementing `TokenVersion` - today only account linking does
  (`CoreUserService.SoftDeleteMergedUserAsync`); future uses: sign out everywhere, account deletion.
- Token minting takes the user's current version (`IAuthService` stays a pure singleton); a stale one is rejected.
- An organization token (`orgId` claim) is also rejected once its user is no longer a current member of that
  organization (BRD-350, `TokenVersionService.IsMember`) - leaving or being removed ends that organization's sessions
  without touching `TokenVersion`, which would sign the user out of every organization. Only membership is cached
  (`ITokenVersionCache.SetMember`), never its absence, so a rejoined member's new token works at once;
  `RevokeAccess`/`Leave` drop the entry after commit.
- Versions are cached in `ITokenVersionCache` (`MemoryTokenVersionCache`, 30 s per host). The bumping host removes the
  entry after commit (`ConnectedAccountsService`); other hosts catch up within 30 s. A shared cache (Redis) would make it
  immediate.
- API keys (McpHost) are validated live against the database and unaffected.

## Last seen

`User.LastSeenAt` (BRD-348) is when the user last used Boards, for activity and retention metrics.
`ICoreUserLastSeenService.Touch` sets it from every way in: `TokenVersionValidation` (each JWT request of WebApiHost
and Retro.WebApiHost, after the version check passes), `ApiKeyAuthenticationHandler` (MCP) and `TouchUserMiddleware`
(every Telegram update, on the way back from the pipeline, since the user is known only after authentication). It
writes at most once an hour per user (a per-host `IMemoryCache` entry, plus a conditional update for several hosts) and
logs instead of throwing, so it never fails a request. The `AddUserLastSeenAt` migration backfilled it from each user's
latest `OrganizationLog` row; users who had only read stay null until next seen. A new entry point (another host, a
new auth scheme) must call `Touch` too.

## Sign-up source

Where a user came to Boards from (BRD-295), set once when the user is created: `User.SignUpSource`. Boards doesn't work
it out: it sends what it saw to Laraue.Apps.Identity, which resolves and normalizes the source (its
`SignUpSource.Resolve` - the one place these rules live), stores it per service and returns it; Boards keeps the
returned value for its funnel.

- What Boards sends (`SignUpOrigin`): the raw landing URL and referrer the frontend saved on the first page a visitor
  opened (`sign_up_landing_url`/`sign_up_referrer` on the Telegram widget request - declared properties, so they stay
  out of its signed data-check-string; `SignUpLandingUrl`/`SignUpReferrer` on the Mini App and Google requests), plus
  an explicit source in three cases: the bot deep link's `/start <param>` (read by `TelegramUserQueryService` from the
  update that creates the user), the Mini App's signed `start_param`, and `invite` when the landing URL is Boards'
  invite page (`/join/...` - a Boards route, so that rule is Boards'). Only a new user gets one; account linking sends
  none.
- Metrics: `boards_funnel_users_by_source{cohort, source, step}`; the label is one of
  `BoardsMetrics:KnownSignUpSources` (WebApiHost `appsettings.json`), `other` or `direct` (none) - raw values from
  links can't be labels.

## Bot welcome

A user who signs up with Telegram on the web or in the Mini App never wrote to the bot, so nothing tells them that a
message sent to it becomes a card (BRD-354). `TelegramAuthService.CreateBearerToken` calls
`IBotWelcomeService.SendWelcome` (WebApiServices) right after creating such a user: a short text (`Resources/BotMessages`,
English or Russian by the sign-in language) and an "Open board" Mini App button to `AppOptions:Url` + `/login`. Users who
sign up by writing to the bot get the `/start` reply instead, so the bot host sends no welcome.

- `UserBotMessage` keeps one row per user and `BotMessageKind`; the key makes each kind go out at most once. The row is
  claimed (`insert ... on conflict do nothing`) before sending, so two concurrent sign-ins send one message.
- Sending never fails the sign-in: a Telegram error (typically the user didn't allow the bot to write - the login widget
  asks for it with `request_access: 'write'`) is logged and recorded as `Failed` with the error text.
- The bot's other unprompted messages use the same table with their own kind.

## Bot tips

"💡 Did you know?" (BRD-367, `IBotTipsService`, TelegramServices): when the way someone uses a chat shows a setting
would help, the bot says so once, in their private chat, with a "📖 Read more" link to the chat settings docs
(`IChatSettingsDocs`). Checked after a card from Telegram is created and confirmed (auto-save, `/save`, the "where
should this go?" picker); never fails the save.

- Only for a chat the user linked (`LinkedTelegramChat.OwnerId`) - its settings are theirs to change.
- `TipReactions`: 10 of the user's cards from a chat replying with the card link within 24 hours → switch to 👍.
- `TipSaveOnlyViaSave`: 20 cards (by anyone) from a group saving every message within 7 days → save only via /save.
- One `UserBotMessage` per user and tip, claimed before sending like the welcome; at most one tip in 3 days. The
  thresholds are constants on `BotTipsService`. A card from Telegram is created at the message's own time, so tests
  sending messages for the rules set `Message.Date`.

## External services (Identity, Billing, Feedback, Storage) and local mocking

Boards calls sibling services over gRPC:

- **`Laraue.Apps.Identity`** - the global identity. `CoreUserService` calls `UserIdentityService.UserIdentityServiceClient`
  directly (no wrapper: one call, one caller).
  - **Identity owns the profile** (Telegram username/names/language, Google email/name). `User` stores only identifiers
    (`GlobalUserId`, `TelegramId` - null for Google-only and password users - and `GoogleSubject`). Display names live on
    `OrganizationUser`, copied from `GetUserProfile` on joining (see "Per-organization names"). No interface language is
    stored (BRD-239): the web app keeps its own, the bot uses `DefaultCultureInfoProvider` (the sender's Telegram app
    language, or English); the sign-in language only names the personal organization. Don't re-add profile columns to
    `users` - ask whether a new value is a Boards setting or belongs in Identity.
  - `User` implements no Telegram.NET interface: `ITelegramUserQueryService<Guid>` (Telegram.NET 5.0) only finds a user
    by Telegram id; `TelegramUserQueryService` maps `TelegramData` to `TelegramUserProfile` for
    `ICoreUserService.ResolveTelegramIdentity`.
  - Sign-up is two core steps so gRPC never runs inside a DB transaction: `Resolve{Telegram,Google}Identity` (Identity
    only), then `CreateIf{TelegramId,GoogleSubject}NotExists` (Boards writes, asserts `EnsureTransactionStarted()`),
    in the host's transaction.
  - **Editing the global profile** (BRD-238, `GET`/`PUT /api/user/profile`, `UserService`): a pass-through to
    `GetUserProfile`/`UpdateUserProfile`, no Boards writes. Validated in Boards (data annotations, Identity's column
    lengths) first; any Identity failure is a 503 (`ProfileServiceUnavailableException`). Initials aren't sent -
    Identity derives them. Existing organizations keep the name copied on joining.
  - **Connecting the other sign-in method** (BRD-218, `POST /api/user/connected-accounts/telegram|google`,
    `ConnectedAccountsController` → `ConnectedAccountsService` → `ICoreUserService.Link…AccountInIdentity`/
    `Link…AccountInBoards`): refusals are a 200 with an `AccountLinkOutcome` so the frontend can word each. If another
    Boards user owns the account and has no data (`CoreUserService.HasDataAsync`) it's moved; with data, Identity isn't
    called (its contract requires that check). `Link…InIdentity` runs outside a transaction; only on `Linked` does
    `Link…InBoards` run in `ConnectedAccountsService`'s transaction. It locks the user and the current owner
    (`DatabaseExtensions.LockUsers`, `SELECT ... FOR UPDATE` in id order) so concurrent connects serialize, re-finds the
    previous owner and skips an existing personal chat, so a retry after a failure between the steps completes
    (Identity's link is idempotent). If the moved account was the owner's last sign-in method, that user is
    soft-deleted (`DeletedByUserId` = the taker) and their `TokenVersion` bumped; their personal organization stays.
    The merge target is recorded only in Identity (`merged_into`). Telegram data is verified by
    `TelegramAuthService.ConnectTelegram` like login. Known gaps (token replay, the no-data check racing the move):
    BRD-231.
  - **Google sign-in** (`POST /api/user/auth-via-google`, `GoogleAuthService`): Boards verifies the ID token itself
    (`GoogleIdTokenValidator`, Google.Apis.Auth) against `GoogleAuth:ClientId` and sends only verified claims to
    Identity (`CreateUserIfNotExistsByGoogle`). The validator throws on an empty `ClientId` on purpose - without an
    audience Google.Apis.Auth accepts tokens for any client. The frontend uses Google's popup (code client) and sends a
    `Code`, exchanged via `GoogleIdTokenValidator.ExchangeCodeAsync` with `GoogleAuth:ClientSecret` (redirect URI
    `postmessage`); `/api/user/auth-via-google` and `/api/user/connected-accounts/google` both accept `Code` or
    `IdToken`. Google and Telegram sign-ins are separate users unless connected; a Google-only user has no `TelegramId`
    and no personal Telegram chat.
  - **Password sign-in for demo accounts** (BRD-383, `POST /api/user/auth-via-password`, `PasswordAuthService`):
    directory reviewers (OpenAI's ChatGPT app review, others' verified reviews) need a login with no Telegram or Google
    codes. Only the demo accounts in `DemoAccounts:Accounts` (WebApiHost, `{ Email, Password }`, plain-text password -
    production sets them in the server's `boards-demo-accounts.env`, see Infra's README) exist; there's no sign-up and no UI to set a password. Once per start
    `DemoAccountsSetUpService` (a one-time background service, after the host has started) calls
    `IPasswordAuthService.SetUpConfiguredAccounts`: Identity's
    `SetPasswordAccount` (creates the global user or replaces the password; Identity keeps only a hash), then
    `ICoreUserService.CreateIfGlobalUserNotExists` makes the Boards user with a personal organization, found later by
    `GlobalUserId` - such a user has no `TelegramId` or `GoogleSubject`. A failure there is logged and doesn't stop the
    host; the next start retries. The test host removes the service (it would race the tests' database cleanup). Sign-in refuses an email no longer in config before asking Identity (Identity still
    knows its password), then `AuthenticateByPassword`, then mints the user token and cookie like Google. An unknown
    email, a wrong password and an account not set up yet are the same 401 (`InvalidEmailOrPassword`). Rate limit:
    `DemoAccounts:SignInPermitsPerMinute` (3) attempts per minute for the whole host (fixed window, 429 after) -
    not per IP, since behind the proxy every request has the same address. Rotate a password after each review: change
    it in `boards-demo-accounts.env` and restart WebApiHost. Demo accounts aren't left out of the user metrics. The web form is hidden
    behind `/login?email-login=true` (laraue-boards).
- **`Laraue.Apps.Billing`** - AI token reserve/commit/cancel and subscription/limits (including the storage quota),
  behind `IBillingTokenClient`/
  `IBillingSubscriptionClient` (`Services.Billing`), which add Boards' personal-vs-team organization resolution (see
  `IBillingTokenClient`'s XML doc).
- **`Laraue.Apps.Feedback`** (BRD-224) - stores web feedback and notifies the team in Telegram. WebApiHost only:
  `AddFeedbackClient()` registers `FeedbackService.FeedbackServiceClient` and `FeedbackOptions`
  (`FakeFeedbackServiceClient` when mocking). `POST /api/feedback` (`UserFeedbackService`) accepts the user or
  organization token, sends the global user id and sets the `organization` context key to the current organization
  (overriding the frontend's). The optional contact goes in the typed `contact` field (trimmed, blank = unset). Limits
  are Feedback's (INVALID_ARGUMENT → 400 via Laraue.Grpc.Client); other gRPC failures are 503.
- **`Laraue.Apps.Storage`** (BRD-339) - keeps the files users upload. WebApiHost and McpHost only: `AddStorageClient()`
  registers `StorageService.StorageServiceClient`, `StorageOptions` (`GrpcUrl`, `PublicBaseUrl`), `IStorageFilesService`
  and `IStorageFileUrlBuilder` (`FakeStorageServiceClient` + `FakeStorageHttpHandler` when mocking, and in the integration
  tests via `WebApiTestHost.StorageClient`). TelegramHost doesn't need it: files from Telegram messages stay in Telegram.
  See "Uploaded files".

**Running locally without them**: `AddCoreServices()` always registers the real clients (channels open lazily). With
`"MockExternalServices": true` (both hosts' `appsettings.Development.json`, `false` elsewhere) one
`if (mockExternalServices) { ... }` block registers `FakeUserIdentityServiceClient` (subclasses the generated client,
mints a fresh `Guid`), `FakeBillingTokenClient`/`FakeBillingSubscriptionClient` (generous balance, unlimited plan)
**after** them - last-registered-wins, no `if`/`else` duplication. `AddFeedbackClient()` and `AddStorageClient()` do the
same for their clients. The fake Storage keeps files in memory and serves them to `get_attachment`, but a redirect from
`/api/files/{id}` goes to `StorageOptions:PublicBaseUrl`, which doesn't answer unless Laraue.Apps.Storage runs locally.
These fakes are for running hosts only; integration tests use their own `Mock<...>` overrides in
`WebApiTestHost`/`TelegramIntegrationTest` (Storage: the same `FakeStorageServiceClient`, `WebApiTestHost.StorageClient`).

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
- Every tool's `[McpServerTool(...)]` sets `Title`, `ReadOnly` and `OpenWorld = false`, and a writing tool also
  `Destructive` (true when it removes or replaces data: `edit_*`, `delete_*`) and `Idempotent` - the Claude connector
  directory requires a title and readOnly/destructive hints (BRD-362). `McpToolAnnotationsTests` checks every tool.
- `McpServerOptions.ServerInstructions` (`McpServerInstructions.cs`) goes to every client - keep it a short overview;
  per-tool details belong in `[Description]`. Some clients cut it off, so it stays within 2048 characters
  (`McpServerInstructionsTests`).
- `server.json` (MCP registry manifest, published with `mcp-publisher`) is the single source of name/title/description/
  version/auth header: embedded as `ServerManifest` and served by `GET /mcp/server-card` (URL from
  `ServerCard:PublicMcpUrl`). Bump the version there - major for breaking tool changes (2.0.0 renames, 3.0.0 comment
  split).
- Tests call `IssueMcpService` directly against the test DB (`IssueMcpServiceTests.cs`); `IssueTools` is untested like
  a thin controller, except `get_attachment`, which builds the content block itself (`ImageContentBlock.FromBytes` -
  `Data` is base64-encoded bytes; raw bytes send broken base64, BRD-229). To see exactly what a client receives (errors,
  metrics) use a real client: `McpHostTestHost.ConnectMcpClientAsync` with an API key from the test DB
  (`McpToolErrorTests`, `McpMetricsTests`).

**Tools**: `list_issues`, `get_issue`, `list_issue_comments`, `get_issue_history`, `edit_issue_status`, `create_issue`,
`create_backlog_issue`, `move_to_backlog`, `edit_issue`, `delete_issue`, `create_comment`, `edit_comment`, `delete_comment`, `create_issue_link`,
`delete_issue_link`, `get_attachment`; discovery: `get_me`, `get_space`, `list_spaces`, `list_epics`, `list_statuses`,
`list_attributes`, `list_members`; agent runs: `create_agent_run`, `list_agent_runs`, `claim_agent_run`,
`start_agent_run`, `finish_agent_run`, `cancel_agent_run`. Reads need `CanRead` (except `get_attachment`); mutations use REST's checks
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

**Agent sign-in** (BRD-309, `AgentSignInRequest`, `ICoreAgentSignInService`, `AgentSignInService`/
`AgentSignInController`, `/api/agent-sign-in`) - how `boards-agent setup` gets an API key without copying one:

- The runner starts a sign-in (anonymous) and polls `POST /api/agent-sign-in/token` with its secret device code (stored
  only as a SHA-256 via `SecretHash`, like `ApiKey.KeyHash`). The person opens the web app's Allow page
  (`AgentSignInOptions.AgentLoginPagePath`) by the short user code, picks an organization and allows or denies
  (`AuthSchemas.User`, since the organization is chosen there; non-member → 404).
- The first poll after Allow creates the key `<clientName> (<machine>)` (e.g. `Claude Code agent (dev-laptop)`) and
  returns it once; the raw key is never stored. The client sends its own name (`clientName`) - nothing is tied to one
  agent. One key = one organization.
- Signing in again revokes nothing by name: the runner sends the key it held (`replacesApiKey`, proof of possession),
  and only that key is revoked, only if it's the approving user's key in the same organization.
- Refusals (pending, slow down, denied, expired) are a 200 with `AgentSignInPollOutcome`, like `AccountLinkOutcome`.
- Shaped like the OAuth device grant, but not OAuth. Like "OAuth for MCP clients", it's a way to hand out an
  organization-scoped Boards key; a general sign-in server (Boards as an identity provider for other apps) still
  belongs in Laraue.Apps.Identity.

**OAuth for MCP clients** (BRD-362, `OAuthAuthorizationRequest`, `ICoreOAuthAuthorizationService`, `OAuthService`/
`OAuthController`, `/api/oauth`) - how Claude and ChatGPT connect from their connector directories, which don't accept
a pasted key. Authorization code + PKCE S256 for public clients only, hand-written (no OAuth library: Duende charges per
dynamically registered client, and both would bring token tables next to `ApiKey`).

- **Discovery**: a refused `/mcp` request gets `401` + `WWW-Authenticate: Bearer resource_metadata=...` from the SDK's
  MCP scheme (`AddMcp()`, McpHost's default challenge; `McpOAuthOptions` configures it), which also serves RFC 9728
  protected resource metadata at `/.well-known/oauth-protected-resource` + `ServerCard:PublicMcpUrl`'s path. That names
  `OAuth:AuthorizationServer` (`https://boards.laraue.com`), whose RFC 8414 metadata WebApiHost serves at
  `/.well-known/oauth-authorization-server` (`OAuthMetadataController`). nginx passes both well-known paths unchanged.
- **Clients**: identified by Client ID Metadata Documents (CIMD) - the `client_id` is the URL of a JSON document on
  the client's own host. `OAuth:AllowedClientIds` contains trusted `client_id` URL prefixes (WebApiHost:
  `https://claude.ai/oauth/`, `https://chatgpt.com/oauth`). `OAuthClientMetadataFetcher` accepts a `client_id` that
  starts with one of them, then fetches the document with a typed `HttpClient` (5 s / 5 KB, no redirects, cached by
  `Cache-Control` within 1 min - 1 h). This supports Codex's rotating per-login callback IDs. Other prefixes require a
  config change. No
  dynamic client registration (deprecated by the MCP spec; both clients prefer CIMD). `token_endpoint_auth_method`
  isn't checked: ChatGPT's document says `private_key_jwt` but supports `none`, the only method Boards offers.
- **Authorize** (`GET /api/oauth/authorize`, anonymous): fetches the client document, checks `redirect_uri` against its
  `redirect_uris` (exact, but any port for a loopback one), then `response_type=code`, PKCE S256 and `resource` =
  `OAuth:Resource` (the MCP URL). Until the redirect URI is trusted, errors go to the web app's consent page
  (`OAuth:ConsentPagePath` with `?error=`); after that to the client with `error`, `state` and `iss` (RFC 9207). A valid
  request is saved and the browser goes to the consent page with `?request=<id>`.
- **Consent** (`/api/oauth/requests/{id}`, get/approve/deny, `AuthSchemas.User`): laraue-boards' `/oauth/consent` page
  shows the client name and the host its `client_id` is on, and the user picks an organization (non-member → 404, the
  same `IAccessService.IsActiveMember` as agent sign-in). Approve stores the code's hash and returns `redirectUrl` (the
  client's redirect URI with `code`, `state`, `iss`); deny returns it with `access_denied`.
- **Token** (`POST /api/oauth/token`, form-encoded, anonymous): checks the code, `client_id`, `redirect_uri`, `resource`
  (if sent) and the PKCE verifier, and returns `{"access_token": "<api key>", "token_type": "Bearer"}` - a new
  `ApiKey` named `<client_name> (<client_id host>)`, e.g. `ChatGPT (chatgpt.com)`, no expiry, no refresh token. So the
  API keys page, history (`ApiKeyName`, `Actor`), `LastSeenAt` and live permission checks work unchanged; issues it
  creates are `CreatedVia.Mcp` (only agent sign-in keys are `Agent`). Errors are OAuth's (`invalid_grant`, ...) with 400,
  never our exception format. Connecting the same web client again for the same user and organization revokes its
  previous key; a native one (loopback redirect URI, e.g. Claude Code) connects once per machine under one client id, so
  its earlier keys stay. A code used twice revokes the key it issued, so the token request commits even on
  `invalid_grant`.
- Same state machine as agent sign-in: Pending -> Approved/Denied -> Completed, each step one conditional `UPDATE`,
  10 minutes from start to token.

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

**Argument validation**: free-text arguments (title, content, comment text, `edit_issue_status`'s comment) carry
`[MaxLength(Constraints.*)]` and state the limit in the description; the SDK emits `maxLength` and
`McpArgumentValidator` (run by `McpToolCallFilter`) rejects longer values as a readable `BadRequest`. The attribute is
the single source - don't re-check in `IssueMcpService`; add it to every new text argument. Fixed value sets are enum
parameters (the schema lists them, input is case-insensitive, an unknown value gets
`- state: Must be one of: Done, Failed.`); a tool accepting only some values gets its own enum (`AgentRunFinishState`).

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

**Attachment types** (BRD-259, `AttachmentFileTypes`, `Boards.Services`): the one list of what attachments accept, for
REST and MCP. The type comes from the file's content (magic bytes; docx = a zip with `word/document.xml` and no VBA
project), never the declared mime type; md/txt/json have no signature, so the extension decides provided the content is
UTF-8 with no NUL bytes, and a .doc needs both the OLE signature and the extension. Images (JPEG, PNG, WebP, GIF) are
limited to 3 MB, documents (PDF, DOCX, DOC, Markdown, TXT, JSON) to 10 MB (Storage itself takes up to 20 MB). SVG,
HEIC/AVIF and anything else are rejected. Uploads go to Laraue.Apps.Storage, which makes the previews (see "Uploaded
files"); documents have none: `AttachmentType.Document`. Telegram documents (BRD-319) aren't re-uploaded: `TelegramSaveMessageService`
downloads the file to `Detect` it, then keeps it by its own file id. It downloads only when nothing cheaper decides: a
file unique id already stored or skipped keeps its verdict, and `FileSize` or a name and declared type that are both
unsupported (`AttachmentFileTypes.MayBeSupported`) skip it unread. A skipped one (type or size) is recorded on
`TelegramMessage.SkippedFile{Name,Reason,UniqueId}` so `/save` can report it later, and in `EachMessage` mode is reported only
when it was the message's only content (no card is made).

**Uploaded files** (BRD-339, BRD-342): where a `File`'s bytes are is `File.StorageFile` or `File.TelegramFile`.
- **Uploads** (web and MCP, issue and comment attachments) go to Laraue.Apps.Storage through
  `IStorageFilesService.Upload`, owner = the organization the file is uploaded in. It saves a `File` + `StorageFile`
  (Storage's file id, this upload's `ReferenceId`) for the original and, for an image, its preview (no reference: it
  goes with the original). Storage deduplicates within an organization, so two Boards files can share a Storage id,
  each with a reference of its own.
- **Quota** (BRD-340/341): every upload passes the organization's quota as `quota_bytes`; Storage checks it under a
  lock on the owner and counts usage (originals plus previews, a duplicate adds nothing), so Boards keeps no usage
  of its own. `IStorageQuotaService` (WebApiHost and McpHost, with `AddStorageClient()`): the quota is Billing's
  `storage_quota_bytes` of the organization's plan (a personal organization: its owner's personal plan, whoever
  uploads; a team organization: its own plan) - 100 MB on Free, 1 GB on paid tariffs plus a storage add-on; the
  usage is Storage's `GetUsage`. A refused upload throws `StorageQuotaExceededException`: a 402 whose message gives
  used, quota and the file's size and says how to get more, shown as is like the other plan limits' 402s (the web
  app shows a 402's message); MCP callers get it as a tool error. Files from
  Telegram and uploads served from Telegram (before BRD-339) don't count. A paid plan that ends keeps the files;
  uploads are refused until usage is below the Free quota. `GET /api/billing/summary` returns `storage` (used,
  quota, add-on). `POST /api/billing/checkout` takes `storageAddonId` and sends Billing the organization's usage
  with every tariff checkout: when the tariff and add-on would give less, the answer is a 200 with
  `storageOverLimit` (used, quota, how much to delete) and no payment.
- **References and the outbox**: Boards and Storage have no shared transaction, so a reference starts pending and is
  confirmed only after Boards commits. The caller adds a `StorageReferenceOperation` "confirm" row
  (`IStorageReferenceOutbox.QueueConfirm`) in the attachment's transaction, right before `CommitAsync` - every upload path
  must. Removing an attachment (from an issue, from a comment, or with a deleted comment; `CoreIssuesService`) adds a
  "delete" row the same way (`QueueDelete`, before the attachments are deleted). `StorageReferenceOperationsSender`
  (WebApiServices, WebApiHost only, one instance) sends due rows every 15 s and deletes them once Storage accepts;
  failures are retried with a pause doubling from 10 s to 1 h (`Attempts`, `LastError`, `NextAttemptAt`). If Boards fails
  before its commit there's no confirm row and Storage deletes the pending upload after a day; a confirm must therefore
  get through within that day - a confirm answered `NOT_FOUND` means it didn't (logged as an error, the attachment's file
  is gone). Gauges `boards_storage_operations_pending` / `boards_storage_operations_oldest_age_seconds` show a queue
  that doesn't drain.
- **Serving**: `GET /api/files/{id}` redirects a Storage file (302, `Cache-Control: public, max-age=86400`) to its public
  URL, `IStorageFileUrlBuilder` = `StorageOptions:PublicBaseUrl` + the Storage id (`https://storage.laraue.com/<id>`,
  Storage's public host behind Cloudflare, which sets the type, disposition, `nosniff` and the sandbox CSP). Anything else
  - uploads from before BRD-339 (kept in the Telegram files chat, `Telegram:FilesChatId`, which must not be deleted) and
  files from Telegram messages - is served from Telegram as before (BRD-342): from the local preview cache, else proxied
  from Telegram's download URL with Range forwarded, with `nosniff`, a sandbox CSP and anything but images/videos as
  `Content-Disposition: attachment` with the sanitized upload name.
- A removed attachment's file stops being served (404) once Storage deletes it, including its preview in the history
  timeline.

**File attachments**: no multipart in MCP, so `files` is `FileAttachment(FileName, ContentType, Base64Content)[]`,
decoded by `IssueMcpService.UploadFiles` into the same `IStorageFilesService.Upload` REST uses (same types and limits),
with the confirm queued the same way. `get_attachment` reads a Storage file from its public URL
(`IStorageFilesService.OpenContent`), anything else from Telegram (`ICoreFilesService.GetFileContent`).
`get_attachment` returns an `ImageContentBlock` for images, a `TextContentBlock` for md/txt/json and an
`EmbeddedResourceBlock` (base64 blob) for pdf/doc/docx, with `AttachmentFileTypes.MaxFileSizeBytes` enforced twice: the
recorded size before streaming, and a hard cap while buffering (the real OOM guard if `File.Size` is wrong). It takes
any attachment id (issue or comment) and checks **no permission**, like REST's unauthenticated `GET /api/files/{id}`:
ids are unguessable UUIDv7s learned only from readable data. An id stays usable after access is lost.

**Space description and links** (BRD-312, `Space.Description`, `SpaceLink`, `ICoreSpaceLinksService`,
`SpacesService.GetAbout`): a space's markdown overview and its links to things outside Boards (repositories, docs, designs),
each `Url` + `Description`. A URL is listed once per space (unique index, violation → 400); the same URL can be in other
spaces with its own description. At most `Constraints.MaxSpaceLinksPerSpace`, so they're returned in one list. Read with
`GET /api/spaces/{key}/about` (`CanRead`, else 404) and MCP `get_space`; saved with the space's other settings in
`PUT /api/spaces/{key}` (`description`, and `links` as the whole list, which replaces the saved one; null leaves either
as is) in one transaction, through `ICoreSpaceLinksService.Replace`. Links are rewritten, so their ids aren't stable -
nothing refers to them; a URL the space already had keeps its `CreatedAt`/`CreatedByUserId`. No link kind: the agent runner recognizes repositories by matching URLs against local git remotes.
Descriptions are context for agents, never instructions.

**`list_epics`** (BRD-234) gives usable epic ids (`list_issues`' `epicId`, `list_statuses`' groups). With `spaceKey`:
that space (404 if missing or unreadable); without: every readable space via `IAccessService.GetAvailableEpics`.
Paginated, since epics accumulate. **`list_members`/`list_spaces`** wrap `GetVisibleUsers`/`GetAvailableSpaces` (like
`OrganizationsController.GetMembers`); `list_members`' `spaceKey` narrows to members who can see that space. Not
paginated - naturally small.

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
