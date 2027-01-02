"""Check two Runbooks connections at the same local URL in one installed Codex profile."""

from contextlib import contextmanager
from functools import partial
import json
from pathlib import Path
import subprocess
import sys

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))

import codex_http_check as check
from codex_http_check import require
import codex_paired_read as paired
import runbooks_http


def verify_pair(listing, titles, *, first_empty=False):
    wire = json.dumps(listing)
    require(all(marker not in wire for marker in (runbooks_http.load_contract()["result"]["marker"],
                                                  "SYNTHETIC-CHECKLIST-v1")),
            "Document returned during discovery.")
    require(set(listing) <= {"data", "nextCursor"}, "Unexpected supplementary discovery data.")
    rows = listing["data"]
    names = (check.SERVER, check.SECOND_SERVER)
    require(listing.get("nextCursor") is None and isinstance(rows, list) and len(rows) == 2
            and {s["name"] for s in rows} == set(names), "Expected both configured names exactly once.")
    expected_tool = {**runbooks_http.load_contract()["tool"], "name": runbooks_http.TOOL}
    for server in rows:
        name = server["name"]
        require(set(server) <= {"name", "tools", "authStatus", "serverInfo", "resources", "resourceTemplates"}
                and server.get("resources", []) == [] and server.get("resourceTemplates", []) == [],
                "Unexpected supplementary discovery data.")
        check.verify_listing({**listing, "data": [server]}, server_name=name,
                             empty_title=titles[name] if first_empty and name == check.SERVER else None)
        info = server.get("serverInfo")
        require(isinstance(info, dict) and info.get("name") == "synthetic-runbooks"
                and info.get("version") == "1" and info.get("title") == titles[name],
                "Expected a fresh listing for this connection.")
        require(info == {"name": "synthetic-runbooks", "version": "1", "title": titles[name],
                         **{key: None for key in ("description", "icons", "websiteUrl") if key in info}},
                "Unexpected supplementary discovery data.")
        expected = {} if first_empty and name == check.SERVER else {runbooks_http.TOOL: expected_tool}
        require(json.dumps(server["tools"], sort_keys=True) == json.dumps(expected, sort_keys=True),
                "Unexpected tool definition.")


def expected_history():
    start = paired.DISCOVERY * 2
    calls = ["tools/call"]
    return start + calls * 3 + paired.DISCOVERY, start + calls * 2 + paired.DISCOVERY + calls


def verify_history(pair):
    # Compare the entire history, including the gaps between intermediate checks.
    for s, methods in zip((pair.anna, pair.boris), expected_history()):
        require(s.valid and [m for m in s.methods if m != "ping"] == methods,
                "Unexpected activity in the complete connection history.")


def activity(pair):
    return tuple((s.valid, s.reads, s.receipt, tuple(s.call_tags), s.empty_listings, s.last_empty_title, s.last_visible_title,
                  tuple(m for m in s.methods if m != "ping")) for s in (pair.anna, pair.boris))


