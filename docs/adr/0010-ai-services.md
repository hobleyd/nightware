# ADR 0010 — AI services: one console page, Stalwart and Nextcloud configured from it

Status: accepted (2026-12-08), implemented in 1.94.0–1.96.0. Amends ADR 0001 §43 (threat submission is
implemented) and ADR 0002 (a global-admin page that configures backends, and an
internal endpoint on the console host).

## Context

Asked for: an AI page in the console that configures a local model (Ollama, or
laya-mlx) or a cloud service, applied to both Stalwart and Nextcloud, and
`IThreatReporter` implemented. Step 0 on the running stack (Stalwart v1.1.0,
Nextcloud 35.0.3, integration_openai 5.0.0) found:

- **Stalwart has an AI spam stage, but it is Enterprise-only.** `x:AiModel`
  (variants `OpenAi`, `Anthropic`, `Gemini`, `Ollama`, `TypeSafe`) and the
  `x:SpamAi` singleton (tiers of models, categories, yes/no signals,
  `Automatic` or `Shadow` mode) are `enterprise: true` in `/api/schema`. Without
  a licence (`x:Enterprise.licenseKey` is `None` here) both objects are stored,
  but `x:Action ClassifySpam` reports `aiGate: null`: the stage never runs.
  An `x:AiModel`'s `apiKey` is masked on read.
- **laya-mlx is not a chat model.** It is a typed-decision model (yes/no,
  choice, score). The local bridge (`laya_mlx_bridge.py`, `:8766`) serves
  TypeSafe's Jev "System One" wire (`POST /v1/systemone`), which is exactly what
  Stalwart's `TypeSafe` model speaks. Nextcloud cannot use it: integration_openai
  needs OpenAI-compatible chat and audio endpoints.
- **Stalwart CE has MTA hooks** (`x:MtaHook`, not Enterprise): at DATA it POSTs
  `{context, envelope, message{headers, contents, size}}` and takes
  `{action: accept|reject|discard|quarantine, response, modifications}`.
  Verified: the hook sees the whole message and its `addHeader` lands on the
  stored copy, but **the spam filter does not see hook headers** (a
  `x:SpamRule` on the header never fired) and **filing into Junk follows the
  spam filter's own verdict** (a hook-added `X-Spam-Status: Yes` stayed in the
  Inbox). Only the recipient's Sieve script can file by the hook's header.
- **A JMAP move into Junk already trains Stalwart's classifier**: it creates an
  `x:SpamTrainingSample` (`isSpam: true`); a move out creates a ham sample.
- **Nextcloud takes its AI settings over HTTP with the console's credential**:
  `POST ocs/v1.php/cloud/apps/integration_openai` enables the app (`DELETE`
  disables it), `PUT index.php/apps/integration_openai/admin-config[/sensitive]`
  stores settings and the encrypted API key (Basic auth passes the password
  confirmation), and `provisioning_api` reads app config back (the key comes
  back in clear, so the console never shows it). The app must be on disk:
  `configure.sh` installs it.

## Decisions

### D1 — One page, the backends are the record
`/console/ai`, global admins only. The console stores nothing (ADR 0002 D1):
each backend holds its own part, the page reads both and shows drift.

| Part | Record |
|---|---|
| Spam model (native) | Stalwart `x:AiModel` named `nightware` + `x:SpamAi` |
| Spam model (CE fallback) | Stalwart `x:MtaHook` carrying `X-Nightware-Ai-Config` (it has no name; the header is how the console knows its own), with the config sealed in it (D4) |
| Recording summaries and transcripts | Nextcloud `integration_openai` admin config + `spreed` `call_recording_*` |

The form has one **AI service** (kind, base URL as the containers reach it,
API key, model) and switches for what uses it, plus an optional **transcription
service** (OpenAI-compatible audio endpoint and model) for Nextcloud:

| Kind | Spam (native) | Spam (CE hook) | Nextcloud |
|---|---|---|---|
| Ollama | `Ollama` | `/api/chat` | `<url>/v1` (OpenAI-compatible) |
| OpenAI-compatible (cloud or local) | `OpenAi` | `/chat/completions` | yes |
| Anthropic | `Anthropic` | `/v1/messages` | no (shown as not supported) |
| Gemini | `Gemini` | `generateContent` | no |
| laya-mlx / TypeSafe | `TypeSafe` | `/v1/systemone` | no |

API keys are write-only: blank keeps the stored one. Applying writes Stalwart
then Nextcloud; a failure in one leaves the other applied and shows Repair,
never rolls back.

