"""Two read-only services with identical tool names in one temporary Codex profile."""

from functools import partial
import json
from pathlib import Path
import secrets
import subprocess
import sys

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))

import codex_http_check as check
from codex_http_check import require
import codex_paired_read as paired
import codex_same_profile as same
import runbooks_http


def verify_checklist(response, receipt):
    """Match the second service by its whole document, independently of the first."""
    return verify_control(response, receipt, "Release checklist", "SYNTHETIC-CHECKLIST-v1",
                          label="checklist")


def verify_control(response, receipt, title, marker, *, label="control document"):
    """Match a control document by its complete result and current receipt."""
    expected = {"title": title, "marker": marker, "sourceReceipt": receipt,
                "document": f"# {title}\n\nFixture: {marker}\n\nThis document is read-only."}
    require(isinstance(response, dict) and set(response) <= {"content", "structuredContent", "_meta", "isError"}
            and response.get("_meta") == {"sourceReceipt": receipt}
            and isinstance(response.get("content"), list) and len(response["content"]) == 1
            and isinstance(response["content"][0], dict) and set(response["content"][0]) == {"type", "text"},
            f"Unexpected supplementary data in the {label}.")
    try:
        content = response["content"]
        require(isinstance(receipt, str) and receipt and isinstance(content, list) and len(content) == 1
                and content[0]["type"] == "text" and isinstance(content[0]["text"], str)
                and (response.get("isError") is False or response.get("isError") is None)
                and response["structuredContent"] == expected, f"Expected a fresh {label}.")
        actual = json.loads(content[0]["text"], object_pairs_hook=runbooks_http.unique_object)
    except (ValueError, LookupError, TypeError, AttributeError):
        raise check.CheckFailed(f"Malformed {label}.") from None
    require(actual == expected, f"{label.capitalize()} text did not match the source.")
    return title, marker


def verify_restart(pair, before, receipts):
    """Include the complete handoff between processes and the last shutdown."""
    a, b = pair.anna, pair.boris
    after = same.activity(pair)
    require(len(before) == 2 and before[0][2] != before[1][2], "Incomplete original process evidence.")
    for i, (valid, reads, receipt, tags, empty, hidden, shown, methods) in enumerate(before):
        require(methods == tuple(same.expected_history()[i]), "Unexpected activity at the process boundary.")
        new_valid, new_reads, new_receipt, new_tags, new_empty, new_hidden, new_shown, history = after[i]
        require(valid and new_valid and reads == 2 + i and receipt in receipts
                and len(tags) == 3 and len(new_tags) == 4 and new_tags[:-1] == tags
                and history == methods + tuple(paired.DISCOVERY * 2 + ["tools/call"]),
                "Incomplete or repeated delivery after restart.")
        require(new_reads == reads + i and (new_receipt == receipt if not i else new_receipt not in receipts),
                "Unexpected source read after restart.")
        require((empty, new_empty) == ((1, 3) if not i else (0, 0))
                and (new_shown == shown if not i else new_hidden is hidden is None),
                "Unexpected discovery after restart.")
    previous = {value for row in before for value in row[5:7]}
    current = (a.last_empty_title, b.last_visible_title)
    tags = a.call_tags + b.call_tags
    require(len(receipts) == 5 and len(set(tags)) == 8 and len(set(current)) == 2
            and not previous.intersection(current)
            and all(isinstance(x, str) and x for x in (*tags, *current, b.receipt)),
            "Missing or stale delivery evidence after restart.")


def verify_discovery(pair, before, cycles):
    """Require each discovery to finish before sending the next app-server request."""
    after = same.activity(pair)
    for i, (valid, reads, receipt, tags, empty, hidden, shown, methods) in enumerate(before):
        now_valid, now_reads, now_receipt, now_tags, now_empty, now_hidden, now_shown, history = after[i]
        require(valid and now_valid and (now_reads, now_receipt, now_tags) == (reads, receipt, tags)
                and history == methods + tuple(paired.DISCOVERY * cycles),
                "Expected an exact restart discovery cycle without reads.")
        require(now_empty == empty + (cycles if not i else 0)
                and (now_shown == shown if not i else now_hidden is hidden is None),
                "Unexpected discovery during restart.")
    return pair.anna.last_empty_title, pair.boris.last_visible_title


