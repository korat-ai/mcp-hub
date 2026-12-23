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
        self.server.batches[self.path].append(self.rfile.read(length))
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", "2")
        self.end_headers()
        self.wfile.write(b"{}")

    def log_message(self, *args):
        pass


@contextlib.contextmanager
def receiver():
    with HTTPServer(("127.0.0.1", 0), Handler) as server:
        server.address = f"127.0.0.1:{server.server_port}"
        server.batches = {"/source": [], "/v1/logs": []}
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


def filter_examples():
    """One matching and four unrelated records, each carrying unlisted fields."""
    def field(key, value):
        return {"key": key, "value": {"stringValue": value}}

    def example(service="korat-cloud", scope="Korat.Cloud.SpaceMcp",
                name="korat.space_mcp.tool.call", body="korat.space_mcp.tool.call"):
        extra = field("private.extra", "PRIVATE_INPUT")
        return {
            "resource": {"attributes": [field("service.name", service), extra]},
            "scopeLogs": [{
                "scope": {"name": scope, "attributes": [extra]},
                "logRecords": [{"eventName": name, "body": {"stringValue": body},
                                "attributes": [field("korat.outcome", "failed"), extra]}],
            }],
        }

    return json.dumps({"resourceLogs": [
        example(), example(service="other"), example(scope="other"), example(name="other"), example(body="other"),
    ]}).encode()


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
