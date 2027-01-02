"""Run the Codex CLI directly against one temporary synthetic HTTP source."""

from contextlib import contextmanager
from dataclasses import dataclass
import json
import os
from pathlib import Path
import re
import secrets
import select
import shutil
import subprocess
import sys
import tempfile
import time

if __name__ == "__main__":  # Keep imports local even with python3 -I.
    sys.path.insert(0, str(Path(__file__).resolve().parent))

import runbooks_http

SERVER = "synthetic_runbooks"
SECOND_SERVER = "synthetic_runbooks_2"
SERVICE_SLOTS = ("original", "sibling", "south", "fresh")
VERSION = "codex-cli 0.144.5"


class CheckFailed(Exception):
    """Use only fixed diagnostics. Never echo paths, client output or RPC data."""


@dataclass(frozen=True)
class ToolCallError:
    code: int


def require(condition, message):
    if not condition:
        raise CheckFailed(message)


def verify_listing(listing, *, empty_title=None, server_name=SERVER):
    contract = runbooks_http.load_contract()
    tool = contract["tool"]
    require(contract["fixtureVersion"] == 1 and tool["name"] == "get_runbook",
            "Expected the Runbooks v1 fixture.")
    require(contract["result"]["marker"] not in json.dumps(listing), "Document returned during discovery.")
    require(listing.get("nextCursor") is None and len(listing["data"]) == 1,
            "Expected one complete listing.")
    server = listing["data"][0]
    require(server["name"] == server_name and server["authStatus"] == "unsupported"
            and isinstance(server["tools"], dict), "Unexpected server or tool.")
    if empty_title is not None:
        # An entry for a configured but unreachable server can also have no tools.
        info = server.get("serverInfo")
        require(not server["tools"] and isinstance(info, dict)
                and info.get("name") == "synthetic-runbooks" and info.get("version") == "1"
                and info.get("title") == empty_title,
                "Expected an empty listing from the same fixture.")
        return
    require(list(server["tools"]) == [runbooks_http.TOOL], "Unexpected tool list.")
    found = server["tools"][runbooks_http.TOOL]
    require(found["name"] == runbooks_http.TOOL and found["annotations"].get("readOnlyHint") is True
            and json.dumps(found["inputSchema"], sort_keys=True) == json.dumps(tool["inputSchema"], sort_keys=True),
            "Unexpected tool definition.")


def verify_read(response, receipt, *, stamped=False):
    # This fixture returns one document. A second reader's data alongside
    # a correct result must not count as an isolated read.
    require(isinstance(response, dict) and set(response) <= {"content", "structuredContent", "_meta", "isError"},
            "Unexpected read result.")
    expected = runbooks_http.load_contract()["result"]
    if stamped:
        expected["sourceReceipt"] = receipt
    content = response.get("content")
    require((response.get("isError") is False or response.get("isError") is None)
            and response.get("structuredContent") == expected and isinstance(content, list)
            and len(content) == 1 and isinstance(content[0], dict)
            and set(content[0]) == {"type", "text"} and content[0]["type"] == "text"
            and isinstance(content[0]["text"], str), "Incomplete read.")
    try:
        document = json.loads(content[0]["text"], object_pairs_hook=runbooks_http.unique_object)
    except ValueError:
        raise CheckFailed("Missing document in text.") from None
    require(document == expected and document["title"] == "Synthetic release rollback runbook"
            and document["marker"] == "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1",
            "Text differs from the fixture.")
    require(isinstance(receipt, str) and receipt and response.get("_meta") == {"sourceReceipt": receipt},
            "Missing or mismatched read receipt.")
    return document["title"], document["marker"]


def verify_unavailable(response, *, refusal=None):
    meta = None if refusal is None else {runbooks_http.REFUSAL_TAG: refusal}
    require(isinstance(response, dict) and set(response) <= {"isError", "content", "_meta", "structuredContent"}
            and response.get("isError") is True and response.get("structuredContent") is None
            and response.get("_meta") == meta and response.get("content") == [
                {"type": "text", "text": runbooks_http.UNAVAILABLE}
            ], "Expected only the explicit unavailable result.")


def start_thread(rpc):
    thread = rpc("thread/start", {"ephemeral": True})["thread"]["id"]
    require(isinstance(thread, str) and thread, "Missing temporary thread.")
    return thread


def status(rpc, thread):
    return rpc("mcpServerStatus/list", {"threadId": thread, "detail": "toolsAndAuthOnly"})


