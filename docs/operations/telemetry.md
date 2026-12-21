# Space-MCP operational telemetry

Korat Cloud exports OpenTelemetry traces and metrics to a customer-managed OTLP collector when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Enable the Space-MCP completion signal with `Korat__Cloud__SpaceMcp__ExportToolOutcomes=true` on Cloud. The standard dispatch path applies when the flag is off or the collector endpoint is unset. A collector endpoint alone enables the legacy relay signals.

Use the collector endpoint and protocol configured for your deployment. For example, an internal collector with an OTLP/gRPC receiver can be configured as follows.

```sh
OTEL_EXPORTER_OTLP_ENDPOINT=https://otel-collector.example.invalid:4317
OTEL_EXPORTER_OTLP_PROTOCOL=grpc
Korat__Cloud__SpaceMcp__ExportToolOutcomes=true
```

Supply any required collector credentials through deployment secrets using the exporter's `OTEL_EXPORTER_OTLP_HEADERS` setting. Restart Cloud to apply exporter changes. In a multi-silo deployment, update every silo to the release supporting the additive internal tool outcome RPC before enabling the flag. Before rolling back to an older release, disable the flag on all instances and restart or drain the instances using it. An older silo cannot handle the new RPC. The gateway will return a dispatch failure for a call sent to an older silo. It does not retry that call on the legacy RPC. Both public MCP addresses use the same rollout flag.

## From health to a call

1. Use deployment health checks to establish availability. Inspect the tool call count and duration by outcome to narrow the failure window.
2. Search the trace store for service `korat-cloud` and span `korat.space_mcp.tool.call` in that window. Filter by outcome and reason, then inspect the span attributes for the authenticated caller and resolved target. Use the trace ID to correlate with any logs that carry the same trace ID.
3. For alerting, apply the existing metrics stack's thresholds for failure rate or mean duration. Check histogram resolution before using a percentile for a latency objective. Counts and the duration histogram cover the observed outcome even if the corresponding trace was sampled out. Configure application and collector sampling for the degree of per-call attribution you need.

