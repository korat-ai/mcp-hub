"""Rehearse two installed Codex clients losing one synthetic tool together."""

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


def exercise(profiles, *, second_first):
    seen = set()
    rows = []
    with ExitStack() as stack:
        slots = (profiles.first, profiles.second, profiles.owner)
        require(len({s.url for s in slots}) == 1 and tuple(s.reader for s in slots) == ("first", "second", "marina"),
                "Expected three test slots on the same URL.")
        a, b, owner = readers = [Profile(s, stack, seen) for s in slots]
        require(len({r.path for r in readers}) == 3, "Expected distinct temporary profiles.")
        order = (b, a) if second_first else (a, b)

        def call(phase, reader, available, *, stopped=None):
            reader.call(available)
            for active in readers:
                active.verify()
                require((active.client.process.poll() is None) == (active is not stopped),
                        "Unexpected process state during a read.")
            rows.append([phase, reader.slot.reader, "document" if available else "unavailable"])

        for r in readers:
            r.open(r is not b)
        require(len({r.client.process.pid for r in readers}) == 3, "Expected distinct installed clients.")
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


def main():
    try:
        print(json.dumps([run(), run(second_first=True)]))
    except check.CheckFailed as failure:
        print(str(failure), file=sys.stderr)
        return 1
    except Exception:
        print("Two-profile Runbooks check incomplete.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    if len(sys.argv) != 1:
        raise SystemExit(2)
    sys.exit(main())
