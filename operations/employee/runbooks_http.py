"""Temporary, read-only Streamable HTTP fixture for the native Codex check."""

from collections.abc import Callable
from contextlib import contextmanager, ExitStack
from dataclasses import dataclass, field
from http.server import BaseHTTPRequestHandler, HTTPServer, ThreadingHTTPServer
import json
from pathlib import Path
import secrets
from threading import Event, Lock, Thread


TOOL = "runbooks__get_runbook"
REQUEST_TAG = "example.test/readCheck"
REFUSAL_TAG = "example.test/refusalReceipt"
UNAVAILABLE = "Synthetic runbook unavailable"
_PROTOCOLS = ("2025-03-26", "2025-06-18", "2025-11-25")
_CONTRACT = Path(__file__).resolve().parents[2] / "sdks" / "conformance" / "runbooks-v1.json"
_READER_HEADER = "X-Runbooks-Reader"
_HOLD_TIMEOUT = 15


def load_contract():
    return json.loads(_CONTRACT.read_text(encoding="utf-8"))


@dataclass
class _Evidence:
    url: str = field(repr=False)
    port: int
    methods: list[str] = field(default_factory=list)
    last_empty_title: str | None = field(default=None, repr=False)
    last_visible_title: str | None = field(default=None, repr=False)
    empty_listings: int = 0
    call_tags: list[str | None] = field(default_factory=list, repr=False)
    reads: int = 0
    valid: bool = True
    receipt: str | None = field(default=None, repr=False)
    refusal: str | None = field(default=None, repr=False)
    reader: str | None = None
    first_list_sent: Event = field(default_factory=Event, repr=False, compare=False)

    @property
    def calls(self):
        return len(self.call_tags)


@dataclass
class _ReaderState:
    evidence: _Evidence
    initialized: bool = False
    discovered: bool = False
    protocol: str | None = None
    call_ids: set[str | int] = field(default_factory=set, repr=False)
    listing_title: str | None = None
    lock: Lock = field(default_factory=Lock)
    restored: bool = False


@dataclass
class _Pair:
    anna: _Evidence
    boris: _Evidence
    held: Event
    release: Event
    empty_reply_sent: Event
    unavailable_reply_sent: Event
    restore_anna: Callable[[], _Evidence]
    prepare_restart: Callable[[], None]
    marina: _Evidence | None = None


@dataclass
class _Profiles:
    first: _Evidence
    second: _Evidence
    owner: _Evidence
    show_second: Event = field(default_factory=Event)
    hide_both: Event = field(default_factory=Event)
    withdrawn: dict[str, Event] = field(default_factory=lambda: {"first": Event(), "second": Event()})

    def hide_one(self, reader):
        if reader not in self.withdrawn or self.hide_both.is_set() or any(e.is_set() for e in self.withdrawn.values()):
            raise ValueError("Expected one decision for a reader.")
        self.withdrawn[reader].set()


class _ServiceSelection:
    def __init__(self, states, closing):
        self.slots = {name: state.evidence for name, state in states.items()}
        self._states = states
        self._closing = closing
        self._withdrawn = False
        self._approved = False

    def hidden(self, reader):
        return (reader == "original" and self._withdrawn
                or reader == "fresh" and not self._approved)

    def withdraw(self):
        with self._states["original"].lock:
            if self._closing.is_set() or self._withdrawn:
                raise ValueError("Expected one withdrawal in the active fixture.")
            self._withdrawn = True

    def approve_new(self):
        with self._states["original"].lock, self._states["fresh"].lock:
            if self._closing.is_set() or not self._withdrawn or self._approved:
                raise ValueError("Expected one approval after withdrawal in the active fixture.")
            self._approved = True


@dataclass
class _Overlap:
    profiles: _Profiles
    peer: _Evidence
    held: Event
    release: Event
    empty_reply_sent: Event
    activate_next: Callable[[], None]
    cancel: Callable[[], None]


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate JSON member")
        result[key] = value
    return result


def _reject_constant(_):
    raise ValueError("Invalid JSON constant")


