"""Verify Prometheus samples and the dashboard expressions against Reporter.cs."""

import json
import math
from collections import Counter
from pathlib import Path


DASHBOARD = Path(__file__).resolve().parents[3] / "operations/telemetry/member-delivery.json"
LEGACY = "korat_mcp_tool_calls_total"
RESPONSES = "korat_space_mcp_member_tool_responses_total"
CALLS = "korat_space_mcp_tool_calls_total"
DURATION = "korat_space_mcp_tool_duration_seconds"
DURATION_COUNT = DURATION + "_count"
DURATION_SUM = DURATION + "_sum"
DURATION_BUCKET = DURATION + "_bucket"

RESPONSE_LABELS = ("korat_response", "korat_dispatch_reason")
OUTCOME_LABELS = ("korat_outcome",)
RESPONSE_GROUPS = (
    ("write_returned_confirmed", "completed"),
    ("withheld", "completed"),
    ("write_returned_confirmation_unknown", "completed"),
    ("write_returned_confirmed", "backend_error"),
)
INTERRUPTED = ("write_interrupted", "completed")
OUTCOME_MULTIPLIERS = {"succeeded": 2, "denied": 1, "failed": 1}

METRIC_DIMENSIONS = {
    LEGACY: (),
    RESPONSES: RESPONSE_LABELS,
    CALLS: OUTCOME_LABELS,
    DURATION_COUNT: OUTCOME_LABELS,
    DURATION_SUM: OUTCOME_LABELS,
    DURATION_BUCKET: OUTCOME_LABELS + ("le",),
}

SCRAPE_METRICS = {
    "up", "scrape_duration_seconds", "scrape_samples_scraped",
    "scrape_samples_post_metric_relabeling", "scrape_series_added",
}


def check_canary(labels, context):
    assert all("MONITOR_TEST_PRIVATE_" not in part
               for pair in labels.items() for part in pair), f"{context}: private canary in labels"


def index_samples(rows, dimensions, context, fixed=None):
    """Collect a vector by its expected dimensions, rejecting duplicate or extra series."""
    fixed = fixed or {}
    expected_labels = set(dimensions) | fixed.keys()
    result = {}
    for row in rows:
        labels = row["metric"]
        check_canary(labels, context)
        assert labels.keys() == expected_labels, (
            f"{context}: unexpected label set (expected {sorted(expected_labels)}, "
            f"found {sorted(labels)})"
        )
        assert all(labels[key] == value for key, value in fixed.items()), (
            f"{context}: unexpected fixed label value"
        )
        key = tuple(labels[name] for name in dimensions)
        assert key not in result, f"{context}: duplicate series"
        try:
            value = float(row["value"][1])
        except (IndexError, TypeError, ValueError):
            raise AssertionError(f"{context}: invalid sample value") from None
        assert math.isfinite(value) and value >= 0, f"{context}: expected a finite nonnegative value"
        result[key] = value
    return result


def expect_keys(actual, expected, context):
    assert actual.keys() == expected.keys(), (
        f"{context}: expected {len(expected)} series, found {len(actual)} "
        f"({len(expected.keys() - actual.keys())} missing, {len(actual.keys() - expected.keys())} extra)"
    )


def expect_values(actual, expected, context):
    expect_keys(actual, expected, context)
    for key, value in expected.items():
        assert actual[key] == value, f"{context}: expected {value}, got {actual[key]}"


