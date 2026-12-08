# ADR 0001 — Decisions fixed before the feature phases fan out

Status: accepted (2026-11-15). Source: architecture review of the initial plan
against the NightMail client (`graph_api_datasource_impl.dart`,
`graph_message_parser.dart`, `mail_poller_cubit.dart`). These override
anything contradictory in `architecture.md` or the phase docs.

## Identifiers

1. **Message ids are tagged.** `e.<jmapId>` for ordinary mail; `d.<base64url(Message-ID)>`
   for any message carrying `$draft`. JMAP emails are immutable apart from
   keywords/mailboxes, so a draft PATCH or attachment change is
   create-replacement + destroy, which changes the JMAP id — but the client
   chains `PATCH → attachments → send` on one draft id. The façade mints the
   `Message-ID` header on draft creation, preserves it across replacements and
   resolves `d.` ids by listing the Drafts mailbox newest first (`Email/query
   {inMailbox: drafts}` + `Email/get messageId`, paged, bounded at 10 pages) and
   confirming with `MailItemId.MatchesDraft`. *Amended:* Stalwart 1.1 never
   matches a `header: ["Message-ID", v]` filter, and its header index is
   asynchronous, so the originally planned header query found nothing live.
   The codec `Adapters.Jmap/Mail/Ids/MailItemId.cs` is skeleton-owned and frozen.
   `Email/get` always fetches `keywords` and `messageId` so the right form is
   emitted everywhere (list, delta, get).
2. **Moves keep the id** (JMAP ids are stable); `POST messages/{id}/move` returns
   the message with the same id. The client reads `response.id` either way.
3. **Folder ids are the JMAP mailbox id, everywhere**, on every route. The client
   compares them with `parentFolderId` and uses them in `$filter`.
4. **Calendar occurrence ids are first-class write targets** (accept/decline/
   cancel/DELETE/PATCH on an occurrence = "this occurrence only": exception
   VEVENT or `EXDATE`). Organizer PATCH of start/end bumps `SEQUENCE` so Sabre
   re-sends the iTIP REQUEST.
5. Attachment ids are `a.` + base64url(JSON `[ordinal, size, name]`), where
   ordinal counts leaf parts with the same name and size in structure order
   (`Adapters.Jmap/Mail/Ids/AttachmentItemId.cs`). *Amended:* JMAP `partId`s
   and part `blobId`s both change on every draft rebuild, and the client lists
   attachments once then deletes several in a loop; name and decoded size are
   what survive. Used for message attachments, draft add/remove and
   `CalendarPart.PartId` alike.

## Delta

6. Built on `Email/changes` + `Email/get(mailboxIds,…)`. Created/updated in the
   folder → upsert; destroyed → `@removed {reason: "deleted"}`. The client
   distinguishes the two reasons. *Amended 2026-11-21:* `@removed {reason:
   "changed"}` comes from `Email/queryChanges` on the folder's query (its query
   state is in the token), so only messages that left the folder are reported,
   not every change outside it. A token without a query state, or a page where
   the server can't calculate the query's changes, falls back to the original
   rule (updated and not in the folder → removed) and captures a state.
7. Initial sync = `Email/query inMailbox`, sorted `receivedAt desc`, `position`
   paging. Token payload `{v, mailboxId, phase: initial|changes, position|state,
   select, top}` — `$select`/`$top` are frozen into the token as Graph does.
   *Amended 2026-11-22:* each later page is anchored just after the previous
   page's last message (`anchor`, `anchorOffset: 1`; the token adds `a`), so a
   deletion above the cursor can't push a message past it unseen. When the
   anchor itself is gone (`anchorNotFound`) the page is read by position from
   one page earlier; the overlap is repeated upserts. Older tokens still page
   by position.
   `nextLink` and `deltaLink` are interchangeable inputs (the client stores a
   nextLink as its token when it caps paging).
8. `cannotCalculateChanges` → `ErrorKind.SyncStateGone` → HTTP 410
   `syncStateNotFound`; the client resyncs on 410.

## Layering

9. `$search` KQL is parsed in the Api into the provider-neutral `SearchQuery`.
   Adapters translate a model, never a grammar.
10. `GraphTimeZone` and Windows↔IANA mapping live in `Application/Common/Time`.
    The client sends `Prefer: outlook.timezone="UTC"` on calendar calls and
    nothing on mail (Graph default UTC); v1 may be UTC-only but the type exists.
11. `ReplyComposer` is Application logic producing `DraftContent`; no MIME
    library in Application. MimeKit stays in `Adapters.Jmap`.