def fixture():
    """Serve just the repository's Runbooks example until the context exits."""
    return _fixture(paired=False)


def paired_fixture(*, empty_held_reply=False, post_failure_call=False, withdraw_after_refusal=False,
                   stamp_lists=False, with_owner=False):
    """Serve independent test readers at the same loopback URL."""
    if with_owner and not (empty_held_reply and post_failure_call and withdraw_after_refusal):
        raise ValueError("The owner requires the withdrawal and restoration scenario.")
    if withdraw_after_refusal and not post_failure_call:
        raise ValueError("Withdrawal requires the additional call.")
    if post_failure_call and not empty_held_reply:
        raise ValueError("The additional call requires the empty held reply.")
    return _fixture(paired=True, empty_held_reply=empty_held_reply,
                    post_failure_call=post_failure_call, withdraw_after_refusal=withdraw_after_refusal,
                    stamp_lists=stamp_lists, with_owner=with_owner)


def service_fixture():
    """One local profile with an independent release checklist in its second slot."""
    return _fixture(paired=True, empty_held_reply=True, post_failure_call=True,
                    withdraw_after_refusal=True, stamp_lists=True, checklist=True)


def two_profile_fixture():
    """Two local client slots and one unaffected reader on a single URL."""
    return _fixture(paired=True, stamp_lists=True, two_profiles=True)


def overlap_fixture():
    """Revoke the first slot while its read is held and enable a second slot."""
    return _fixture(paired=True, stamp_lists=True, two_profiles=True, overlap=True)


def service_selection_fixture():
    """One synthetic source URL with independent service selection slots."""
    return _fixture(paired=True, stamp_lists=True, service_selection=True)