def raw_metrics(query, dimensions_by_metric=METRIC_DIMENSIONS, deployment=None):
    grouped = {}
    scrape_instances = set()
    selector = 'job="korat-hub"'
    scope = {}
    if deployment:
        selector += f',korat_deployment="{deployment}"'
        scope["korat_deployment"] = deployment
    for row in query("{" + selector + "}"):
        labels = row["metric"]
        check_canary(labels, "raw metrics")
        scrape_instances.add(labels.get("instance"))
        if labels["__name__"] in SCRAPE_METRICS:
            assert labels.keys() == {"__name__", "instance", "job", *scope}, "unexpected scrape labels"
            continue
        grouped.setdefault(labels["__name__"], []).append(row)

    expect_keys(grouped, dimensions_by_metric, "raw metrics")
    assert len(scrape_instances) == 1 and None not in scrape_instances and "" not in scrape_instances, (
        "raw metrics: expected one scrape instance"
    )
    scrape_instance = next(iter(scrape_instances))
    metrics = {}
    for name, dimensions in dimensions_by_metric.items():
        metrics[name] = index_samples(
            grouped[name], ("exported_instance",) + dimensions, name,
            {"__name__": name, "job": "korat-hub", "instance": scrape_instance, "exported_job": "korat-cloud", **scope},
        )
    return metrics


def identify_replicas(legacy, totals):
    assert len(set(totals.values())) == len(totals), "Each reporter needs a distinct reference count"
    assert sorted(legacy.values()) == sorted(totals.values()), (
        f"{LEGACY}: expected distinct replica counts {sorted(totals.values())}, "
        f"got {sorted(legacy.values())}"
    )
    ids_by_count = {value: key[0] for key, value in legacy.items()}
    assert all(ids_by_count.values()), f"{LEGACY}: empty exported_instance"
    return {role: ids_by_count[total] for role, total in totals.items()}


def verify_histogram(metrics, completions):
    expect_values(metrics[DURATION_COUNT], completions, DURATION_COUNT)
    expect_keys(metrics[DURATION_SUM], completions, DURATION_SUM)

    grouped = {}
    for (instance, outcome, bound), value in metrics[DURATION_BUCKET].items():
        try:
            limit = float(bound)
        except ValueError:
            raise AssertionError(f"{DURATION_BUCKET}: invalid bucket boundary") from None
        assert (math.isfinite(limit) and limit >= 0) or bound == "+Inf", (
            f"{DURATION_BUCKET}: invalid bucket boundary"
        )
        buckets = grouped.setdefault((instance, outcome), {})
        assert limit not in buckets, f"{DURATION_BUCKET}: duplicate numeric bucket boundary"
        assert value.is_integer(), f"{DURATION_BUCKET}: expected an integer bucket count"
        buckets[limit] = value

    expect_keys(grouped, completions, DURATION_BUCKET)
    expected_bounds = None
    for key, count in completions.items():
        buckets = grouped[key]
        bounds = sorted(buckets)
        assert len(bounds) >= 2 and buckets.get(math.inf) == count, (
            f"{DURATION_BUCKET}: missing finite bucket or incorrect +Inf count"
        )
        assert all(buckets[lower] <= buckets[upper] for lower, upper in zip(bounds, bounds[1:])), (
            f"{DURATION_BUCKET}: non-monotonic bucket counts"
        )
        if expected_bounds is None:
            expected_bounds = bounds
        assert bounds == expected_bounds, f"{DURATION_BUCKET}: inconsistent histogram boundaries"


def dashboard_vectors(query):
    """Use the installed dashboard expressions, so changes to them affect the smoke test."""
    panels = json.loads(DASHBOARD.read_text(encoding="utf-8"))["panels"]
    assert sorted(panel["id"] for panel in panels) == [1, 2, 3, 4, 5], "dashboard: unexpected panels"
    vectors = {}
    for panel in panels:
        targets = panel["targets"]
        assert len(targets) == 1, f"dashboard panel {panel['id']}: expected one target"
        vectors[panel["id"]] = query(targets[0]["expr"])
    return vectors


def combine_increases(query, name, dimensions):
    # Read each process separately. Summing in Python checks the panel aggregation
    # without assuming that a ten-minute extrapolation equals a raw event count.
    totals = Counter()
    for row in query(f'increase({name}{{job="korat-hub"}}[10m])'):
        group = tuple(row["metric"][key] for key in dimensions)
        totals[group] += float(row["value"][1])
    return totals