def start_replacement(rpc, source):
    # On the pinned CLI, thread/start can return before startup even reaches
    # the fixture. Only a list sent for this new process can unblock status.
    offset = len(source.methods)
    source.first_list_sent.clear()
    thread = start_thread(rpc)
    require(source.first_list_sent.wait(10) and source.valid and
            [m for m in source.methods[offset:] if m != "ping"]
            == ["initialize", "notifications/initialized", "tools/list"],
            "Incomplete replacement startup discovery.")
    return thread


def check_empty_status(rpc, source, thread, *, expected_calls=2, expected_reads=1):
    before = source.last_empty_title
    listing = status(rpc, thread)
    title = source.last_empty_title
    require(source.valid and title and title != before
            and source.calls == expected_calls and source.reads == expected_reads,
            "Expected fresh empty discovery without another read.")
    verify_listing(listing, empty_title=title)


def open_reader(rpc, source, *, thread=None, sent=None, fresh_visible=False):
    """Discover once and return a serial read bound to the original thread."""
    if thread is None:
        thread = start_thread(rpc)
    previous = source.last_visible_title if fresh_visible else None
    listing = status(rpc, thread)
    verify_listing(listing)
    if fresh_visible:
        info = listing["data"][0].get("serverInfo")
        title = source.last_visible_title
        require(title and title != previous and isinstance(info, dict)
                and info.get("name") == "synthetic-runbooks" and info.get("version") == "1"
                and info.get("title") == title,
                "Expected the restored fixture's newly issued title.")
    require(source.valid and "tools/list" in source.methods and source.calls == source.reads == 0
            and source.receipt is None, "Expected discovery before any read.")
    return bind_reader(rpc, source, thread, SERVER, sent)


def bind_reader(rpc, source, thread, server_name, sent=None):
    """Bind each tagged call to a previously checked name in this thread."""
    # A retry of the first call can also produce a total of two requests.
    # Match each app-server request to its own HTTP delivery in order.
    if sent is None:
        sent = []
    require(not sent, "Expected an empty request log.")

    def call(*, allow_client_error_without_http=False, while_pending=None):
        require(source.valid and source.call_tags == sent, "Unexpected call before sending.")
        sent.append(f"{len(sent) + 1}-{secrets.token_hex(16)}")
        options = {} if while_pending is None else {"while_pending": while_pending}
        response = rpc("mcpServer/tool/call", {
            "threadId": thread, "server": server_name, "tool": runbooks_http.TOOL,
            "arguments": {"runbook_id": "release-rollback"},
            "_meta": {runbooks_http.REQUEST_TAG: sent[-1]},
        }, **options)
        # Only the separately requested diagnostic call may fail before HTTP.
        # All earlier app-server requests still require an exact source delivery.
        expected = sent
        if allow_client_error_without_http and isinstance(response, ToolCallError):
            expected = sent[:-1]
        require(source.valid and source.call_tags == expected, "Call did not match its HTTP request.")
        return response

    return call


def exercise(rpc, source):
    thread = start_thread(rpc)
    call = open_reader(rpc, source, thread=thread)
    result = call()
    require(source.reads == 1, "Expected one new read.")
    verified = verify_read(result, source.receipt)
    verify_unavailable(call())
    require(source.valid and source.calls == 2 and source.reads == 1,
            "Expected two distinct calls and just one read.")
    check_empty_status(rpc, source, thread)
    return verified


def reply(message, expected):
    require(type(message.get("id")) is int and message["id"] == expected
            and "method" not in message and "error" not in message
            and isinstance(message.get("result"), dict), "Unexpected app-server reply.")
    return message["result"]


def notification(message):
    return (isinstance(message, dict) and isinstance(message.get("method"), str)
            and set(message) <= {"method", "params", "jsonrpc"})


