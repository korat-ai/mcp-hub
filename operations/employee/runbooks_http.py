"""Temporary, read-only Streamable HTTP fixture for the native Codex check."""

from contextlib import contextmanager
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, HTTPServer
import json
from pathlib import Path
import secrets
from threading import Thread


TOOL = "runbooks__get_runbook"
REQUEST_TAG = "example.test/readCheck"
UNAVAILABLE = "Synthetic runbook unavailable"
_PROTOCOLS = ("2025-03-26", "2025-06-18", "2025-11-25")
_CONTRACT = Path(__file__).resolve().parents[2] / "sdks" / "conformance" / "runbooks-v1.json"


def load_contract():
    return json.loads(_CONTRACT.read_text(encoding="utf-8"))


@dataclass
class _Evidence:
    url: str = field(repr=False)
    port: int
    methods: list[str] = field(default_factory=list)
    call_tags: list[str | None] = field(default_factory=list, repr=False)
    reads: int = 0
    valid: bool = True
    receipt: str | None = field(default=None, repr=False)

    @property
    def calls(self):
        return len(self.call_tags)


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate JSON member")
        result[key] = value
    return result


def _reject_constant(_):
    raise ValueError("Invalid JSON constant")


@contextmanager
def fixture():
    """Serve just the repository's Runbooks example until the context exits."""
    contract = load_contract()
    tool = {**contract["tool"], "name": TOOL}
    document = contract["result"]
    success = {
        "content": [{"type": "text", "text": json.dumps(document)}],
        "structuredContent": document,
    }
    unavailable = {
        "isError": True,
        "content": [{"type": "text", "text": UNAVAILABLE}],
    }
    path = "/mcp/" + secrets.token_urlsafe(24)
    # Codex probes these metadata locations before initializing MCP. An empty
    # 404 is the entire response; this fixture has no authorization metadata.
    resource = "/.well-known/oauth-protected-resource"
    authorization = "/.well-known/oauth-authorization-server"
    openid = "/.well-known/openid-configuration"
    metadata_probes = {
        resource, resource + path, path + resource,
        authorization, authorization + path, openid + path, path + openid,
    }
    # A single sequential server and closed HTTP connections make the two
    # call counters unambiguous, including repeated discovery requests.
    initialized = False
    discovered = False
    protocol = None
    first_call_id = None

    class Handler(BaseHTTPRequestHandler):
        timeout = 3

        def log_message(self, *_):
            pass

        def log_error(self, *_):
            evidence.valid = False

        def send_error(self, code, *_args, **_kwargs):
            self.reject(code)

        def respond(self, status, message=None):
            body = b"" if message is None else json.dumps(message).encode("utf-8")
            self.send_response(status)
            if status == 405:
                self.send_header("Allow", "POST")
            if body:
                self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            if body:
                self.wfile.write(body)

        def reject(self, status):
            evidence.valid = False
            self.respond(status)

        def check_request(self):
            if ("Origin" in self.headers or "Sec-Fetch-Site" in self.headers or
                    self.headers.get_all("Host") != [f"127.0.0.1:{evidence.port}"]):
                self.reject(403)
                return False
            if self.path != self.requestline.split()[1]:
                self.reject(404)
                return False
            return True

        def do_GET(self):
            if not self.check_request():
                return
            if self.path == path:
                self.respond(405)
            elif self.path in metadata_probes:
                self.respond(404)
            else:
                self.reject(404)

        def do_POST(self):
            if not self.check_request():
                return
            if self.path != path:
                self.reject(404)
                return
            if (self.headers.get_content_type() != "application/json" or
                    "Transfer-Encoding" in self.headers or
                    not {"application/json", "text/event-stream"} <= {
                        item.strip() for item in self.headers.get("Accept", "").split(",")
                    }):
                self.reject(400)
                return
            try:
                lengths = self.headers.get_all("Content-Length", [])
                if len(lengths) != 1:
                    raise ValueError("Expected one Content-Length")
                size = int(lengths[0])
                if not 0 < size <= 65536:
                    raise ValueError("Invalid body size")
                body = self.rfile.read(size)
                if len(body) != size:
                    raise ValueError("Incomplete body")
                request = json.loads(body.decode("utf-8"),
                                     object_pairs_hook=unique_object,
                                     parse_constant=_reject_constant)
                self.dispatch(request)
            except (ValueError, OSError, RecursionError):
                self.reject(400)

        def dispatch(self, request):
            nonlocal initialized, discovered, protocol, first_call_id
            if (not isinstance(request, dict) or
                    request.get("jsonrpc") != "2.0" or
                    set(request) - {"jsonrpc", "method", "params", "id"} or
                    not isinstance(request.get("method"), str)):
                self.reject(400)
                return
            method = request["method"]
            params = request.get("params", {})
            if not isinstance(params, dict) or not isinstance(params.get("_meta", {}), dict):
                self.reject(400)
                return
            meta = params.pop("_meta", {})
            request_id = request.get("id")
            notification = method == "notifications/initialized"
            if (notification and "id" in request or
                    not notification and type(request_id) not in (str, int)):
                self.reject(400)
                return

            version = self.headers.get("MCP-Protocol-Version")
            if version is not None and (version not in _PROTOCOLS or
                                        method != "initialize" and protocol is not None and version != protocol):
                self.reject(400)
                return

            if method == "initialize":
                client = params.get("clientInfo")
                if (set(params) != {"protocolVersion", "capabilities", "clientInfo"} or
                        not isinstance(params.get("capabilities"), dict) or
                        not isinstance(client, dict) or
                        not all(isinstance(client.get(key), str) for key in ("name", "version")) or
                        not isinstance(params.get("protocolVersion"), str)):
                    self.reject(400)
                    return
                requested = params["protocolVersion"]
                protocol = requested if requested in _PROTOCOLS else _PROTOCOLS[-1]
                initialized = False
                discovered = False
                result = {
                    "protocolVersion": protocol,
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "synthetic-runbooks", "version": "1"},
                }
            elif method == "notifications/initialized" and protocol and not params:
                initialized = True
                evidence.methods.append(method)
                self.respond(202)
                return
            elif method == "ping" and not params:
                result = {}
            elif method == "tools/list" and initialized and not params:
                discovered = True
                result = {"tools": [tool]}
            elif method == "tools/call" and initialized and discovered and params == {
                "name": TOOL,
                "arguments": contract["arguments"],
            }:
                if evidence.calls >= 2 or (evidence.calls == 1 and first_call_id == request_id):
                    self.reject(400)
                    return
                tag = meta.get(REQUEST_TAG)
                evidence.call_tags.append(tag if isinstance(tag, str) else None)
                if evidence.calls == 1:
                    first_call_id = request_id
                    evidence.reads += 1
                    evidence.receipt = "synthetic-read:" + secrets.token_urlsafe(24)
                    result = {**success, "_meta": {"sourceReceipt": evidence.receipt}}
                else:
                    result = unavailable
            else:
                self.reject(400)
                return

            evidence.methods.append(method)
            self.respond(200, {"jsonrpc": "2.0", "id": request_id, "result": result})

    class FixtureServer(HTTPServer):
        def handle_error(self, *_):
            evidence.valid = False

    with FixtureServer(("127.0.0.1", 0), Handler) as server:
        port = server.server_port
        evidence = _Evidence(f"http://127.0.0.1:{port}{path}", port)
        worker = Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05})
        worker.start()
        try:
            yield evidence
        finally:
            server.shutdown()
            worker.join()
