"""End-to-end checks for the optional versioned latency stream and Grafana query."""
import json
import math
import subprocess
from collections import defaultdict
from pathlib import Path

from samples import (
    CALLS, DURATION_BUCKET, DURATION_COUNT, DURATION_SUM, LEGACY,
    METRIC_DIMENSIONS, OUTCOME_LABELS, RESPONSES, expect_keys, expect_values,
    identify_replicas, index_samples, raw_metrics,
)

DASHBOARD = Path(__file__).resolve().parents[3] / "operations/telemetry/tool-latency.json"
LATENCY = "korat_space_mcp_tool_latency_v1_seconds"
DIMENSIONS = {key: value for key, value in METRIC_DIMENSIONS.items() if key != RESPONSES}
DIMENSIONS.update({LATENCY + "_count": OUTCOME_LABELS, LATENCY + "_sum": OUTCOME_LABELS,
                   LATENCY + "_bucket": (*OUTCOME_LABELS, "le")})

# Independent of the view definition. Never change the bounds of an existing stream.
V1 = (0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.125, 0.15, 0.2, 0.25, 0.275, 0.3,
      0.4, 0.5, 0.75, 1, 1.5, 2, 3, 5, 10, 15, 30, 60, math.inf)
ORIGINAL = (0, 5, 10, 25, 50, 75, 100, 250, 500, 750, 1000, 2500, 5000, 7500, 10000, math.inf)
BATCHES = {"a": (2, 3), "b": (7, 6), "off": (23, 3), "other": (2, 3),
           "replacement": (17, 4), "legacy": (11, 3)}
OUTCOMES = ("succeeded", "failed", "denied")


def verify_panel_gaps(tmp, promtool, env):
    """A partial reporter must not change the estimate from a healthy peer."""
    expr = json.loads(DASHBOARD.read_bytes())["panels"][0]["targets"][0]["expr"]

    def reporter(name, *, omit=(), legacy=100, infinite=100):
        labels = (f'job="korat-hub",korat_deployment="primary",instance="collector",'
                  f'exported_job="korat-cloud",exported_instance="{name}",korat_outcome="succeeded"')
        rows = []

        def add(metric, rate, le=None):
            dimensions = labels if le is None else labels + f',le="{le}"'
            rows.append({"series": metric + "{" + dimensions + "}", "values": f"{rate * 3}+{rate}x10"})

        if "original" not in omit:
            add(DURATION_COUNT, legacy)
        if "count" not in omit:
            add(LATENCY + "_count", 100)
        # All samples are at 200 ms. The 150–200 ms interval gives 197.5 ms.
        for bound in V1:
            if bound not in omit:
                if math.isinf(bound):
                    add(LATENCY + "_bucket", infinite, "+Inf")
                else:
                    add(LATENCY + "_bucket", 100 if bound >= 0.2 else 0, str(bound))
        return rows

    healthy = reporter("a")
    # A rate can still be computed after a series has stopped. Keep past
    # observations from a retired process only when the whole histogram agrees.
    partial, retired = reporter("b"), reporter("b")
    for row in partial:
        if 'le="0.2"' in row["series"]:
            row["values"] = "300 400 500 stale _ _ _ _ _ _ _"
    for row in retired:
        prefix = "0 0 0" if row["values"].startswith("0+") else "300 400 500"
        row["values"] = prefix + " stale _ _ _ _ _ _ _"
    # The expected buckets can all match even when an extra, short-lived
    # series also contributes to histogram_quantile.
    extra = next(row for row in partial if 'le="0.2"' in row["series"])
    unexpected = {**extra, "series": extra["series"].replace('le="0.2"', 'le="0.19"')}
    cases = {
        "complete": healthy + reporter("b"),
        "retired": healthy + retired,
        "one bucket ends early": healthy + partial,
        "additional short-lived bucket": healthy + reporter("b") + [unexpected],
        "missing finite bucket": healthy + reporter("b", omit=(0.2,)),
        "missing both counts": healthy + reporter("b", omit=("count", "original")),
        "missing original": healthy + reporter("b", omit=("original",)),
        "inconsistent infinite bucket": healthy + reporter("b", infinite=101),
        "opposite count errors": reporter("a", legacy=99) + reporter("b", legacy=101),
    }
    expected = [{"labels": '{korat_outcome="succeeded"}', "value": 0.1975}]
    tests = [{"name": name, "interval": "1m", "input_series": series, "promql_expr_test": [{
        "expr": expr, "eval_time": "10m", "exp_samples": expected if name in ("complete", "retired") else [],
    }]} for name, series in cases.items()]
    rules = tmp / "panel-tests.yml"
    rules.write_text(json.dumps({"evaluation_interval": "1m", "fuzzy_compare": True, "tests": tests}))
    subprocess.run([promtool, "test", "rules", rules], check=True, env=env)


