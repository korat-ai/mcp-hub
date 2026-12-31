"""Check two independent installed clients on the same local Runbooks fixture."""

from concurrent.futures import ThreadPoolExecutor
from functools import partial
import json
from pathlib import Path
import subprocess
import sys

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))

import codex_http_check as check
from codex_http_check import require
import runbooks_http


EMPTY_404 = object()


def read_or_empty_404(message, expected):
    """Recognize only the empty HTTP failure observed on the pinned CLI."""
    if "error" not in message:
        return check.reply(message, expected)
    error = message["error"]
    # The app-server uses -32603 for both 404 and 503. Require the specific
    # transport outcome, with no body, extra data, or simultaneous result.
    diagnostic = (
        f"tool call failed for `{check.SERVER}/{runbooks_http.TOOL}`: Transport send error: "
        "Transport [rmcp::transport::worker::WorkerTransport<rmcp::transport::"
        "streamable_http_client::StreamableHttpClientWorker<codex_rmcp_client::"
        "http_client_adapter::StreamableHttpClientAdapter>>] error: unexpected server response: HTTP 404: "
    )
    require(type(message.get("id")) is int and isinstance(error, dict)
            and type(error.get("code")) is int
            and message == {"id": expected, "error": {"code": -32603, "message": diagnostic}},
            "Unexpected tool call failure.")
    return EMPTY_404


def initializations(pair):
    # Starting a thread and listing its tools may each trigger discovery.
    return tuple(s.methods.count("initialize") for s in (pair.anna, pair.boris))


def exercise(pair, anna_rpc, boris_rpc, *, empty_held_reply=False):
    first, peer = pair.anna, pair.boris
    read_first = check.open_reader(anna_rpc, first)
    read_peer = check.open_reader(boris_rpc, peer)
    starts = initializations(pair)
    require(all(starts), "Expected both clients to initialize.")
    receipts = set()

    def record_read(source, count):
        require(source.valid and source.calls == source.reads == count,
                "Expected a new read by this client.")
        require(isinstance(source.receipt, str) and source.receipt and source.receipt not in receipts,
                "Missing or repeated source receipt.")
        receipts.add(source.receipt)

    def received(source, count, result):
        record_read(source, count)
        require(isinstance(result, dict), "Expected a fresh document.")
        check.verify_read(result, source.receipt, stamped=True)

    received(first, 1, read_first())
    received(peer, 1, read_peer())
    require(not pair.held.is_set() and not pair.release.is_set(), "Unexpected early hold.")

    # The first client waits in its own RPC. Only the test driver can release
    # the source, after the peer's reply has been checked in full.
    with ThreadPoolExecutor(max_workers=1) as pool:
        pending = pool.submit(read_first)
        try:
            require(pair.held.wait(10) and first.valid and first.calls == first.reads == 2,
                    "The source did not hold the second read.")
            held_receipt = first.receipt
            require(not pending.done() and not pair.release.is_set(), "The read completed too early.")
            received(peer, 2, read_peer())
            require(not pending.done() and not pair.release.is_set() and first.valid,
                    "The peer did not finish during the hold.")
            require(not pair.empty_reply_sent.is_set(), "An empty reply was sent before release.")
        finally:
            pair.release.set()
        result = pending.result(timeout=30)
        require(first.receipt == held_receipt, "The held response was replaced.")
        if empty_held_reply:
            record_read(first, 2)
            require(result is EMPTY_404 and pair.empty_reply_sent.wait(1),
                    "Expected an empty held reply at both source and client.")
            received(peer, 3, read_peer())
        else:
            received(first, 2, result)
    require(len(set(first.call_tags + peer.call_tags)) == len(receipts), "Request tags overlapped.")
    require(starts == initializations(pair), "Expected continuous use after discovery.")
    return starts


def run(*, empty_held_reply=False):
    with runbooks_http.paired_fixture(empty_held_reply=empty_held_reply) as pair:
        require(pair.anna.url == pair.boris.url, "Expected one fixture endpoint.")
        with check.isolated_client(pair.anna, reader="anna") as (anna, first_home), \
                check.isolated_client(pair.boris, reader="boris") as (boris, second_home):
            require(anna.process.pid != boris.process.pid and not first_home.samefile(second_home),
                    "Expected two separate clients and profiles.")
            first_rpc = partial(anna.rpc, tool_reply=read_or_empty_404) if empty_held_reply else anna.rpc
            starts = exercise(pair, first_rpc, boris.rpc, empty_held_reply=empty_held_reply)
    require(not first_home.exists() and not second_home.exists(), "A temporary profile remains.")
    require(starts == initializations(pair) and pair.anna.valid and pair.boris.valid
            and pair.anna.calls == pair.anna.reads == 2
            and pair.boris.calls == pair.boris.reads == (3 if empty_held_reply else 2),
            "Unexpected source activity.")
    if empty_held_reply:
        return {"heldHttp404": True, "peerReadWhileHeld": True, "peerReadAfterFailure": True,
                "distinctSourceReads": 5, "documentsReceived": 4}
    return {"client": check.VERSION, "transport": "direct loopback HTTP", "tool": runbooks_http.TOOL,
            "separateProfiles": True, "sameEndpoint": True, "discoveryBeforeRead": True,
            "peerReadWhileHeld": True, "heldReplyMatched": True, "distinctReceipts": 4,
            "signInTested": False, "hubTested": False, "revocationTested": False}


def main():
    try:
        report = run()
        report["emptyHeldReply"] = run(empty_held_reply=True)
        print(json.dumps(report, indent=2))
    except check.CheckFailed as failure:
        print(str(failure), file=sys.stderr)
        return 1
    except (OSError, subprocess.SubprocessError, ValueError, LookupError, TypeError, AttributeError, RuntimeError):
        print("Could not verify the two local clients.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    if len(sys.argv) != 1:
        sys.exit("This local client check accepts no arguments.")
    sys.exit(main())
