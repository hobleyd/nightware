# Monitoring and alerting

## Health checks

| Probe | Use it for | Healthy means |
|---|---|---|
| `GET /healthz/live` | Container liveness (the compose healthcheck uses it) | The process answers HTTP. Never restart the façade because a *backend* is down. |
| `GET /healthz` | Readiness / external uptime check | Stalwart's JMAP session, Nextcloud's DAV root and Keycloak's realm metadata all answer. Returns 503 `Unhealthy` otherwise. The result is cached for 10 s (one backend round per 10 s however often it is hit), so a recovery or an outage shows up to 10 s late; poll no faster than that. |
| `https://auth.<domain>/realms/nightware/.well-known/openid-configuration` | Keycloak availability as NightMail sees it | 200 through Caddy. Alert on the first failure (see README: token refresh). |
| Keycloak `:9000/health/ready`, Nextcloud `status.php`, Stalwart `/healthz/live` | Per-backend, inside the network | As in `deploy/docker-compose.yml`. |

Anonymous, never rate-limited, never traced.

## Telemetry export

Set `Telemetry:Otlp:Endpoint` (compose: `NIGHTWARE_OTLP_ENDPOINT`) to an OpenTelemetry Collector;
traces, metrics and logs are then exported over OTLP (`Telemetry:Otlp:Protocol`: `Grpc` or
`HttpProtobuf`). Off by default in the application; stdout JSON logs are always on.

### Grafana (the compose stack)

`deploy/docker-compose.yml` runs `grafana`, Grafana's open-source all-in-one OpenTelemetry image
(`grafana/otel-lgtm`): an OpenTelemetry Collector on 4317 (gRPC) and 4318 (HTTP) in front of
Prometheus (metrics), Tempo (traces) and Loki (logs), with Grafana and those three data sources
already provisioned. The façade exports to `http://grafana:4317` unless `NIGHTWARE_OTLP_ENDPOINT`
says otherwise (empty turns export off). No port is published; everything stays on the compose
network. Data is in the `grafana-data` volume.

