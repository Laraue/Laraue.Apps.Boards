# Telegram bot

Part of [AGENTS.md](../../AGENTS.md).

## Chat linking, saving and search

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

## Bot tour

BRD-408, `IBotTourService` (TelegramServices). Two parts:

- **Introduction**, once per user: a short message ("your first card is saved to «space»; edits update it, deleting the
  message keeps the card; send /help") to the private chat after their first confirmed card from it, with "📋 Open board"
  (the space's backlog) and "📖 Read more" (the landing) buttons. The space comes from the user's latest card from that
  chat; none found, nothing is sent. `/start` itself stays a short greeting with no buttons. `BotTipsService.AfterCardCreated` (the single "after a card was
  created" hook) calls it first and skips the tips on that save. Users who had the bot before it shipped get it on their
  next card, since the `Tour` row is what marks it as given. Claimed before sending like the welcome; a Telegram error
  is logged and recorded as `Failed`, and never fails the save. A group save never sends it.
- **/help** (private chats), any time and any number of times, so someone who skipped the introduction can come back:
  one message with three hints (title, text, "n / 3"), edited in place: `/tour/{page}` (◀ Back / Next ▶, clamped to
  1..3, so a stale or double tap is harmless) and `/tour-done` ("Got it", on every hint, deletes the message). Hints (1 chat
  modes, 2 a separate chat, 3 inline search) are `TourHint{n}Title`/`Text` phrases; each has "📖 Read more" to its docs. Only the
  user it was sent to can page it: the private chat's id is the user's own, so a press whose sender isn't the message's
  chat is ignored.
- User-facing wording avoids tracker terms: an epic is a "board", a status a "column", a destination "where it saves".
- Tests asserting on every `SendMessageRequest` after a new user's first private save must leave the introduction out
  (it starts with 🎉), as `TelegramReplyModeTests.Replies` does.
