# Phase 30 — AI services

> **Status (2026-12-08): in progress, local only.** Asked for: "an AI config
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
| Spam hook endpoint and classifier (D3, D4), Sieve junk rule (D5) | to do |

## Done
| Gap | Version |
|---|---|
| Threat submission | 1.94.0 |
| AI page: Stalwart native/hook settings, Nextcloud transcripts and summaries | 1.95.0 |
