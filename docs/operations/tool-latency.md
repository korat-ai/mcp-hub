# Optional tool handling percentile

The tool handling latency view estimates p95 per outcome for observations
from session gating through the server handling result. The existing call
counter, duration histogram and call-weighted mean retain their meaning.
HTTP response delivery and receipt confirmation have their own observations.

## Enable the additional histogram

On Cloud, enable the optional histogram alongside the existing completion
signal and configure a customer-managed OTLP collector.

```sh
OTEL_EXPORTER_OTLP_ENDPOINT=http://127.0.0.1:4317
OTEL_EXPORTER_OTLP_PROTOCOL=grpc
Korat__Cloud__SpaceMcp__ExportToolOutcomes=true
Korat__Cloud__SpaceMcp__ExportToolLatency=true
```

The endpoint above is for the local example. Use the endpoint, protocol and
credential handling appropriate to your deployment. Both feature flags must
be enabled and the endpoint set for the optional histogram to be exported.
The optional histogram is off by default.

The additional metric stream is `korat.space_mcp.tool.latency.v1` in seconds. With
the translation configured in the example collector, Prometheus receives
`korat_space_mcp_tool_latency_v1_seconds_bucket`,
`korat_space_mcp_tool_latency_v1_seconds_count` and
`korat_space_mcp_tool_latency_v1_seconds_sum`. It records the same duration
with the same `korat.outcome` dimension as
`korat.space_mcp.tool.duration`. The additional stream has these 24 finite
bucket boundaries in seconds.

```text
0.005  0.01  0.025  0.05  0.075  0.1
0.125  0.15  0.2    0.25  0.275  0.3
0.4    0.5   0.75   1     1.5    2
3      5     10     15    30     60
```

Prometheus also exposes the cumulative `+Inf` bucket. That makes 25
bucket series plus count and sum, for 27 additional series per outcome
and reporting process. The three outcomes (`succeeded`, `denied`,
`failed`) give a maximum of 81 additional series per process. For a
deployment with N simultaneous reporting processes, budget up to 81 × N
additional active histogram series. Historical process identities retained
across restarts and replacement can increase storage cardinality. This is
in addition to all existing metrics.

Hosted metrics operators should review active-series charges, ingestion
limits and retention. Self-managed Prometheus operators should review
scrape volume, storage, memory and query load. The default boundaries are
pilot choices. Check their usefulness against representative call durations
and the operator's budget before enabling the histogram.

## Collect from one deployment

Use a dedicated collector accepting trusted reporters from the deployment
and a dedicated operator Prometheus storage and data source for that
deployment. Preserve distinct process identities from OTLP, exposed by
Prometheus as `exported_instance` with the example collector and
`honor_labels: false`. Verify identity on multiple reporters. The
percentage estimate combines all reporter measurements in the deployment.
Tenant boundaries depend on receiver, storage and data source access
controls. Labels and dashboard filters select data within that scope.

For the local example, use [collector.yaml](../../operations/telemetry/collector.yaml)
with [prometheus-latency.yml](../../operations/telemetry/prometheus-latency.yml)
as the dedicated Prometheus scrape configuration. The latter keeps the
existing dashboard measurements and the new histogram. It adds the static
scrape label `korat_deployment: primary` to the job `korat-hub` on the
deployment's collector target. Match both the job and deployment in every
metric selector in the optional panel. If you change the primary label
value, edit the scrape configuration and all of those selectors together.
Keep other deployments in their own storage and data sources.

Ensure that both histogram families, including all cumulative bucket
series, are scraped from every process that records tool handling duration.
Check actual metric names, boundaries and the process identities before
reading the percentile.

## Rollout and rollback

1. Install the additional scrape configuration and verify the existing
   completion signals and mean. Account for the
   [tool outcome RPC rollout requirements](telemetry.md) when upgrading.
2. Upgrade the reporting processes to the release supporting both
   histograms. Enable the latency flag on the chosen deployment and restart
   the processes to apply it. The existing outcome flag and OTLP export
   must also be enabled. Check the exported v1 boundaries and process
   identities.