def observations(folder, phase, count):
    """Read the actual .NET MeterListener observations before OTLP aggregation."""
    rows = json.loads((folder / (phase + ".json")).read_text())
    result = defaultdict(list)
    for row in rows:
        assert row.keys() == {"outcome", "seconds"} and row["outcome"] in OUTCOMES
        seconds = row["seconds"]
        assert math.isfinite(seconds) and seconds > 0
        result[row["outcome"]].append(seconds)
    if folder.name == "off":
        assert not rows, "The latency flag alone must not activate tool measurements"
    else:
        slow = folder.name in ("b", "replacement")
        # Reject a run if the injected distribution was lost to scheduling delays.
        limits = {"succeeded": (0.26, 0.275) if slow else (0.11, 0.125),
                  "failed": (2.5, 3) if slow else (1.25, 1.5), "denied": (70, math.inf)}
        for outcome, (minimum, maximum) in limits.items():
            actual = result[outcome]
            assert len(actual) == count and min(actual) >= minimum - 1e-6 and max(actual) <= maximum, (
                f"{folder.name} {phase} {outcome}: wrong count or latency outside fixture interval")
    return result


def histogram(metrics, samples, count, total, bucket, bounds):
    expect_values(metrics[count], {key: len(values) for key, values in samples.items()}, count)
    expect_keys(metrics[total], samples, total)
    for key, values in samples.items():
        assert math.isclose(metrics[total][key], math.fsum(values)), f"{total}: wrong duration sum"
    cumulative = {(instance, outcome, bound): sum(v <= bound for v in values)
                  for (instance, outcome), values in samples.items() for bound in bounds}
    rows = metrics[bucket]
    converted = {(instance, outcome, float(le)): n for (instance, outcome, le), n in rows.items()}
    assert len(converted) == len(rows), f"{bucket}: duplicate numeric bound"
    expect_values(converted, cumulative, bucket)


def expected_p95(weighted):
    """Find the raw weighted quantile and interpolate inside its single finite bucket."""
    target = 0.95 * math.fsum(weight for _, weight in weighted)
    cumulative = 0
    for actual, weight in sorted(weighted):
        cumulative += weight
        if cumulative >= target:
            break
    upper = next(bound for bound in V1 if actual <= bound)
    if not math.isfinite(upper):
        return None
    lower = max([0] + [bound for bound in V1 if bound < upper])
    preceding = math.fsum(w for v, w in weighted if v <= lower)
    inside = math.fsum(w for v, w in weighted if lower < v <= upper)
    estimate = lower + (upper - lower) * (target - preceding) / inside
    assert lower < actual <= upper and abs(actual - estimate) <= upper - lower
    return estimate, actual, lower, upper


