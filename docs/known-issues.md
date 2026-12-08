# Known issues and follow-ups

Collected from the phase reports (2026-11-15). Each item says where it bites and
what a fix needs. Ordered by impact within each section.

## Behaviour gaps the client can notice

### Mail
- **A `d.` draft moved out of Drafts can't be resolved.** The locator only lists
  Drafts. The client never moves drafts.
- **A POST with no `Content-Type`** to a JSON route gets the 400 unknown-route
  answer. The client always sends the header.
- Stalwart reports `hasAttachment: false` on some invitation mail that carries
  an `.ics` and an image.

### Calendar
- **An outside invitation reaches the calendar when its event is first asked
  for** (`messages/{id}/event`, which NightMail does when it shows the
  invitation), not when it arrives: Nextcloud doesn't process inbound iMIP.
  An update or cancellation from the outside organizer doesn't change the copy.
- **RSVP comments and proposed times reach outside organizers only; cancel and
  forward comments reach nobody.** For an organizer outside Nextcloud the
  façade mails the answer itself (an iTIP REPLY, or COUNTER with the proposed
  time) and keeps Nextcloud quiet. Everyone inside Nextcloud already gets
  Nextcloud's own iMIP mail ("Invitation:", "Re:", "Cancelled:", verified
  2026-11-24), which carries no comment: Sabre's REPLY and CANCEL drop COMMENT.
  A façade mail beside it would be a second notice of the same answer, and
  silencing Nextcloud (`SCHEDULE-AGENT=CLIENT`) also stops the calendar
  update. For outside attendees of a cancellation or forward, taking over from
  Sabre doesn't work either: marking an existing attendee client-scheduled
  makes Sabre send them a CANCEL at once, and a forwarded attendee marked so
  would never get later updates. Phase 27 tried the second-mail approach and
  reverted it. `sendResponse: false` works for both. Inbound COUNTERs from
  external organizers do work.
- **A `calendarView` walk is a snapshot for a minute.** The CalDAV expand
  REPORT can't page, so a follow-up page (`$skiptoken`) reads the first
  page's sorted expansion, kept per caller, calendar and window for a minute
  when that first page has more to come (a single-page poll keeps nothing; at
  most 200,000 instances held; a window over 50,000 isn't kept and its pages
  expand again). An event changed mid-walk shows up on the next first page.

### OneDrive (phases 20, 27)
- **Delta needs Nextcloud's activity app.** A default install enables it; without it `root/delta` is
  `501 notSupported`. An item moved out of the caller's view (an unshare) is reported as deleted, which is what a client
  should do with it anyway. The initial listing pages by offset over a name ordering: an item renamed during a long
  first sync may be listed twice, never missed (the activity stream reports it again afterwards).
- **Only the caller's own drive, or a shared mailbox's.** `/users/{x}/drive` for any other person is 403, `/drives/{id}`
  for their drive 404: the façade reads files as the caller and Nextcloud has no way to open another user's home. A
  shared mailbox's drive is the folder it shares with its members (ADR 0008 D12).
- **`createLink` and `invite`** create Nextcloud shares; Nextcloud sends its own notification for an invitation, and
  Graph's `message`/`sendInvitation` aren't used. `organization` links, `embed` links (Nextcloud's share pages refuse
  to be framed by other sites) and roles other than `read`/`write` are `400 notSupported`.
- **Only the caller's own drive** also means `/users/{x}/drive` can't show what `x` shared: those items are under the
  caller's `sharedWithMe` instead. Another user's items are listed there and opened through the caller's own drive.
- No item activities (beta only), `follow` or SharePoint (`/sites`) (ADR 0008 D7). `preview`'s `getUrl` is a rendered
  image, not an interactive viewer. `sharedWithMe` isn't paged (Nextcloud lists every share at once); `recent` is the
  100 newest files. Version ids are seconds: two writes in one second leave one version.
