"""Run the Codex CLI directly against one temporary synthetic HTTP source."""

from contextlib import contextmanager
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
VERSION = "codex-cli 0.144.5"


class CheckFailed(Exception):
    """Use only fixed diagnostics. Never echo paths, client output or RPC data."""


def require(condition, message):
    if not condition:
        raise CheckFailed(message)


def verify_listing(listing, *, empty_title=None):
    contract = runbooks_http.load_contract()
    tool = contract["tool"]
    require(contract["fixtureVersion"] == 1 and tool["name"] == "get_runbook",
            "Expected the Runbooks v1 fixture.")
    require(contract["result"]["marker"] not in json.dumps(listing), "Document returned during discovery.")
    require(listing.get("nextCursor") is None and len(listing["data"]) == 1,
            "Expected one complete listing.")
    server = listing["data"][0]
    require(server["name"] == SERVER and server["authStatus"] == "unsupported"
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


def verify_unavailable(response):
    require(isinstance(response, dict) and set(response) <= {"isError", "content", "_meta", "structuredContent"}
            and response.get("isError") is True and response.get("structuredContent") is None
            and response.get("_meta") is None and response.get("content") == [
                {"type": "text", "text": runbooks_http.UNAVAILABLE}
            ], "Expected only the explicit unavailable result.")


def start_thread(rpc):
    thread = rpc("thread/start", {"ephemeral": True})["thread"]["id"]
    require(isinstance(thread, str) and thread, "Missing temporary thread.")
    return thread


def status(rpc, thread):
    return rpc("mcpServerStatus/list", {"threadId": thread, "detail": "toolsAndAuthOnly"})


def check_empty_status(rpc, source, thread):
    before = source.last_empty_title
    listing = status(rpc, thread)
    title = source.last_empty_title
    require(source.valid and title and title != before and source.calls == 2 and source.reads == 1,
            "Expected fresh empty discovery without another read.")
    verify_listing(listing, empty_title=title)


def open_reader(rpc, source, *, thread=None):
    """Discover once and return a serial read bound to the original thread."""
    if thread is None:
        thread = start_thread(rpc)
    verify_listing(status(rpc, thread))
    require(source.valid and "tools/list" in source.methods and source.calls == source.reads == 0
            and source.receipt is None, "Expected discovery before any read.")

    # A retry of the first call can also produce a total of two requests.
    # Match each app-server request to its own HTTP delivery in order.
    sent = []

    def call():
        require(source.valid and source.call_tags == sent, "Unexpected call before sending.")
        sent.append(f"{len(sent) + 1}-{secrets.token_hex(16)}")
        response = rpc("mcpServer/tool/call", {
            "threadId": thread, "server": SERVER, "tool": runbooks_http.TOOL,
            "arguments": {"runbook_id": "release-rollback"},
            "_meta": {runbooks_http.REQUEST_TAG: sent[-1]},
        })
        require(source.valid and source.call_tags == sent, "Call did not match its HTTP request.")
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
    """Serial app-server requests. Ignore notifications, never service requests."""

    def __init__(self, process):
        self.process = process
        self.identifier = 0
        self.pending = b""

    def rpc(self, method, params, *, tool_reply=reply):
        self.identifier += 1
        request = {"method": method, "params": params, "id": self.identifier}
        self.process.stdin.write(json.dumps(request).encode() + b"\n")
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
                continue
            decode = tool_reply if method == "mcpServer/tool/call" else reply
            return decode(message, self.identifier)
        raise CheckFailed("Timed out waiting for the client.")

    def finish(self):
        """Account for any trailing RPC replies, including buffered partial lines."""
        require(self.process.poll() is None, "The client exited before shutdown.")
        self.process.stdin.close()
        tail = bytearray(self.pending)
        deadline = time.monotonic() + 5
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
        for line in tail.splitlines():
            require(notification(json.loads(line, object_pairs_hook=runbooks_http.unique_object)),
                    "Unexpected additional client reply.")


@contextmanager
def isolated_client(source, *, reader=None):
    """One installed client, limited to the temporary fixture's loopback port."""
    binary = shutil.which("codex")
    require(sys.platform == "darwin" and binary and Path("/usr/bin/sandbox-exec").is_file(),
            "The isolated client check needs macOS, sandbox-exec and Codex CLI 0.144.5.")
    require(type(source.port) is int and 0 < source.port < 65536 and
            re.fullmatch(rf"http://127\.0\.0\.1:{source.port}/mcp/[A-Za-z0-9_-]+", source.url),
            "Expected the temporary local fixture.")
    require(reader in (None, "anna", "boris"), "Unknown fixture reader.")
    header = "" if reader is None else f'http_headers = {{ "X-Runbooks-Reader" = "{reader}" }}\n'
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
            f'[mcp_servers.{SERVER}]\nurl = {json.dumps(source.url)}\n{header}', encoding="utf-8")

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


def run():
    with runbooks_http.fixture() as source:
        with isolated_client(source) as (client, first):
            title, marker = exercise(client.rpc, source)
        require(not first.exists(), "The original profile remains.")
        starts = source.methods.count("initialize")
        with isolated_client(source) as (fresh, second):
            check_empty_status(fresh.rpc, source, start_thread(fresh.rpc))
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