def check_deployment(query, deployment, totals, batches, previous):
    metrics = raw_metrics(query, DIMENSIONS, deployment)
    ids = identify_replicas(metrics[LEGACY], totals)
    assert all(ids[role] == instance for role, instance in previous.items()), "Process identity changed"
    all_samples = {(ids[role], outcome): values + changed.get(outcome, [])
                   for role in totals for baseline, changed in [batches[role]]
                   for outcome, values in baseline.items()}
    precise = {k: v for k, v in all_samples.items() if k[0] != ids.get("legacy")}
    expect_values(metrics[CALLS], {k: len(v) for k, v in all_samples.items()}, CALLS)
    histogram(metrics, all_samples, DURATION_COUNT, DURATION_SUM, DURATION_BUCKET, ORIGINAL)
    histogram(metrics, precise, LATENCY + "_count", LATENCY + "_sum", LATENCY + "_bucket", V1)

    # Reference from the separate call counter, before summing across processes.
    # Rate extrapolation can differ by process, especially across a restart.
    selector = f'job="korat-hub",korat_deployment="{deployment}"'
    rates = index_samples(query("rate(" + CALLS + "{" + selector + "}[10m])"),
                          ("exported_instance", "korat_outcome", "instance"), "reference rates",
                          {"job": "korat-hub", "korat_deployment": deployment, "exported_job": "korat-cloud"})
    by_process = {(replica, outcome): value for (replica, outcome, _), value in rates.items()}
    expect_keys(by_process, all_samples, "per-process rates")
    groups = defaultdict(list)
    partial = set()
    for role, instance in ids.items():
        if role == "off":
            continue
        for outcome in OUTCOMES:
            values = batches[role][1].get(outcome, [])
            rate = by_process[instance, outcome]
            assert (rate > 0) == bool(values), f"{role}: unexpected rate for {outcome}"
            if values:
                if role == "legacy":
                    partial.add(outcome)
                groups[outcome].extend((value, rate / len(values)) for value in values)

    panel, = json.loads(DASHBOARD.read_text())["panels"]
    target, = panel["targets"]
    assert panel["fieldConfig"]["defaults"]["unit"] == "s"
    assert panel["fieldConfig"]["defaults"]["custom"]["spanNulls"] is False
    expr = target["expr"].replace('korat_deployment="primary"', f'korat_deployment="{deployment}"')
    actual = index_samples(query(expr), OUTCOME_LABELS, "latency panel")
    expected = {}
    for outcome, weighted in groups.items():
        if outcome in partial:
            continue
        reference = expected_p95(weighted)
        if reference is not None:
            estimate, empirical, lower, upper = reference
            expected[(outcome,)] = estimate
            observed = actual.get((outcome,), math.nan)
            assert math.isclose(observed, estimate, rel_tol=1e-8), (
                f"{deployment} {outcome}: expected {estimate}, got {observed}")
            assert abs(observed - empirical) <= upper - lower
    expect_keys(actual, expected, f"{deployment} p95 including quiet and overflow groups")
    print(f"{deployment}: {len(precise) * (len(V1) + 2)} v1 series, "
          f"p95 seconds { {k[0]: round(v, 6) for k, v in actual.items()} }", flush=True)
    return ids


def verify_latency(tmp, report, sample, finish):
    batches, totals, identities = {}, {}, {"primary": {}, "secondary": {}}
    # Finish the original processes before launching a real replacement. The
    # collector retains old counters. The replacement must use a fresh identity.
    for roles in (("a", "b", "off", "other"), ("replacement",), ("legacy",)):
        report(roles)
        for phase in ("baseline", "changed", "repeat"):
            query = sample(roles, phase)
            print(f"Latency {roles[0]} {phase}", flush=True)
            for role in roles:
                initial, delta = BATCHES[role]
                if phase == "baseline":
                    batches[role] = (observations(tmp / role, phase, initial), {})
                    totals[role] = initial
                elif phase == "changed":
                    batches[role] = (batches[role][0], observations(tmp / role, phase, delta))
                    totals[role] += delta
            for deployment in identities:
                scope = {k: v for k, v in totals.items() if (k == "other") == (deployment == "secondary")}
                identities[deployment] = check_deployment(query, deployment, scope, batches, identities[deployment])
            assert set(identities["primary"].values()).isdisjoint(identities["secondary"].values())
        finish(roles)
    print("Latency: two deployments, restart, overflow and partial coverage checked.", flush=True)