- **`@microsoft.graph.downloadUrl` is on a single file's GET only**, not in listings (each URL seals the caller's
  token). **`file.hashes`** is there only when Nextcloud stored a checksum (an uploader sent `OC-Checksum`, as
  Nextcloud's desktop client does): `sha1Hash`/`sha256Hash`, never `quickXorHash`. The façade never hashes content.

### Chat search (phase 28, ADR 0009 D10)
- **Text matches as a substring, on what Talk stores.** `budget` also finds
  `budgets`, where Microsoft Search matches word prefixes. Talk matches the
  query's longest free-text term against the stored message, so a word that
  appears only in a mention's display name or a shared file's name isn't
  found when it is that term; other words are checked on the message as
  clients see it.
- **Pages can be short or empty.** `from` is Talk's offset over its own
  matches. A page whose matches fail the rest of the query (`IsMentioned:`,
  `hasAttachment:`, `NOT`, `OR`, a sender by name) has fewer hits than `size`,
  possibly none, with `moreResultsAvailable` true while Talk returned a full
  page. A query Talk can't filter at all (`IsMentioned:true` alone) walks all
  of the caller's messages 25 at a time. `size` is at most 25.
- **`to:` matches one-on-one chats only**, as Microsoft documents it.
- **A channel hit carries its team and channel, not the post a reply belongs
  to.** Microsoft's page shows no channel hit, so the shape follows the
  channel messages API (`channelIdentity`, `chatId` null) and isn't captured.

### Directory
- **A photo is cropped to its centre square** (phase 27): Nextcloud keeps only
  a square JPEG or PNG, so the façade turns any other image (JPEG, PNG, GIF,
  WebP, BMP, ICO; HEIC only where the platform has a codec) upright by its
  EXIF orientation, crops the centre square and re-encodes it at most 1024 px
  a side (SkiaSharp). There is no way to choose the crop. An image over 50
  megapixels is refused (400) before decoding.

### Tasks and settings
- **Automatic replies: `contactsOnly` answers the contacts as of the last
  write.** Contacts live in Nextcloud, out of the mail filter's reach, so their
  addresses (outside the entity's domains, at most 1,000, each checked to be a
  plain address) are written into the filter when the reply is saved and again
  when the façade creates, changes or deletes a contact. A contact changed in
  Nextcloud directly reaches the filter at the next such write. The admin
  console can't read contacts, so a reply it saves keeps the last list (and its
  form offers everyone or internal only). "Internal" means a sender from one of
  the domains of the entity that owns the mailbox's domain, looked up when the
  reply is saved.
- **Upload URLs can be replayed until they expire** (≤ 15 min); each replay adds
  another attachment of exactly the declared size to the same task.
- `ATTACH` values carry the configured `Dav:BaseUrl` host (`http://nextcloud/`
  in compose), so other CalDAV clients see an internal URL. Reads use only the
  path.
- Attachments for a shared mailbox's task go to the owner's Files; the upload
  only works if Nextcloud lets the delegate write there.

### Documents (`/shares`)
- **Share-token guessing through the façade isn't slowed by Nextcloud.** The
  api container's pinned address is exempt from Nextcloud's brute-force
  throttling (otherwise a few dead links from anyone throttled public shares
  for everyone; `deploy/README.md`), so the only bound is a Keycloak sign-in
  and the per-user rate limit. If that proves too loose, forward the reader's
  address instead (Nextcloud already trusts the stack subnet as a proxy) so
  Nextcloud throttles per reader.
- An unknown share token is a Nextcloud 503, which the DAV resilience pipeline
  probably retries before it is mapped to 404: extra latency on dead links,
  same answer.
- Collabora's outbound TLS verification is off in compose
  (`COLLABORA_SSL_VERIFICATION=false`) because it fetches richdocuments'
  settings over the Caddy-CA `cloud.` name. Turn it on with public certificates.
- In-browser editing was verified at the protocol level (WOPI session over the
  editor's websocket, save landed in Nextcloud), not in a rendered browser.

### Directory
- `/users/{shared}` describes a shared mailbox only to its members, by address
  and its identity's name. A console rename renames the identities too (phase
  27) when the console's Stalwart role may act on the account (the Admin role,
  as for automatic replies); otherwise the old name stays and is logged.
- A new member of a shared mailbox reaches it at once: an address the cached
  JMAP session doesn't know makes the façade fetch the session again, at most
  every 30 seconds per caller (phase 27). Removal is immediate (the mail server
  refuses).
