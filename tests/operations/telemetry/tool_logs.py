"""Inspect the raw .NET log signal and the records an operator receives over OTLP/HTTP."""

import contextlib
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
import re
import threading


class Handler(BaseHTTPRequestHandler):
    def do_POST(self):
        length = int(self.headers.get("Content-Length", "0"))
        if (self.path not in self.server.batches or self.headers.get_content_type() != "application/json"
                or not 0 < length <= 1024 * 1024):
            self.server.invalid = True
            self.send_error(400)
            return
        body = self.rfile.read(length)
        failure = self.server.failure if self.path == "/v1/logs" else None
        if failure == 503:
            self.server.rejected[503].append(body)
            status, response = 503, b'{"code":14,"message":"temporarily unavailable"}'
        elif failure == 400:
            self.server.rejected[400].append(body)
            status, response = 400, b'{"code":3,"message":"invalid record"}'
        else:
            self.server.batches[self.path].append(body)
            status, response = 200, b"{}"
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(response)))
        self.end_headers()
        self.wfile.write(response)

    def log_message(self, *args):
        pass


@contextlib.contextmanager
def receiver():
    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        server.address = f"127.0.0.1:{server.server_port}"
        server.batches = {"/source": [], "/v1/logs": []}
        server.failure = None
        server.rejected = {503: [], 400: []}
        server.invalid = False
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield server
        finally:
            server.shutdown()
            worker.join()


def source_config(folder, sink):
    # Test-only tap before filtering. A Collector filter must not hide accidental
    # export of other application logs, scopes or data from the private provider.
    path = folder / "source.yaml"
    path.write_text(f"""exporters:
  otlp_http/source:
    logs_endpoint: http://{sink.address}/source
    encoding: json
    compression: none
service:
  pipelines:
    logs/source:
      receivers: [otlp]
      exporters: [otlp_http/source]
""")
    return path


def attributes(node):
    pairs = node["attributes"]
    assert all(set(pair["value"]) == {"stringValue"} for pair in pairs)
    result = {pair["key"]: pair["value"]["stringValue"] for pair in pairs}
    assert len(result) == len(pairs), "Duplicate log field"
    return result


def records(batches):
    for batch in batches:
        data = json.loads(batch)
        assert "PRIVATE_INPUT" not in json.dumps(data), "Unexpected private marker in OTLP log"
        for resource in data["resourceLogs"]:
            assert attributes(resource["resource"]) == {"service.name": "korat-cloud"}
            for group in resource["scopeLogs"]:
                assert group["scope"]["name"] == "Korat.Cloud.SpaceMcp"
                assert not group["scope"].get("attributes")
                yield from group["logRecords"]


def field(key, value):
    return {"key": key, "value": {"stringValue": value}}


def log_resource(record, service="korat-cloud", scope="Korat.Cloud.SpaceMcp", extra_fields=()):
    return {
        "resource": {"attributes": [field("service.name", service), *extra_fields]},
        "scopeLogs": [{
            "scope": {"name": scope, "attributes": list(extra_fields)},
            "logRecords": [record],
        }],
    }


def filter_examples():
    """One matching and four unrelated records, each carrying unlisted fields."""

    def example(service="korat-cloud", scope="Korat.Cloud.SpaceMcp",
                name="korat.space_mcp.tool.call", body="korat.space_mcp.tool.call"):
        extra = field("private.extra", "PRIVATE_INPUT")
        return log_resource({"eventName": name, "body": {"stringValue": body},
                             "attributes": [field("korat.outcome", "failed"), extra]},
                            service, scope, extra_fields=(extra,))

    return json.dumps({"resourceLogs": [
        example(), example(service="other"), example(scope="other"), example(name="other"), example(body="other"),
    ]}).encode()


def pressure_id(role, sequence):
    if role not in ("a", "b") or not 1 <= sequence <= 1000:
        raise ValueError("Expected role a or b and sequence 1..1000")
    # The .NET reporter uses a leading zero for trace IDs.
    return f"f000000{role}{sequence:024x}"


def pressure_payload(role, sequence):
    record = {
        "eventName": "korat.space_mcp.tool.call",
        "body": {"stringValue": "korat.space_mcp.tool.call"},
        "timeUnixNano": str(1_700_000_000_000_000_000 + sequence),
        "severityNumber": 9,
        "traceId": pressure_id(role, sequence),
        "spanId": f"{role}{sequence:015x}",
        "flags": 1,
        "attributes": [field("korat.outcome", "succeeded"), field("korat.reason", "completed")],
    }
    return json.dumps({"resourceLogs": [log_resource(record)]}).encode()


def verify_logs(role, sink):
    assert not sink.invalid, "Invalid OTLP/HTTP request"
    expected = {}
    tool = "3316348dbadfb7b11c7c2ea235949419e23f9fa898ad2c198f999617912a9925"
    # The owner and employee share a registration. The same employee then uses another one.
    for seq, (user, consumer, client, outcome, reason) in enumerate((
        (1, "owner", "shared", "succeeded", "completed"),
        (2, "member_1", "shared", "denied", "grant_unavailable"),
        (2, "member_2", "member-2", "failed", "backend_error"),
    ), start=1):
        expected[f"0000000{role}{seq:024x}"] = {
            "korat.outcome": outcome, "korat.reason": reason, "korat.space.id": "sp_log_overlap",
            "korat.caller.user.id": f"0000000{role}-0000-0000-0000-{user:012d}",
            "korat.caller.consumer.id": "cagg_log_" + consumer,
            "korat.application.id": f"oauth-{role}-{client}", "korat.upstream.identity": "unknown",
            "mcp.server.id": "unknown" if outcome == "denied" else "srv_log_overlap",
            "mcp.tool.id": "unknown" if outcome == "denied" else tool,
        }

    for path, batches in sink.batches.items():
        seen = set()
        for record in records(batches):
            trace = record["traceId"]
            assert trace in expected and trace not in seen, f"{role} {path}: extra or duplicate event"
            seen.add(trace)
            assert record["eventName"] == "korat.space_mcp.tool.call"
            assert record["body"] == {"stringValue": "korat.space_mcp.tool.call"}
            assert int(record["timeUnixNano"]) > 0
            assert re.fullmatch("[0-9a-f]{16}", record["spanId"]) and int(record["spanId"], 16)
            assert record.get("flags", 0) & 1 == (expected[trace]["korat.outcome"] != "denied")
            assert attributes(record) == expected[trace], f"{role} {path}: wrong fields or attribution"
        assert seen == expected.keys(), f"{role} {path}: missing event"