**Page layout (amended 2026-12-09).** The page has three equal parts: the AI
service (kind, URL, model, key), Mail (what classifies inbound mail: the mail
server's built-in spam filter only, or the built-in filter and the AI service,
through Stalwart's AI stage when licensed and Nightware's hook otherwise), and
Call recordings (transcription, and summaries with the AI service). The Mail
line names what reads mail now; the built-in filter runs in every case. The
model is a list the console asks the service for (Ollama `/api/tags`,
OpenAI-compatible `/models`, the laya-mlx bridge's `/v1/models`, Anthropic and
Gemini model lists), through the page's own script file under a policy that
allows this origin's scripts only; without the script a "Find models" button
reloads the page with the list. laya-mlx takes no model: its bridge serves one
and answers without being told (verified); for Stalwart's AI stage, which must be
told, the bridge's listed model is used. A service nothing uses is not saved
anywhere (the console stores nothing), and the page says so.

**Two services, one for mail (amended 2026-12-09, 1.101).** An LLM (Ollama,
OpenAI-compatible, Anthropic, Gemini) and a Type 1 model (laya-mlx behind
TypeSafe's Jev API) can both be set up at once. The page's top block is the
status and the choices: **Mail** picks one of the built-in filter only, the LLM
or the Type 1 model (either/or); **Call recordings** shows the transcription
server; **Call summaries** picks off or the LLM (Ollama or OpenAI-compatible
only). Below it, the LLM, the Type 1 model and the transcription server are set
up. Both services, their keys, each one's refusal threshold and Mail's choice
are sealed together (`AiServicesConfig`) into the Nightware hook's header. The
hook stays switched off (`enable` = `false`; verified on 1.1.0: Stalwart then
makes no call, and a 3,000-character header is stored intact) whenever it is not
what classifies mail: on the built-in filter, and beside Stalwart's own AI
stage when licensed. So the mail server keeps both services and the console
still stores nothing. A hook sealed before this (one service) opens into its
slot. "Forget" removes the hook, the model and Nextcloud's settings. The
transcription server is kept in the same sealed record, so **Call
transcription** can be switched off and on without entering it again. Each of
the LLM and the Type 1 model has a **Test** button: the service as entered
classifies a plain phishing sample the way the hook would, and the page shows
its verdict and time. The Type 1 model may also be laya-serve (upstream
Laya on Linux, as ishtar runs it; ansible 7795cec): it routes between its own
checkpoints and refuses (422) a model name it does not publish, so the Jev
request never names one, and it has no `/v1/models`, so its loaded checkpoints
are read from `/health` with the key (verified against laya 0.5.13).

### D2 — Native when licensed, hook otherwise
The page reads `x:Enterprise`. Licensed: it writes `x:AiModel` + `x:SpamAi`
(`Enable`, one tier, Stalwart's default categories, signals and instructions,
mode from the form) and removes the Nightware hook. Unlicensed: it writes the
hook (D3) and sets `x:SpamAi` to `Disable`. Either way a `ReloadSettings`
follows. The page names the mode in use.

### D3 — CE fallback: a Nightware MTA hook
`POST /internal/spam-hook` on the console host (not routed by Caddy, which
answers `/console/internal/*` with 404; Stalwart reaches
`http://nightware-admin:8080`). The model client lives in its own adapter,
`Nightware.Adapters.Ai`. It builds a fact record like Stalwart's AI stage's
(sender, Reply-To, subject, reply/unsubscribe markers, link texts with their
real hosts, attachment names, body without quotes cut to 6000 chars) plus the sender's SPF, DKIM and DMARC
results, asks the model for one of Stalwart's seven categories with a
confidence, and answers:

- `accept` adding `X-Nightware-AI: <category>; p=<confidence>; junk=<yes|no>[; dmarc=<result>]`;
  `junk=yes` for `bulk_spam`, `phishing` and `malware` at or above 0.65;
- `reject` with `550 5.7.1` for `phishing` or `malware` at or above the reject
  threshold, unless the From domain passed DMARC. The threshold is empty
  (never refuse) until an admin sets one: chat models' confidence is their own
  say-so (gemma4:26b answered 1.00 for every sample), so no default threshold
  means anything;
- `accept` unchanged on any failure (fail open): a configuration that does not
  unseal, a model error, or the 15 s deadline. Stalwart waits 20 s and its
  `tempFailOnError` is false, so a dead console never delays mail.

**Authentication (amended 2026-12-08).** Stalwart leaves its own
`Authentication-Results` out of what it hands a hook, so the console asks
Stalwart for them: the `TroubleshootDmarc` action (`x:Action/set`, permission
`actionTroubleshootDmarc`) runs SPF, DKIM and DMARC for the message, client
address, HELO and envelope as SMTP does, without the rest of the spam pipeline
(about 200 ms on the dev stack). It gets 5 s of the 15 s; without an answer the
model classifies without it. Chat models get `authentication: {spf, dkim,
dmarc, fromDomainVerified}` and a rule that a verified organization's own
domain is not phishing of it while a verified lookalike proves nothing.
laya-mlx is not given them: with them it took the PayPal lookalike for
legitimate (0.38–0.47) where it had said phishing 0.80. Verified live: a
github.com sender from a GitHub address passes SPF and DMARC; the same From
from another address gets SPF softfail and DMARC fail; with the results
gemma4:26b refuses only the lookalike and laya-mlx files the real GitHub reset
as Junk but no longer risks refusing it.

**Forged verdicts (amended 2026-12-08).** Stalwart appends a header the hook
adds after the message's own headers (verified on 1.1.0), so a sender's own
`X-Nightware-AI` would sit beside the hook's. The hook therefore deletes every
`X-Nightware-AI` the message arrived with (`changeHeader` with an empty value,
highest index first; verified), even when it fails open, so a message the hook
saw carries at most its own verdict. Readers take the last instance. A message
the hook never saw (AI off, or from the stack's own network) can still carry a
forged one; it can only file its own mail into Junk or mislabel the console's
"what the filter said".

The hook's `enable` expression skips authenticated submissions and the stack's
own subnet (`Ai__SkipNetworks`). Headers that arrive with the message are left
as they are: a sender who forges `junk=yes` only files their own mail into
Junk. laya-mlx answers a Jev `choice` with probabilities; an impersonation and a
credential-request signal both at 0.8 or more make the verdict `phishing`.
Verified on the dev stack: Stalwart calls the hook from outside the subnet,
sending the configured header (a test value that does not unseal, so the
console answered `accept` unchanged), and not from inside it (one call for
three messages). The sealed path from a real Apply was not exercised live.

### D4 — The hook's config rides with the call
The console seals `{kind, url, model, apiKey, thresholds}` with Data Protection
(purpose `ai-spam-hook`) into the `X-Nightware-Ai-Config` request header of the
`x:MtaHook`. The endpoint unseals it per request (cached by value), so it needs
no store and only the console's key ring opens it. A request without a header
that unseals is answered `accept` with no change.

### D5 — Filing into Junk on CE: the Nightware Sieve script
`SieveScriptWriter` starts the user's `nightware-rules` script, whenever the
account has a Junk mailbox, with
`if header :contains "X-Nightware-AI" "junk=yes" { fileinto :mailboxid "<junk>" "INBOX"; stop; }`,
before the automatic reply and the rules (junk gets no reply). The header is
absent when nothing adds it, so this is inert in native mode and before the
hook is on. When the hook is turned on, the console rewrites every user
and shared mailbox's script from what it holds (carrying a Stalwart
`VacationResponse` over, as the rule store does), active; a mailbox with
another active script is left alone and named on the page. While the hook is
on the console repeats this at start and every `Ai__JunkFilingInterval`
(15 minutes; zero turns it off), skipping active scripts that already carry the
junk test, so mailboxes created later join without another Apply. Verified: the block compiles in Stalwart
1.1 and files `junk=yes` into Junk while `junk=no` stays in the Inbox.

### D6 — Threat submission
`POST /security/threatSubmission/emailThreats` is implemented (amends ADR 0001
§43): `messageUrl`'s `users/{id}/messages/{id}` is parsed, the mailbox resolved
through `IMailboxResolver`, and `IThreatReporter` (JMAP, as the caller) moves
the message into Junk, which trains Stalwart's classifier. `category` maps to
`ThreatCategory`; `notJunk` moves to the Inbox. The answer is a Graph
`emailThreatSubmission` with 201.

**Phishing apart from junk (amended 2026-12-08).** A `phishing` report also
sets the JMAP keyword `$phishing` (IANA's registered IMAP keyword) and a
`malware` report `$malware`, in the same `Email/set` as the move; `notJunk`
clears both. The marks are the only record: the console's **Phishing reports**
page (global admins) queries every mailbox for either keyword, newest first, up
to 100 per mailbox and 500 in all, and groups them by sender domain so one
campaign reaching several mailboxes stands out. A message deleted for good, or
marked not junk, leaves the list; report times are not kept, so the list shows
when each message arrived. NightMail (aebc3a31) sends the submission for
NightMail Server accounts with the account's own token, then makes its usual
junk move, which finds the message already there (ids are stable across
moves); a server older than 1.98 answers 501 and NightMail falls back to the
move alone.

**Acting on reports (amended 2026-12-08, 1.99).**
- *Not junk by moving:* any move into the Inbox (NightMail's "Not junk" is a
  plain `move`) clears both marks, as the `notJunk` submission does.
- *Audit:* the API logs each submission (`Nightware.Audit.ThreatReports`:
  reporter, mailbox, category, Graph id, `Message-ID`, sender; never subject or
  body). The console audits each look at the list (`phishing.viewed`), each
  message view and `.eml` download, each removal and each block or unblock.
- *What the filter said:* the list shows the hook's verdict on arrival (the last
  `X-Nightware-AI`), DMARC from the topmost `Authentication-Results` (Stalwart
  prepends its own) and the envelope domain from `Return-Path`. "Missed" is a
  report the filter did not file as junk, the set to tune a model or threshold on.
- *Sent as your own domains:* a report whose From is one of the deployment's
  domains (or a subdomain) with a recorded DMARC result other than pass is
  listed first. Mail between your own mailboxes has no
  `Authentication-Results`, so it is never flagged.
- *Missed:* a report counts as let through only when a verdict was recorded
  (Stalwart's own topmost `X-Spam-Status`, or the hook's) and neither flagged
  it; a message with neither is "not recorded".
- *Remove from mailboxes:* the copies of a report (same `Message-ID`, or the
  same sender address and subject within 7 days of it). The server is asked
  for the sender's mail within 7 days of the report and both are compared
  here: Stalwart 1.1.0 never matches `Message-ID` in a `header` condition
  (verified; it does match `Subject`) or a sender domain's mail of the last 7 days, in
  every mailbox the admin may act on. The page lists them; confirming finds
  them again and moves those in the Inbox or another folder to Junk. Junk,
  Deleted Items, Sent and Drafts are left alone; nothing is deleted or marked
  as a report. A whole own domain (or one around it) cannot be removed.
- *Block:* global admins add a domain to Stalwart's in-memory `spam-block`
  lookup (`x:MemoryLookupKey`, the domain and `*.domain`, then
  `ReloadLookupStores`). The MAIL FROM stage refuses unauthenticated senders
  whose *envelope* domain is in it (`550 5.7.1`; verified on 1.1.0 with the
  reload sent; a key without the reload was not tried). The page offers the envelope domains a report was
  sent through. Own domains, and any domain within or containing one, are refused.
- *Details:* headers, links shown inert (`hxxps`, `[.]`) with their real hosts,
  attachment names and the text, for a message that still carries a mark; the
  original downloads as an `message/rfc822` attachment.
- *Scope:* global admins see and act on every mailbox; entity admins on those of
  their entities' domains (list, details, removal); blocks are global only.
- *Cost:* the list is read from every mailbox once and shared by all admins,
  each seeing it cut to their scope. A read batches mailboxes: JMAP lets each
  call name its own account, so one request searches `maxCallsInRequest / 2`
  mailboxes (8 on Stalwart 1.1.0, whose limit is 16 calls), 8 requests at a
  time, and only mailboxes with hits are asked for their folder names. The
  console reads it in the background at start and every
  `Phishing__RefreshInterval` (5 minutes; zero turns it off), so a page shows it
  at once; a page reads it itself only when it is over 10 minutes old, and
  "Read again" reuses a read from the last 30 seconds. One read runs at a time.
  Up to 100 reports per mailbox and 5,000 in all are kept; a page lists 500, 50
  at a time. The copy search for a removal is batched the same way.
- *Warning in NightMail* (aba0a9e3): a message whose last `X-Nightware-AI`
  says `phishing` or `malware` opens with a warning above everything else. It
  rides on `internetMessageHeaders`, already in the contract and returned in
  full by the façade (verified). A user's own report has no Graph carrier
  (the `$phishing` keyword is not exposed), so the warning follows the filter's
  verdict only; the reported message is in Junk anyway.
- *Permissions:* the dev stack's console account is a Stalwart administrator
  (`ADMIN_GLOBAL_ADMINS_ADMINISTER_SERVERS=true`, the default), and everything
  here was verified with it. The custom role (`false`) gains the lookup-key and
  reload permissions in `configure.sh`; that change has not been applied to a
  running Stalwart, and whether that role can read other accounts' mail at all
  was not probed.
- *Training:* a console move into Junk creates a spam training sample, as a
  user's move does (verified); a report of a message already in Junk creates
  none, since nothing moves.
- *Subdomains:* the domain key and the `*.domain` glob together refuse a
  subdomain's sender (verified with both present); the glob alone was not
  tested.

### D7 — Deploy
`configure.sh` always installs integration_openai and keeps `core:text2speech`
off; it only writes AI settings when `NEXTCLOUD_AI_*` is set (seeding),
otherwise it leaves the console's settings alone. Stalwart's hook URL and the
stack subnet reach the console as options.