- A shared mailbox has a calendar, an address book and files (ADR 0004 D6, D7).
  Shared mailboxes created before v1.39 get their calendar, and those before
  v1.80 their address book and files, from the console's Repair. Its drive
  answers items, uploads, sharing and versions; `root/delta`, `search`,
  `sharedWithMe` and `recent` are your own drive's only (501 on its drive).
- Graph-only profile fields (`jobTitle`, `department`, `companyName`,
  `officeLocation`, `businessPhones`, `mobilePhone`) are set on the console's
  user page ("Profile"). `keycloak/configure.sh` declares their attributes;
  until it has run on a stack they are null.

### Chat and channel change notifications (phase 29, ADR 0009 D11)
- **`getAllMessages` reads every chat each poll.** Talk doesn't move a room's
  last message on an edit or delete, so the room list can't say which chats
  changed: one request per chat per `Subscriptions:PollInterval`.
- **A chat's `updated` is its topic only.** Member changes come through
  `chats/{id}/members`; Graph's chat `updated` may also fire for other chat
  properties.
- **A deleted chat, or one the subscriber left, fails each poll** (backing off
  to an hour) until the subscription expires; no `subscriptionRemoved` is sent.
- **Reply resources are constructed** (`…/messages('{post}')/replies('{id}')`):
  Graph's page shows none. A soft delete is `deleted`, which Graph doesn't
  document either.

### Change stream (ADR 0007)
- A signal is up to `ChangeStream:PollInterval` (10 s) late: it polls backend
  state rather than following Stalwart's JMAP push.
- Contacts and To Do have no area yet; NightMail syncs them on its own timers.
- The `chat` area does not signal edits, deletions or reactions (D5): Talk
  doesn't move a room's last message for them. Clients still poll the open
  conversation.
- The per-user cap is per façade instance.

## Operations and security
- **Stalwart's default inbound throttle (25 messages/hour per sender domain and
  recipient)** would cap a whole single-domain organisation at 25 messages an
  hour to any one colleague. `deploy/stalwart/configure.sh` scopes it to
  unauthenticated inbound mail. Nextcloud's iMIP signs in (as `__calendar__`,
  deploy/README.md "iMIP"), so it is no longer limited. Review per deployment.
- **Stalwart doesn't check From against the sender's Identity.** The façade
  enforces it (403 `ErrorSendAsDenied`), but other Stalwart clients (IMAP/SMTP)
  can still spoof. Harden Stalwart's submission policy.
- **`DeltaLinks:SigningKey` is the façade's root secret.** It signs delta links
  and keys the seal on upload/download URLs, which carry callers' access tokens.
  Production refuses to start without one of at least 32 bytes, and compose has
  no default (`deploy/scripts/init-env.sh` generates it). Rotating it is
  disruptive: see `docs/operations/deployment.md`.
- **Email is required but no longer user-editable.** A user created without an
  email can't add one in the account console. An admin must set it, which is
  the intended path because the address is the mailbox.
- **Token-endpoint availability.** NightMail treats any HTTP response to a token
  refresh (including a proxy 502/503) as revoked credentials and forces
  re-sign-in. Keep Keycloak highly available; never put a maintenance page in
  front of its token endpoint.
- Per-user rate limits are per façade instance.
- **A cold start is slow when many devices poll at the same instant.** On a
  façade that has just started, every device's first calendarView (and task
  list) does the token exchange, principal discovery and calendar-home listing
  before its REPORT. Twenty devices on two accounts arriving in the same second
  took 1.6–2 s each on the dev stack (2026-11-21); every later cycle stayed
  under 160 ms (median 90 ms). Real devices don't start in step, so this shows
  up only in the load test's first cycle, which fills its p90/p95. Discovery is
  cached per exchanged token, so each device pays it again when its token is
  refreshed (every 15 minutes).
- Backup procedures: only the `pg_dump`s were exercised; exports, the Stalwart
  tar and every restore are untested (`docs/operations/backup.md`).
- Docker's VM disk filled up during development (Postgres couldn't start);
  build cache is the usual culprit (`docker builder prune`).