@contextmanager
def _fixture(*, paired, empty_held_reply=False, post_failure_call=False, withdraw_after_refusal=False,
             stamp_lists=False, checklist=False, with_owner=False, two_profiles=False, overlap=False,
             service_selection=False):
    contract = load_contract()
    tool = {**contract["tool"], "name": TOOL}
    document = contract["result"]
    sibling = {
        "title": "Release checklist",
        "marker": "SYNTHETIC-CHECKLIST-v1",
        "document": "# Release checklist\n\nFixture: SYNTHETIC-CHECKLIST-v1\n\nThis document is read-only.",
    }
    south = {
        "title": document["title"],
        "marker": "SYNTHETIC-SOUTH-v1",
        "document": f'# {document["title"]}\n\nFixture: SYNTHETIC-SOUTH-v1\n\nThis document is read-only.',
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
    held = Event()
    release = Event()
    empty_reply_sent = Event()
    unavailable_reply_sent = Event()
    closing = Event()
    restart_offsets = {}
    overlap_active = Event()
    next_active = Event()
    transition_lock = Lock()

    class Handler(BaseHTTPRequestHandler):
        timeout = 3

        def setup(self):
            self.state = primary
            super().setup()

        def log_message(self, *_):
            pass

        def log_error(self, *_):
            self.state.evidence.valid = False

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
            self.state.evidence.valid = False
            self.respond(status)

        def select_reader(self, *, required):
            if not paired:
                return True
            readers = self.headers.get_all(_READER_HEADER)
            if readers is None and not required:
                return True
            if not readers or len(readers) != 1 or readers[0] not in states:
                self.reject(400)
                return False
            self.state = states[readers[0]]
            return True

        def check_request(self):
            if ("Origin" in self.headers or "Sec-Fetch-Site" in self.headers or
                    self.headers.get_all("Host") != [f"127.0.0.1:{self.state.evidence.port}"]):
                self.reject(403)
                return False
            if self.path != self.requestline.split()[1]:
                self.reject(404)
                return False
            return True

        def do_GET(self):
            if not self.select_reader(required=False) or not self.check_request():
                return
            if self.path == path:
                self.respond(405)
            elif self.path in metadata_probes:
                self.respond(404)
            else:
                self.reject(404)

        def do_POST(self):
            if not self.select_reader(required=True) or not self.check_request():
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
                with self.state.lock:
                    if paired and self.state is not states[self.state.evidence.reader]:
                        self.reject(400)
                        return
                    self.dispatch(request)
            except (ValueError, OSError, RecursionError):
                self.reject(400)

        def dispatch(self, request):
            state = self.state
            evidence = state.evidence
            if closing.is_set():
                self.reject(503)
                return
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
                                        method != "initialize" and state.protocol is not None and version != state.protocol):
                self.reject(400)
                return

            tool_withdrawn = (
                (not paired and evidence.calls == 2)
                or (withdraw_after_refusal and evidence.reader == "anna" and not state.restored
                    and unavailable_reply_sent.is_set())
            )
            if overlap:
                if evidence.reader == "second" and not next_active.is_set():
                    self.reject(400)
                    return
                tool_withdrawn = evidence.reader == "first" and next_active.is_set()
            elif two_profiles:
                tool_withdrawn = evidence.reader != "marina" and (
                    profiles.hide_both.is_set()
                    or profiles.withdrawn[evidence.reader].is_set()
                    or (evidence.reader == "second" and not profiles.show_second.is_set()))
            elif service_selection:
                tool_withdrawn = selection.hidden(evidence.reader)
            if method == "initialize":
                # This fixture has one active reader. A second initialization
                # before the pending list would make its title ambiguous.
                if state.listing_title is not None and not state.discovered:
                    self.reject(400)
                    return
                client = params.get("clientInfo")
                if (set(params) != {"protocolVersion", "capabilities", "clientInfo"} or
                        not isinstance(params.get("capabilities"), dict) or
                        not isinstance(client, dict) or
                        not all(isinstance(client.get(key), str) for key in ("name", "version")) or
                        not isinstance(params.get("protocolVersion"), str)):
                    self.reject(400)
                    return
                requested = params["protocolVersion"]
                state.protocol = requested if requested in _PROTOCOLS else _PROTOCOLS[-1]
                state.initialized = False
                state.discovered = False
                result = {
                    "protocolVersion": state.protocol,
                    "capabilities": {"tools": {}},
                    "serverInfo": {"name": "synthetic-runbooks", "version": "1"},
                }
                if tool_withdrawn or state.restored or stamp_lists:
                    # Distinguish a fresh listing from cached status with the same tools.
                    state.listing_title = "Synthetic Runbooks " + secrets.token_hex(12)
                    result["serverInfo"]["title"] = state.listing_title
            elif method == "notifications/initialized" and state.protocol and not params:
                state.initialized = True
                evidence.methods.append(method)
                self.respond(202)
                return
            elif method == "ping" and not params:
                result = {}
            elif method == "tools/list" and state.initialized and not params:
                state.discovered = True
                # Reinitializing must not bring back a withdrawn tool.
                result = {"tools": [] if tool_withdrawn else [tool]}
                if not result["tools"]:
                    evidence.empty_listings += 1
                    evidence.last_empty_title = state.listing_title
                elif state.listing_title is not None:
                    evidence.last_visible_title = state.listing_title
            elif method == "tools/call" and state.initialized and state.discovered and params == {
                "name": TOOL,
                "arguments": contract["arguments"],
            }:
                extended_anna = post_failure_call and evidence.reader == "anna"
                call_limit = 3 if empty_held_reply and (evidence.reader == "boris" or extended_anna) else 2
                owner_peer = with_owner and evidence.reader in ("boris", "marina")
                if owner_peer:
                    call_limit = 4
                if state.restored:
                    call_limit = 1
                unavailable_call = extended_anna and not state.restored and evidence.calls == 2
                if unavailable_call and not empty_reply_sent.is_set():
                    self.reject(400)
                    return
                # A fresh process may reuse JSON-RPC IDs. The original source
                # stays live, with one additional tagged request per slot.
                restarted = checklist and evidence.calls == 3 and evidence.reader in restart_offsets
                if two_profiles or service_selection:
                    unavailable_call = tool_withdrawn
                    retry_tag = meta.get(REQUEST_TAG)
                    profile_limit = 8 if evidence.reader == "marina" else 6
                    if overlap:
                        profile_limit = 2 if evidence.reader == "second" else 3
                        if evidence.reader == "first" and evidence.calls == 2 and not empty_reply_sent.is_set():
                            self.reject(400)
                            return
                        if evidence.reader == "second" and evidence.calls == 0 and (
                                not overlap_active.is_set() or release.is_set()):
                            self.reject(400)
                            return
                        if evidence.reader == "second" and evidence.calls == 1 and not empty_reply_sent.is_set():
                            self.reject(400)
                            return
                    if (not isinstance(retry_tag, str) or not retry_tag or retry_tag in evidence.call_tags
                            or evidence.calls >= profile_limit):
                        self.reject(400)
                        return
                elif restarted:
                    unavailable_call = evidence.reader == "anna"
                    retry_tag = meta.get(REQUEST_TAG)
                    methods = [m for m in evidence.methods[restart_offsets[evidence.reader]:] if m != "ping"]
                    if (methods != ["initialize", "notifications/initialized", "tools/list"] * 2 or
                            not isinstance(retry_tag, str) or not retry_tag or retry_tag in evidence.call_tags):
                        self.reject(400)
                        return
                elif evidence.calls >= call_limit or request_id in state.call_ids:
                    self.reject(400)
                    return
                tag = meta.get(REQUEST_TAG)
                evidence.call_tags.append(tag if isinstance(tag, str) else None)
                state.call_ids.add(request_id)
                if (paired and not unavailable_call) or (not paired and evidence.calls == 1):
                    evidence.reads += 1
                    evidence.receipt = "synthetic-read:" + secrets.token_urlsafe(24)
                    # A new _meta alone cannot distinguish replayed content.
                    selected = document
                    if (checklist and evidence.reader == "boris"
                            or service_selection and evidence.reader == "sibling"):
                        selected = sibling
                    elif service_selection and evidence.reader == "south":
                        selected = south
                    payload = {**selected, "sourceReceipt": evidence.receipt} if paired else document
                    result = {
                        "content": [{"type": "text", "text": json.dumps(payload)}],
                        "structuredContent": payload,
                        "_meta": {"sourceReceipt": evidence.receipt},
                    }
                elif two_profiles or service_selection:
                    # Each refusal has its own marker, independent of any document read.
                    evidence.refusal = secrets.token_hex(16)
                    result = {**unavailable, "_meta": {REFUSAL_TAG: evidence.refusal}}
                else:
                    result = unavailable
            else:
                self.reject(400)
                return

            evidence.methods.append(method)
            held_read = (paired and method == "tools/call" and evidence.calls == 2 and
                         (evidence.reader == "first" if overlap else
                          evidence.reader == "anna" and not state.restored))
            if held_read:
                if overlap:
                    with transition_lock:
                        overlap_active.set()
                        held.set()
                else:
                    held.set()
                released = release.wait(_HOLD_TIMEOUT)
                if overlap:
                    with transition_lock:
                        overlap_active.clear()
                if not released:
                    self.reject(503)
                    return
            if closing.is_set():
                self.reject(503)
                return
            if held_read and (empty_held_reply or overlap):
                if overlap and not next_active.is_set():
                    self.reject(503)
                    return
                self.respond(404)
                empty_reply_sent.set()
                return
            self.respond(200, {"jsonrpc": "2.0", "id": request_id, "result": result})
            if method == "tools/list":
                evidence.first_list_sent.set()
            if method == "tools/call" and unavailable_call:
                unavailable_reply_sent.set()

    class FixtureServer(ThreadingHTTPServer if paired else HTTPServer):
        daemon_threads = False

        def handle_error(self, *_):
            primary.evidence.valid = False

    with FixtureServer(("127.0.0.1", 0), Handler) as server:
        port = server.server_port
        url = f"http://127.0.0.1:{port}{path}"
        if service_selection:
            readers = ("original", "sibling", "south", "fresh")
            states = {name: _ReaderState(_Evidence(url, port, reader=name)) for name in readers}
            primary = states["original"]
            selection = _ServiceSelection(states, closing)
            result = selection
        elif two_profiles:
            readers = ("first", "second", "marina")
            if overlap:
                readers += ("boris",)
            states = {name: _ReaderState(_Evidence(url, port, reader=name)) for name in readers}
            primary = states["first"]
            profiles = _Profiles(*(states[name].evidence for name in ("first", "second", "marina")))
            result = profiles
            if overlap:
                def activate_next():
                    # The first reader holds its dispatch lock until release.
                    # A separate lock protects the decision and hold lifecycle.
                    with transition_lock:
                        if (not overlap_active.is_set() or release.is_set() or closing.is_set() or
                                next_active.is_set() or not profiles.first.valid):
                            raise RuntimeError("The next slot requires one active held read.")
                        profiles.withdrawn["first"].set()
                        profiles.show_second.set()
                        next_active.set()

                def cancel():
                    # Signal cancellation before unblocking the held handler.
                    closing.set()
                    release.set()

                result = _Overlap(profiles, states["boris"].evidence, held, release,
                                  empty_reply_sent, activate_next, cancel)
        elif paired:
            readers = ("anna", "boris", "marina") if with_owner else ("anna", "boris")
            states = {name: _ReaderState(_Evidence(url, port, reader=name)) for name in readers}
            primary = states["anna"]
            original_anna = primary
            original_boris = states["boris"]
            original_marina = states.get("marina")
            peers = [original_boris, original_marina] if with_owner else [original_boris]
            peer_count = 3 if with_owner else 2

            def restore_anna():
                nonlocal primary
                # Do not wait on a handler whose held response needs the driver.
                if not withdraw_after_refusal or not unavailable_reply_sent.is_set():
                    raise RuntimeError("Restoration requires the explicit source refusal.")
                with ExitStack() as stack:
                    for reader in [original_anna, *peers]:
                        stack.enter_context(reader.lock)
                    if closing.is_set() or states["anna"] is not original_anna:
                        raise RuntimeError("Restoration is available only once in the active fixture.")
                    anna = original_anna.evidence
                    if (not anna.valid or (anna.calls, anna.reads) != (3, 2) or
                            any(not peer.evidence.valid or
                                (peer.evidence.calls, peer.evidence.reads) != (peer_count, peer_count)
                                for peer in peers) or
                            not anna.empty_listings or not original_anna.discovered or not anna.last_empty_title or
                            anna.last_empty_title != original_anna.listing_title):
                        if with_owner:
                            raise RuntimeError("Expected a fresh empty listing and three reads per peer before restoration.")
                        raise RuntimeError("Expected a fresh empty listing and two peer reads before restoration.")
                    primary = _ReaderState(_Evidence(url, port, reader="anna"), restored=True)
                    states["anna"] = primary
                    return primary.evidence

            def prepare_restart():
                # The driver verifies that the old process exited. The fixture records
                # its boundary and requires two new complete discoveries before calls.
                with original_anna.lock, original_boris.lock:
                    a, b = original_anna.evidence, original_boris.evidence
                    if (not checklist or closing.is_set() or restart_offsets or
                            not unavailable_reply_sent.is_set() or not a.valid or not b.valid or
                            (a.calls, a.reads, b.calls, b.reads, a.empty_listings, b.empty_listings) != (3, 2, 3, 3, 1, 0) or
                            not original_anna.discovered or not original_boris.discovered or
                            not a.first_list_sent.is_set() or not b.first_list_sent.is_set()):
                        raise RuntimeError("Expected the completed original client scenario before restart.")
                    for source in (a, b):
                        restart_offsets[source.reader] = len(source.methods)
                        source.first_list_sent.clear()

            result = _Pair(primary.evidence, original_boris.evidence, held, release, empty_reply_sent,
                           unavailable_reply_sent, restore_anna, prepare_restart,
                           original_marina.evidence if with_owner else None)
        else:
            primary = _ReaderState(_Evidence(url, port))
            result = primary.evidence
        worker = Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05})
        worker.start()
        try:
            yield result
        finally:
            if paired:
                closing.set()
                release.set()
            server.shutdown()
            worker.join()
