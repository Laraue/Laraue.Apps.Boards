# Attachments and uploaded files

Part of [AGENTS.md](../../AGENTS.md).

## Attachments

**Attachment types** (BRD-259, `AttachmentFileTypes`, `Boards.Services`): the one list of what attachments accept, for
REST and MCP. The type comes from the file's content (magic bytes; docx = a zip with `word/document.xml` and no VBA
project), never the declared mime type; md/txt/json have no signature, so the extension decides provided the content is
UTF-8 with no NUL bytes, and a .doc needs both the OLE signature and the extension. Images (JPEG, PNG, WebP, GIF) are
limited to 3 MB, documents (PDF, DOCX, DOC, Markdown, TXT, JSON) to 10 MB (Storage itself takes up to 20 MB). SVG,
HEIC/AVIF and anything else are rejected. Uploads go to Laraue.Apps.Storage, which makes the previews (see "Uploaded
files"); documents have none: `AttachmentType.Document`. Telegram documents (BRD-319): `TelegramSaveMessageService`
downloads the file to `Detect` it, then records it by its own Telegram file id until it gets onto a card (BRD-413, see "Uploaded files"). It downloads only when nothing cheaper decides: a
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
  app shows a 402's message); MCP callers get it as a tool error. Files still
  kept in Telegram (uploads before BRD-339, and files of Telegram messages not yet saved to a card) don't count. A paid plan that ends keeps the files;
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
- **Telegram files move to Storage (BRD-413)**: a message's photo/video/document is recorded as `File` + `TelegramFile`
  (its file id) when the message arrives, so nothing is uploaded for messages nobody saves. When the attachment is linked
  to a card (`CoreIssuesService.LinkExistingAttachments`, so every `/save` path), `ITelegramFilesMigrator.MoveToStorage`
  downloads it from Telegram, uploads it with `IStorageFilesService.Upload` for the card's organization (quota applies:
  `StorageQuotaExceededException` refuses the save, `SaveRefusal` shows its message), queues the confirm in the same
  transaction and points the attachment to the new files. A video's thumbnail is uploaded as a file of its own (Storage
  only previews images), its reference deleted with the attachment's. A file Telegram no longer gives stays in Telegram.
  TelegramHost therefore calls `AddStorageClient()` and needs `StorageOptions`.
  `TelegramFilesBackfill` (WebApiHost, one instance) moves the attachments of live issues and comments saved before
  BRD-413 the same way, and first deletes the attachments of issues already deleted. The Telegram-serving path above
  remains for what hasn't moved; remove it, and `TelegramFile`, once the backfill has finished.
- **Deleting issues deletes their files (BRD-413)**: issues are soft-deleted, so `IIssueAttachmentsCleaner.DeleteForIssues`
  queues the Storage deletes and deletes the attachments of the issues and of their comments, in the delete's
  transaction: a single issue delete, `ICoreIssuesService.DeleteInStatuses` (columns, epics, spaces) and an organization
  delete. A deleted issue can't get its files back, and its quota is freed. Any new way to delete issues must call it.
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
