# External services

Part of [AGENTS.md](../../AGENTS.md).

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
