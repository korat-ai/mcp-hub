"""Rehearse one or both installed Codex clients losing a synthetic tool."""

from contextlib import ExitStack
import json
import os
from pathlib import Path
import secrets
import sys

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parent))

import codex_http_check as check
from codex_http_check import require
from codex_paired_read import DISCOVERY
import runbooks_http as fixture


class Profile:
    def __init__(self, slot, stack, seen):
        self.slot, self.seen = slot, seen
        self.start, self.path = stack.enter_context(check.isolated_profile(slot, reader=slot.reader))
        self.directory = self.path.stat()
        self.marker = self.path / ".direct-read-check"
        self.identity = secrets.token_hex(16)
        with self.marker.open("x", encoding="ascii") as stream:
            stream.write(self.identity)
        self.process = stack.enter_context(ExitStack())
        self.history, self.tags = [], []
        self.reads = self.empty = 0
        self.visible_title = self.empty_title = self.receipt = self.refusal = None

    def verify(self):
        s = self.slot
        require(s.valid and [m for m in s.methods if m != "ping"] == self.history
                and s.reads == self.reads and s.receipt == self.receipt and s.refusal == self.refusal
                and s.call_tags == self.tags
                and s.empty_listings == self.empty and s.last_empty_title == self.empty_title
                and s.last_visible_title == self.visible_title, "Unexpected activity at the fixture.")

    def remember(self, value):
        require(isinstance(value, str) and value and value not in self.seen, "Missing or repeated test marker.")
        self.seen.add(value)
        return value

    def discovery(self, visible):
        self.history.extend(DISCOVERY)
        if visible:
            title = self.visible_title = self.remember(self.slot.last_visible_title)
        else:
            self.empty += 1
            title = self.empty_title = self.remember(self.slot.last_empty_title)
        self.verify()
        return title

    def open(self, visible):
        self.verify()
        self.slot.first_list_sent.clear()
        self.client, path = self.process.enter_context(self.start())
        require(path == self.path and os.path.samestat(self.directory, path.stat()) and self.marker.is_file()
                and self.marker.read_text(encoding="ascii") == self.identity, "Unexpected profile change.")
        self.thread = self.remember(check.start_thread(self.client.rpc))
        require(self.slot.first_list_sent.wait(10), "Missing startup discovery.")
        self.discovery(visible)
        self.refresh(visible)

    def refresh(self, visible):
        self.verify()
        listing = check.status(self.client.rpc, self.thread)
        title = self.discovery(visible)
        check.verify_listing(listing, empty_title=None if visible else title)
        info = listing["data"][0].get("serverInfo")
        require(isinstance(info, dict) and info.get("name") == "synthetic-runbooks"
                and info.get("version") == "1" and info.get("title") == title, "Stale discovery.")

    def call(self, available):
        self.verify()
        tag = self.remember(secrets.token_hex(16))
        response = self.client.rpc("mcpServer/tool/call", {
            "threadId": self.thread, "server": check.SERVER, "tool": fixture.TOOL,
            "arguments": {"runbook_id": "release-rollback"}, "_meta": {fixture.REQUEST_TAG: tag},
        })
        self.tags.append(tag)
        self.history.append("tools/call")
        if available:
            self.reads += 1
            self.receipt = self.remember(self.slot.receipt)
            check.verify_read(response, self.receipt, stamped=True)
        else:
            self.refusal = self.remember(self.slot.refusal)
            check.verify_unavailable(response, refusal=self.refusal)
        self.verify()


def start_readers(profiles, stack, rows, *, both_visible):
    seen = set()
    slots = (profiles.first, profiles.second, profiles.owner)
    require(len({s.url for s in slots}) == 1 and tuple(s.reader for s in slots) == ("first", "second", "marina"),
            "Expected three test slots on the same URL.")
    readers = [Profile(s, stack, seen) for s in slots]
    require(len({r.path for r in readers}) == 3, "Expected distinct temporary profiles.")
    if both_visible:
        profiles.show_second.set()
    for reader in readers:
        reader.open(both_visible or reader.slot is not profiles.second)
    require(len({r.client.process.pid for r in readers}) == 3, "Expected distinct installed clients.")

    def call(phase, reader, available, *, stopped=None):
        reader.call(available)
        for active in readers:
            active.verify()
            require((active.client.process.poll() is None) == (active is not stopped),
                    "Unexpected process state during a read.")
        rows.append([phase, reader.slot.reader, "document" if available else "unavailable"])

    return readers, call


def exercise(profiles, *, second_first):
    rows = []
    with ExitStack() as stack:
        readers, call = start_readers(profiles, stack, rows, both_visible=False)
        a, b, owner = readers
        order = (b, a) if second_first else (a, b)
        call("initial", a, True)
        call("initial", b, False)
        call("initial", owner, True)
        profiles.show_second.set()
        b.refresh(True)
        for r in order:
            call("bothVisible", r, True)
        call("bothVisible", owner, True)

        # Use the original threads and their last known tool name before any
        # manual refresh. An empty listing by itself never proves a refusal.
        profiles.hide_both.set()
        for r in order:
            call("beforeRefresh", r, False)
        call("beforeRefresh", owner, True)
        for r in order:
            r.refresh(False)
            call("afterRefresh", r, False)
        call("afterRefresh", owner, True)

        for index, r in enumerate(order, 1):
            r.process.close()
            call(f"stopped{index}", owner, True, stopped=r)
            r.open(False)
            for current in order:
                call(f"restart{index}", current, False)
            call(f"restart{index}", owner, True)
    return readers, rows


