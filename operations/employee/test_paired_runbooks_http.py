from concurrent.futures import ThreadPoolExecutor
import unittest
from unittest.mock import patch

import codex_http_check as check
import runbooks_http
import test_runbooks_http as single


class PairedRunbooksHttpTests(unittest.TestCase):
    rpc = single.RunbooksHttpTests.rpc
    initialize = single.RunbooksHttpTests.initialize
    discover = single.RunbooksHttpTests.discover

    def request(self, service, method, payload=None, *, headers=None, **kwargs):
        return single.RunbooksHttpTests.request(
            self, service, method, payload,
            headers={"X-Runbooks-Reader": service.reader, **(headers or {})}, **kwargs,
        )

    def read(self, service, request_id, tag):
        return self.rpc(service, "tools/call", {
            "name": runbooks_http.TOOL,
            "arguments": runbooks_http.load_contract()["arguments"],
            "_meta": {runbooks_http.REQUEST_TAG: tag},
        }, request_id=request_id)

    def receipt(self, response, service, request_id):
        status, reply = response
        self.assertEqual(status, 200)
        self.assertEqual(reply["id"], request_id)
        receipt = reply["result"]["_meta"]["sourceReceipt"]
        self.assertEqual(reply["result"]["structuredContent"],
                         {**runbooks_http.load_contract()["result"], "sourceReceipt": receipt})
        self.assertTrue(receipt)
        self.assertEqual(receipt, service.receipt)
        return receipt

    def test_both_read_twice_on_one_url_with_anna_held(self):
        with ThreadPoolExecutor(max_workers=1) as pool, runbooks_http.paired_fixture() as pair:
            self.assertEqual(pair.anna.url, pair.boris.url)
            self.assertEqual(pair.anna.port, pair.boris.port)
            self.assertEqual((pair.anna.reader, pair.boris.reader), ("anna", "boris"))
            self.assertEqual(single.RunbooksHttpTests.request(
                self, pair.anna, "GET", path="/.well-known/oauth-protected-resource"), (404, b""))

            receipts = set()
            for service in (pair.anna, pair.boris):
                self.initialize(service)
                self.discover(service)
                receipts.add(self.receipt(self.read(service, 3, service.reader + "-1"), service, 3))

            pending = pool.submit(self.read, pair.anna, 4, "anna-2")
            self.assertTrue(pair.held.wait(2))
            self.assertEqual((pair.anna.calls, pair.anna.reads), (2, 2))
            self.assertEqual(pair.anna.call_tags, ["anna-1", "anna-2"])
            self.assertFalse(pending.done())
            receipts.add(self.receipt(self.read(pair.boris, 4, "boris-2"), pair.boris, 4))
            self.assertEqual((pair.boris.calls, pair.boris.reads), (2, 2))
            self.assertEqual(pair.boris.call_tags, ["boris-1", "boris-2"])
            self.assertFalse(pair.release.is_set())
            self.assertFalse(pending.done())
            pair.release.set()
            receipts.add(self.receipt(pending.result(timeout=2), pair.anna, 4))
            self.assertEqual(len(receipts), 4)
            self.assertFalse(pair.empty_reply_sent.is_set())
            for service in (pair.anna, pair.boris):
                self.assertEqual(service.methods, ["initialize", "notifications/initialized",
                                                   "tools/list", "tools/call", "tools/call"])
                self.assertTrue(service.valid)
                self.assertNotIn("title", self.initialize(service))
                self.discover(service)
                self.assertIsNone(service.last_empty_title)
                self.assertEqual((service.calls, service.reads), (2, 2))
        self.assertTrue(pair.anna.valid and pair.boris.valid)

    def test_empty_held_reply_with_three_boris_reads(self):
        with ThreadPoolExecutor(max_workers=1) as pool, runbooks_http.paired_fixture(
                empty_held_reply=True) as pair:
            receipts = set()
            for service in (pair.anna, pair.boris):
                self.initialize(service)
                self.discover(service)
                receipts.add(self.receipt(self.read(service, 3, service.reader + "-1"), service, 3))

            pending = pool.submit(self.read, pair.anna, 4, "anna-2")
            self.assertTrue(pair.held.wait(2))
            self.assertEqual((pair.anna.calls, pair.anna.reads), (2, 2))
            self.assertEqual(pair.anna.call_tags, ["anna-1", "anna-2"])
            self.assertTrue(pair.anna.receipt)
            receipts.add(pair.anna.receipt)
            self.assertFalse(pending.done())
            self.assertFalse(pair.empty_reply_sent.is_set())

            receipts.add(self.receipt(self.read(pair.boris, 4, "boris-2"), pair.boris, 4))
            self.assertFalse(pair.release.is_set())
            self.assertFalse(pending.done())
            self.assertFalse(pair.empty_reply_sent.is_set())
            pair.release.set()
            self.assertEqual(pending.result(timeout=2), (404, b""))
            self.assertTrue(pair.empty_reply_sent.wait(2))

            receipts.add(self.receipt(self.read(pair.boris, 5, "boris-3"), pair.boris, 5))
            self.assertEqual(len(receipts), 5)
            self.assertEqual(pair.boris.call_tags, ["boris-1", "boris-2", "boris-3"])
            for service, reads in ((pair.anna, 2), (pair.boris, 3)):
                self.assertNotIn("title", self.initialize(service))
                self.discover(service)
                self.assertIsNone(service.last_empty_title)
                self.assertEqual((service.calls, service.reads), (reads, reads))
        self.assertTrue(pair.anna.valid and pair.boris.valid)

    def test_opt_in_third_anna_request_returns_only_unavailable_with_no_new_receipt(self):
        with ThreadPoolExecutor(max_workers=1) as pool, runbooks_http.paired_fixture(
                empty_held_reply=True, post_failure_call=True) as pair:
            receipts = set()
            for service in (pair.anna, pair.boris):
                self.initialize(service)
                self.discover(service)
                receipts.add(self.receipt(self.read(service, 3, service.reader + "-1"), service, 3))

            pending = pool.submit(self.read, pair.anna, 4, "anna-2")
            self.assertTrue(pair.held.wait(2))
            held_receipt = pair.anna.receipt
            receipts.add(held_receipt)
            self.assertFalse(pending.done())
            self.assertFalse(pair.unavailable_reply_sent.is_set())
            receipts.add(self.receipt(self.read(pair.boris, 4, "boris-2"), pair.boris, 4))
            self.assertFalse(pending.done())
            pair.release.set()
            self.assertEqual(pending.result(timeout=2), (404, b""))
            self.assertTrue(pair.empty_reply_sent.wait(1))

            self.assertEqual(self.read(pair.anna, 5, "anna-3"), (200, {
                "jsonrpc": "2.0", "id": 5,
                "result": {"isError": True, "content": [
                    {"type": "text", "text": runbooks_http.UNAVAILABLE}]}}))
            self.assertTrue(pair.unavailable_reply_sent.wait(1))
            self.assertEqual(pair.anna.receipt, held_receipt)
            self.assertEqual((pair.anna.calls, pair.anna.reads), (3, 2))
            self.assertEqual(pair.anna.call_tags, ["anna-1", "anna-2", "anna-3"])
            receipts.add(self.receipt(self.read(pair.boris, 5, "boris-3"), pair.boris, 5))
            self.assertEqual(len(receipts), 5)
            # A refused call alone does not opt the original check into withdrawal.
            self.assertNotIn("title", self.initialize(pair.anna))
            self.discover(pair.anna)
            self.assertIsNone(pair.anna.last_empty_title)
            self.assertTrue(pair.anna.valid and pair.boris.valid)
            self.assertEqual(self.read(pair.anna, 6, "anna-extra"), (400, b""))
            self.assertEqual((pair.anna.calls, pair.anna.reads), (3, 2))

    def test_new_anna_request_cannot_reuse_earlier_id(self):
        with runbooks_http.paired_fixture(empty_held_reply=True, post_failure_call=True) as pair:
            pair.release.set()
            self.initialize(pair.anna)
            self.discover(pair.anna)
            self.assertEqual(self.read(pair.anna, 3, "anna-1")[0], 200)
            self.assertEqual(self.read(pair.anna, 4, "anna-2"), (404, b""))
            self.assertTrue(pair.empty_reply_sent.wait(1))
            for request_id in (3, 4):
                self.assertEqual(self.read(pair.anna, request_id, "repeat"), (400, b""))
            self.assertFalse(pair.unavailable_reply_sent.is_set())
            self.assertEqual((pair.anna.calls, pair.anna.reads), (2, 2))
            self.assertFalse(pair.anna.valid)

    def test_only_anna_has_fresh_empty_discovery_after_unavailable(self):
        with self.assertRaises(ValueError):
            runbooks_http.paired_fixture(empty_held_reply=True, withdraw_after_refusal=True)
        with runbooks_http.paired_fixture(empty_held_reply=True, post_failure_call=True,
                                          withdraw_after_refusal=True) as pair:
            pair.release.set()
            for service in (pair.anna, pair.boris):
                self.assertNotIn("title", self.initialize(service))
                self.discover(service)
                self.receipt(self.read(service, 3, service.reader + "-1"), service, 3)

            self.assertEqual(self.read(pair.anna, 4, "anna-2"), (404, b""))
            self.assertTrue(pair.empty_reply_sent.wait(1))
            self.assertFalse(pair.unavailable_reply_sent.is_set())
            for service in (pair.anna, pair.boris):
                self.assertNotIn("title", self.initialize(service))
                self.discover(service)
                self.assertIsNone(service.last_empty_title)

            self.assertEqual(self.read(pair.anna, 5, "anna-3"), (200, {
                "jsonrpc": "2.0", "id": 5,
                "result": {"isError": True, "content": [
                    {"type": "text", "text": runbooks_http.UNAVAILABLE}]}}))
            self.assertTrue(pair.unavailable_reply_sent.wait(1))
            anna_receipt = pair.anna.receipt
            boris_receipt = pair.boris.receipt
            previous = None
            for count in (1, 2):
                title = self.initialize(pair.anna)["title"]
                self.assertTrue(title)
                self.assertNotEqual(title, previous)
                self.assertEqual(pair.anna.last_empty_title, previous)
                self.discover(pair.anna, expected_tools=[])
                self.assertEqual(pair.anna.last_empty_title, title)
                self.assertEqual(pair.anna.empty_listings, count)
                previous = title
                self.assertNotIn("title", self.initialize(pair.boris))
                self.discover(pair.boris)
                self.assertIsNone(pair.boris.last_empty_title)
                self.assertEqual(pair.boris.empty_listings, 0)
            self.assertEqual((pair.anna.calls, pair.anna.reads), (3, 2))
            self.assertEqual((pair.boris.calls, pair.boris.reads), (1, 1))
            self.assertEqual(pair.anna.receipt, anna_receipt)
            self.assertEqual(pair.boris.receipt, boris_receipt)
            self.receipt(self.read(pair.boris, 4, "boris-2"), pair.boris, 4)
            self.assertEqual((pair.boris.calls, pair.boris.reads), (2, 2))
            self.assertTrue(pair.anna.valid and pair.boris.valid)

    def withdrawal(self, pair, *, peer_reads=2):
        pair.release.set()
        for service in (pair.anna, pair.boris):
            self.initialize(service)
            self.discover(service)
            self.receipt(self.read(service, 3, service.reader + "-1"), service, 3)
        self.assertEqual(self.read(pair.anna, 4, "anna-2"), (404, b""))
        self.assertTrue(pair.empty_reply_sent.wait(1))
        for request_id in range(4, peer_reads + 3):
            self.receipt(self.read(pair.boris, request_id, "boris-more"), pair.boris, request_id)
        self.assertEqual(self.read(pair.anna, 5, "anna-3"), (200, {
            "jsonrpc": "2.0", "id": 5,
            "result": {"isError": True, "content": [
                {"type": "text", "text": runbooks_http.UNAVAILABLE}]}}))
        self.assertTrue(pair.unavailable_reply_sent.wait(1))

    def test_replacement_finishes_its_own_startup_before_requesting_status(self):
        # Cover thread/start returning both before initialize and before tools/list.
        # Complete actual HTTP discovery inside wait() without scheduling sleeps.
        for late in (False, True):
            with self.subTest(late=late), runbooks_http.paired_fixture(
                    empty_held_reply=True, post_failure_call=True, withdraw_after_refusal=True) as pair:
                self.withdrawal(pair)
                self.assertTrue(pair.anna.first_list_sent.wait(1))
                for empty in (True, False):
                    source = pair.anna if empty else pair.restore_anna()
                    tools = [] if empty else None
                    wait = source.first_list_sent.wait
                    startup = []

                    def complete(timeout):
                        if late:
                            startup.append(self.initialize(source))
                        self.discover(source, tools)
                        return wait(timeout)

                    def rpc(method, params):
                        if method == "thread/start":
                            self.assertFalse(source.first_list_sent.is_set())
                            if not late:
                                startup.append(self.initialize(source))
                            return {"thread": {"id": "new"}}
                        self.assertEqual(method, "mcpServerStatus/list")
                        self.assertEqual(params["threadId"], "new")
                        self.assertTrue(source.first_list_sent.is_set())
                        info = self.initialize(source)
                        self.assertNotEqual(info["title"], startup[0]["title"])
                        listed = self.discover(source, tools)["result"]["tools"]
                        return {"data": [{"name": check.SERVER, "authStatus": "unsupported",
                                          "tools": {t["name"]: t for t in listed}, "serverInfo": info}]}

                    with patch.object(source.first_list_sent, "wait", side_effect=complete) as finished:
                        thread = check.start_replacement(rpc, source)
                        if empty:
                            check.check_empty_status(rpc, source, thread, expected_calls=3, expected_reads=2)
                        else:
                            check.open_reader(rpc, source, thread=thread, fresh_visible=True)
                        finished.assert_called_once()
                    self.assertTrue(wait(1) and source.valid)
                    self.assertEqual(source.empty_listings, 2 if empty else 0)

    def test_incomplete_discovery_cannot_reuse_a_previous_signal(self):
        with runbooks_http.paired_fixture(stamp_lists=True) as pair:
            source = pair.anna
            self.initialize(source)
            self.discover(source)
            self.assertTrue(source.first_list_sent.wait(1))

            def start(method, params):
                self.assertEqual(method, "thread/start")
                self.assertFalse(source.first_list_sent.is_set())
                self.initialize(source)
                return {"thread": {"id": "new"}}

            for signalled in (False, True):
                with self.subTest(signalled=signalled), patch.object(source.first_list_sent, "wait",
                                                                    return_value=signalled):
                    with self.assertRaisesRegex(check.CheckFailed, "startup"):
                        check.start_replacement(start, source)
                # Finish the outstanding request before testing the next start.
                self.discover(source)
                self.assertTrue(source.first_list_sent.wait(1))

    def test_one_profile_distinguishes_both_initial_and_refreshed_lists(self):
        with runbooks_http.paired_fixture(empty_held_reply=True, post_failure_call=True,
                                          withdraw_after_refusal=True, stamp_lists=True) as pair:
            initial = self.initialize(pair.boris)["title"]
            self.assertTrue(initial)
            self.assertIsNone(pair.boris.last_visible_title)
            self.assertFalse(pair.boris.first_list_sent.is_set())
            self.discover(pair.boris)
            self.assertTrue(pair.boris.first_list_sent.wait(1))
            self.assertEqual(pair.boris.last_visible_title, initial)
            self.assertFalse(pair.anna.first_list_sent.is_set())
            self.withdrawal(pair)
            previous = pair.boris.last_visible_title
            self.assertTrue(pair.anna.last_visible_title)
            self.assertNotIn(previous, (initial, None, pair.anna.last_visible_title))
            for _ in range(2):
                hidden = self.initialize(pair.anna)["title"]
                self.discover(pair.anna, expected_tools=[])
                self.assertEqual(pair.anna.last_empty_title, hidden)
                visible = self.initialize(pair.boris)["title"]
                self.assertTrue(visible)
                self.assertNotIn(visible, (hidden, previous))
                self.assertEqual(pair.boris.last_visible_title, previous)
                self.discover(pair.boris)
                self.assertEqual(pair.boris.last_visible_title, visible)
                previous = visible
            self.assertEqual((pair.anna.calls, pair.anna.reads), (3, 2))
            self.assertEqual((pair.boris.calls, pair.boris.reads), (2, 2))
            self.receipt(self.read(pair.boris, 5, "boris-3"), pair.boris, 5)
            self.assertTrue(pair.anna.valid and pair.boris.valid)

    def fresh_checklist(self, source, number, tag, receipts):
        import codex_service_restart as restart

        status, reply = self.read(source, number, tag)
        self.assertEqual((status, reply["id"]), (200, number))
        self.assertEqual(restart.verify_checklist(reply["result"], source.receipt)[0], "Release checklist")
        self.assertNotIn(source.receipt, receipts)
        receipts.add(source.receipt)

    def service_first_process(self, pair):
        a, b = pair.anna, pair.boris
        pair.release.set()
        for source in (a, b):
            for _ in range(2):
                self.initialize(source)
                self.discover(source)
        receipts = {self.receipt(self.read(a, 3, "a1"), a, 3)}
        self.fresh_checklist(b, 3, "b1", receipts)
        self.assertEqual(self.read(a, 4, "a2"), (404, b""))
        self.assertTrue(pair.empty_reply_sent.wait(1))
        self.assertNotIn(a.receipt, receipts)
        receipts.add(a.receipt)
        refused = {"isError": True, "content": [{"type": "text", "text": runbooks_http.UNAVAILABLE}]}
        self.assertEqual(self.read(a, 5, "a3"), (200, {"jsonrpc": "2.0", "id": 5, "result": refused}))
        self.assertTrue(pair.unavailable_reply_sent.wait(1))
        self.fresh_checklist(b, 4, "b2", receipts)
        self.initialize(a)
        self.discover(a, expected_tools=[])
        self.initialize(b)
        self.discover(b)
        self.fresh_checklist(b, 5, "b3", receipts)
        return receipts, refused

    def test_fourth_read_requires_restart_boundary(self):
        with runbooks_http.service_fixture() as pair:
            self.service_first_process(pair)
            # Fresh request IDs alone cannot distinguish the old process.
            for source in (pair.anna, pair.boris):
                with self.subTest(source=source.reader):
                    self.assertEqual(self.read(source, 6, source.reader + "4"), (400, b""))
                    self.assertEqual(source.calls, 3)

    def test_fourth_read_requires_both_new_discoveries(self):
        for cycles in (0, 1, 3):
            with self.subTest(cycles=cycles), runbooks_http.service_fixture() as pair:
                self.service_first_process(pair)
                pair.prepare_restart()
                for source in (pair.anna, pair.boris):
                    self.assertFalse(source.first_list_sent.is_set())
                    for _ in range(cycles):
                        self.initialize(source)
                        self.discover(source, expected_tools=[] if source is pair.anna else None)
                    self.assertEqual(self.read(source, 6, source.reader + "4"), (400, b""))
                    self.assertEqual(source.calls, 3)

    def test_two_documents_and_a_new_process_with_reused_rpc_numbers(self):
        with runbooks_http.service_fixture() as pair:
            a, b = pair.anna, pair.boris
            with self.assertRaises(RuntimeError):
                pair.prepare_restart()
            receipts, refused = self.service_first_process(pair)
            pair.prepare_restart()
            with self.assertRaises(RuntimeError):
                pair.prepare_restart()
            for _ in range(2):
                self.initialize(a)
                self.discover(a, expected_tools=[])
                self.initialize(b)
                self.discover(b)
            self.assertEqual(self.read(a, 3, "a4"), (200, {"jsonrpc": "2.0", "id": 3, "result": refused}))
            self.fresh_checklist(b, 3, "b4", receipts)
            self.assertEqual((a.calls, a.reads, b.calls, b.reads, len(receipts)), (4, 2, 4, 4, 6))
            self.assertTrue(a.valid and b.valid)
            self.assertEqual(self.read(b, 6, "extra"), (400, b""))
            self.assertEqual((b.calls, b.reads), (4, 4))

    def test_owner_requires_withdrawal_mode(self):
        for options in ({}, {"empty_held_reply": True},
                        {"empty_held_reply": True, "post_failure_call": True}):
            with self.subTest(options=options), self.assertRaises(ValueError):
                runbooks_http.paired_fixture(with_owner=True, **options)
        with runbooks_http.paired_fixture() as pair:
            self.assertIsNone(pair.marina)
            self.assertEqual(self.rpc(pair.anna, "ping", headers={"X-Runbooks-Reader": "marina"}),
                             (400, b""))

    def test_owner_and_peer_survive_withdrawal_and_restoration(self):
        with ThreadPoolExecutor(max_workers=1) as pool, runbooks_http.paired_fixture(
                empty_held_reply=True, post_failure_call=True, withdraw_after_refusal=True,
                with_owner=True, stamp_lists=True) as pair:
            anna, boris, marina = pair.anna, pair.boris, pair.marina
            self.assertEqual(marina.reader, "marina")
            self.assertEqual((marina.url, marina.port), (anna.url, anna.port))
            receipts = set()
            titles = set()

            def read(source, number):
                receipt = self.receipt(self.read(source, number, f"{source.reader}-{number}"), source, number)
                self.assertNotIn(receipt, receipts)
                receipts.add(receipt)

            for source in (anna, boris, marina):
                titles.add(self.initialize(source)["title"])
                self.discover(source)
                read(source, 3)
            self.assertEqual(len(titles), 3)
            pending = pool.submit(self.read, anna, 4, "anna-4")
            self.assertTrue(pair.held.wait(2))
            receipts.add(anna.receipt)
            for source in (boris, marina):
                read(source, 4)
                self.assertFalse(pending.done())
            pair.release.set()
            self.assertEqual(pending.result(timeout=2), (404, b""))
            self.assertTrue(pair.empty_reply_sent.wait(1))
            self.assertEqual(self.read(anna, 5, "anna-5"), (200, {
                "jsonrpc": "2.0", "id": 5,
                "result": {"isError": True, "content": [
                    {"type": "text", "text": runbooks_http.UNAVAILABLE}]}}))
            self.assertTrue(pair.unavailable_reply_sent.wait(1))
            hidden = self.initialize(anna)["title"]
            self.discover(anna, expected_tools=[])
            self.assertEqual(anna.last_empty_title, hidden)
            self.assertNotIn(hidden, titles)
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
            read(boris, 5)
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
            read(marina, 5)
            restored = pair.restore_anna()
            self.assertEqual((restored.calls, restored.reads), (0, 0))
            title = self.initialize(restored)["title"]
            self.assertNotIn(title, titles | {hidden})
            self.discover(restored)
            read(restored, 3)
            for source in (boris, marina):
                read(source, 6)
                self.assertEqual(source.call_tags, [f"{source.reader}-{n}" for n in (3, 4, 5, 6)])
                self.assertEqual((source.calls, source.reads, source.empty_listings), (4, 4, 0))
                self.assertTrue(source.valid)
            self.assertEqual((anna.calls, anna.reads, restored.calls, restored.reads), (3, 2, 1, 1))
            self.assertTrue(anna.valid and restored.valid)
            self.assertEqual(len(receipts), 11)

    def test_restore_rejects_missing_invalid_or_extra_peer_read(self):
        for reader in ("boris", "marina"):
            for defect in ("missing", "invalid", "extra"):
                with self.subTest(reader=reader, defect=defect), runbooks_http.paired_fixture(
                        empty_held_reply=True, post_failure_call=True, withdraw_after_refusal=True,
                        with_owner=True) as pair:
                    self.withdrawal(pair, peer_reads=2)
                    self.initialize(pair.marina)
                    self.discover(pair.marina)
                    for number in (3, 4):
                        self.receipt(self.read(pair.marina, number, str(number)), pair.marina, number)
                    self.initialize(pair.anna)
                    self.discover(pair.anna, expected_tools=[])
                    for source in (pair.boris, pair.marina):
                        if source.reader != reader or defect != "missing":
                            self.receipt(self.read(source, 5, "third"), source, 5)
                    source = getattr(pair, reader)
                    if defect == "invalid":
                        self.assertEqual(self.read(source, 5, "repeat"), (400, b""))
                    elif defect == "extra":
                        self.receipt(self.read(source, 6, "extra"), source, 6)
                    with self.assertRaises(RuntimeError):
                        pair.restore_anna()
                    self.assertEqual((pair.anna.calls, pair.anna.reads), (3, 2))

    def test_owner_and_peer_reject_reused_third_rpc_id_independently(self):
        for reader in ("marina", "boris"):
            with self.subTest(reader=reader), runbooks_http.paired_fixture(
                    empty_held_reply=True, post_failure_call=True, withdraw_after_refusal=True,
                    with_owner=True) as pair:
                source = getattr(pair, reader)
                other = pair.boris if source is pair.marina else pair.marina
                self.initialize(source)
                self.discover(source)
                for number in (3, 4, 5):
                    self.receipt(self.read(source, number, str(number)), source, number)
                self.assertEqual(self.read(source, 5, "repeat"), (400, b""))
                self.assertEqual((source.calls, source.reads), (3, 3))
                self.assertFalse(source.valid)
                self.assertTrue(other.valid and pair.anna.valid)
                self.assertEqual(self.read(source, 6, "fresh")[0], 200)
                self.assertEqual(self.read(source, 7, "extra"), (400, b""))
                self.assertEqual((source.calls, source.reads), (4, 4))

    def test_restore_anna_preserves_prior_evidence_and_peer(self):
        with runbooks_http.paired_fixture(empty_held_reply=True, post_failure_call=True,
                                          withdraw_after_refusal=True) as pair:
            self.withdrawal(pair)
            hidden_titles = []
            for _ in range(2):
                hidden_titles.append(self.initialize(pair.anna)["title"])
                self.discover(pair.anna, expected_tools=[])
                self.assertEqual(pair.anna.last_empty_title, hidden_titles[-1])
            self.assertEqual(len(set(hidden_titles)), 2)
            self.assertEqual(pair.anna.empty_listings, 2)
            anna_snapshot = (list(pair.anna.methods), list(pair.anna.call_tags), pair.anna.receipt)
            boris_snapshot = (list(pair.boris.methods), list(pair.boris.call_tags), pair.boris.receipt)
            restored = pair.restore_anna()
            self.assertIsNot(restored, pair.anna)
            self.assertEqual((restored.reader, restored.url, restored.port),
                             (pair.anna.reader, pair.anna.url, pair.anna.port))
            self.assertEqual((restored.methods, restored.call_tags, restored.reads), ([], [], 0))
            self.assertIsNone(restored.receipt)
            self.assertEqual(restored.empty_listings, 0)
            self.assertIsNone(restored.last_empty_title)
            self.assertIsNone(restored.last_visible_title)
            title = self.initialize(restored)["title"]
            self.assertNotIn(title, hidden_titles)
            self.assertIsNone(restored.last_visible_title)
            self.discover(restored)
            self.assertEqual(restored.last_visible_title, title)
            new_title = self.initialize(restored)["title"]
            self.assertNotIn(new_title, hidden_titles + [title])
            self.assertEqual(restored.last_visible_title, title)
            self.discover(restored)
            self.assertEqual(restored.last_visible_title, new_title)
            receipt = self.receipt(self.read(restored, 3, "anna-restored"), restored, 3)
            self.assertNotIn(receipt, (anna_snapshot[2], boris_snapshot[2]))
            self.assertEqual(restored.call_tags, ["anna-restored"])
            self.assertEqual((restored.calls, restored.reads), (1, 1))
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
            self.assertEqual(self.read(restored, 4, "anna-excess"), (400, b""))
            self.assertEqual((restored.calls, restored.reads, restored.receipt), (1, 1, receipt))
            self.assertEqual(anna_snapshot, (pair.anna.methods, pair.anna.call_tags, pair.anna.receipt))
            self.assertEqual(boris_snapshot, (pair.boris.methods, pair.boris.call_tags, pair.boris.receipt))
            self.assertTrue(pair.anna.valid and pair.boris.valid)
            self.assertFalse(restored.valid)
            self.receipt(self.read(pair.boris, 5, "boris-continuity"), pair.boris, 5)
            self.assertEqual((pair.boris.calls, pair.boris.reads), (3, 3))

    def test_restore_requires_refusal_completed_empty_discovery_and_two_peer_reads(self):
        with runbooks_http.paired_fixture() as pair:
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
        with runbooks_http.paired_fixture(empty_held_reply=True, post_failure_call=True,
                                          withdraw_after_refusal=True) as pair:
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
            self.withdrawal(pair, peer_reads=1)
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
            self.initialize(pair.anna)
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
            self.discover(pair.anna, expected_tools=[])
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
            self.receipt(self.read(pair.boris, 4, "boris-2"), pair.boris, 4)
            self.initialize(pair.anna)
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
            self.discover(pair.anna, expected_tools=[])
            self.assertEqual(pair.restore_anna().calls, 0)
        with runbooks_http.paired_fixture(empty_held_reply=True, post_failure_call=True,
                                          withdraw_after_refusal=True) as pair:
            self.withdrawal(pair, peer_reads=3)
            self.initialize(pair.anna)
            self.discover(pair.anna, expected_tools=[])
            with self.assertRaises(RuntimeError):
                pair.restore_anna()

    def test_empty_listing_on_original_connection_cannot_stand_in_for_reconnect(self):
        with runbooks_http.paired_fixture(empty_held_reply=True, post_failure_call=True,
                                          withdraw_after_refusal=True) as pair:
            self.withdrawal(pair)
            self.discover(pair.anna, expected_tools=[])
            self.assertIsNone(pair.anna.last_empty_title)
            with self.assertRaises(RuntimeError):
                pair.restore_anna()
            self.initialize(pair.anna)
            self.discover(pair.anna, expected_tools=[])
            self.assertEqual(pair.restore_anna().reads, 0)

    def test_restored_anna_requires_fresh_initialize_and_discover(self):
        with runbooks_http.paired_fixture(empty_held_reply=True, post_failure_call=True,
                                          withdraw_after_refusal=True) as pair:
            self.withdrawal(pair)
            self.initialize(pair.anna)
            self.discover(pair.anna, expected_tools=[])
            restored = pair.restore_anna()
            self.assertEqual(self.read(restored, 3, "premature"), (400, b""))
            self.assertEqual(self.rpc(restored, "tools/list", request_id=2), (400, b""))
            self.initialize(restored)
            self.assertEqual(self.read(restored, 3, "premature"), (400, b""))
            self.assertIsNone(restored.receipt)
            self.assertEqual((restored.calls, restored.reads), (0, 0))
            self.discover(restored)
            self.receipt(self.read(restored, 3, "fresh"), restored, 3)
            self.assertEqual(restored.call_tags, ["fresh"])
            self.assertTrue(pair.anna.valid and pair.boris.valid)

    def test_new_anna_request_requires_empty_held_reply_mode(self):
        with self.assertRaises(ValueError):
            runbooks_http.paired_fixture(post_failure_call=True)

    def test_third_read_is_reserved_for_the_peer_with_a_new_request_id(self):
        with runbooks_http.paired_fixture(empty_held_reply=True) as pair:
            pair.release.set()
            for service in (pair.anna, pair.boris):
                self.initialize(service)
                self.discover(service)
                self.assertEqual(self.read(service, 3, "first")[0], 200)
                self.assertEqual(self.read(service, 4, "second")[0], 404 if service is pair.anna else 200)

            for request_id in (3, 4):
                self.assertEqual(self.read(pair.boris, request_id, "repeat"), (400, b""))
            self.assertEqual(self.read(pair.boris, 5, "third")[0], 200)
            self.assertEqual(self.read(pair.boris, 6, "extra"), (400, b""))
            self.assertEqual(self.read(pair.anna, 5, "extra"), (400, b""))
            self.assertEqual(pair.boris.call_tags, ["first", "second", "third"])
            self.assertEqual(pair.anna.call_tags, ["first", "second"])
            self.assertFalse(pair.anna.valid or pair.boris.valid)

    def test_initialization_discovery_ids_and_call_limit_are_per_reader(self):
        with runbooks_http.paired_fixture() as pair:
            self.initialize(pair.anna)
            self.discover(pair.anna)
            self.assertEqual(self.read(pair.boris, 3, "boris-1"), (400, b""))
            self.assertFalse(pair.boris.valid)
            self.assertTrue(pair.anna.valid)
            self.initialize(pair.boris)
            self.assertEqual(self.read(pair.boris, 3, "boris-1"), (400, b""))
            self.discover(pair.boris)
            self.assertEqual(self.read(pair.boris, 3, "boris-1")[0], 200)
            self.assertEqual(self.read(pair.boris, 3, "boris-repeat"), (400, b""))
            self.assertEqual(self.read(pair.boris, 4, "boris-2")[0], 200)
            self.assertEqual(self.read(pair.boris, 5, "boris-extra"), (400, b""))
            self.assertEqual(pair.boris.call_tags, ["boris-1", "boris-2"])
            self.assertEqual((pair.boris.calls, pair.boris.reads), (2, 2))
            self.assertEqual((pair.anna.calls, pair.anna.reads), (0, 0))
            self.assertFalse(pair.held.is_set())

    def test_post_requires_one_known_reader_header(self):
        for headers in ({}, {"X-Runbooks-Reader": "other"},
                        {"X-Runbooks-Reader": "anna", "x-runbooks-reader": "anna"}):
            with self.subTest(headers=headers), runbooks_http.paired_fixture() as pair:
                self.assertEqual(single.RunbooksHttpTests.request(
                    self, pair.anna, "POST", {"jsonrpc": "2.0", "id": 1, "method": "ping"},
                    headers=headers), (400, b""))
                self.assertFalse(pair.anna.valid and pair.boris.valid)
                self.assertEqual((pair.anna.methods, pair.boris.methods), ([], []))

    def test_held_read_times_out_without_document(self):
        for empty in (False, True):
            with self.subTest(empty=empty), patch.object(runbooks_http, "_HOLD_TIMEOUT", 0.05), \
                    runbooks_http.paired_fixture(empty_held_reply=empty) as pair:
                self.initialize(pair.anna)
                self.discover(pair.anna)
                self.assertEqual(self.read(pair.anna, 3, "anna-1")[0], 200)
                self.assertEqual(self.read(pair.anna, 4, "anna-2"), (503, b""))
                self.assertTrue(pair.held.is_set())
                self.assertFalse(pair.anna.valid)
                self.assertFalse(pair.release.is_set())
                self.assertTrue(pair.boris.valid)
                self.assertFalse(pair.empty_reply_sent.is_set())

    def test_context_exit_releases_pending_read_and_marks_invalid(self):
        for empty in (False, True):
            with self.subTest(empty=empty), ThreadPoolExecutor(max_workers=1) as pool:
                with runbooks_http.paired_fixture(empty_held_reply=empty) as pair:
                    self.initialize(pair.anna)
                    self.discover(pair.anna)
                    self.assertEqual(self.read(pair.anna, 3, "anna-1")[0], 200)
                    pending = pool.submit(self.read, pair.anna, 4, "anna-2")
                    self.assertTrue(pair.held.wait(2))
                    self.assertFalse(pending.done())
                self.assertTrue(pair.release.is_set())
                self.assertEqual(pending.result(timeout=2), (503, b""))
                self.assertFalse(pair.anna.valid)
                self.assertTrue(pair.boris.valid)
                self.assertFalse(pair.empty_reply_sent.is_set())


if __name__ == "__main__":
    unittest.main()