- **Dev stack TLS trust is off by default between backends.** With
  `CADDY_TLS=internal` Collabora (`COLLABORA_SSL_VERIFICATION=false`) and
  Stalwart's OIDC directory (`STALWART_ALLOW_INVALID_CERTS=true`) do not
  verify the public URL's certificate. With a publicly trusted certificate
  (ACME or certificate files) both can verify; set
  `COLLABORA_SSL_VERIFICATION=true` and `STALWART_ALLOW_INVALID_CERTS=false`
  (verified 2026-11-16 with a Let's Encrypt wildcard).
- **Stalwart and Keycloak share the `/auth/` prefix.** Stalwart can't run
  under a path, so its web admin (`/admin/`, `/account/`, `/login`) sits at
  the host root, and the sign-in it uses calls Stalwart's own OAuth endpoints
  (`/auth/token`, `/auth/jwks.json`, ...). Caddy sends those exact paths to
  Stalwart and the rest of `/auth/` to Keycloak, whose paths all sit under
  `/auth/realms`, `/auth/admin`, `/auth/resources` and `/auth/js`. A
  Stalwart upgrade that adds an OAuth endpoint needs it added to the list in
  `caddy/Caddyfile`; `smoke.sh` checks one from each side.
- **`BIND_ADDRESS` on macOS.** Docker Desktop can publish ports on
  `127.0.0.1` or `0.0.0.0` only, not on one specific other address such as a
  WireGuard interface; a LAN-facing dev stack listens on every interface.
  Collabora's plain port stays on `COLLABORA_BIND_ADDRESS` (loopback), since
  it offers `convert-to` to any private address.
- **`occ richdocuments:activate-config` clears the WOPI callback URL**, after
  which Collabora would call back on the public URL, outside its alias group.
  Rerun `deploy/nextcloud/configure.sh` after using it.

## Threat submission (ADR 0010 D6)
`beta/security/threatSubmission/emailThreats` is implemented as the caller's
own move into Junk (or the Inbox for `notJunk`), which trains Stalwart's spam
classifier; phishing and malware are also marked for the console's phishing
report list. NightMail sends it for NightMail Server accounts too. The
answer's `status` is `succeeded`, not Microsoft's `pending`.
- **A report has no time of its own.** The mark lives on the message; the list
  shows when the message arrived, and who reported it is in the API's audit log
  (`Nightware.Audit.ThreatReports`), not on the page.
- **A report's own mark is not visible to Graph clients.** NightMail's warning
  follows the spam filter's verdict header, not the user's report.
- **The phishing list still walks every mailbox**, though in the background
  (every 5 minutes) and 8 mailboxes to a request, 64 at once. That is one
  request per 8 mailboxes per refresh: 625 for 5,000 mailboxes. Far beyond that,
  an index of reports would be the next step.
- **Copies are found by sender within a week of the report**, then compared by
  Message-ID or exact subject: Stalwart 1.1.0 does not match Message-ID in a
  header search.

## Admin console (phase 8)

- **Shares an origin with Nextcloud, Stalwart's web UI, Keycloak and Collabora.**
  The console lives at `https://PUBLIC_HOST/console`; a cross-site-scripting flaw
  in any of those apps would run with the console's cookie in reach (a cookie
  path is not a security boundary). Fix: serve the console from its own host
  (e.g. `admin.PUBLIC_HOST`, needs a DNS name and certificate) with a `__Host-`
  cookie. Until then, keep `ADMIN_ALLOWED_CIDRS` narrow where you can.
- **Alias uniqueness against other users' aliases** is checked against mailboxes
  and Keycloak e-mail addresses, not against other users' `nightware_aliases`
  attributes.
- **Keycloak user updates are read-modify-write** (no ETag); an alias or marker
  write racing an offboarding could write `enabled: true` back. The console's
  own writes are sequential per request; two admins acting on one user at the
  same moment could still collide.
- **The user list** asks Stalwart and Nextcloud about each member (8 at a time,
  up to 200 members; above that it shows Keycloak only). An address missing from
  Stalwart costs a bounded scan of all accounts (no alias filter in Stalwart).
- **Nextcloud has no narrower role than administrator** for provisioning, so the
  console's Nextcloud account is a full administrator with a static password.
- **Stalwart rejects reserved test TLDs** (`.example`) as domains; use `.test` or
  a real domain on test stacks.
- **Not yet covered by automated live tests:** the walk-through in the phase
  report was run by hand against an isolated stack; `smoke.sh` and
  `Nightware.Integration.Tests` do not exercise the console yet.