def restart(pair, rpc, before, receipts, *, previous_titles):
    a, b = pair.anna, pair.boris
    thread = check.start_thread(rpc)
    for source in (a, b):
        require(source.first_list_sent.wait(10), "Missing discovery on the new process.")
    previous = set(previous_titles)
    require(len(previous) == 6 and {row[6] for row in before}.issubset(previous)
            and before[0][5] in previous, "Expected all six original discovery titles.")
    startup = verify_discovery(pair, before, 1)
    require(all(isinstance(t, str) and t for t in startup) and len(set(startup)) == 2
            and not previous.intersection(startup), "Stale startup status on the new process.")
    listing = check.status(rpc, thread)
    current = verify_discovery(pair, before, 2)
    require(all(isinstance(t, str) and t for t in current) and len(set((*startup, *current))) == 4
            and not previous.intersection(current), "Expected independent startup and status discoveries after restart.")
    titles = dict(zip((check.SERVER, check.SECOND_SERVER), current))
    same.verify_pair(listing, titles, first_empty=True)

    def call(name, source):
        tag = secrets.token_hex(16)
        old = list(source.call_tags)
        response = rpc("mcpServer/tool/call", {
            "threadId": thread, "server": name, "tool": runbooks_http.TOOL,
            "arguments": {"runbook_id": "release-rollback"},
            "_meta": {runbooks_http.REQUEST_TAG: tag},
        })
        require(source.valid and source.call_tags == old + [tag], "Missing HTTP request after restart.")
        return response

    denied = call(check.SERVER, a)
    require(denied == {"isError": True, "content": [{"type": "text", "text": runbooks_http.UNAVAILABLE}]}
            and denied["isError"] is True and a.reads == 2 and a.receipt == before[0][2],
            "Expected another refusal without a source read.")
    title, marker = verify_checklist(call(check.SECOND_SERVER, b), b.receipt)
    verify_restart(pair, before, receipts)
    return title, marker


def run(*, overlap=False):
    receipts, titles = set(), set()
    with runbooks_http.service_fixture() as pair:
        with check.isolated_profile(pair.anna, same_profile=True) as (start, profile):
            config = profile / "config.toml"
            snapshot = config.read_bytes()
            identity = profile.stat()
            with start() as (first, path):
                require(profile == path, "Unexpected temporary profile.")
                result = same.exercise(pair, partial(first.rpc, tool_reply=paired.read_or_empty_404),
                                       verify_second=verify_checklist, receipts=receipts, discovery_titles=titles,
                                       overlap=overlap)
                before = same.activity(pair)
            require(first.process.poll() == 0 and same.activity(pair) == before,
                    "Unexpected activity as the original process stopped.")
            require(config.read_bytes() == snapshot, "Profile changed on shutdown.")
            pair.prepare_restart()
            with start() as (second, path):
                require(first.process is not second.process and profile == path
                        and (profile.stat().st_dev, profile.stat().st_ino) == (identity.st_dev, identity.st_ino)
                        and config.read_bytes() == snapshot, "The new process must use the original profile.")
                title, marker = restart(pair, second.rpc, before, receipts, previous_titles=titles)
                final = same.activity(pair)
            require(second.process.poll() == 0 and config.read_bytes() == snapshot,
                    "The new process did not stop cleanly.")
    verify_restart(pair, before, receipts)
    require(not profile.exists() and same.activity(pair) == final, "Unexpected change during final shutdown.")
    return {"client": check.VERSION, "transport": "direct loopback HTTP", "tool": runbooks_http.TOOL,
            "signInTested": False, "hubTested": False, "revocationTested": False,
            "firstProcess": result, "secondService": title, "secondMarker": marker,
            "reusedProfile": True, "clientProcesses": 2, "newProcessFirstSourceRefused": True,
            "newProcessSecondSourceRead": True, "distinctHttpCalls": pair.anna.calls + pair.boris.calls,
            "distinctSourceReads": pair.anna.reads + pair.boris.reads,
            "documentsReceived": result["documentsReceived"] + 1}


if __name__ == "__main__":
    if sys.argv[1:] not in ([], ["--read-while-held"]):
        sys.exit("Usage: codex_service_restart.py [--read-while-held]")
    try:
        print(json.dumps(run(overlap=bool(sys.argv[1:])), indent=2))
    except check.CheckFailed as failure:
        sys.exit(str(failure))
    except (OSError, subprocess.SubprocessError, ValueError, LookupError, TypeError, AttributeError, RuntimeError):
        sys.exit("Could not verify the two local services.")