| Metric | Instrument | Dimensions |
| --- | --- | --- |
| `korat.space_mcp.tool.calls` | Counter of observed calls | `korat.outcome` |
| `korat.space_mcp.tool.duration` | Histogram in seconds, from session gating to the server handling result | `korat.outcome` |
| `korat.space_mcp.tool.latency.v1` | Optional [finer histogram](tool-latency.md) of the same duration in seconds | `korat.outcome` |
| `korat.space_mcp.member.tool_responses` | Counter of [buffered employee responses](#buffered-employee-responses) | `korat.response`, `korat.dispatch.reason` |
| `korat.mcp.tool_calls` | Legacy relay frame observation counter | None |

The outcome labels are `succeeded`, `denied`, and `failed`. The legacy relay count has no outcome and may include the same logical call or a delivery retry. Queries on its former Space, server, or tool labels should use the Space-MCP traces for attribution.

The structured completion span has the following attributes.

| Attribute | Meaning |
| --- | --- |
| `korat.outcome`, `korat.reason` | Bounded classification shown below |
| `korat.space.id` | Space from the authenticated request |
| `korat.caller.user.id` | Employee account for member requests, otherwise the Space owner |
| `korat.caller.consumer.id` | Durable authorization identity derived from the OAuth client, user and Space |
| `korat.application.id` | Validated OAuth registration ID or `unknown`. A registration can represent a shared client, and the ID does not establish the application product or instance. |
| `korat.upstream.identity` | `unknown` until a trusted source can establish an effective upstream identity |
| `mcp.server.id` | Server ID from the resolved catalog route or `unknown` |
| `mcp.tool.id` | Lowercase SHA-256 of the UTF-8 registered tool name, scoped by server ID, or `unknown`. This is a correlation value and can be matched against a known catalog. |

| Outcome | Reasons |
| --- | --- |
| `succeeded` | `completed`, `access_requested`, `already_granted` |
| `denied` | `session_required`, `session_mismatch`, `not_initialized`, `unresolved_tool`, `grant_unavailable` |
| `failed` | `invalid_request`, `backend_unavailable`, `backend_error`, `malformed_backend_response`, `internal_error` |

Unresolved tools include unknown names and names hidden by the caller's catalog. A resolved route produces `grant_unavailable` when authorization cannot confirm publication, a grant and its approved definition, or when shared admission subsequently denies access or requests approval. The backend's JSON-RPC error and an MCP result with a valid envelope and `isError: true` both produce `backend_error`. Missing or invalid `content` or a non-boolean `isError` produce `malformed_backend_response` in telemetry while preserving the existing MCP response. Request-access tools have separate success reasons because they do not invoke an upstream tool.

Keep completion spans and their identifiers in a restricted trace or log destination with customer-defined retention. The signal omits raw session IDs, credentials, arbitrary request IDs, raw tool names, arguments, results and exception text. Legacy relay spans remain a separate signal with Space ID, server ID and relay direction.

## Buffered employee responses

Use the [Collector and Prometheus example](#check-the-employee-dashboard)
to compare the current counter with its recent change in Grafana.

Use `korat.space_mcp.member.tool_responses` to investigate gaps between a
tool result and the server writing its reply. The same collector and
`ExportToolOutcomes` settings enable this counter. It covers member
`tools/call` requests that produce a buffered response and reach the final
delivery decision. It excludes owner requests, initialization, notifications,
early refusals and dispatch failures that never produce a response body.

| `korat.response` | What the server observed |
| --- | --- |
| `withheld` | Final admission was refused or uncertain. The server returned HTTP 404 without writing the tool reply. |
| `write_interrupted` | The HTTP write threw or was cancelled. Some bytes may have left the server. |
| `write_returned_confirmed` | The write returned and storage reported one matching receipt update within the confirmation wait. |
| `write_returned_confirmation_unknown` | The write returned, but the server could not confirm that update. The row may already have been committed. |

`korat.dispatch.reason` retains the tool classification from the table above.
For example, `completed` with `withheld` means the tool finished and the reply
was held back. A `backend_error` response can be written and confirmed. The
two measurement tags allow up to 4 × 13 combinations per resource. They
carry no user, session, application, service or tool identifiers. There is
no additional span. Operators can group these observations across replicas
without exposing completion spans.

The existing tool counter and duration keep their previous meaning. A
withheld reply counts as `denied` with reason `grant_unavailable`. An
interrupted write contributes no completion. When a write returns, completion
precedes the separate receipt wait. Do not add the two counters together.

The server waits up to three seconds for confirmation. A retry only attempts
to record the original receipt. If the first update committed but its reply
was lost, the retry can match zero rows. That observation stays unknown even
if recovery later finds a confirmed receipt. Check the original receipt
before acting. No measurement proves device receipt or user action. Missing
samples can also reflect a stopped process, an exporter failure or a disabled
flag. Use durable records for individual investigations.

For a Prometheus exporter translating dots to underscores and adding the
counter suffix, the following query groups changes over ten minutes.
Check the actual scrape names before installing a dashboard.

```promql
sum by (korat_response, korat_dispatch_reason) (
  increase(korat_space_mcp_member_tool_responses_total{job="korat-hub"}[10m])
)
```

### Check the employee dashboard

The [Collector](../../operations/telemetry/collector.yaml) and
[Prometheus](../../operations/telemetry/prometheus.yml) examples run on one
machine. They use loopback only. In this example, point the OTLP/gRPC
exporter at `http://127.0.0.1:4317`. Prometheus scrapes `127.0.0.1:9464`.
The Collector discards spans. The Prometheus scrape keeps the tool
completion, duration, member response and legacy relay series. General
scrape health such as `up` is generated by Prometheus.

1. Use a dedicated receiver for trusted reporters from one deployment.
   Keep the default instance identity unique to each process. The
   [exporter](https://github.com/open-telemetry/opentelemetry-collector-contrib/blob/v0.167.0/exporter/prometheusexporter/README.md)
   exposes it as `instance`. With
   [honor_labels disabled](https://prometheus.io/docs/prometheus/latest/configuration/configuration/#scrape_config),
   Prometheus preserves it as `exported_instance`. Check this label on two
   reporters before summing. A shared identity can merge their counters.
2. In Grafana, import [member-delivery.json](../../operations/telemetry/member-delivery.json)
   and select the Prometheus data source with job `korat-hub`. Limit access
   to the deployment the operator may observe. These metrics have no
   tenant filter. Keep tenant isolation in the receiver, storage and
   data source access controls. A scrape job name alone cannot enforce it.
3. Check scrape status, then compare the current response counts with the
   estimated changes. A healthy scrape can still show stale data after an
   emitter stops. A missing series can also mean export is disabled or no
   sample was observed. Keep gaps visible when configuring external alerts.

For example, the first scrape after an interruption may already show
`write_interrupted = 1`. Two identical scrapes yield zero estimated change.
The current counter still shows one. The snapshot sums exposed counters
across processes and can fall when series expire or processes restart.
Prometheus [increase](https://prometheus.io/docs/prometheus/latest/querying/functions/#increase)
extrapolates and handles observed resets per series. The dashboard applies
it before aggregation. The duration panel uses the
[combined duration and observation rates](https://prometheus.io/docs/practices/histograms/#count-and-sum-of-observations)
to show a mean weighted by the number of calls. A mean can hide slow calls.
Check actual bucket boundaries before calculating percentiles. A wide
first bucket can make even a fast operation appear slow when a percentile
is interpolated within that bucket. Use the receipt history for individual cases.
These panels cannot show whether a device received a response.

#### Reproduce on synthetic data

From the repository root, use the SDK in `global.json`, Python 3.12 or
later and a fresh working directory on Linux x86-64 or macOS arm64.

```sh
work=$(mktemp -d)
python3 -IB tests/operations/telemetry/download.py "$work/tools"
python3 -IB tests/operations/telemetry/check.py --bin-dir "$work/tools"
```

The downloader verifies pinned Collector and Prometheus archives. The
check builds opt-in fixtures in the auth test project. First it runs
the delivery reporter in three processes, on temporary loopback ports, with
one-second scrapes. Two processes set the environment flag shown above.
A third omits it and emits only a legacy control. The two reporters use
different synthetic durations (100 and 250 ms) and event volumes so each
contributes a different share to the combined mean. Different baselines, changed
counts, a first interruption and a repeated cumulative export exercise
the five dashboard expressions against Prometheus. The test compares the
displayed estimates with independently summed per-process increases and
their weighted mean at the same evaluation time.

Next, the same command checks the [optional latency panel](tool-latency.md)
against partial data with promtool. It then runs a separate set of
reporters for two temporary deployments. They share one Prometheus
instance for the isolation test. Each has its own Collector.

The check starts neither a Hub nor a Grafana server. It verifies the
instrumentation and queries, leaving browser rendering, live employee
requests, multi-host delivery and recovery to separate acceptance checks.
Both reporters skip themselves outside the test harness if a previous opt-in
build is reused with `dotnet test --no-build`.

## Collector and log integration

- **Prometheus.** Configure the collector's OTLP receiver and Prometheus exporter, then scrape the exporter's endpoint with Prometheus. Use the exported instrument names shown by your collector. The exporter can translate dots, counter suffixes, and units according to its naming configuration. Aggregate replicas by `korat_outcome` for call counts and durations. [Prometheus exporter configuration](https://github.com/open-telemetry/opentelemetry-collector-contrib/tree/main/exporter/prometheusexporter)
- **Grafana.** Query the Prometheus data source for dashboards or alerts and send the trace pipeline to Tempo with an OTLP exporter. Use Grafana Explore to inspect the completion span and, where available, follow trace-to-logs links. [Grafana telemetry pipelines](https://grafana.com/docs/grafana-cloud/send-data/alloy/collect/opentelemetry-to-lgtm-stack/), [Tempo trace-to-logs configuration](https://grafana.com/docs/grafana/latest/datasources/tempo/configure-tempo-data-source/configure-trace-to-logs/)
- **Azure Monitor.** Forward the collector's metrics and traces using Azure Monitor's OTLP ingestion instructions for a configured Application Insights resource and managed workspace. Map the workspace and region in the collector, then query metrics in the Azure Monitor workspace and find individual spans in Application Insights. [Azure Monitor OTLP ingestion](https://learn.microsoft.com/azure/azure-monitor/containers/opentelemetry-protocol-ingestion)
- **Log integration.** The completion record is an OTLP span. To centralize this record in a log store, configure collector-side span-to-log conversion with a filter for `korat.space_mcp.tool.call`, a field allowlist matching the table above, and the trace ID retained as a structured field. For Grafana Alloy, use its span logging connector and Loki trace correlation. Keep user, Space, app, server, tool and trace IDs out of log index labels. Application stdout and error tracking have their own configuration. [Grafana Alloy span logging](https://grafana.com/docs/tempo/latest/set-up-for-tracing/instrument-send/set-up-collector/grafana-alloy/automatic-logging/)

## Member session recovery

When the optional [recovery service](../architecture/member-connection.md#resume-pending-work-after-a-restart)
runs, the existing `Korat.Cloud.Relay` meter emits one count per observed
turn on `korat.member.recovery.turns`. The OTLP exporter uses the existing
collector endpoint and requires no tool-outcome flag. The only measurement
tag is `korat.outcome`.

| Outcome | Interpretation |
| --- | --- |
| `idle` | The worker found no claimable work. Another worker might hold a lease. |
| `checkpointed` | A page was saved with no unknown operations reported for that page. |
| `completed` | The optional [full decision](../architecture/member-invalidation-completion.md) committed for one original approval. |
| `uncertain` | A page was saved with one or more unresolved operations. |
| `lost_claim` | The checkpoint was refused. Another worker may now own the task. |
| `failed` | The turn ended with an error or exceeded its cancellation budget. |

The final decision reads a new snapshot. Its `completed` outcome takes
precedence when a missing confirmation has arrived since the last page.
All other page counters describe only that page. A clean tail can be
`checkpointed` while an earlier item still requires attention. The saved
completion time and audit event are the durable result for that approval.

During [opening recovery](../architecture/member-opening.md#evidence-for-an-individual-attempt),
a previously admitted session still needs transport confirmation, even
when its receipt is sealed. This can produce repeated `uncertain` turns
after the session row becomes terminal. Investigate the original receiver
before treating the cleanup as complete.

Saved pages also report `korat.member.recovery.publisher.stops`. The only
tag is `korat.outcome`. The values `pending` and `confirmed` count matching
[local publisher records](../architecture/member-publisher-stop.md) as seen
on that page. Repeated passes can observe the same session. Missing or
inconsistent history contributes to neither value. A confirmed local stop
can coexist with an uncertain turn while delivery elsewhere remains open.
No sample is emitted for a zero count.

Saved pages also report `korat.member.recovery.http.stops` with one
`korat.outcome` tag per observation. Values describe [HTTP worker evidence](../architecture/member-http-stop.md)
for each session. A sealed session with complete coverage and all workers
confirmed contributes `confirmed`. A covered zero with no rows contributes
`no_registered_work`. Uncertain evidence contributes `pending`. A repeat
pass can observe the same session again. No identifiers or payloads are
included. The counter cannot establish final delivery to an employee.

The [employee response history](../architecture/member-response-history.md)
uses `korat.member.recovery.response.handles`. Each saved page counts one
observation per handle, even when it has several upstream sessions. The
only tag is `korat.outcome`. A value of `no_writes` requires explicit
coverage from opening and zero attempts. A value of `returned` requires
every write to have returned at the Hub. Unconfirmed writes contribute
`pending`. Missing coverage or inconsistent totals contribute `unknown`.
Both cause an `uncertain` turn. One handle can be present on several
pages. A lost checkpoint emits no response measurements. No label
identifies the user, request or connection.

The [original Space receiver](../architecture/member-receiver-stop.md)
reports `korat.member.recovery.receiver.stops`. The only tag is
`korat.outcome`. A plan prevented from starting contributes `blocked`.
An original registration with confirmed local cleanup contributes `drained`.
An unsealed plan or unconfirmed start contributes `pending`. An opening
without verifiable receiver history contributes `unknown`. The last two
make the turn `uncertain` even when HTTP output has finished. Each handle
counts once per saved page. Repeated scans can count it again. A lost
checkpoint emits no observations. A drained receiver does not establish
client delivery or completion of the entire withdrawal.

The [consumer index](../architecture/member-consumer-index.md) reports
`korat.member.recovery.registrations` with the single tag `korat.outcome`.
Each verified handle contributes once per saved opening page. A durable
closure contributes `closed`. Missing or unverified registration history
contributes `unknown` and makes the turn `uncertain`. A later scan can count
the same handle again. Index closure alone says nothing about local delivery.

For inter-node employee replies, `korat.member.recovery.transfer.handles` counts
each handle once per saved opening page. Its only tag is `korat.outcome`.
A covered handle with zero attempts contributes `no_transfers`. When every
attempt matches the original receiver and backend, unfinished work contributes
`pending`. The handle contributes `all_settled` once each attempt has a
recorded outcome. The sender can withhold before publication without a claim.
The original receiver can withhold after a claim or confirm that the callback
returned. A publication alone leaves the attempt pending. Missing coverage,
inconsistent totals or disputed identities contribute `unknown`. Both
`pending` and `unknown` make the turn `uncertain`. A repeat scan can count
the handle again. Device receipt remains unobserved.

For [employee openings](../architecture/member-opening-history.md),
`korat.member.recovery.openings` records one observation at the end of a
saved grant scan, including an empty scan. The only tag is `korat.outcome`.
For a retired approval, `no_openings` means verified coverage from issuance
with zero reservations. `recorded` means a positive matching count. Neither
outcome proves the entire withdrawal has finished. `awaiting_retirement`
means a closed assignment still has its original approval. An enabled
[recovery worker](../architecture/member-assignment-retirement.md) normally
retires a matching approval before measuring the first page. Missing or
inconsistent history and measurement timeouts contribute `unknown`. The
last two outcomes make the turn `uncertain`. A later pass can observe the
same grant again. A lost claim contributes no opening observation.

An owner investigating one case can open [removal history](../architecture/member-removal-history.md)
on the sharing page. The last saved observation and the next worker retry have separate
timestamps. A timeout describes the Hub's check. It cannot establish how long the
upstream service took. Keep these per-person details out of metric tags.

In the external monitoring system, look for sustained failures or uncertainty
and for the disappearance of all turns on an enabled worker. A stopped worker
can cancel a turn without reporting an outcome. These counts describe polling
and progress, not unique sessions, queue depth or confirmed remote closure.
Client names, organization IDs and session IDs are absent from the tags.

## Coverage

The completion signal covers authenticated, successfully parsed Space-MCP `tools/call` requests that pass the transport header checks. It includes missing or mismatched sessions, route and grant outcomes, backend outcomes, and failures retrieving the binding or dispatching. Duration ends before the HTTP response write. The signal does not classify rate limiting, authentication or transport rejection before body parsing, malformed request bodies, JSON-RPC notifications, discovery, prompts, resources, or direct CLI relay calls. It describes the result returned by the Space boundary and cannot prove whether an upstream operation ran after a timeout.
