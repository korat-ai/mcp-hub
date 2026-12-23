"""Bounded outage on a dedicated Collector, observed through the operator's scrape job."""

from collections import Counter
import json
import urllib.error
import urllib.request

from tool_logs import pressure_id, pressure_payload, records


def pressure_config(folder, port):
    # Only in this test. One blocked consumer and four records including the
    # in-flight request make saturation independent of the .NET batch size.
    path = folder / "pressure.yaml"
    path.write_text(f"""receivers:
  otlp:
    protocols:
      http:
        endpoint: 127.0.0.1:{port}
exporters:
  otlp_http/tool_logs:
    sending_queue:
      sizer: items
      queue_size: 4
      num_consumers: 1
    retry_on_failure:
      initial_interval: 250ms
      max_interval: 1s
      max_elapsed_time: 2m
""")
    return path


def send(port, role, sequence, *, refused=False):
    # No retry here. Only the Collector can replay a buffered export.
    client = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    request = urllib.request.Request(f"http://127.0.0.1:{port}/v1/logs", data=pressure_payload(role, sequence),
                                     headers={"Content-Type": "application/json"})
    try:
        with client.open(request, timeout=5) as response:
            assert not refused and response.status == 200 and not json.load(response).get("partialSuccess")
    except urllib.error.HTTPError as error:
        with error:
            assert refused and error.code == 503 and json.load(error)["code"] == 14


def snapshot(query, targets):
    # Check everything the job kept, including labels. Counters can be absent
    # before their first increment. Queue gauges and up must always be present.
    states = {"primary": {}, "secondary": {}}
    for row in query('{job="korat-log-delivery"}'):
        labels = row["metric"].copy()
        name = labels.pop("__name__")
        if name.startswith("scrape_"):
            continue
        deployment = labels.pop("korat_deployment")
        assert labels.pop("job") == "korat-log-delivery"
        assert labels.pop("instance") == targets[0 if deployment == "primary" else 1]
        if name == "up":
            assert not labels
            key = name
        elif name.startswith("otelcol_exporter_queue_"):
            assert labels == {"exporter": "otlp_http/tool_logs", "data_type": "logs"}
            key = name.removeprefix("otelcol_exporter_queue_")
            assert key in ("size", "capacity")
        elif name.startswith("otelcol_exporter_"):
            assert labels == {"exporter": "otlp_http/tool_logs"}
            key = name.removeprefix("otelcol_exporter_").removesuffix("_log_records")
            assert key in ("sent", "enqueue_failed", "send_failed")
        else:
            assert labels.keys() == {"receiver", "transport"} and labels["receiver"] == "otlp"
            assert labels["transport"] in ("http", "grpc")
            if name == "otelcol_receiver_accepted_log_records":
                key = labels["transport"]
            else:
                assert name == "otelcol_receiver_refused_log_records"
                key = "refused" if labels["transport"] == "http" else "grpc_refused"
        value = float(row["value"][1])
        if value or key in ("size", "capacity", "up"):
            assert key not in states[deployment]
            states[deployment][key] = value
    return states["primary"], states["secondary"]


def check_records(role, sink, *, final=False):
    def ids(batches):
        return [event["traceId"] for event in records(batches)]

    assert not sink.invalid and not sink.batches["/source"]
    expected = [f"0000000{role}{n:024x}" for n in (1, 2, 3)] + [pressure_id(role, 1)]
    assert Counter(ids(sink.batches["/v1/logs"])) == Counter(expected), f"{role}: wrong records after delivery"
    attempts = ids(sink.rejected[503])
    if role == "a":
        assert len(attempts) >= 2 and set(attempts) == {pressure_id(role, 1)}
    else:
        assert not attempts
    assert ids(sink.rejected[400]) == ([pressure_id(role, 3)] if final and role == "a" else [])
