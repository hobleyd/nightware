# Phase 30 — AI services

> **Status (2026-12-08): done, local only.** Asked for: "an AI config
> screen in the console which allows us to configure either a local LLM (Ollama
> or laya-mlx) or Cloud AI services … fold into the configs for both Stalwart
> and Nextcloud … then implement IThreatReporter". Decisions: ADR 0010.

## Step 0
Findings are in ADR 0010's Context. Probes were run against the dev stack and
reverted: an `x:AiModel` + `x:SpamAi` in shadow mode (no AI stage without a
licence), a throwaway MTA hook with a header spam rule (the rule never fired;
the hook's `X-Spam-Status: Yes` did not file into Junk), JMAP moves into and out
of Junk (training samples created), and integration_openai's admin routes with
the console's Nextcloud credential.

## Work
| Piece | Where |
|---|---|
| `AiProviderKind`, `AiEndpoint`, `MailAiMode`, `AiTranscription` | `Domain/Administration/AiServices.cs` |
| `IMailAi`, `IGroupwareAi`, `AiOptions`, `SpamHookConfig` (sealed), `GetAiSettings`, `ApplyAiSettings` | `Application/Administration/Ai` |
| `StalwartMailAi` (`x:AiModel`, `x:SpamAi`, `x:MtaHook`, `x:Enterprise`, `ClassifySpam` probe) | `Adapters.Jmap/Administration` |
| `NextcloudGroupwareAi` (app enable over OCS, admin-config routes, provisioning_api reads, Talk flags) | `Adapters.Dav/Administration` |
| `/console/ai` page | `Admin/Pages/Ai` |
| `configure.sh` installs integration_openai and leaves AI to the console unless `NEXTCLOUD_AI_*` is set; Caddy refuses `/console/internal/*`; `Ai__*` env | `deploy/` |
| Threat submission (D6) | `Api/Features/Security`, `Application/Security`, `Adapters.Jmap/Security` |
| `IMessageClassifier`, `ClassifyInboundMessage`, `IMailboxJunkFiling` | `Application/Administration/Ai` |
| `AiMessageClassifier` (Ollama, OpenAI-compatible, Anthropic, Gemini, Jev), `MessageFacts` (MimeKit) | `Adapters.Ai` (new) |
| `SpamHookEndpoint` (`POST /internal/spam-hook`) | `Admin/Hosting` |
| Junk test in `SieveScriptWriter`; `StalwartJunkFiling` sweep | `Adapters.Jmap/Mail/Rules`, `Adapters.Jmap/Administration` |
| `ISenderAuthenticator` → `StalwartSenderAuthenticator` (`TroubleshootDmarc`) | `Application/Administration/Ai`, `Adapters.Jmap/Administration` |
| `KeepJunkFiling` + `JunkFilingSweep` (every `Ai__JunkFilingInterval`) | `Application/Administration/Ai`, `Admin/Hosting` |
| `$phishing`/`$malware` marks (`JmapThreatReporter`); `IReportedThreats` → `StalwartReportedThreats`, `ListReportedThreats`, `/console/phishing` | `Adapters.Jmap/Security`, `Application/Administration/Phishing`, `Adapters.Jmap/Administration`, `Admin/Pages/Phishing` |

## Done
| Gap | Version |
|---|---|
| Threat submission | 1.94.0 |
| AI page: Stalwart native/hook settings, Nextcloud transcripts and summaries | 1.95.0 |
| Spam hook, model clients, Sieve junk filing | 1.96.0 |
| Sender authentication for the hook, refusal off by default, periodic junk-filing sweep | 1.97.0 |
| Phishing and malware reports marked apart from junk; console Phishing reports page; NightMail submits for Nightware accounts | 1.98.0 |
| Remove copies from mailboxes, block senders, audit trail, filter verdict and DMARC per report, own-domain spoofing first, message details and `.eml`, entity scope, 2-minute cache and paging; hook deletes forged verdict headers; Inbox moves clear report marks | 1.99.0 |
| NightMail warns on messages the filter judged phishing or malware (nightmail aba0a9e3) | 1.99.2 |
| Phishing list read in the background and shared, mailboxes batched 8 to a request | 1.99.5 |
| AI page: service, Mail and Call recordings as equal parts; Mail says what reads mail; model list from the service; laya-mlx without a model | 1.100.0 |
| An LLM and a Type 1 model kept together, Mail choosing one, Call summaries choosing the LLM; both sealed in a switched-off hook | 1.101.0 |
| AI page full width, three aligned choices (Mail spam detection, Call transcription, Call summaries), Save in the status block, Test buttons; transcription server kept when off | 1.102.0 |

## Verified on the dev stack (2026-12-08)
- The hook as `StalwartMailAi` writes it is accepted; Stalwart calls it from a
  client outside `DOCKER_SUBNET` with the header (not from inside it), and the
  console answers `accept` (fail open) when the header does not unseal.
- `x:MtaHook/get` and `x:AiModel/get` without ids list every object.
- `AiMessageClassifier` against the live models
  (`LiveClassifierTests`, opt-in with `NIGHTWARE_AI_OLLAMA_URL` /
  `NIGHTWARE_AI_JEV_URL`):

  | Message | gemma4:26b (Ollama) | laya-mlx (Jev) |
  |---|---|---|
  | PayPal lookalike asking for card details | phishing 1.00, refused | phishing 0.80, Junk |
  | GitHub password reset | transactional 1.00 | **phishing 0.91, Junk** |
  | Hetzner invoice | transactional 1.00 | transactional 0.47 |
  | Newsletter with unsubscribe | newsletter 1.00 | legitimate 0.51 |
  | Colleague asking about lunch | legitimate 1.00 | legitimate 0.96 |

  gemma answers 1.00 for everything, so its confidence carries no signal; the
  hook has no SPF/DKIM results, which is what would tell a real github.com
  reset from a lookalike.
- The Sieve junk test compiles and files `junk=yes` into Junk; `junk=no` stays.
- Ollama `/api/chat` with the schema answers `phishing`, 0.99 for the probe
  sample (gemma4:26b; 7 s of a cold 8.7 s was loading the model, so requests
  send `keep_alive`).
- laya-mlx's bridge answers the Jev `choice` with probabilities (`criteria`,
  not `options`, names the choices).