def expected_mean(query):
    seconds = combine_increases(query, DURATION_SUM, OUTCOME_LABELS)
    calls = combine_increases(query, DURATION_COUNT, OUTCOME_LABELS)
    expect_keys(seconds, calls, "duration series")
    assert all(n > 0 for n in calls.values()), "no new duration samples"
    return {key: seconds[key] / n for key, n in calls.items()}


def verify_dashboard(query, phase, member_counts):
    panels = dashboard_vectors(query)
    expect_values(index_samples(panels[1], (), "panel 1"), {(): 1}, "panel 1")

    snapshot = Counter()
    for (_, response, reason), count in member_counts.items():
        snapshot[(response, reason)] += count
    expect_values(index_samples(panels[2], RESPONSE_LABELS, "panel 2"), snapshot, "panel 2")
    if phase == "baseline":
        return

    member_changes = index_samples(panels[3], RESPONSE_LABELS, "panel 3")
    expect_keys(member_changes, snapshot, "panel 3")
    increases = combine_increases(query, RESPONSES, RESPONSE_LABELS)
    expect_keys(member_changes, increases, "panel 3 reference")
    for group, change in member_changes.items():
        assert math.isclose(change, increases[group]), f"panel 3: wrong increase for {group}"
        if group == INTERRUPTED:
            # This series first appeared with value 1. Subsequent scrapes expose
            # the same value, so increase cannot observe that first occurrence.
            assert change == 0, "panel 3: new interruption series should have zero estimated increase"
        else:
            assert change > 0, f"panel 3: missing estimated increase for {group}"

    for panel_id, expected in ((4, combine_increases(query, CALLS, OUTCOME_LABELS)),
                               (5, expected_mean(query))):
        values = index_samples(panels[panel_id], OUTCOME_LABELS, f"panel {panel_id}")
        expect_keys(values, {(k,): None for k in OUTCOME_MULTIPLIERS}, f"panel {panel_id}")
        expect_keys(values, expected, f"panel {panel_id} reference")
        for key, value in values.items():
            assert math.isclose(value, expected[key]), f"panel {panel_id}: wrong {key} value"
            assert value > 0, f"panel {panel_id}: expected positive value for {key}"


def verify(query, phase, previous=None):
    """Verify a stable baseline, changed batch, or repeated cumulative report."""
    assert phase in ("baseline", "changed", "repeat"), f"Unknown reporter phase: {phase}"
    totals = {"a": 2, "b": 7, "off": 11} if phase == "baseline" else {"a": 5, "b": 13, "off": 24}

    metrics = raw_metrics(query)
    replicas = identify_replicas(metrics[LEGACY], totals)
    if previous is not None:
        assert replicas == previous, "Reporter identity changed between phases"

    member_counts = {
        (replicas[role], *group): totals[role]
        for role in ("a", "b")
        for group in RESPONSE_GROUPS
    }
    if phase != "baseline":
        member_counts[(replicas["b"], *INTERRUPTED)] = 1
    expect_values(metrics[RESPONSES], member_counts, RESPONSES)

    completions = {
        (replicas[role], outcome): totals[role] * multiplier
        for role in ("a", "b")
        for outcome, multiplier in OUTCOME_MULTIPLIERS.items()
    }
    expect_values(metrics[CALLS], completions, CALLS)
    verify_histogram(metrics, completions)
    for (replica, outcome), count in completions.items():
        # The clock only adds elapsed time to our synthetic 100/250 ms offsets.
        minimum = 0.1 if replica == replicas["a"] else 0.25
        assert metrics[DURATION_SUM][replica, outcome] >= count * (minimum - 1e-6), (
            f"{DURATION_SUM}: missing synthetic duration for {outcome}"
        )

    verify_dashboard(query, phase, member_counts)
    return replicas