3. In Grafana, [import a dashboard](https://grafana.com/docs/grafana/latest/visualizations/dashboards/build-dashboards/import-dashboards/)
   using [tool-latency.json](../../operations/telemetry/tool-latency.json)
   and select the dedicated Prometheus data source. The five panels in
   [member-delivery.json](../../operations/telemetry/member-delivery.json)
   continue to work independently.
4. Allow enough scrapes and traffic to establish matching rates across
   each process for the trailing ten-minute window. Check for missing
   reporters and data gaps before interpreting the graph.

To roll back, disable the latency flag across the deployment, restart or
drain the processes using it, then downgrade. If the target release also
predates the outcome RPC, follow the outcome flag's separate rollback
requirements in [operational telemetry](telemetry.md).

The deployment may contain old and new reporters during either transition.
The legacy and v1 histograms have distinct names to avoid combining
incompatible boundaries. A future change to the v1 boundaries requires a
separately versioned metric stream and corresponding query and scrape
configuration. Retain the old metric until its query windows expire.

## Read the panel

Each plotted point estimates p95 separately for the outcome in the preceding
ten minutes. Prometheus computes rates per original series before summing
cumulative buckets across reporters. This handles observed counter resets
before aggregation. The query only displays an outcome when:

- The combined v1 observation rate is positive.
- Every observed positive legacy or v1 count rate has a matching count
  rate in the other histogram, checked by exact process label sets and
  outcome before aggregation. A missing or unequal rate in either family
  suppresses that outcome, including mismatches that could cancel in
  a fleet-wide sum.
- Each process with a positive count or bucket rate has exactly 25 v1
  bucket rates for that outcome. All 25 buckets need the same number of
  samples as the v1 count in the window. The `+Inf` rate must match the
  count rate. A bucket that stops updating early suppresses the point.
  Retiring an entire process together preserves its contribution while
  matching observations remain in the window. The guard also catches
  bucket traffic left behind when both counts are missing.
- The combined rate in the cumulative 60-second bucket covers at least
  95% of the v1 count rate. The query accepts both `60` and `60.0`
  spellings of the boundary label. When the percentile falls within the
  infinite bucket, Prometheus can return the preceding finite boundary
  (60 seconds). The guard suppresses that misleading estimate.
  At exactly 95% finite coverage, floating-point rounding can also
  suppress a point. For example, 19 calls at 200 ms and one at 70 s per
  minute can give a finite rate just below 95% of the total. Keep this
  conservative gap to avoid displaying a false 60-second value.

Gaps remain visible. No traffic, incomplete coverage during rollout or
rollback, and a p95 that exceeds 60 seconds can all produce a gap.
The guard compares observed sample counts and rates estimated from
scraped counters. Equal sample counts cannot verify that timestamps
match or detect a substituted boundary. Verify the actual boundary values
at rollout. If a reporter is missing entirely from the scrape,
never contributes sufficient samples to estimate a rate, or the collector
fails to receive both instruments, the panel may lack evidence of that
reporter's traffic. Independently inspect deployment health, reporter
coverage and scrape/export health. The panel does not establish
availability or client receipt.

Classic histogram quantiles interpolate within a bucket. Under the
effective observed distribution, if the p95 falls in the 0.2–0.25 s
bucket, the estimate is limited to that 50 ms interval. In the 30–60 s
bucket, the interval spans 30 seconds. The interval above 60 seconds is
unbounded. The true percentile of
individual calls can also be affected by the sample coverage and rate
extrapolation. Sparse observations can make the estimate unstable. Compare
the existing call counts and mean with the percentile and evaluate the
bucket resolution before choosing operational thresholds. The pilot
boundaries define recording resolution and convey no customer SLO.
See [Prometheus histogram functions](https://prometheus.io/docs/prometheus/latest/querying/functions/#histogram_quantile)
and [histogram estimation guidance](https://prometheus.io/docs/practices/histograms/).

## Reproduce on synthetic data

Follow the [existing telemetry reproduction instructions](telemetry.md#reproduce-on-synthetic-data),
including the pinned Collector and Prometheus downloads. The same root-level
`tests/operations/telemetry/check.py` command runs the employee response and
latency fixtures with two temporary deployments. It exercises the metric
streams and panel query against synthetic observations.
