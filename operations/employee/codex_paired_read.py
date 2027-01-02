"""Check independent installed clients on the same local Runbooks fixture."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, contextmanager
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
DISCOVERY = ["initialize", "notifications/initialized", "tools/list"]
CLIENT_ERROR_DIAGNOSTIC = "Tool-specific client error without HTTP delivery."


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


def read_or_client_error(message, expected):
    if "error" not in message:
        return check.reply(message, expected)
    error = message.get("error")
    # An app-server error from the additional request is evidence only when
    # the driver also observes no HTTP delivery. Keep it separate from the
    # confirmed second request's exact 404 and the tool's unavailable result.
    prefix = f"tool call failed for `{check.SERVER}/{runbooks_http.TOOL}`: "
    contract = runbooks_http.load_contract()["result"]
    require(isinstance(error, dict) and type(message.get("id")) is int
            and type(error.get("code")) is int
            and isinstance(error.get("message"), str)
            and message == {"id": expected, "error": {
                "code": -32603, "message": error["message"]}}
            and error["message"].startswith(prefix)
            and len(prefix) < len(error["message"]) <= 1024
            and error["message"].isprintable()
            and all(value not in error["message"] for value in (
                contract["title"], contract["marker"], "synthetic-read:", "/Users/", "/tmp/",
                "file://", "http://", "https://")),
            "Unexpected additional client call failure.")
    # The arbitrary diagnostic suffix is never copied into the report.
    return check.ToolCallError(error["code"])


def original_readers(pair):
    if getattr(pair, "marina", None) is not None:
        return pair.anna, pair.boris, pair.marina
    return pair.anna, pair.boris


def initializations(pair):
    # Starting a thread and listing its tools may each trigger discovery.
    return tuple(s.methods.count("initialize") for s in original_readers(pair))


def listings(pair):
    return tuple(s.methods.count("tools/list") for s in original_readers(pair))


def activity(readers):
    """Snapshot the evidence before a later read can overwrite the previous receipt."""
    return tuple((s.valid, s.calls, s.reads, tuple(s.call_tags), s.receipt,
                  tuple(m for m in s.methods if m != "ping")) for s in readers)


def rediscover_anna(pair, reopen, starts, discoveries):
    reader = pair.anna
    require(starts == initializations(pair) and discoveries == listings(pair)
            and not reader.empty_listings, "Unexpected discovery before reconnecting.")
    previous, receipt = reader.last_empty_title, reader.receipt
    offset = len(reader.methods)
    peers = activity(original_readers(pair)[1:])
    reopen()
    current, listed = initializations(pair), listings(pair)
    # The CLI can discover at startup and again on status. A final empty
    # status must not conceal a visible tool during startup.
    observed = [m for m in reader.methods[offset:] if m != "ping"]
    require(reader.valid and reader.last_empty_title and reader.last_empty_title != previous
            and observed in (DISCOVERY, DISCOVERY * 2)
            and reader.empty_listings == listed[0] - discoveries[0]
            and peers == activity(original_readers(pair)[1:])
            and reader.calls == 3 and reader.reads == 2 and reader.receipt == receipt,
            "Only the new profile may rediscover, with every list empty and no new read.")
    return current, listed


def visible_discoveries(source):
    observed = [m for m in source.methods if m != "ping"]
    require(observed in (DISCOVERY, DISCOVERY * 2) and not source.empty_listings,
            "Expected only complete visible discoveries before the restored read.")
    return observed.count("tools/list")


def verify_restored(source, outcome, tags, receipt):
    # Check again after Boris reads. An extra request during teardown must
    # not count as fresh evidence for either generation.
    observed = [m for m in source.methods if m != "ping"]
    require(source.valid and not source.empty_listings and source.calls == source.reads == 1
            and source.receipt == receipt and source.call_tags == tags and len(tags) == 1
            and observed == DISCOVERY * outcome["restoredDiscoveries"] + ["tools/call"],
            "Unexpected activity on the restored reader.")


def exercise(pair, anna_rpc, boris_rpc, *, empty_held_reply=False, post_failure_call=False,
             reconnect=None, restore=None, owner_rpc=None):
    owner = getattr(pair, "marina", None)
    require((owner_rpc is None) == (owner is None) and (owner is None or restore is not None),
            "The owner check requires three readers and restoration.")
    require(restore is None or reconnect is not None, "Expected empty discovery before restoration.")
    require(reconnect is None or post_failure_call, "Expected a new request before reconnecting.")
    require(not post_failure_call or empty_held_reply, "Expected the empty held reply.")
    first, peer = pair.anna, pair.boris
    first_requests, peer_requests, owner_requests = [], [], []
    read_first = check.open_reader(anna_rpc, first, sent=first_requests)
    ready = activity((first,))
    read_peer = check.open_reader(boris_rpc, peer, sent=peer_requests)
    require(ready == activity((first,)), "The first reader changed during peer discovery.")
    if owner is not None:
        require(owner.reader == "marina" and owner.url == peer.url == first.url
                and owner is not peer and owner is not first, "Expected an independent owner reader.")
        ready = activity((first, peer))
        read_owner = check.open_reader(owner_rpc, owner, sent=owner_requests)
        require(ready == activity((first, peer)), "A reader changed during owner discovery.")
    starts = initializations(pair)
    discoveries = listings(pair)
    require(all(starts), "Expected all clients to initialize.")
    receipts = set()
    steps = []
    restored_requests = []

    def record_read(source, count):
        require(source.valid and source.calls == source.reads == count,
                "Expected a new read by this client.")
        require(isinstance(source.receipt, str) and source.receipt and source.receipt not in receipts,
                "Missing or repeated source receipt.")
        receipts.add(source.receipt)

    def received(source, count, result, label=None):
        record_read(source, count)
        require(isinstance(result, dict), "Expected a fresh document.")
        title, marker = check.verify_read(result, source.receipt, stamped=True)
        steps.append(f"{label or source.reader}-{count}:document")
        return title, marker

    def survivors(count):
        received(peer, count, read_peer())
        if owner is not None:
            received(owner, count, read_owner())
            require(starts[1:] == initializations(pair)[1:] and discoveries[1:] == listings(pair)[1:],
                    "A surviving client reconnected or refreshed its tool list.")

    title, marker = received(first, 1, read_first())
    survivors(1)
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
            steps.append("anna-2:held")
            survivors(2)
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
            steps.append("anna-2:emptyHttp404")
            if post_failure_call:
                # The held RPC has finished. This is one new request on the same
                # thread, not a retry or re-discovery of the held operation.
                response = read_first(allow_client_error_without_http=True)
                require(first.valid and first.reads == 2 and first.receipt == held_receipt,
                        "The additional request read another document.")
                if isinstance(response, check.ToolCallError):
                    require(first.calls == 2 and not pair.unavailable_reply_sent.is_set(),
                            "The additional client error was delivered over HTTP.")
                    outcome = {"outcome": "clientErrorWithoutHttp", "sourceRefusalConfirmed": False,
                               "error": {"code": response.code, "message": CLIENT_ERROR_DIAGNOSTIC}}
                else:
                    require(isinstance(response, dict) and response.get("isError") is True
                            and response == {"isError": True, "content": [
                        {"type": "text", "text": runbooks_http.UNAVAILABLE}]},
                        "Expected only the explicit unavailable result on the new request.")
                    require(first.calls == 3 and pair.unavailable_reply_sent.wait(1),
                            "The new source refusal was not confirmed.")
                    outcome = {"outcome": "sourceUnavailable", "sourceRefusalConfirmed": True,
                               "response": runbooks_http.UNAVAILABLE}
                steps.append(f"anna-3:{outcome['outcome']}")
                if reconnect is not None:
                    require(outcome["sourceRefusalConfirmed"], "Expected refusal before reconnecting.")
                    starts, discoveries = rediscover_anna(pair, reconnect, starts, discoveries)
                    outcome["freshDiscoveries"] = first.empty_listings
                    steps.append("anna:freshProfileEmpty")
                    if owner is not None:
                        # A later successful read cannot establish availability during the refusal.
                        survivors(3)
                    if restore is not None:
                        # A new synthetic generation is created only by the driver.
                        # Neither reconnect nor a discovery makes the tool available.
                        original = activity(original_readers(pair))
                        with restore() as (restored, rpc, thread):
                            require(restored is not first and restored is not peer and restored is not owner
                                    and restored.reader == "anna"
                                    and restored.url == first.url and restored.port == first.port,
                                    "Expected a new Anna reader on the same fixture.")
                            call = check.open_reader(rpc, restored, thread=thread, sent=restored_requests,
                                                     fresh_visible=True)
                            require(restored.last_visible_title != first.last_empty_title,
                                    "The restored discovery repeated the empty title.")
                            outcome["restoredDiscoveries"] = visible_discoveries(restored)
                            steps.append("anna:restoredProfileVisible")
                            received(restored, 1, call(), "anna-restored")
                            restored_receipt = restored.receipt
                        verify_restored(restored, outcome, restored_requests, restored_receipt)
                        require(original == activity(original_readers(pair)),
                                "Original clients changed during restoration.")
                        outcome.update(restoredAnnaHttpCalls=restored.calls, restoredAnnaSourceReads=restored.reads)
            survivors(4 if owner is not None else 3)
        else:
            received(first, 2, result)
    # Check both app-server attempts and source deliveries, including the
    # additional request in the case where it was rejected before HTTP.
    sent = first_requests + peer_requests + restored_requests + owner_requests
    source_tags = first.call_tags + peer.call_tags
    if owner is not None:
        source_tags += owner.call_tags
        for source, requests in ((peer, peer_requests), (owner, owner_requests)):
            history = [method for method in source.methods if method != "ping"]
            require(source.valid and source.calls == source.reads == len(requests) == 4
                    and source.call_tags == requests and not source.empty_listings
                    and history in (DISCOVERY + ["tools/call"] * 4, DISCOVERY * 2 + ["tools/call"] * 4),
                    "Expected four uninterrupted reads from each surviving client.")
        outcome.update(marinaHttpCalls=owner.calls, marinaSourceReads=owner.reads)
    if restore is not None:
        verify_restored(restored, outcome, restored_requests, restored_receipt)
        source_tags += restored.call_tags
    require(len(set(sent)) == len(sent) and len(set(source_tags)) == len(source_tags),
            "Request tags overlapped.")
    require(starts == initializations(pair), "Expected continuous use after discovery.")
    if post_failure_call:
        expected_anna_calls = 3 if outcome["outcome"] == "sourceUnavailable" else 2
        peer_count = 4 if owner is not None else 3
        expected_reads = 2 + peer_count + len(restored_requests) + len(owner_requests)
        require(len(first_requests) == 3 and len(peer_requests) == peer_count and len(receipts) == expected_reads,
                "Unexpected request or distinct source read count.")
        require(first.valid and peer.valid and first.calls == expected_anna_calls
                and first.reads == 2 and first.receipt == held_receipt and peer.calls == peer.reads == peer_count
                and first.call_tags == first_requests[:expected_anna_calls]
                and peer.call_tags == peer_requests
                and pair.unavailable_reply_sent.is_set() == (expected_anna_calls == 3)
                and discoveries == listings(pair),
                "Unexpected source activity after the additional request.")
        outcome.update({"annaHttpCalls": first.calls, "annaSourceReads": first.reads,
                        "borisHttpCalls": peer.calls, "borisSourceReads": peer.reads,
                        "distinctRequestTags": len(set(sent)), "distinctHttpTags": len(set(source_tags)),
                        "distinctSourceReads": len(receipts), "documentsReceived": len(receipts) - 1,
                        "documentTitle": title, "documentMarker": marker, "verifiedOrder": steps})
        return starts, outcome
    require(len(set(source_tags)) == len(receipts), "Request tags overlapped.")
    return starts


def run(*, empty_held_reply=False, post_failure_call=False, reconnect=False, restore=False, with_owner=False):
    require(not with_owner or restore, "The owner check requires restoration.")
    require(not restore or reconnect, "Expected empty discovery before restoration.")
    require(not reconnect or post_failure_call, "Expected a new request before reconnecting.")
    with runbooks_http.paired_fixture(empty_held_reply=empty_held_reply,
                                      post_failure_call=post_failure_call,
                                      withdraw_after_refusal=reconnect, with_owner=with_owner) as pair:
        readers = original_readers(pair)
        require(len(readers) == (3 if with_owner else 2) and all(s.url == pair.anna.url for s in readers),
                "Expected one fixture endpoint.")
        with ExitStack() as clients:
            original = clients.enter_context(ExitStack())
            anna, first_home = original.enter_context(check.isolated_client(pair.anna, reader="anna"))
            boris, second_home = clients.enter_context(check.isolated_client(pair.boris, reader="boris"))
            require(anna.process.pid != boris.process.pid and not first_home.samefile(second_home),
                    "Expected two separate clients and profiles.")

            original_pids = {anna.process.pid, boris.process.pid}
            surviving_homes = [second_home]
            if with_owner:
                marina, owner_home = clients.enter_context(check.isolated_client(pair.marina, reader="marina"))
                require(marina.process.pid not in original_pids and not owner_home.samefile(first_home)
                        and not owner_home.samefile(second_home), "Expected a separate owner process and profile.")
                original_pids.add(marina.process.pid)
                surviving_homes.append(owner_home)

            def survivor_receipts():
                return tuple(s.receipt for s in readers[1:])

            def separate_home(home):
                return all(not home.samefile(other) for other in surviving_homes)

            at_reconnect = None
            previous_home = previous_pid = None
            restored = None

            def reopen_anna():
                nonlocal at_reconnect, previous_home, previous_pid
                require(at_reconnect is None and pair.unavailable_reply_sent.is_set()
                        and all(s.calls == s.reads == 2 for s in readers[1:]),
                        "Expected one reconnect after the refusal, before the peer's last read.")
                # A late discovery by the retiring profile cannot certify its replacement.
                before = initializations(pair), listings(pair)
                original.close()
                require(not first_home.exists() and before == (initializations(pair), listings(pair)),
                        "Unexpected activity while closing the first client.")
                with check.isolated_client(pair.anna, reader="anna") as (fresh, home):
                    require(fresh.process.pid not in original_pids and home != first_home and separate_home(home),
                            "Expected a fresh client and profile for the same reader.")
                    thread = check.start_replacement(fresh.rpc, pair.anna)
                    check.check_empty_status(fresh.rpc, pair.anna, thread,
                                             expected_calls=3, expected_reads=2)
                    after = initializations(pair), listings(pair)
                require(not home.exists() and after == (initializations(pair), listings(pair))
                        and all(s.calls == s.reads == 2 for s in readers[1:]),
                        "Unexpected activity while closing the fresh client.")
                at_reconnect = survivor_receipts()
                previous_home, previous_pid = home, fresh.process.pid

            @contextmanager
            def restore_anna():
                nonlocal restored
                require(previous_home is not None and not previous_home.exists() and not first_home.exists()
                        and all(path.exists() for path in surviving_homes),
                        "Expected only the original peers before restoring the fixture.")
                if with_owner:
                    require(all(s.calls == s.reads == 3 for s in readers[1:])
                            and set(at_reconnect).isdisjoint(survivor_receipts()),
                            "Both surviving clients must read while Anna's tool is absent.")
                else:
                    require(at_reconnect == survivor_receipts(), "Unexpected read before restoring the fixture.")
                restored = pair.restore_anna()
                with check.isolated_client(restored, reader="anna") as (new, home):
                    require(new.process.pid not in original_pids and new.process.pid != previous_pid
                            and home not in (first_home, previous_home) and separate_home(home),
                            "Expected a separate profile for the restored reader.")
                    yield restored, new.rpc, check.start_replacement(new.rpc, restored)
                require(not home.exists(), "The restored client's temporary profile remains.")

            first_rpc = partial(anna.rpc, tool_reply=read_or_empty_404) if empty_held_reply else anna.rpc
            if post_failure_call:
                def first_rpc(method, params):
                    decoder = (read_or_client_error if pair.empty_reply_sent.is_set()
                               else read_or_empty_404)
                    return anna.rpc(method, params, tool_reply=decoder)

                starts, outcome = exercise(pair, first_rpc, boris.rpc, empty_held_reply=empty_held_reply,
                                           post_failure_call=True, reconnect=reopen_anna if reconnect else None,
                                           restore=restore_anna if restore else None,
                                           owner_rpc=marina.rpc if with_owner else None)
                active = readers if restored is None else (*readers, restored)
                source_activity = activity(active)
            else:
                starts = exercise(pair, first_rpc, boris.rpc, empty_held_reply=empty_held_reply)
    require(not first_home.exists() and not any(path.exists() for path in surviving_homes),
            "A temporary profile remains.")
    expected_anna_calls = outcome["annaHttpCalls"] if post_failure_call else 2
    expected_peer_calls = 4 if with_owner else (3 if empty_held_reply else 2)
    require(starts == initializations(pair) and pair.anna.valid
            and pair.anna.calls == expected_anna_calls and pair.anna.reads == 2
            and all(s.valid and s.calls == s.reads == expected_peer_calls for s in readers[1:]),
            "Unexpected source activity.")
    if post_failure_call:
        require(source_activity == activity(active)
                and pair.unavailable_reply_sent.is_set() == (outcome["outcome"] == "sourceUnavailable"),
                "Unexpected source activity.")
        continuity = {"originalThreads": True}
        if reconnect:
            require(at_reconnect and all(at_reconnect) and all(survivor_receipts())
                    and set(at_reconnect).isdisjoint(survivor_receipts()),
                    "Missing a fresh peer read after reconnecting.")
            continuity = {"freshProfileRelistedEmpty": True, "peerReadAfterReconnect": True,
                          "peerOriginalThread": True}
        if restore:
            require(restored is not None and restored.valid and restored.calls == restored.reads == 1,
                    "Missing read on the restored fixture.")
            starts = (starts[0] + restored.methods.count("initialize"), *starts[1:])
            continuity.update(fixtureRestoredByDriver=True, restoredProfileRead=True, peerReadAfterRestore=True)
        if with_owner:
            continuity.update(ownerOriginalThread=True, ownerReadWhileHeld=True, ownerReadAfterRestore=True,
                              bothReadWhileToolAbsent=True)
        return {"client": check.VERSION, "transport": "direct loopback HTTP",
                "tool": runbooks_http.TOOL, "separateProfiles": True, "sameEndpoint": True,
                **continuity, "discoveryBeforeRead": True,
                "initializations": list(starts), "heldHttp404": True, "peerReadWhileHeld": True,
                "peerReadAfterNewRequest": True, "postFailureCall": outcome,
                "signInTested": False, "hubTested": False, "revocationTested": False}
    if empty_held_reply:
        return {"heldHttp404": True, "peerReadWhileHeld": True, "peerReadAfterFailure": True,
                "distinctSourceReads": 5, "documentsReceived": 4}
    return {"client": check.VERSION, "transport": "direct loopback HTTP", "tool": runbooks_http.TOOL,
            "separateProfiles": True, "sameEndpoint": True, "discoveryBeforeRead": True,
            "peerReadWhileHeld": True, "heldReplyMatched": True, "distinctReceipts": 4,
            "signInTested": False, "hubTested": False, "revocationTested": False}


def main(*, post_failure_call=False, reconnect=False, restore=False, with_owner=False):
    try:
        if post_failure_call or reconnect or restore or with_owner:
            restore = restore or with_owner
            report = run(empty_held_reply=True, post_failure_call=True, reconnect=reconnect or restore,
                         restore=restore, with_owner=with_owner)
            print(json.dumps(report, indent=2))
            return 0 if report["postFailureCall"]["sourceRefusalConfirmed"] else 1
        report = run()
        report["emptyHeldReply"] = run(empty_held_reply=True)
        print(json.dumps(report, indent=2))
    except check.CheckFailed as failure:
        print(str(failure), file=sys.stderr)
        return 1
    except (OSError, subprocess.SubprocessError, ValueError, LookupError, TypeError, AttributeError, RuntimeError):
        print("Could not verify the three local clients." if with_owner else
              "Could not verify the two local clients.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    if sys.argv[1:] not in ([], ["--post-failure-call"], ["--reconnect-after-refusal"],
                            ["--restore-after-refusal"], ["--restore-with-owner"]):
        sys.exit("Use one of --post-failure-call, --reconnect-after-refusal, "
                 "--restore-after-refusal or --restore-with-owner.")
    sys.exit(main(post_failure_call=sys.argv[1:] == ["--post-failure-call"],
                  reconnect=sys.argv[1:] == ["--reconnect-after-refusal"],
                  restore=sys.argv[1:] == ["--restore-after-refusal"],
                  with_owner=sys.argv[1:] == ["--restore-with-owner"]))