class Client:
    """One reader, including a nested call whose reply must arrive first."""

    def __init__(self, process):
        self.process = process
        self.identifier = 0
        self.pending = b""
        self.reader = None
        self.closed_before_start = set()

    def _observe(self, message):
        if message["method"] != "thread/closed":
            return
        closed = message.get("params")
        require(isinstance(closed, dict) and isinstance(closed.get("threadId"), str)
                and closed["threadId"], "Missing closed thread ID.")
        thread = closed["threadId"]
        if self.reader is None:
            # thread/start can deliver notifications before it returns the ID.
            self.closed_before_start.add(thread)
        require(thread != self.reader, "The reader thread closed during the check.")

    def _bind(self, thread):
        require(isinstance(thread, str) and thread and thread not in self.closed_before_start
                and self.reader in (None, thread), "Expected one open reader thread.")
        self.reader = thread
        self.closed_before_start.clear()

    def rpc(self, method, params, *, tool_reply=reply, while_pending=None, regular_reply=reply):
        if "threadId" in params:
            self._bind(params["threadId"])
        self.identifier += 1
        request = {"method": method, "params": params, "id": self.identifier}
        self.process.stdin.write(json.dumps(request).encode() + b"\n")
        before_release = 0
        if while_pending is not None:
            # One stdout reader. The nested call must complete first. A reply
            # that already started cannot count as the later released answer.
            with while_pending():
                self.pending = bytes(self._available_output(time.monotonic() + 5))
                before_release = len(self.pending)
        deadline = time.monotonic() + 30
        while time.monotonic() < deadline:
            if b"\n" not in self.pending:
                if not select.select([self.process.stdout], [], [], 1)[0]:
                    continue
                chunk = os.read(self.process.stdout.fileno(), 65536)
                require(chunk and len(self.pending) + len(chunk) <= 4 * 1024 * 1024,
                        "Missing or oversized client reply.")
                self.pending += chunk
                continue
            line, self.pending = self.pending.split(b"\n", 1)
            message = json.loads(line, object_pairs_hook=runbooks_http.unique_object)
            if notification(message):
                self._observe(message)
                before_release -= len(line) + 1
                continue
            require(before_release <= 0, "The held RPC began responding before release.")
            decode = tool_reply if method == "mcpServer/tool/call" else regular_reply
            result = decode(message, request["id"])
            if method == "thread/start":
                self._bind(result["thread"]["id"])
            return result
        raise CheckFailed("Timed out waiting for the client.")

    def _available_output(self, deadline):
        """Include buffered and immediately readable bytes, even a partial line."""
        tail = bytearray(self.pending)
        while self.reader is not None and select.select([self.process.stdout], [], [], 0)[0]:
            require(time.monotonic() < deadline, "Client output did not settle.")
            chunk = os.read(self.process.stdout.fileno(), 65536)
            require(chunk, "The client exited before shutdown.")
            tail.extend(chunk)
            require(len(tail) <= 4 * 1024 * 1024, "Oversized client output.")
        return tail

    def finish(self):
        """Account for any trailing RPC replies, including buffered partial lines."""
        require(self.process.poll() is None, "The client exited before shutdown.")
        deadline = time.monotonic() + 5
        tail = self._available_output(deadline)
        before_shutdown = len(tail)
        self.process.stdin.close()
        while True:
            left = deadline - time.monotonic()
            require(left > 0 and select.select([self.process.stdout], [], [], left)[0],
                    "Client output did not close.")
            chunk = os.read(self.process.stdout.fileno(), 65536)
            if not chunk:
                break
            tail.extend(chunk)
            require(len(tail) <= 4 * 1024 * 1024, "Oversized client output at shutdown.")
        require(not tail or tail.endswith(b"\n"), "Partial client reply at shutdown.")
        for line in tail.splitlines(keepends=True):
            message = json.loads(line, object_pairs_hook=runbooks_http.unique_object)
            require(notification(message), "Unexpected additional client reply.")
            # Count a split notice by its first byte, even if it ended later.
            if self.reader is not None and before_shutdown > 0:
                self._observe(message)
            before_shutdown -= len(line)


