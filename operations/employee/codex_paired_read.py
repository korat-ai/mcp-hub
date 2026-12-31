"""Check two independent installed clients on the same local Runbooks fixture."""

from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import subprocess
import sys

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))

import codex_http_check as check
from codex_http_check import require
import runbooks_http


def initializations(pair):
    # Starting a thread and listing its tools may each trigger discovery.
    return tuple(s.methods.count("initialize") for s in (pair.anna, pair.boris))


def exercise(pair, anna_rpc, boris_rpc):
    first, peer = pair.anna, pair.boris
    read_first = check.open_reader(anna_rpc, first)
    read_peer = check.open_reader(boris_rpc, peer)
    starts = initializations(pair)
    require(all(starts), "Expected both clients to initialize.")
    receipts = set()

    def received(source, count, result):
        require(source.valid and source.calls == source.reads == count,
                "Expected a new read by this client.")
        check.verify_read(result, source.receipt, stamped=True)
        require(source.receipt not in receipts, "Repeated source receipt.")
        receipts.add(source.receipt)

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
        finally:
            pair.release.set()
        received(first, 2, pending.result(timeout=30))
        require(first.receipt == held_receipt, "The held response was replaced.")
    require(len(set(first.call_tags + peer.call_tags)) == 4, "Request tags overlapped.")
    require(starts == initializations(pair), "Expected continuous use after discovery.")
    return starts


def run():
    with runbooks_http.paired_fixture() as pair:
        require(pair.anna.url == pair.boris.url, "Expected one fixture endpoint.")
        with check.isolated_client(pair.anna, reader="anna") as (anna, first_home), \
                check.isolated_client(pair.boris, reader="boris") as (boris, second_home):
            require(anna.process.pid != boris.process.pid and not first_home.samefile(second_home),
                    "Expected two separate clients and profiles.")
            starts = exercise(pair, anna.rpc, boris.rpc)
    require(not first_home.exists() and not second_home.exists(), "A temporary profile remains.")
    require(starts == initializations(pair) and
            all(s.valid and s.calls == s.reads == 2 for s in (pair.anna, pair.boris)),
            "Unexpected source activity.")
    return {"client": check.VERSION, "transport": "direct loopback HTTP", "tool": runbooks_http.TOOL,
            "separateProfiles": True, "sameEndpoint": True, "discoveryBeforeRead": True,
            "peerReadWhileHeld": True, "heldReplyMatched": True, "distinctReceipts": 4,
            "signInTested": False, "hubTested": False, "revocationTested": False}


def main():
    try:
        print(json.dumps(run(), indent=2))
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
