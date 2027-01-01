from concurrent.futures import ThreadPoolExecutor
import unittest
from unittest.mock import patch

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
        self.assertTrue(pair.anna.valid and pair.boris.valid)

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