def exercise(pair, rpc, *, verify_second=None, receipts=None, discovery_titles=None, overlap=False):
    # These are two synthetic source slots. Both calls use the same installed
    # process, thread and tool. Only the locally configured server name differs.
    a, b = pair.anna, pair.boris
    require(a.url == b.url and a is not b, "Expected distinct readers on one endpoint.")
    thread = check.start_thread(rpc)
    # Startup opens both connections asynchronously. Asking for status
    # earlier can interleave two handshakes on the same fixture slot.
    for s in (a, b):
        require(s.first_list_sent.wait(10) and s.valid
                and [m for m in s.methods if m != "ping"] == paired.DISCOVERY,
                "Expected both startup lists before requesting status.")
    startup = (a.last_visible_title, b.last_visible_title)
    initial = check.status(rpc, thread)
    titles = {check.SERVER: a.last_visible_title, check.SECOND_SERVER: b.last_visible_title}
    require(all(isinstance(t, str) and t for t in (*startup, *titles.values()))
            and len(set((*startup, *titles.values()))) == 4, "Expected distinct startup and status titles.")
    verify_pair(initial, titles)
    for s in (a, b):
        require(s.valid and s.calls == s.reads == 0 and s.receipt is None,
                "Unexpected activity during discovery.")
        require([m for m in s.methods if m != "ping"] == paired.DISCOVERY * 2,
                "Expected initial status to discover both connections.")
    sent_a, sent_b = [], []
    first = check.bind_reader(rpc, a, thread, check.SERVER, sent_a)
    second = check.bind_reader(rpc, b, thread, check.SECOND_SERVER, sent_b)
    if receipts is None:
        receipts = set()
    require(not receipts and not discovery_titles, "Expected an empty read history.")

    def record(s, count):
        require(s.valid and s.calls == s.reads == count and isinstance(s.receipt, str)
                and s.receipt and s.receipt not in receipts, "Missing or repeated source read.")
        receipts.add(s.receipt)

    def read(s, count, result):
        record(s, count)
        require(isinstance(result, dict), "Expected a document from this connection.")
        if s is b and verify_second is not None:
            return verify_second(result, s.receipt)
        return check.verify_read(result, s.receipt, stamped=True)

    title, _ = read(a, 1, first())
    read(b, 1, second())
    require(not pair.held.is_set() and not pair.release.is_set(), "Unexpected early hold.")

    held = None

    @contextmanager
    def while_pending():
        nonlocal held
        try:
            require(pair.held.wait(10) and not pair.release.is_set() and not pair.empty_reply_sent.is_set()
                    and a.call_tags == sent_a, "Expected a held response on the first connection.")
            record(a, 2)
            held = a.receipt
            if overlap:
                read(b, 2, second())
                require(a.valid and pair.held.is_set() and not pair.release.is_set()
                        and not pair.empty_reply_sent.is_set(), "Second document arrived outside the hold.")
            yield
        finally:
            pair.release.set()

    require(first(while_pending=while_pending) is paired.EMPTY_404 and held and pair.empty_reply_sent.wait(1),
            "Expected a confirmed empty HTTP 404.")
    require(not pair.unavailable_reply_sent.is_set(), "Premature source refusal.")
    refusal = first()
    require(isinstance(refusal, dict) and refusal.get("isError") is True and refusal == {
        "isError": True, "content": [{"type": "text", "text": runbooks_http.UNAVAILABLE}]}
        and pair.unavailable_reply_sent.wait(1) and a.calls == 3 and a.reads == 2 and a.receipt == held,
        "Expected a new refusal without another read.")

    # Prove continuity before explicitly updating the tool lists.
    if not overlap:
        read(b, 2, second())
    for s, count in ((a, 3), (b, 2)):
        methods = [m for m in s.methods if m != "ping"]
        require(methods == paired.DISCOVERY * 2 + ["tools/call"] * count and not s.empty_listings,
                "Unexpected reconnect or discovery before refresh.")

    previous = (*startup, *titles.values())
    before = (len(a.methods), len(b.methods))
    refreshed = check.status(rpc, thread)
    for s, offset in zip((a, b), before):
        require([m for m in s.methods[offset:] if m != "ping"] == paired.DISCOVERY,
                "Expected one fresh discovery per connection.")
    require(a.empty_listings == 1 and isinstance(a.last_empty_title, str)
            and a.last_empty_title and a.last_empty_title not in previous
            and not b.empty_listings, "Only the first connection should lose the tool.")
    require(isinstance(b.last_visible_title, str) and b.last_visible_title and b.last_visible_title not in previous
            and b.last_visible_title != a.last_empty_title, "Expected a new title for the second connection.")
    verify_pair(refreshed, {check.SERVER: a.last_empty_title, check.SECOND_SERVER: b.last_visible_title},
                first_empty=True)
    read(b, 3, second())
    verify_history(pair)
    require(a.reads == 2 and a.receipt == held and a.call_tags == sent_a
            and b.call_tags == sent_b and len(set(sent_a + sent_b)) == 6 and len(receipts) == 5,
            "Unexpected activity on the two connections.")
    if discovery_titles is not None:
        discovery_titles.update((*previous, a.last_empty_title, b.last_visible_title))
    return {"documentTitle": title, "documentsReceived": 4, "distinctSourceReads": len(receipts),
            "distinctHttpCalls": len(sent_a + sent_b), "firstRefused": True, "onlyFirstRelistedEmpty": True,
            "secondReadBeforeRefresh": True, "secondReadAfterRefresh": True,
            **({"secondReadWhileHeld": True} if overlap else {})}


def run():
    with runbooks_http.paired_fixture(empty_held_reply=True, post_failure_call=True,
                                      withdraw_after_refusal=True, stamp_lists=True) as pair:
        with check.isolated_client(pair.anna, same_profile=True) as (client, profile):
            result = exercise(pair, partial(client.rpc, tool_reply=paired.read_or_empty_404))
            final = activity(pair)
    verify_history(pair)
    require(not profile.exists() and activity(pair) == final, "Unexpected activity during shutdown.")
    return {"client": check.VERSION, "transport": "direct loopback HTTP", "tool": runbooks_http.TOOL,
            "sameProfile": True, "sameEndpoint": True, "sameThread": True,
            "signInTested": False, "hubTested": False, "revocationTested": False, **result}


def main():
    try:
        print(json.dumps(run(), indent=2))
    except check.CheckFailed as failure:
        print(str(failure), file=sys.stderr)
        return 1
    except (OSError, subprocess.SubprocessError, ValueError, LookupError, TypeError, AttributeError, RuntimeError):
        print("Could not verify the two local connections.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    if len(sys.argv) != 1:
        sys.exit("This local client check accepts no arguments.")
    sys.exit(main())
