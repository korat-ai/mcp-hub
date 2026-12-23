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
2. Search the trace store for service `korat-cloud` and span `korat.space_mcp.tool.call` in that window. If you enabled [tool outcome logs](#optional-tool-outcome-logs), search by the same service and event body in the log store, including for unsampled requests. Filter by outcome and reason, then inspect the attributes for the authenticated caller and resolved target. Use the trace ID for correlation when available.
3. For alerting, apply the existing metrics stack's thresholds for failure rate or mean duration. Check histogram resolution before using a percentile for a latency objective. Counts and the duration histogram cover the observed outcome even if the corresponding trace was sampled out. Configure application and collector sampling for the degree of per-call attribution you need.

| Metric | Instrument | Dimensions |
| --- | --- | --- |
| `korat.space_mcp.tool.calls` | Counter of observed calls | `korat.outcome` |
| `korat.space_mcp.tool.duration` | Histogram in seconds, from session gating to the server handling result | `korat.outcome` |
| `korat.space_mcp.tool.latency.v1` | Optional [finer histogram](tool-latency.md) of the same duration in seconds | `korat.outcome` |
| `korat.space_mcp.member.tool_responses` | Counter of [buffered employee responses](#buffered-employee-responses) | `korat.response`, `korat.dispatch.reason` |
| `korat.mcp.tool_calls` | Legacy relay frame observation counter | None |

The outcome labels are `succeeded`, `denied`, and `failed`. The legacy relay count has no outcome and may include the same logical call or a delivery retry. Queries on its former Space, server, or tool labels should use the Space-MCP traces for attribution.

The structured completion span and optional log record share these attributes.

| Attribute | Meaning |
| --- | --- |
| `korat.outcome`, `korat.reason` | Bounded classification shown below |
| `korat.space.id` | Space from the authenticated request |
| `korat.caller.user.id` | Employee account for member requests, otherwise the Space owner |
| `korat.caller.consumer.id` | Durable authorization identity derived from the OAuth client, user and Space |
| `korat.application.id` | Validated OAuth client ID (`client_id`) or `unknown`. A registration can represent a shared client, and the ID does not establish the application product or instance. |
| `korat.upstream.identity` | `unknown` until a trusted source can establish an effective upstream identity |
| `mcp.server.id` | Server ID from the resolved catalog route or `unknown` |
| `mcp.tool.id` | Lowercase SHA-256 of the UTF-8 registered tool name, scoped by server ID, or `unknown`. This is a correlation value and can be matched against a known catalog. |

| Outcome | Reasons |
| --- | --- |
| `succeeded` | `completed`, `access_requested`, `already_granted` |
| `denied` | `session_required`, `session_mismatch`, `not_initialized`, `unresolved_tool`, `grant_unavailable` |
| `failed` | `invalid_request`, `backend_unavailable`, `backend_error`, `malformed_backend_response`, `internal_error` |

Unresolved tools include unknown names and names hidden by the caller's catalog. A resolved route produces `grant_unavailable` when authorization cannot confirm publication, a grant and its approved definition, or when shared admission subsequently denies access or requests approval. The backend's JSON-RPC error and an MCP result with a valid envelope and `isError: true` both produce `backend_error`. Missing or invalid `content` or a non-boolean `isError` produce `malformed_backend_response` in telemetry while preserving the existing MCP response. Request-access tools have separate success reasons because they do not invoke an upstream tool.

Keep completion spans, logs and their identifiers in a restricted destination with customer-defined retention. The signal omits raw session IDs, credentials, arbitrary request IDs, raw tool names, arguments, results and exception text. Legacy relay spans remain a separate signal with Space ID, server ID and relay direction.

## Optional tool outcome logs

Use this profile for **one dedicated installation** with one destination authorized to receive the entire installation's tool outcomes. A Space ID is not a tenant boundary. Never point a shared service at an individual customer's log store. For separate installations use separate Collectors and destinations, even when Space and server IDs overlap.

1. Prepare an OTLP/HTTP JSON receiver on loopback port 4318. Restrict reader access and set retention in the receiving system. Keep user, Space, application, server, tool and trace IDs out of index labels. The [overlay](../../operations/telemetry/collector-tool-logs.yaml) forwards to `/v1/logs`. For another destination, configure its supported encoding, endpoint, TLS and authentication on the [OTLP HTTP exporter](https://github.com/open-telemetry/opentelemetry-collector/tree/v0.167.0/exporter/otlphttpexporter). The sample assumes trusted processes on one host.
2. Start the pinned Collector with both files from the repository root. The base file alone has no log pipeline. Its Prometheus endpoint stays on port 9464, and its trace pipeline still discards received spans.

   ```sh
   otelcol --config operations/telemetry/collector.yaml \
           --config operations/telemetry/collector-tool-logs.yaml
   ```

3. After the rollout checks above, configure each Cloud process on that host and restart it. The [pinned .NET exporter](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.15.3/src/OpenTelemetry.Exporter.OpenTelemetryProtocol/OtlpExporterOptions.cs#L235-L248) uses the common OTLP endpoint, protocol and headers. Setting only `OTEL_EXPORTER_OTLP_LOGS_ENDPOINT` will not redirect these logs. Route them at the Collector. Disable any span-to-log conversion for this event to avoid duplicates.

   ```ini
   OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317
   OTEL_EXPORTER_OTLP_PROTOCOL=grpc
   Korat__Cloud__SpaceMcp__ExportToolOutcomes=true
   Korat__Cloud__SpaceMcp__ExportToolLogs=true
   ```

4. Search a narrow time range in the receiving system for service `korat-cloud`, scope `Korat.Cloud.SpaceMcp` and event name and body `korat.space_mcp.tool.call`. To investigate a denied call, filter `korat.outcome=denied` by the employee's `korat.caller.user.id` and the registration's `korat.application.id`. Inspect `korat.reason`, Space and route. For example, `grant_unavailable` with an unknown route is insufficient to decide whether a backend executed. Use the installation's approved client registry for names. A caller's Hub account does not identify their upstream account.
5. To stop per-call log export, remove `Korat__Cloud__SpaceMcp__ExportToolLogs` on all instances and restart them. Drain the Collector before removing the overlay. Metrics and completion spans keep their own settings. Existing records follow the destination's retention policy.

The private provider emits only the tool outcome signal. It does not collect application stdout, exceptions, logging scopes or baggage. It uses [the current request's trace context](https://opentelemetry.io/docs/languages/dotnet/logs/correlation/) when present. The log can exist without a stored trace. Its span ID can belong to the enclosing request. The Collector filters by service, scope, event name and body, then keeps the listed attributes. This filter assumes trusted input and cannot authenticate a sender.

Log shipping uses a bounded in-memory batch queue. If you override the [batch settings](https://github.com/open-telemetry/opentelemetry-dotnet/blob/core-1.15.3/src/OpenTelemetry/Logs/Processor/BatchExportLogRecordProcessorOptions.cs), keep `OTEL_BLRP_MAX_EXPORT_BATCH_SIZE` at or below `OTEL_BLRP_MAX_QUEUE_SIZE`. If initialization fails, tool outcomes stay enabled and Cloud attempts to log a single warning, `Space MCP tool log export could not be initialized and has been disabled.` Fix the settings and restart the affected process.

Process termination, congestion or an unavailable destination can cause loss. Retries can produce duplicates. Use the external system to monitor delivery and alert on gaps. These are operational observations. They provide neither a durable audit history nor confirmation of delivery to the caller. See [coverage](#coverage) and [buffered employee responses](#buffered-employee-responses).

### Monitor delivery to the log store

For a dedicated installation, enable [Collector internal metrics](https://opentelemetry.io/docs/collector/internal-telemetry/) separately from the application's metrics on port 9464. The base profile leaves them off. With Collector 0.167.0, add the [third file](../../operations/telemetry/collector-tool-log-health.yaml) to the log setup above. Allow the existing queue to drain before restarting the Collector.

```sh
otelcol --config operations/telemetry/collector.yaml \
        --config operations/telemetry/collector-tool-logs.yaml \
        --config operations/telemetry/collector-tool-log-health.yaml
```

Merge the job under `scrape_configs` from [the Prometheus example](../../operations/telemetry/prometheus-tool-log-health.yml) into the operator's configuration. Set `korat_deployment` to a stable installation label and validate the combined file with `promtool check config` before reloading Prometheus. The scraper must share the Collector's network namespace to reach `127.0.0.1:8888/metrics`. Keep that endpoint local. It includes internal details beyond the series and labels retained by this job. Keep each customer's monitoring and log destination separate. Labels alone cannot isolate tenants in a shared service.

1. Check `up{job="korat-log-delivery"}` for every expected instance. A missing target, a zero or missing queue gauges leave a gap in monitoring. Check the scraper before interpreting the counters.
2. Graph the percentage of the export queue in use per installation and instance. The shipped exporter uses the [default queue and retry settings](https://github.com/open-telemetry/opentelemetry-collector/blob/v0.167.0/exporter/exporterhelper/README.md). Capacity is 1,000 export requests. One request can include many records. A sustained rise during traffic can indicate a slow or unavailable destination. Check the destination and Collector logs while retries are in progress.

   ```promql
   100 * otelcol_exporter_queue_size{job="korat-log-delivery"}
     / otelcol_exporter_queue_capacity{job="korat-log-delivery"}
   ```

3. Use the following counters in the same job, split by deployment and instance. Compare changes within a time window, accounting for process restarts. Some series first appear on activity. A new nonzero failure counter can matter even before a rate is available.

| Record counter | Meaning |
| --- | --- |
| `otelcol_receiver_accepted_log_records` | Received at the OTLP input, before filtering. Includes unrelated input. |
| `otelcol_receiver_refused_log_records` | Refused at the input. The sender may retry. |
| `otelcol_exporter_enqueue_failed_log_records` | Could not enter the tool log queue. The same record can count as refused. |
| `otelcol_exporter_sent_log_records` | Export reported success. Check searchability in the receiving system separately. |
| `otelcol_exporter_send_failed_log_records` | Export failed permanently or exhausted retries. A temporary retry can fill the queue without incrementing this counter. |

Avoid summing failures or subtracting sends from accepts to count lost calls. The [OTLP response](https://opentelemetry.io/docs/specs/otlp/) and retry behavior matter. The sample uses memory, with a five-minute retry budget per export. Restarts, overflow and permanent refusals can lose records. A successful retry may duplicate one. Check the receiving system against known events. These metrics cannot detect losses before the Collector or prove a durable, complete audit history. To stop monitoring, remove the scrape job and reload Prometheus, then drain and restart the Collector with the original two files. The application and tool log settings stay unchanged.

### Look up an employee and application

If your destination exports OTLP/HTTP JSON batches, try this `jq` example on a bounded export from one installation. Each row in `events.jsonl` holds one unmodified OTLP request. These IDs are synthetic. The example matches the employee's denied request, excluding the owner using the same client and the same employee using a second client. The sample Collector sends HTTP requests and does not create this file.

```sh
jq --arg user '0000000a-0000-0000-0000-000000000002' --arg client 'oauth-a-shared' '
  .resourceLogs[]
  | select(any(.resource.attributes[];
      .key == "service.name" and .value.stringValue == "korat-cloud"))
  | .scopeLogs[] | select(.scope.name == "Korat.Cloud.SpaceMcp")
  | .logRecords[] | select(.eventName == "korat.space_mcp.tool.call")
  | (.attributes | map({key, value: .value.stringValue}) | from_entries) as $fields
  | select($fields["korat.caller.user.id"] == $user and $fields["korat.application.id"] == $client)
  | {timeUnixNano, traceId, outcome: $fields["korat.outcome"], reason: $fields["korat.reason"],
     space: $fields["korat.space.id"], server: $fields["mcp.server.id"], tool: $fields["mcp.tool.id"]}
' events.jsonl
```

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
check builds opt-in fixtures in the auth test project and verifies the provider
and dispatcher tests ran without skips. It compares the
unfiltered OTLP log signal with the output of the overlay at two independent
loopback receivers. It checks the nine fields, trace context, a sampled-out
denial, two registrations, overlapping IDs and both single-switch controls.
The extra unfiltered pipeline exists only in this synthetic test. A separate
Collector run checks that other services, scopes, events and extra fields
stay out of the destination.

A second pair of independent Collectors runs the [delivery check](#monitor-delivery-to-the-log-store).
Only this test adds a loopback HTTP input, shorter retries and a four-record
queue with one consumer. Each side receives three synthetic .NET outcomes
over gRPC and one generated HTTP record. One destination returns 503 until
Prometheus observes a full queue and a further input is refused. The other
side keeps delivering. After recovery the check compares every test ID,
then verifies a separate permanent 400 rejection at the destination.
The two test targets share a temporary Prometheus to exercise the labels.
This bounded test measures delivery behavior under those settings, without
estimating production capacity or testing tenant separation in one process.

It then runs the delivery reporter in three processes, on temporary loopback ports, with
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
All reporters skip themselves outside the test harness if a previous opt-in
build is reused with `dotnet test --no-build`.

## Collector and log integration

- **Prometheus.** Configure the collector's OTLP receiver and Prometheus exporter, then scrape the exporter's endpoint with Prometheus. Use the exported instrument names shown by your collector. The exporter can translate dots, counter suffixes, and units according to its naming configuration. Aggregate replicas by `korat_outcome` for call counts and durations. [Prometheus exporter configuration](https://github.com/open-telemetry/opentelemetry-collector-contrib/tree/main/exporter/prometheusexporter)
- **Grafana.** Query the Prometheus data source for dashboards or alerts and send the trace pipeline to Tempo with an OTLP exporter. Use Grafana Explore to inspect the completion span and, where available, follow trace-to-logs links. [Grafana telemetry pipelines](https://grafana.com/docs/grafana-cloud/send-data/alloy/collect/opentelemetry-to-lgtm-stack/), [Tempo trace-to-logs configuration](https://grafana.com/docs/grafana/latest/datasources/tempo/configure-tempo-data-source/configure-trace-to-logs/)
- **Azure Monitor.** Forward the collector's metrics and traces using Azure Monitor's OTLP ingestion instructions for a configured Application Insights resource and managed workspace. Map the workspace and region in the collector, then query metrics in the Azure Monitor workspace and find individual spans in Application Insights. [Azure Monitor OTLP ingestion](https://learn.microsoft.com/azure/azure-monitor/containers/opentelemetry-protocol-ingestion)
- **Log integration.** Use the [dedicated OTLP log profile](#optional-tool-outcome-logs). For installations already using [Grafana Alloy span logging](https://grafana.com/docs/tempo/latest/set-up-for-tracing/instrument-send/set-up-collector/grafana-alloy/automatic-logging/), select one source per event. Span conversion depends on trace sampling.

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

The completion signal covers authenticated, successfully parsed Space-MCP `tools/call` requests that pass the transport header checks. It includes missing or mismatched sessions, route and grant outcomes, backend outcomes, and failures retrieving the binding or dispatching.

For a buffered reply, duration includes the HTTP write and ends before the separate receipt wait. An interrupted write produces no completion record. A withheld member reply produces `grant_unavailable` with unknown route IDs even if the tool completed. Consult the [employee response counter](#buffered-employee-responses) for the separate dispatch result.

The signal does not classify rate limiting, authentication or transport rejection before body parsing, malformed request bodies, JSON-RPC notifications, discovery, prompts, resources, or direct CLI relay calls. It describes the result returned by the Space boundary and cannot prove whether an upstream operation ran after a timeout.
