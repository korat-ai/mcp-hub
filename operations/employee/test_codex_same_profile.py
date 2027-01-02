"""Controls for a single thread with two aliases, without processes or network."""

from contextlib import contextmanager, nullcontext
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Event
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import codex_http_check as check
import codex_paired_read as paired
import codex_same_profile as same
import runbooks_http


class SameProfileTests(unittest.TestCase):
    def scenario(self, fault=None, *, reverse=False, delayed=(), shutdown=None, overlap=False):
        contract = runbooks_http.load_contract()
        tool = dict(contract["tool"], name=runbooks_http.TOOL)
        document = contract["result"]

        def source(reader):
            return runbooks_http._Evidence("http://127.0.0.1:8080/mcp/test", 8080, reader=reader)

        pair = SimpleNamespace(anna=source("anna"), boris=source("boris"),
                               held=Event(), release=Event(),
                               empty_reply_sent=Event(), unavailable_reply_sent=Event())
        aliases = {check.SERVER: pair.anna, check.SECOND_SERVER: pair.boris}
        order = []
        issued = {alias: [] for alias in aliases}
        injected = Event()
        discoveries = 0

        def listing(alias, current, refreshed):
            tools = {runbooks_http.TOOL: tool}
            status = {"name": alias, "authStatus": "unsupported", "tools": tools}
            hidden = refreshed and current is pair.anna
            if hidden:
                status["tools"] = {}
            status["serverInfo"] = {
                "name": "synthetic-runbooks", "version": "1",
                "title": current.last_empty_title if hidden else current.last_visible_title,
            }
            return status

        def rpc(method, params, *, while_pending=None):
            nonlocal discoveries
            if method == "thread/start":
                order.append("thread")
                for source in aliases.values():
                    if source.reader in delayed:
                        def finish_startup(timeout, s=source):
                            self.assertGreater(timeout, 0)
                            self.assertEqual(order, ["thread"])
                            s.methods.extend(paired.DISCOVERY)
                            s.last_visible_title = "startup-" + s.reader
                            return True
                        source.first_list_sent = SimpleNamespace(wait=finish_startup)
                    elif source is pair.boris and fault == "startup-not-ready":
                        injected.set()
                        source.first_list_sent = SimpleNamespace(wait=lambda timeout: False)
                    else:
                        source.methods.extend(paired.DISCOVERY)
                        source.last_visible_title = "startup-" + source.reader
                        source.first_list_sent.set()
                return {"thread": {"id": "one-thread"}}
            self.assertEqual(params["threadId"], "one-thread")
            if method == "mcpServerStatus/list":
                discoveries += 1
                refreshed = discoveries == 2
                order.append("refresh" if refreshed else "discover")
                rows = []
                for alias, current in aliases.items():
                    if refreshed and fault == "no-fresh-initialize" and current is pair.anna:
                        injected.set()
                        current.methods.append("tools/list")
                    else:
                        current.methods.extend(paired.DISCOVERY)
                    if not refreshed:
                        current.last_visible_title = "initial-" + current.reader
                    elif current is pair.anna:
                        current.last_empty_title = "fresh-empty-title"
                        current.empty_listings += 1
                    else:
                        current.last_visible_title = "fresh-visible-title"
                        if fault == "cross-source-visible-title":
                            injected.set()
                            current.last_visible_title = pair.anna.last_empty_title
                    rows.append(listing(alias, current, refreshed))
                if not refreshed and fault == "swapped-first-status":
                    injected.set()
                    rows[0]["name"], rows[1]["name"] = rows[1]["name"], rows[0]["name"]
                if not refreshed and fault == "startup-title-reused":
                    injected.set()
                    pair.anna.last_visible_title = rows[0]["serverInfo"]["title"] = "startup-anna"
                if refreshed and fault == "swapped-aliases":
                    injected.set()
                    rows[0]["name"], rows[1]["name"] = rows[1]["name"], rows[0]["name"]
                if refreshed and fault == "cached-alias":
                    injected.set()
                    rows[0] = listing(check.SERVER, pair.anna, False)
                if refreshed and fault == "stale-title":
                    injected.set()
                    rows[0]["serverInfo"]["title"] = "previous-empty-title"
                if refreshed and fault == "cached-second":
                    injected.set()
                    rows[1] = listing(check.SECOND_SERVER, pair.boris, False)
                    rows[1]["serverInfo"]["title"] = "initial-boris"
                if refreshed and fault == "missing-visible-title":
                    injected.set()
                    del rows[1]["serverInfo"]["title"]
                if refreshed and fault == "stale-visible-title":
                    injected.set()
                    rows[1]["serverInfo"]["title"] = "previous-visible-title"
                if refreshed and fault == "missing-source-visible-title":
                    injected.set()
                    pair.boris.last_visible_title = None
                if not refreshed and fault == "duplicated-alias":
                    injected.set()
                    rows[1]["name"] = check.SERVER
                if not refreshed and fault == "missing-alias":
                    injected.set()
                    rows.pop()
                if not refreshed and fault == "wrong-tool":
                    injected.set()
                    rows[1]["tools"] = {"other": tool}
                if reverse:
                    rows.reverse()
                if fault == ("document-on-refresh" if refreshed else "document-on-start"):
                    injected.set()
                    return {"data": rows, "extra": document}
                return {"data": rows}

            self.assertEqual(method, "mcpServer/tool/call")
            alias = params["server"]
            self.assertIn(alias, aliases)
            self.assertEqual(params["tool"], runbooks_http.TOOL)
            self.assertEqual(params["arguments"], contract["arguments"])
            tag = params["_meta"][runbooks_http.REQUEST_TAG]
            self.assertTrue(tag)
            issued[alias].append(tag)
            current = aliases[alias]
            number = len(issued[alias])
            order.append(f"{current.reader}-{number}")
            held = current is pair.anna and number == 2
            refused = current is pair.anna and number == 3
            peer_second = current is pair.boris and number == 2

            if current is pair.boris and number == 1 and fault == "reconnect-after-first-read":
                injected.set()
                self.assertEqual(pair.anna.reads, 1)
                pair.anna.methods.extend(paired.DISCOVERY)
            if peer_second and fault == "extra-reconnect":
                injected.set()
                current.methods.extend(paired.DISCOVERY)
            if peer_second and fault == "wrong-source":
                injected.set()
                current = pair.anna

            if refused:
                self.assertTrue(pair.empty_reply_sent.is_set())
            if not (refused and fault == "missing-http"):
                current.call_tags.append(tag)
                current.methods.append("tools/call")
            else:
                injected.set()

            if peer_second and fault == "extra-http":
                injected.set()
                current.call_tags.append(tag)
                current.methods.append("tools/call")
            if refused:
                pair.unavailable_reply_sent.set()
                result = {"isError": True, "content": [
                    {"type": "text", "text": runbooks_http.UNAVAILABLE}]}
                if fault == "refusal-receipt":
                    injected.set()
                    result["_meta"] = {"sourceReceipt": current.receipt}
                if fault == "refusal-read":
                    injected.set()
                    current.reads += 1
                    current.receipt = "unexpected-refusal-read"
                return result

            previous = current.receipt
            current.reads += 1
            current.receipt = f"{current.reader}-receipt-{number}"
            if peer_second and fault == "stale-source-receipt":
                injected.set()
                current.receipt = previous
            if held:
                pair.held.set()
                if fault == "premature-release":
                    injected.set()
                    pair.release.set()
                if fault == "no-hold-check":
                    injected.set()
                    pair.empty_reply_sent.set()
                    return paired.EMPTY_404
                with while_pending():
                    self.assertFalse(pair.release.is_set())
                if not pair.release.wait(3):
                    raise check.CheckFailed("The simulated source was never released.")
                pair.empty_reply_sent.set()
                return paired.EMPTY_404

            if peer_second and overlap:
                self.assertTrue(pair.held.is_set())
                self.assertFalse(pair.release.is_set())
                self.assertFalse(pair.empty_reply_sent.is_set())
                if fault == "released-during-read":
                    injected.set()
                    pair.release.set()
                if fault == "first-finished":
                    injected.set()
                    pair.empty_reply_sent.set()
            payload = dict(document, sourceReceipt=current.receipt)
            result = {"content": [{"type": "text", "text": json.dumps(payload)}],
                      "structuredContent": payload, "_meta": {"sourceReceipt": current.receipt}}
            if peer_second and fault == "stale-receipt":
                injected.set()
                result["_meta"] = {"sourceReceipt": previous}
            if peer_second and fault == "stale-text":
                injected.set()
                result["content"][0]["text"] = json.dumps(dict(document, sourceReceipt=previous))
            return result

        if fault == "late-handshake":
            verify = same.verify_pair

            def extra_discovery(*args, **kwargs):
                verify(*args, **kwargs)
                if discoveries == 2:
                    injected.set()
                    pair.boris.methods.extend(paired.DISCOVERY)

            with patch.object(same, "verify_pair", extra_discovery):
                with self.assertRaisesRegex(check.CheckFailed, "complete connection history"):
                    same.exercise(pair, rpc, overlap=overlap)
            self.assertTrue(injected.is_set())
            return

        if fault:
            expected = {
                "premature-release": "Expected a held response",
                "no-hold-check": "Expected a confirmed empty HTTP 404",
                "released-during-read": "Second document arrived outside the hold",
                "first-finished": "Second document arrived outside the hold",
                "document-on-start": "Document returned during discovery",
                "document-on-refresh": "Document returned during discovery",
                "swapped-first-status": "Expected a fresh listing for this connection",
                "startup-title-reused": "Expected distinct startup and status titles",
                "startup-not-ready": "Expected both startup lists before requesting status",
                "duplicated-alias": "Expected both configured names exactly once",
                "missing-alias": "Expected both configured names exactly once",
                "wrong-tool": "Unexpected tool list",
                "cached-alias": "Expected an empty listing from the same fixture",
                "swapped-aliases": "Unexpected tool list",
                "stale-title": "Expected an empty listing from the same fixture",
                "no-fresh-initialize": "Expected one fresh discovery per connection",
                "extra-reconnect": "Unexpected reconnect or discovery before refresh",
                "reconnect-after-first-read": "Unexpected reconnect or discovery before refresh",
                "cached-second": "Expected a fresh listing for this connection",
                "missing-visible-title": "Expected a fresh listing for this connection",
                "stale-visible-title": "Expected a fresh listing for this connection",
                "missing-source-visible-title": "Expected a new title for the second connection",
                "cross-source-visible-title": "Expected a new title for the second connection",
                "wrong-source": "Call did not match its HTTP request",
                "missing-http": "Call did not match its HTTP request",
                "extra-http": "Call did not match its HTTP request",
                "stale-receipt": "Missing or mismatched read receipt",
                "stale-text": "Text differs from the fixture",
                "stale-source-receipt": "Missing or repeated source read",
                "refusal-receipt": "Expected a new refusal without another read",
                "refusal-read": "Expected a new refusal without another read",
            }
            with self.assertRaisesRegex(check.CheckFailed, expected[fault]):
                same.exercise(pair, rpc, overlap=overlap)
            self.assertTrue(injected.is_set(), f"Fault {fault} was not exercised")
            return

        if shutdown is None:
            report = same.exercise(pair, rpc, overlap=overlap)
        else:
            # Keep the real exercise and both run() checks. The process and fixture
            # are in-memory doubles; the profile is a real temporary directory.
            exercise = same.exercise

            def finish_exercise(*args, **kwargs):
                result = exercise(*args, **kwargs)
                if shutdown == "before-snapshot":
                    # Extra request after exercise's last history verification.
                    pair.boris.methods.append("tools/call")
                return result

            @contextmanager
            def client(source, *, same_profile):
                self.assertIs(source, pair.anna)
                self.assertTrue(same_profile)
                with TemporaryDirectory() as path:
                    yield SimpleNamespace(rpc=lambda method, params, while_pending=None, **_: rpc(
                        method, params, while_pending=while_pending)), Path(path)
                    if shutdown == "after-snapshot":
                        # Late source evidence from a completed read changes the
                        # activity snapshot without changing the method sequence.
                        pair.boris.receipt = "late-receipt"

            with patch.object(runbooks_http, "paired_fixture", return_value=nullcontext(pair)), \
                    patch.object(check, "isolated_client", client), \
                    patch.object(same, "exercise", finish_exercise):
                report = same.run()
            self.assertTrue(report["sameProfile"] and report["sameThread"])
        middle = ["boris-2", "anna-3"] if overlap else ["anna-3", "boris-2"]
        self.assertEqual(order, ["thread", "discover", "anna-1", "boris-1", "anna-2",
                                 *middle, "refresh", "boris-3"])
        if overlap:
            self.assertIs(report["secondReadWhileHeld"], True)
        else:
            self.assertNotIn("secondReadWhileHeld", report)
        self.assertEqual(report["documentsReceived"], 4)
        self.assertEqual(report["distinctSourceReads"], 5)
        self.assertEqual(pair.anna.call_tags, issued[check.SERVER])
        self.assertEqual(pair.boris.call_tags, issued[check.SECOND_SERVER])
        self.assertEqual((pair.anna.calls, pair.anna.reads), (3, 2))
        self.assertEqual((pair.boris.calls, pair.boris.reads), (3, 3))

    def test_run_checks_history_and_activity_after_exercise(self):
        self.scenario(shutdown="clean")
        for fault, diagnostic in (("before-snapshot", "complete connection history"),
                                  ("after-snapshot", "Unexpected activity during shutdown")):
            with self.subTest(fault=fault), self.assertRaisesRegex(check.CheckFailed, diagnostic):
                self.scenario(shutdown=fault)

    def test_second_document_is_verified_before_releasing_the_first(self):
        for reverse in (False, True):
            with self.subTest(reverse=reverse):
                self.scenario(reverse=reverse, overlap=True)

    def test_incomplete_hold_and_late_or_unverified_second_document_fail(self):
        for fault in ("no-hold-check", "premature-release", "released-during-read", "first-finished",
                      "stale-text", "stale-source-receipt", "wrong-source", "extra-http", "extra-reconnect"):
            with self.subTest(fault=fault):
                self.scenario(fault, overlap=True)

    def test_one_thread_and_both_listing_orders(self):
        for reverse in (False, True):
            with self.subTest(reverse=reverse):
                self.scenario(reverse=reverse)

    def test_delayed_startup_completes_before_status(self):
        for delayed in (("anna",), ("boris",), ("anna", "boris")):
            with self.subTest(delayed=delayed):
                self.scenario(delayed=delayed)

    def test_incorrect_discovery_is_rejected(self):
        for fault in ("document-on-start", "document-on-refresh",
                      "swapped-first-status", "startup-title-reused", "startup-not-ready", "late-handshake",
                      "duplicated-alias", "missing-alias", "wrong-tool", "cached-alias",
                      "swapped-aliases", "stale-title", "no-fresh-initialize", "extra-reconnect",
                      "reconnect-after-first-read", "cached-second", "missing-visible-title",
                      "stale-visible-title", "missing-source-visible-title", "cross-source-visible-title"):
            with self.subTest(fault=fault):
                self.scenario(fault)

    def test_unverified_or_misattributed_read_is_rejected(self):
        for fault in ("wrong-source", "missing-http", "extra-http", "stale-receipt", "stale-text",
                      "stale-source-receipt", "refusal-receipt", "refusal-read"):
            with self.subTest(fault=fault):
                self.scenario(fault)


if __name__ == "__main__":
    unittest.main()