def run(*, second_first=False):
    with fixture.two_profile_fixture() as profiles:
        readers, rows = exercise(profiles, second_first=second_first)
    for reader in readers:
        reader.verify()
        require(not reader.path.exists(), "Temporary profile still present.")
    require([(len(r.tags), r.reads) for r in readers] == [(6, 2), (6, 1), (8, 8)], "Incomplete run.")
    return {"version": check.VERSION, "directFixture": True, "signIn": False,
            "firstRestart": "second" if second_first else "first",
            "title": fixture.load_contract()["result"]["title"], "attempts": rows}


def run_selective(selected, decide):
    """Use the confirmed reader, never the row position, to change the example."""
    require(selected in ("first", "second"), "Expected a reader to withdraw.")
    rows = []
    with fixture.two_profile_fixture() as profiles, ExitStack() as stack:
        readers, call = start_readers(profiles, stack, rows, both_visible=True)
        target = next(r for r in readers if r.slot.reader == selected)
        original = {r: (r.client.process, r.thread) for r in readers}

        def sample(phase, *, withdrawn=False, stopped=None):
            for r in readers:
                if r is stopped:
                    continue
                if phase != "restart" or r is not target:
                    process, thread = original[r]
                    require(r.client.process is process and r.thread == thread, "Unexpected reconnection.")
                call(phase, r, not withdrawn or r is not target, stopped=stopped)

        sample("initial")
        require(decide("cancel") is None, "Cancellation changed the selection.")
        sample("cancelled")
        confirmed = decide("confirm")
        require(confirmed == selected, "Expected confirmation for the selected reader.")
        profiles.hide_one(confirmed)
        sample("beforeRefresh", withdrawn=True)
        for reader in readers:
            reader.refresh(reader is not target)
        sample("afterRefresh", withdrawn=True)
        target.process.close()
        sample("stopped", withdrawn=True, stopped=target)
        target.open(False)
        require(target.client.process is not original[target][0], "Expected a new process.")
        sample("restart", withdrawn=True)
    for r in readers:
        r.verify()
        require(not r.path.exists(), "Temporary profile still present.")
        require((len(r.tags), r.reads) == ((5, 2) if r is target else (6, 6)), "Incomplete selective run.")
    return {"version": check.VERSION, "directFixture": True, "signIn": False, "withdrawn": confirmed,
            "title": fixture.load_contract()["result"]["title"], "attempts": rows}


def run_replacement(decide):
    """Withdraw first, approve second, and activate second on separate decisions."""
    rows = []
    with fixture.two_profile_fixture() as profiles, ExitStack() as stack:
        readers, call = start_readers(profiles, stack, rows, both_visible=False)
        first, second, owner = readers
        original = {r: (r.client.process, r.thread) for r in readers}

        def sample(phase, first_available, second_available, *, stopped=None):
            for reader, available in zip(readers, (first_available, second_available, True)):
                if reader is stopped or (phase == "revoked" and reader is second):
                    continue
                if phase != "restart" or reader is not first:
                    process, thread = original[reader]
                    require(reader.client.process is process and reader.thread == thread, "Unexpected reconnection.")
                call(phase, reader, available, stopped=stopped)

        def decision(phase, expected):
            selected = decide(phase)
            require(isinstance(selected, str) and selected == expected, f"Unexpected {phase} decision.")
            return selected

        sample("initial", True, False)
        profiles.hide_one(decision("revoke", "first"))
        sample("revoked", False, False)
        first.refresh(False)
        second.refresh(False)
        sample("refreshed", False, False)

        decision("approve", "second")
        first.refresh(False)
        second.refresh(False)
        sample("approved", False, False)

        decision("activate", "second")
        profiles.show_second.set()
        first.refresh(False)
        second.refresh(True)
        sample("activated", False, True)
        first.process.close()
        sample("stopped", False, True, stopped=first)
        first.open(False)
        require(first.client.process is not original[first][0], "Expected a new process.")
        sample("restart", False, True)
    for reader in readers:
        reader.verify()
        require(not reader.path.exists(), "Temporary profile still present.")
    require([(len(r.tags), r.reads) for r in readers] == [(6, 1), (6, 3), (7, 7)],
            "Incomplete replacement run.")
    return {"version": check.VERSION, "directFixture": True, "signIn": False,
            "title": fixture.load_contract()["result"]["title"], "attempts": rows}


def main(argv=()):
    args = tuple(argv)
    if args not in ((), ("--withdraw-one",), ("--replace-approval",)):
        return 2
    try:
        if args == ("--replace-approval",):
            choices = {"revoke": "first", "approve": "second", "activate": "second"}
            print(json.dumps(run_replacement(choices.__getitem__)))
        elif args == ("--withdraw-one",):
            def example(reader):
                return run_selective(reader, lambda phase: reader if phase == "confirm" else None)
            print(json.dumps([example("first"), example("second")]))
        else:
            print(json.dumps([run(), run(second_first=True)]))
    except check.CheckFailed as failure:
        print(str(failure), file=sys.stderr)
        return 1
    except Exception:
        print("Two-profile Runbooks check incomplete.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