@contextmanager
def isolated_profile(source, *, reader=None, same_profile=False, service_selection=False):
    """Keep one local profile for the lifetime of its temporary HTTP fixture."""
    binary = shutil.which("codex")
    require(sys.platform == "darwin" and binary and Path("/usr/bin/sandbox-exec").is_file(),
            "The isolated client check needs macOS, sandbox-exec and Codex CLI 0.144.5.")
    require(type(source.port) is int and 0 < source.port < 65536 and
            re.fullmatch(rf"http://127\.0\.0\.1:{source.port}/mcp/[A-Za-z0-9_-]+", source.url),
            "Expected the temporary local fixture.")
    require(reader in (None, "anna", "boris", "marina", "first", "second"), "Unknown fixture reader.")
    if reader in ("marina", "first", "second"):
        require(getattr(source, "reader", None) == reader, "Expected the selected fixture slot.")
    require(not same_profile or reader is None, "Choose a single reader or the paired profile.")
    if service_selection:
        require(reader is None and not same_profile, "Choose only the service selection profile.")
        require(getattr(source, "reader", None) == "original", "Expected the original service slot.")
        entries = tuple(("synthetic_" + slot, slot) for slot in SERVICE_SLOTS)
    else:
        entries = ((SERVER, "anna"), (SECOND_SERVER, "boris")) if same_profile else ((SERVER, reader),)
    servers = ""
    for name, slot in entries:
        servers += f'[mcp_servers.{name}]\nurl = {json.dumps(source.url)}\n'
        if slot is not None:
            servers += f'http_headers = {{ "X-Runbooks-Reader" = "{slot}" }}\n'
    with tempfile.TemporaryDirectory(prefix="direct-read-", dir="/tmp") as directory:
        root = Path(directory).resolve()
        profile = root / "profile"
        profile.mkdir()
        env = {"PATH": "/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin",
               "HOME": str(root), "TMPDIR": str(root), "CODEX_HOME": str(profile)}
        policy = f'''(version 1)
(allow default)
(deny file-read* file-write* (subpath "/Users"))
(deny network*)
(allow network-outbound (remote ip "localhost:{source.port}"))'''
        program = ["/usr/bin/sandbox-exec", "-p", policy, str(Path(binary).resolve())]
        version = subprocess.check_output(program + ["--version"], cwd=root, env=env,
                                          stderr=subprocess.DEVNULL, timeout=10)
        require(version.strip() == VERSION.encode(), "Expected Codex CLI 0.144.5.")
        (profile / "config.toml").write_text(
            'cli_auth_credentials_store = "file"\nmcp_oauth_credentials_store = "file"\n'
            'check_for_update_on_startup = false\n[analytics]\nenabled = false\n'
            + servers, encoding="utf-8")

        @contextmanager
        def start():
            with subprocess.Popen(program + ["app-server", "--listen", "stdio://"], cwd=root, env=env,
                                  stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=subprocess.DEVNULL, bufsize=0) as process:
                try:
                    client = Client(process)
                    client.rpc("initialize", {"clientInfo": {"name": "direct_read", "version": "1"},
                                              "capabilities": {"experimentalApi": True}})
                    process.stdin.write(b'{"method":"initialized","params":{}}\n')
                    yield client, profile
                    client.finish()
                finally:
                    process.stdin.close()
                    try:
                        process.wait(timeout=5)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        raise CheckFailed("Client did not stop after the check.") from None
                require(process.returncode == 0, "Client did not exit normally.")

        yield start, profile


@contextmanager
def isolated_client(source, *, reader=None, same_profile=False):
    with isolated_profile(source, reader=reader, same_profile=same_profile) as (start, _):
        with start() as instance:
            yield instance


def run():
    with runbooks_http.fixture() as source:
        with isolated_client(source) as (client, first):
            title, marker = exercise(client.rpc, source)
        require(not first.exists(), "The original profile remains.")
        starts = source.methods.count("initialize")
        with isolated_client(source) as (fresh, second):
            check_empty_status(fresh.rpc, source, start_replacement(fresh.rpc, source))
            require(source.methods.count("initialize") > starts, "Missing new initialization.")
        require(not second.exists(), "The fresh profile remains.")
    require(source.valid and source.calls == 2 and source.reads == 1, "Unexpected source activity.")
    return {"client": VERSION, "transport": "direct loopback HTTP", "tool": runbooks_http.TOOL,
            "title": title, "marker": marker,
            "discoveryBeforeRead": True, "requestsMatched": True,
            "textAndStructuredMatch": True, "receiptMatched": True,
            "originalThreadRelistedEmpty": True, "freshProfileRelistedEmpty": True,
            "nextCallUnavailable": True, "calls": source.calls, "reads": source.reads,
            "signInTested": False, "hubTested": False, "revocationTested": False}


def main():
    try:
        print(json.dumps(run(), indent=2))
    except CheckFailed as failure:
        print(str(failure), file=sys.stderr)
        return 1
    except (OSError, subprocess.SubprocessError, ValueError, LookupError, TypeError, AttributeError):
        print("Could not verify the local fixture or client response.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    if len(sys.argv) != 1:
        sys.exit("This local client check accepts no arguments.")
    sys.exit(main())
