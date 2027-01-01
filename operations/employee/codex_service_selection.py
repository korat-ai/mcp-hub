"""Check one synthetic withdrawal with a sibling service and a namesake."""

from functools import partial
import json
from pathlib import Path
import subprocess
import sys

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))

import codex_http_check as check
from codex_http_check import require
from codex_paired_read import DISCOVERY
from codex_service_restart import verify_checklist, verify_control
import runbooks_http


def verify_rpc_reply(message, expected):
    require(isinstance(message, dict) and set(message) == {"id", "result"},
            "Unexpected service reply envelope.")
    return check.reply(message, expected)


def verify_document(slot, response, receipt):
    if slot == "sibling":
        return verify_checklist(response, receipt)
    if slot == "south":
        # Same display title as the original, different source and body.
        return verify_control(response, receipt, "Synthetic release rollback runbook", "SYNTHETIC-SOUTH-v1")
    return check.verify_read(response, receipt, stamped=True)


def exercise(fixture, rpc):
    slots = fixture.slots
    names = {"synthetic_" + key: key for key in check.SERVICE_SLOTS}
    require(set(slots) == set(names.values()) and all(s.reader == k for k, s in slots.items())
            and len({s.url for s in slots.values()}) == 1, "Expected four slots on one local URL.")
    rpc = partial(rpc, tool_reply=verify_rpc_reply, regular_reply=verify_rpc_reply)
    thread = check.start_thread(rpc)
    tags = {k: [] for k in slots}
    readers = {k: check.bind_reader(rpc, slots[k], thread, name, tags[k]) for name, k in names.items()}
    history = {k: [] for k in slots}
    receipts = dict.fromkeys(slots)
    refusal_receipts = dict.fromkeys(slots)
    empty_titles = dict.fromkeys(slots)
    visible_titles = dict.fromkeys(slots)
    empty_counts = dict.fromkeys(slots, 0)
    seen = set()
    documents, refusals = [], []
    listings = []

    def fresh(value):
        require(isinstance(value, str) and value and value not in seen, "Missing or repeated fixture evidence.")
        seen.add(value)

    def check_history():
        for k, s in slots.items():
            require(s.valid and [m for m in s.methods if m != "ping"] == history[k]
                    and s.call_tags == tags[k] and s.calls == history[k].count("tools/call")
                    and s.reads == sum(d[0] == k for d in documents)
                    and s.receipt == receipts[k] and s.refusal == refusal_receipts[k]
                    and s.empty_listings == empty_counts[k]
                    and s.last_empty_title == empty_titles[k] and s.last_visible_title == visible_titles[k],
                    "Unexpected activity on a local service.")

    def listing(hidden, *, startup=False):
        if startup:
            for s in slots.values():
                require(s.first_list_sent.wait(10), "Missing startup discovery.")
        else:
            reply = check.status(rpc, thread)
            require(isinstance(reply, dict), "Expected a service status response.")
            rows = reply.get("data")
            require(reply.get("nextCursor") is None and isinstance(rows, list) and len(rows) == len(names)
                    and all(isinstance(row, dict) and isinstance(row.get("name"), str) for row in rows)
                    and {r["name"] for r in rows} == set(names),
                    "Expected each service once in the same status response.")
            markers = (runbooks_http.load_contract()["result"]["marker"], "SYNTHETIC-SOUTH-v1",
                       "SYNTHETIC-CHECKLIST-v1")
            serialized = json.dumps(reply)
            require(not any(marker in serialized for marker in markers),
                    "Unexpected document during discovery.")
            require(set(reply) <= {"data", "nextCursor"}, "Unexpected supplementary discovery data.")
            by_name = {row["name"]: row for row in rows}
            tool = {**runbooks_http.load_contract()["tool"], "name": runbooks_http.TOOL}
        for name, k in names.items():
            s = slots[k]
            title = s.last_empty_title if k in hidden else s.last_visible_title
            fresh(title)
            if k in hidden:
                empty_counts[k] += 1
                empty_titles[k] = title
            else:
                visible_titles[k] = title
            history[k].extend(DISCOVERY)
            if not startup:
                row = by_name[name]
                require(set(row) <= {"name", "tools", "authStatus", "serverInfo", "resources", "resourceTemplates"}
                        and row.get("resources", []) == [] and row.get("resourceTemplates", []) == [],
                        "Unexpected supplementary discovery data.")
                check.verify_listing({"data": [row]}, server_name=name, empty_title=title if k in hidden else None)
                info = row.get("serverInfo")
                require(isinstance(info, dict) and info.get("name") == "synthetic-runbooks"
                        and info.get("version") == "1" and info.get("title") == title,
                        "Discovery came from the wrong service.")
                require(info == {"name": "synthetic-runbooks", "version": "1", "title": title,
                                 **{key: None for key in ("description", "icons", "websiteUrl") if key in info}},
                        "Unexpected supplementary discovery data.")
                expected = {} if k in hidden else {runbooks_http.TOOL: tool}
                require(json.dumps(row["tools"], sort_keys=True) == json.dumps(expected, sort_keys=True),
                        "Unexpected tool definition.")
        check_history()
        if not startup:
            listings.append([k for k in check.SERVICE_SLOTS if k not in hidden])

    def call(k, *, unavailable=False):
        source = slots[k]
        check_history()
        result = readers[k]()
        history[k].append("tools/call")
        fresh(source.call_tags[-1])
        if unavailable:
            fresh(source.refusal)
            check.verify_unavailable(result, refusal=source.refusal)
            require(source.receipt == receipts[k], "Unavailable service returned a new read.")
            refusal_receipts[k] = source.refusal
            refusals.append(k)
        else:
            fresh(source.receipt)
            title, marker = verify_document(k, result, source.receipt)
            receipts[k] = source.receipt
            documents.append([k, title, marker])
        check_history()

    listing({"fresh"}, startup=True)
    listing({"fresh"})
    call("original")
    call("sibling")
    call("south")
    call("fresh", unavailable=True)

    fixture.withdraw()
    call("original", unavailable=True)  # Use the previous discovery before refreshing.
    listing({"original", "fresh"})
    call("original", unavailable=True)  # A refreshed list must not revive the old document.
    call("sibling")
    call("south")
    call("fresh", unavailable=True)

    fixture.approve_new()
    listing({"original"})
    call("fresh")
    call("original", unavailable=True)
    call("sibling")
    call("south")
    report = {"client": check.VERSION, "transport": "direct loopback HTTP", "tool": runbooks_http.TOOL,
              "signInTested": False, "hubTested": False, "revocationTested": False,
              "visible": listings, "documents": documents, "refused": refusals,
              "distinctHttpCalls": sum(len(sent) for sent in tags.values()),
              "documentsReceived": len(documents), "refusals": len(refusals)}
    return report, check_history


def run():
    with runbooks_http.service_selection_fixture() as fixture:
        with check.isolated_profile(fixture.slots["original"], service_selection=True) as (start, path):
            with start() as (client, _):
                result, check_history = exercise(fixture, client.rpc)
    # The expected history belongs to the exercise. Sampling the fixture after
    # it returns could accidentally bless a late read before shutdown begins.
    check_history()
    require(not path.exists(), "Temporary profile still present.")
    return result


if __name__ == "__main__":
    if sys.argv[1:]:
        sys.exit("Usage: codex_service_selection.py")
    try:
        print(json.dumps(run(), indent=2))
    except check.CheckFailed as failure:
        sys.exit(str(failure))
    except (OSError, subprocess.SubprocessError, ValueError, LookupError, TypeError, AttributeError, RuntimeError):
        sys.exit("Could not verify synthetic service selection.")