Grafana is at `https://<PUBLIC_HOST>/grafana/`, reachable from `ADMIN_ALLOWED_CIDRS` like the
console, and linked (straight to the Nightware overview dashboard) from the console dashboard's Systems panel (`Admin:GrafanaUrl`) for global
admins. It signs in through Keycloak only (client `nightware-grafana`, the console's MFA), and only
`nightware-global-admin` gets in, as a Grafana Admin. The local `admin` account
(`GRAFANA_ADMIN_PASSWORD`) is break-glass, through the API; the login form is off.

### The Nightware overview dashboard

Grafana provisions **Dashboards → Nightware → Nightware overview** from
`deploy/grafana/dashboards/nightware-overview.json` (provider `deploy/grafana/dashboards.yaml`,
both mounted read-only into the `grafana` service). The file is the source of truth: Grafana will
not save edits to it, so change the JSON (or save a copy under another name). It shows:

| Row | What it shows | Source |
|---|---|---|
| Email volume | Sent, received, delivered to mailboxes, spam, bounced and deferred over the time range, then sent/received and delivery outcomes per 5 minutes, message size (average, p95), open connections | Stalwart |
| Latency summary | One table: each component's average, p95 and request count over the time range: the Graph API, Stalwart's SMTP sessions and delivery attempts, and each backend client of the façade | Façade and Stalwart |
| Graph API | Requests by status class, latency (average, p95), 5xx and throttled ratios, latency per route (variable `route`) and a per-route table | Façade |
| Backends | Average and p95 latency, call rate and failures per backend client (variable `backend`): `Nightware.Jmap` is Stalwart, `IDavClient` Nextcloud, `Nightware.Keycloak.*` and `IKeycloakAdminClient` Keycloak | Façade |
| Mail server performance | SMTP session time, queue-to-delivered time, delivery attempt time, HTTP request time, memory | Stalwart |
| Façade runtime | Budget overruns, Polly retries and timeouts, CPU, memory, requests in flight, thread-pool queue | Façade |

What the numbers mean:

- **Sent** is `queue.authenticated-message-queued`: a message one of our users submitted
  (authenticated SMTP, or JMAP from the façade's `sendMail`) or one of our services did
  (Nextcloud's calendar invitations sign in as `__calendar__`), counted once however many
  recipients it has. **Received** is `queue.message-queued`: a message another server handed us on
  port 25, also once per message. Mail between two local users counts as sent, not received.
  *Delivered to mailboxes* (`message-ingest.ham` + `.spam`) and the delivery outcomes
  (`delivery.dsn-*`) count once per recipient, so a message to two local users adds 1 to Sent
  and 2 to each of those (verified on Stalwart 1.1.0).
- **Average** is exact (the histogram's sum over its count). **p95** is interpolated inside the
  histogram's buckets. The façade's buckets are fine; Stalwart's are coarse (0.25 s, 0.5 s, 1 s,
  5 s, ... for times; 1 kB, 10 kB, 100 kB, 1 MB, ... for sizes), so its p95 is an estimate.
- Stalwart's **HTTP request time** includes long-lived JMAP push streams (the façade's change
  stream holds one open), so it runs to tens of seconds. The per-call JMAP figure is the
  façade's `Nightware.Jmap` backend client. Its **delivery time** (queued to done) is recorded in
  whole seconds, so it shows queues and retries backing up, not sub-second speed. Neither is in
  the summary table, where they would always read slow; both have panels in Stalwart's row.
- Stalwart creates a counter at its first event, and Prometheus's series starts at that first
  export's value, so the events in the first export after a Stalwart restart can be missed: a kind
  of event that happens once after a restart reads 0 until it happens again.
- Keycloak, Nextcloud, Caddy, Postgres and the admin console export no metrics of their own here;
  the backends appear only as the façade's backend clients.

### Stalwart metrics

`stalwart/configure.sh` points Stalwart's OpenTelemetry metrics exporter (`x:Metrics`) at
`NIGHTWARE_OTLP_ENDPOINT` over gRPC every 15 s (empty: off) and restarts Stalwart when that
changes, because a reload does not start or stop the exporter. They arrive in Prometheus as
`stalwart_*`, with `job="stalwart"`: counters end in `_total`, timings are `_seconds` histograms,
sizes `_bytes` histograms (e.g. `stalwart_queue_message_queued_total`,
`stalwart_smtp_request_time_seconds_bucket`). A counter or histogram appears only after its first
event.

Where to look: **Explore → Tempo** for a trace (search by `service.name = nightware-api`, or a
`graph.request_id`), **Explore → Loki** with `{service_name="nightware-api"}`, and **Explore →
Prometheus** for the metrics below (dots become underscores, e.g.
`http_server_request_duration_seconds_bucket`). Retention is the image's defaults; for longer or
more durable storage, point the façade at your own Collector and backends instead.

Every span and every log record carries `graph.request_id` (the `request-id` response header, also
in every error's `innerError`) and `graph.client_request_id` (echoed from the client). When a user
reports an error, NightMail shows the message; ask for the time and search logs/traces by request id.

## Metrics

| Metric (meter) | Tags worth using | What it tells you |
|---|---|---|
| `http.server.request.duration` (`Microsoft.AspNetCore.Hosting`) | `http.route`, `http.request.method`, `http.response.status_code` | Request rate, latency and status by route template. |
| `http.client.request.duration` (`System.Net.Http`) | `nightware.backend.client` (e.g. `Nightware.Jmap`, `IDavClient`, `Nightware.Keycloak.Token`), `server.address`, `http.response.status_code`, `error.type` | Backend latency and failures per adapter client. |
| `aspnetcore.rate_limiting.requests` (`Microsoft.AspNetCore.RateLimiting`) | `aspnetcore.rate_limiting.result` | Rejections by the per-user limiter. |
| `nightware.request.timeouts` (`Nightware.Api`) | `http.route`, `http.request.method` | Requests that overran the façade's budget (answered 503/504). |
| `resilience.polly.strategy.events` (`Polly`) | `pipeline.name`, `event.name` (`OnRetry`, `OnTimeout`) | Adapter retries and per-attempt timeouts. |
| `kestrel.active_connections`, `System.Runtime` GC/thread-pool | | Saturation. |
| `stalwart_queue_authenticated_message_queued_total`, `stalwart_queue_message_queued_total` (Stalwart) | | Mail sent by our users, and received from other servers. |
| `stalwart_message_ingest_{ham,spam}_total`, `stalwart_delivery_dsn_{success,temp_fail,perm_fail}_total` (Stalwart) | | Mailbox deliveries (and spam), and per-recipient delivery outcomes. |
| `stalwart_{smtp,http}_request_time_seconds`, `stalwart_delivery_{attempt,total}_time_seconds`, `stalwart_message{,_authenticated}_size_bytes` (Stalwart) | | Stalwart's own timings and message sizes. |

## Alerts

| Alert | Condition (suggested) | First look |
|---|---|---|
| **Token endpoint down** | Keycloak OIDC metadata or token endpoint failing for 1 min | Page immediately: every refresh in that window signs users out. [runbook](runbook.md#keycloak-down-or-restarting) |
| Façade not ready | `/healthz` unhealthy 3 min | Which check: the readiness body names it. |
| 5xx ratio | `status >= 500` > 2 % of requests over 10 min | Split by status: 503 = backend/budget, 500 = bug (logs by request id). |
| 401 spike | 401 rate > 5× its 1-day baseline | Issuer/clock/audience problem: [runbook](runbook.md#everyone-gets-401). |
| Backend failures | `http.client.request.duration{error.type}` > 5 % per `nightware.backend.client`, 5 min | That backend. |
| Slow backend | p95 `http.client.request.duration` > 2 s per client, 10 min | [runbook](runbook.md#nextcloud-is-slow). |
| Budget overruns | `nightware.request.timeouts` > 0 sustained 5 min | Slow backend or oversized requests. |
| Throttling | rate-limit rejections > 1 % of requests, 15 min | A runaway client or limits too tight for a heavy user. |
| Latency | p95 `http.server.request.duration` of delta/list routes > 1 s, 15 min | Load target is p95 < 300 ms. |
| Certificate expiry | < 14 days on any public name | Caddy renewals (ACME reachability). |
| Disk | Docker data / volume disk > 85 % | Postgres will not start on a full disk; prune *build cache* (`docker builder prune`), never volumes. |