12. iCalendar is behind `IICalendarCodec` (Application port, Ical.Net impl in
    `Adapters.Dav/Calendar/ICal`), because invitation-mail → event needs it
    outside the DAV adapter.
13. Invitation detection is Phase 2: `MailMessage` carries `CalendarPart` and
    the message DTO emits `@odata.type` `#microsoft.graph.eventMessageRequest|Response`
    and `meetingMessageType`. Phase 4 owns the `messages/{id}/...event` routes;
    Phase 2 must not claim a catch-all under `messages/{id}/`.
14. `$select` projection is applied to `JsonObject` output; `@odata.type` is
    omitted on `$select` GETs (Graph behaviour the client works around).
15. Domain may use BCL types (`DateTimeOffset`, `TimeZoneInfo`); not ASP.NET/HTTP types.

## Auth

16. Adapters never read the bearer token directly. They ask
    `IBackendCredentials.ForAsync(Backend)`, with strategies
    `PassThrough | TokenExchange | ServiceAccount`. Default is Keycloak standard
    token exchange (RFC 8693) per backend audience, cached by token hash in a
    disposable `IMemoryCache`.
17. Directory lookups (`/users`, `/users/{upn}`) use the `nightware-api` service
    account (`view-users`) as the **primary** design. `/people` also reads the
    caller's organizations' groups and shared mailboxes with it
    (`view-organizations`; ADR 0003, ADR 0004).
18. `mailboxSettings.timeZone/language/workingHours` are stored as Keycloak user
    attributes (`zoneinfo`, `locale`, …) via `IUserPreferencesStore` in
    `Adapters.Directory`; auto-replies are JMAP `VacationResponse`.
19. The shared-mailbox probe `GET /users/{addr}/mailFolders/inbox?$select=id`
    must yield 403/404 when not permitted (map JMAP `accountNotFound`/`forbidden`).

## Scope

20. OData whitelist includes `eq ne and in(...)` on `conversationId`,
    `parentFolderId`, `iCalUId`, `status`; `$orderby receivedDateTime desc` /
    `createdDateTime desc`; `$skip`; `$expand=attachments($select=…)`.
    No `$count`, no `ConsistencyLevel`.
21. **Cut**: `$batch` and Graph `subscriptions` (zero client use).
    *Superseded by ADR 0006* (phases 11 and 16).
22. `GET /shares/{id}/driveItem/content?format=pdf` → 501 in v1 (no conversion
    without Collabora). *Amended (Phase 7):* Collabora Online renders Office
    files to PDF through `IDocumentConverter`; without `Collabora:BaseUrl`
    the request is refused (400 `notSupported`) and the client downloads the
    original.
23. `getSchedule.availabilityView` (bucketed 0–4 string) is Application logic.

## Parallelisation

24. Frozen in the skeleton: `Directory.Packages.props`, `.slnx`, `ErrorKind`,
    `GraphErrorMapper`, the **complete** message DTO, adapter options classes and
    `appsettings.json` sections, all port interfaces, and stub implementations
    returning `ErrorKind.Unsupported` so every worktree builds and unknown
    behaviour is a 501 from day one.
25. Conformance fixtures and `endpoints.json` are split per feature and merged
    by the test host.
26. Cross-phase seams (`IMailMessageReader`, `IMailMessageWriter`,
    `IRecentCorrespondents`, `IICalendarCodec`, `IBackendCredentials`) are
    mocked by consumers; their end-to-end flows are tested after merge.

## Testing

27. ArchUnitNET (maintained) instead of NetArchTest; Testcontainers for the
    opt-in integration suite; `JsonNode.DeepEquals` for fixture comparison.
28. WireMock fixtures are recorded from the real stack (`deploy/recordings/`).

## Addendum (2026-11-15)

29. Keycloak user-profile attributes backing `mailboxSettings`: `zoneinfo`
    (Windows or IANA id, normalised to Windows on read), `locale`,
    `nightware_working_hours` (JSON of `WorkingHours`), `nightware_date_format`,
    `nightware_time_format`. All are declared in the realm user profile
    (Keycloak 26 drops undeclared attributes) and writable only by admins and
    the `nightware-api` service account.
30. `dotnet test` runs on Microsoft.Testing.Platform, opted in via `global.json`
    (`"test": {"runner": "Microsoft.Testing.Platform"}`).
