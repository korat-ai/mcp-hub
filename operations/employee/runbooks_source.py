"""One temporary anonymous HTTP source, on the publisher side of the tool name."""

from contextlib import contextmanager
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import secrets
from threading import Event, Lock, Thread

from runbooks_http import load_contract, unique_object

_HOLD_TIMEOUT = 15
_VERSIONS = ("2025-03-26", "2025-06-18", "2025-11-25")


@dataclass(frozen=True)
class Read:
    # A local ordinal identifies an observed session, never an employee.
    session: int
    ordinal: int
    receipt: str = field(repr=False)


@dataclass
class _Session:
    number: int
    version: str
    initialized: bool = False
    discovered: bool = False
    calls: set = field(default_factory=set, repr=False)


class Source:
    def __init__(self):
        self._lock = Lock()
        self._sessions = {}
        self._reads = []
        self._target = None
        self.held = Event()
        self.release = Event()
        self.closing = Event()
        self.valid = True
        self.contract = load_contract()

    @property
    def reads(self):
        """Accepted reads in order, including a read still awaiting release."""
        with self._lock:
            return self._reads.copy()

    @property
    def initializations(self):
        with self._lock:
            return len(self._sessions)

    def hold_next(self, session):
        """Arm one delay after the driver has checked a baseline reply."""
        with self._lock:
            if (self._target is not None or self.release.is_set() or self.closing.is_set() or not self.valid or
                    type(session) is not int or not any(r.session == session for r in self._reads)):
                raise ValueError("Select an observed session once.")
            self._target = session

    def dispatch(self, msg, headers):
        if (not isinstance(msg, dict) or msg.get("jsonrpc") != "2.0" or
                set(msg) - {"jsonrpc", "id", "method", "params"}):
            raise ValueError
        method = msg.get("method")
        params = msg.get("params", {})
        if not isinstance(params, dict) or not isinstance(params.pop("_meta", {}), dict):
            raise ValueError
        if method == "notifications/initialized":
            if "id" in msg:
                raise ValueError
        elif type(msg.get("id")) not in (int, str):
            raise ValueError

        ids = headers.get_all("Mcp-Session-Id", [])
        versions = headers.get_all("MCP-Protocol-Version", [])
        with self._lock:
            if self.closing.is_set():
                raise ValueError
            if method == "initialize":
                version = params.get("protocolVersion")
                client = params.get("clientInfo")
                if (ids or version not in _VERSIONS or versions not in ([], [version]) or
                        not isinstance(params.get("capabilities"), dict) or not isinstance(client, dict) or
                        not all(isinstance(client.get(k), str) for k in ("name", "version"))):
                    raise ValueError
                sid = secrets.token_urlsafe(24)
                self._sessions[sid] = _Session(len(self._sessions) + 1, version)
                return {"protocolVersion": version, "capabilities": {"tools": {}},
                        "serverInfo": {"name": "synthetic-runbooks", "version": "1"}}, sid

            session = self._sessions.get(ids[0]) if len(ids) == 1 else None
            if session is None or versions != [session.version]:
                raise ValueError
            if method == "notifications/initialized" and not params and not session.initialized:
                session.initialized = True
                return None, None
            if not session.initialized:
                raise ValueError
            if method == "ping" and not params:
                return {}, None
            if method == "tools/list" and not params:
                session.discovered = True
                return {"tools": [self.contract["tool"]]}, None
            if (method != "tools/call" or not session.discovered or msg["id"] in session.calls or
                    params != {"name": "get_runbook", "arguments": self.contract["arguments"]}):
                raise ValueError
            session.calls.add(msg["id"])
            read = Read(session.number, len(session.calls), secrets.token_urlsafe(24))
            self._reads.append(read)
            wait = self._target == read.session and not self.held.is_set()
            if wait:
                self.held.set()

        # Never hold the registry lock while the driver checks the other sessions.
        if (wait and not self.release.wait(_HOLD_TIMEOUT)) or self.closing.is_set():
            raise TimeoutError
        document = self.contract["result"]
        return {"content": [{"type": "text", "text": json.dumps(document)}],
                "structuredContent": document, "_meta": {"sourceReceipt": read.receipt}}, None


@contextmanager
def fixture():
    source = Source()
    path = "/mcp/" + secrets.token_urlsafe(24)
    resource = "/.well-known/oauth-protected-resource"
    authorization = "/.well-known/oauth-authorization-server"
    openid = "/.well-known/openid-configuration"
    probes = {resource, resource + path, path + resource, authorization,
              authorization + path, openid + path, path + openid}

    class Handler(BaseHTTPRequestHandler):
        timeout = 3

        def log_message(self, *_):
            pass

        def send_error(self, code, *_args, **_kwargs):
            source.valid = False
            self.respond(code)

        def respond(self, status, message=None, sid=None):
            body = b"" if message is None else json.dumps(message).encode()
            self.send_response(status)
            if body:
                self.send_header("Content-Type", "application/json")
            if sid:
                self.send_header("Mcp-Session-Id", sid)
            if status == 405:
                self.send_header("Allow", "POST")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            if body:
                self.wfile.write(body)

        def local_request(self):
            if (self.headers.get_all("Host") != [f"127.0.0.1:{source.port}"] or
                    self.path != self.requestline.split()[1] or
                    any(h in self.headers for h in ("Origin", "Sec-Fetch-Site", "Authorization", "X-Runbooks-Reader"))):
                self.send_error(403)
                return False
            return True

        def do_GET(self):
            if self.local_request():
                if self.path == path:
                    self.respond(405)
                elif self.path in probes:
                    self.respond(404)
                else:
                    self.send_error(404)

        def do_DELETE(self):
            if self.local_request():
                if self.path == path:
                    self.respond(405)
                else:
                    self.send_error(404)

        def do_POST(self):
            if not self.local_request():
                return
            if self.path != path:
                self.send_error(404)
                return
            try:
                lengths = self.headers.get_all("Content-Length", [])
                accepted = {v.strip() for line in self.headers.get_all("Accept", []) for v in line.split(",")}
                if (self.headers.get_content_type() != "application/json" or "Transfer-Encoding" in self.headers or
                        not {"application/json", "text/event-stream"} <= accepted or len(lengths) != 1):
                    raise ValueError
                length = int(lengths[0])
                if not 0 < length <= 65536:
                    raise ValueError
                body = self.rfile.read(length)
                if len(body) != length:
                    raise ValueError
                msg = json.loads(body.decode(), object_pairs_hook=unique_object)
                result, sid = source.dispatch(msg, self.headers)
            except TimeoutError:
                self.send_error(503)
            except (ValueError, RecursionError):
                self.send_error(400)
            else:
                if result is None:
                    self.respond(202)
                else:
                    self.respond(200, {"jsonrpc": "2.0", "id": msg["id"], "result": result}, sid)

    class Server(ThreadingHTTPServer):
        daemon_threads = False

        def handle_error(self, *_):
            source.valid = False

    with Server(("127.0.0.1", 0), Handler) as server:
        source.port = server.server_port
        source.url = f"http://127.0.0.1:{source.port}{path}"
        worker = Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05})
        worker.start()
        try:
            yield source
        finally:
            source.closing.set()
            source.release.set()
            server.shutdown()
            worker.join()
