# Metrics

Part of [AGENTS.md](../../AGENTS.md).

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
  created in the last 1d/7d/30d by `Issue.CreatedVia`: web, telegram, mcp, onboarding - deleted ones included, it counts
  creations; use it rather than `increase(boards_issues_created_total)`, which loses events on restart),
  `boards_bot_messages_in_window{window, kind, outcome}` (the bot's unprompted messages, see "Bot welcome", by outcome:
  `failed`, `card_within_24h` - a card from Telegram within a day of the message - or `no_card`; every
  `BotMessageKind` gets its own `kind` label automatically, so the tour's introduction is `kind="tour"`, sent right after
  the first card: its `card_within_24h` means a further card, not the first). Soft-deleted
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