31. Unknown routes under `/v1.0` and `/beta` return Graph's own
    `400 BadRequest` ("Resource not found for the segment …"), not 501 — the
    client's fallbacks (cast spellings, RSVP routes, delta reset) key on 400/404.
    A *mapped* route whose port is still unimplemented returns 501.
32. The `$filter` parser accepts the general grammar (or/not/functions/lambdas);
    adapters reject what they cannot translate with `Error.Validation` (400).
33. A REPLY's meeting type comes from the attendee PARTSTAT
    (`CalendarPart.ReplyPartStat`); unknown → `None`. Meeting facts the client
    needs on invitation mail (start/end/location/all-day/proposed time) are
    filled by the Phase 2 get-message use case: it reads the `text/calendar`
    part through `IMailMessageReader` and parses it with `IICalendarCodec`,
    passing the result to `MessageDtoMapper` as `MeetingMessageDetails`.
34. `BackendAuthFailed` (→ 401, client re-auths) is reserved for a rejected
    *subject* token. Façade misconfiguration (bad client secret, unknown
    audience) is `BackendUnavailable` (→ 503).

## Addendum — pre-fan-out review (2026-11-15)

35. Mail write ports return ids (`Result`, `Result<MessageId>`), not messages.
    Use cases re-read via `IMailMessageReader` for response bodies, so the JMAP
    `Email → MailMessage` mapping exists once (Phase 2).
36. `IMailImporter` imports migrated mail (`POST mailFolders/{id}/messages` with
    MAPI 0x0E06/0x0039/0x0E07) via JMAP `Email/import`.
37. `ISchedulingActions.RespondAsync` takes `TimeSlot? proposedNewTime`.
38. `default(Result)`/`default(Result<T>)` are failures (`Result.Uninitialised`),
    so an unconfigured mock can never produce a false green.
39. Self-authorising URLs (To Do `uploadUrl`): an `IRequestCredentialSource`
    recovers the caller's token from the URL; `SelfAuthorisingUrlMiddleware`
    sets `Authorization` before authentication, so validation and token
    exchange are unchanged. *Amended (review fixes):* one mechanism for every
    such URL — a route declares a `SelfAuthorisingUrl` (key purpose, method,
    lifetime, bound route values, URL-only) as endpoint metadata;
    `SelfAuthorisingUrlSealer` seals a `SealedTicket` (token, expiry, optional
    name/size) whose lifetime is capped by the token's `exp`; the single
    `SelfAuthorisingUrlCredentialSource` opens it against the matched route
    values. The ticket travels only in the query (`authtoken`), which logs and
    spans redact. A URL-only route (the To Do upload PUT) ignores any
    `Authorization` header.
40. The mailbox root has the synthetic id `msgfolderroot`
    (`MailboxRoles.RootFolderId`): emitted as top-level `parentFolderId`,
    accepted as a folder id.
41. `IJmapMessageLocator` (Adapters.Jmap/Mail/Ids) resolves `e.`/`d.` ids to the
    current JMAP id. Implemented by Phase 2, consumed by Phase 3.
42. A backend 401 on a credential obtained by TokenExchange/ServiceAccount maps
    to `BackendUnavailable` (façade misconfiguration); only a PassThrough 401 is
    `BackendAuthFailed`.
43. Threat submission and `/shares` stay 501 stubs: the client gates them off
    for NightMail Server accounts. *Amended (Phase 7):* `/shares` is
    implemented for Nextcloud links on the hosts the server advertises in
    discovery (`filesBaseUrls`); any other link is 404. `/content` answers 302
    to a self-authorising download URL (§39, its own key purpose, bound to
    GET + share id + format, 5 minutes or the token's expiry). *Amended (ADR
    0010 D6):* threat submission is implemented: the reported message is moved
    into Junk (or the Inbox for `notJunk`) as the caller, which trains
    Stalwart's spam classifier.

### Domain file ownership during the parallel phases
`Kernel/*` and every port interface: frozen (coordinator only).
`Mail/MailMessage|MailFolder|MailAttachment` → Phase 2; `Mail/MailWrites` → Phase 3
(additive); `Calendar/*`, `Rooms/*` → Phase 4; `Contacts/*`, `Directory/*` → 5A;
`Tasks/*`, `MailboxSettings/*`, `Files/*`, `Security/*` → 5B.
`Api/Features/Mail/Dto/*` → Phase 2 only; Phase 3 request DTOs go in
`Api/Features/Mail/Write/Dto/`. `Adapters.Dav/Calendar/ICal/IcsEditor` may be
extended by Phase 4 only.
