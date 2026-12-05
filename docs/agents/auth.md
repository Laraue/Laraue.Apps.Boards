# Sign-in and sessions

Part of [AGENTS.md](../../AGENTS.md).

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

## Agent sign-in and OAuth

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