- Sender authentication (1.97.0): `TroubleshootDmarc` as the console's own
  account answers in about 200 ms; a github.com sender from a GitHub address
  passes SPF and DMARC, from 203.0.113.7 gets SPF softfail and DMARC fail.
  Live classifier with the results (refusal threshold 0.95):

  | Message | gemma4:26b (Ollama) | laya-mlx (Jev, without the results) |
  |---|---|---|
  | PayPal lookalike, DMARC none | phishing 1.00, refused | phishing 0.80, Junk |
  | GitHub password reset, DMARC pass | transactional 1.00 | phishing 0.91, Junk, not refused |
  | Hetzner invoice, DMARC pass | transactional 1.00 | transactional 0.47 |
  | Newsletter, DMARC pass | newsletter 1.00 | legitimate 0.51 |
  | Colleague, DMARC pass | legitimate 1.00 | legitimate 0.96 |

  Given the results, laya-mlx called the lookalike legitimate (0.38–0.47), so
  it classifies without them.

- Phishing actions (1.99.0): a `spam-block` key refuses `MAIL FROM` from
  outside the stack's network with `550 5.7.1` once `ReloadLookupStores` runs, a
  `*.domain` glob covers subdomains, and removing the key accepts again. A
  hook's `addHeader` lands after the message's own headers; `changeHeader` with
  an empty value deletes a forged `X-Nightware-AI`, two of them when sent last
  index first. All probes reverted.
- End to end on 1.99 (API and console rebuilt): a lookalike PayPal message to
  alice and bob from outside the stack; alice's Graph `threatSubmission` (201)
  marked hers `$phishing` in Junk and logged `threat.reported` with reporter,
  `Message-ID` and sender; the console's account found both of bob's copies by
  sender and window; moving bob's copy to Junk as the console worked and added no
  mark; alice's Graph move back to the Inbox cleared `$phishing`. Test messages
  deleted. The console pages themselves were not clicked through (sign-in needs
  an OTP).

Not verified live: the periodic sweep against Stalwart (the sweep's write is
the Apply path's, verified above), Stalwart's native AI stage (needs an Enterprise licence),
the Anthropic, OpenAI and Gemini wires (no keys here; built to their documented
shapes), and a full click-through of the page (alice's OTP secret is not
captured on this stack).
