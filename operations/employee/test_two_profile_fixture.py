"""Verify the read-only two-profile rehearsal at the fixture HTTP boundary."""

from concurrent.futures import ThreadPoolExecutor
from threading import Event
import unittest
from unittest.mock import patch

import runbooks_http
import test_paired_runbooks_http as paired


class TwoProfileFixtureTests(unittest.TestCase):
    request = paired.PairedRunbooksHttpTests.request
    rpc = paired.PairedRunbooksHttpTests.rpc
    initialize = paired.PairedRunbooksHttpTests.initialize
    discover = paired.PairedRunbooksHttpTests.discover
    read = paired.PairedRunbooksHttpTests.read
    receipt = paired.PairedRunbooksHttpTests.receipt

    def refresh(self, source, *, visible):
        title = self.initialize(source)["title"]
        previous = (source.last_visible_title, source.last_empty_title)
        self.assertTrue(title and title not in previous)
        if visible:
            self.discover(source)
            self.assertTrue(source.last_visible_title == title)
        else:
            self.discover(source, expected_tools=[])
            self.assertTrue(source.last_empty_title == title)

    def refusal(self, source, request_id, tag):
        previous_receipt = source.receipt
        previous_reads = source.reads
        previous_calls = source.calls
        previous_refusal = source.refusal
        observed = self.read(source, request_id, tag)
        self.assertTrue(source.refusal and source.refusal != previous_refusal)
        self.assertTrue(observed == (200, {
            "jsonrpc": "2.0", "id": request_id,
            "result": {"isError": True, "_meta": {runbooks_http.REFUSAL_TAG: source.refusal}, "content": [
                {"type": "text", "text": runbooks_http.UNAVAILABLE}]},
        }))
        self.assertEqual((source.calls, source.reads), (previous_calls + 1, previous_reads))
        self.assertTrue(source.receipt == previous_receipt)
        self.assertEqual(source.call_tags[-1], tag)

    def test_first_and_second_access_changes_preserve_owner_and_evidence(self):
        with runbooks_http.two_profile_fixture() as profiles:
            first, second, owner = profiles.first, profiles.second, profiles.owner
            self.assertTrue(first.url == second.url == owner.url)
            receipts = set()

            def fresh_read(source, request_id, tag):
                receipt = self.receipt(self.read(source, request_id, tag), source, request_id)
                self.assertTrue(receipt not in receipts)
                receipts.add(receipt)

            self.refresh(first, visible=True)
            self.refresh(second, visible=False)
            self.refresh(owner, visible=True)
            # RPC numbers and explicit request tags belong to each slot.
            fresh_read(first, 3, "initial")
            self.refusal(second, 3, "initial")
            self.assertIsNone(second.receipt)
            fresh_read(owner, 3, "initial")

            profiles.show_second.set()
            for source in (first, second):
                self.refresh(source, visible=True)
                fresh_read(source, 4, "granted")
            fresh_read(owner, 4, "granted")

            profiles.hide_both.set()
            for source in (first, second):
                # Explicit calls must fail even when the last listing was visible.
                self.refusal(source, 5, "withdrawn")
                self.refresh(source, visible=False)
                # A new initialization can reuse an RPC ID with a fresh tag.
                self.refusal(source, 3, "restarted")
            self.refresh(owner, visible=True)
            fresh_read(owner, 5, "withdrawn")

            self.assertEqual((first.calls, first.reads, first.empty_listings), (4, 2, 1))
            self.assertEqual((second.calls, second.reads, second.empty_listings), (4, 1, 2))
            self.assertEqual((owner.calls, owner.reads, owner.empty_listings), (3, 3, 0))
            self.assertEqual(len(receipts), 6)
            self.assertTrue(first.valid and second.valid and owner.valid)

    def test_one_decision_changes_only_the_selected_reader(self):
        for chosen in ("first", "second"):
            with self.subTest(chosen=chosen), runbooks_http.two_profile_fixture() as profiles:
                profiles.show_second.set()
                readers = (profiles.first, profiles.second, profiles.owner)
                with self.assertRaises(ValueError):
                    profiles.hide_one("marina")
                for slot in readers:
                    self.refresh(slot, visible=True)
                    self.receipt(self.read(slot, 3, "prior"), slot, 3)
                profiles.hide_one(chosen)
                for duplicate in ("first", "second"):
                    with self.assertRaises(ValueError):
                        profiles.hide_one(duplicate)
                for slot in readers:
                    if slot.reader == chosen:
                        self.refusal(slot, 4, "next")
                        self.refresh(slot, visible=False)
                        self.assertEqual(slot.reads, 1)
                    else:
                        old = slot.receipt
                        fresh = self.receipt(self.read(slot, 4, "next"), slot, 4)
                        self.assertNotEqual(fresh, old)
                        self.refresh(slot, visible=True)
                        self.assertEqual(slot.reads, 2)
                    self.assertTrue(slot.valid)

    def test_restart_requires_a_new_nonempty_explicit_tag(self):
        for tag in ("initial", "", None):
            with self.subTest(tag=tag), runbooks_http.two_profile_fixture() as profiles:
                first = profiles.first
                self.refresh(first, visible=True)
                original = self.receipt(self.read(first, 3, "initial"), first, 3)
                profiles.hide_both.set()
                self.refresh(first, visible=False)
                self.assertEqual(self.read(first, 3, tag), (400, b""))
                self.assertEqual((first.calls, first.reads), (1, 1))
                self.assertEqual(first.call_tags, ["initial"])
                self.assertTrue(first.receipt == original)
                self.assertFalse(first.valid)

    def test_overlap_withdraws_held_first_read_and_allows_second_and_peers(self):
        with ThreadPoolExecutor(max_workers=1) as pool, runbooks_http.overlap_fixture() as plan:
            first, second, owner = plan.profiles.first, plan.profiles.second, plan.profiles.owner
            peer = plan.peer
            self.assertEqual([s.reader for s in (first, second, owner, peer)],
                             ["first", "second", "marina", "boris"])
            self.assertEqual(len({s.url for s in (first, second, owner, peer)}), 1)
            receipts = set()

            def fresh_read(source, request_id, tag):
                receipt = self.receipt(self.read(source, request_id, tag), source, request_id)
                self.assertNotIn(receipt, receipts)
                receipts.add(receipt)

            with self.assertRaises(RuntimeError):
                plan.activate_next()
            for source in (first, owner, peer):
                self.refresh(source, visible=True)
                fresh_read(source, 3, "initial")
            pending = pool.submit(self.read, first, 4, "held")
            self.assertTrue(plan.held.wait(2))
            self.assertEqual((first.calls, first.reads), (2, 2))
            self.assertNotIn(first.receipt, receipts)
            receipts.add(first.receipt)
            self.assertFalse(pending.done())
            plan.activate_next()
            with self.assertRaises(RuntimeError):
                plan.activate_next()
            self.refresh(second, visible=True)
            fresh_read(second, 3, "during")
            for source in (owner, peer):
                fresh_read(source, 4, "during")
            self.assertFalse(pending.done())
            self.assertFalse(plan.release.is_set())
            self.assertFalse(plan.empty_reply_sent.is_set())
            plan.release.set()
            self.assertEqual(pending.result(timeout=2), (404, b""))
            self.assertTrue(plan.empty_reply_sent.wait(1))
            with self.assertRaises(RuntimeError):
                plan.activate_next()

            self.refusal(first, 5, "withdrawn")
            self.refresh(first, visible=False)
            titles = {source.last_visible_title for source in (first, second, owner, peer)}
            self.assertEqual(len(titles), 4)
            self.assertTrue(first.last_empty_title and first.last_empty_title not in titles)
            fresh_read(second, 4, "after")
            for source in (owner, peer):
                fresh_read(source, 5, "after")
                self.assertEqual(source.methods, ["initialize", "notifications/initialized", "tools/list",
                                                  "tools/call", "tools/call", "tools/call"])
            self.assertEqual(len(receipts), 10)
            self.assertEqual((first.calls, first.reads, first.empty_listings), (3, 2, 1))
            self.assertEqual((second.calls, second.reads, second.empty_listings), (2, 2, 0))
            for source in (owner, peer):
                self.assertEqual((source.calls, source.reads, source.empty_listings), (3, 3, 0))
            self.assertTrue(all(s.valid for s in (first, second, owner, peer)))

    def test_overlap_second_cannot_start_before_decision_even_if_event_is_set(self):
        with runbooks_http.overlap_fixture() as plan:
            second = plan.profiles.second
            plan.profiles.show_second.set()
            status, body = self.rpc(second, "initialize", {
                "protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": {
                    "name": "test", "version": "1"}}, request_id=1)
            self.assertEqual((status, body), (400, b""))
            self.assertEqual(second.methods, [])
            self.assertFalse(second.valid)

    def test_overlap_release_without_decision_cannot_confirm_delivery(self):
        with ThreadPoolExecutor(max_workers=1) as pool, runbooks_http.overlap_fixture() as plan:
            first = plan.profiles.first
            self.refresh(first, visible=True)
            self.receipt(self.read(first, 3, "initial"), first, 3)
            pending = pool.submit(self.read, first, 4, "held")
            self.assertTrue(plan.held.wait(2))
            plan.release.set()
            self.assertEqual(pending.result(timeout=2), (503, b""))
            self.assertFalse(first.valid)
            self.assertFalse(plan.empty_reply_sent.is_set())
            with self.assertRaises(RuntimeError):
                plan.activate_next()

    def test_overlap_exit_before_release_cannot_confirm_delivery(self):
        for activated in (False, True):
            with self.subTest(activated=activated), ThreadPoolExecutor(max_workers=1) as pool:
                with runbooks_http.overlap_fixture() as plan:
                    first = plan.profiles.first
                    self.refresh(first, visible=True)
                    self.receipt(self.read(first, 3, "initial"), first, 3)
                    pending = pool.submit(self.read, first, 4, "held")
                    self.assertTrue(plan.held.wait(2))
                    if activated:
                        plan.activate_next()
                    self.assertFalse(pending.done())
                self.assertTrue(plan.release.is_set())
                self.assertEqual(pending.result(timeout=2), (503, b""))
                self.assertFalse(plan.empty_reply_sent.is_set())
                self.assertFalse(first.valid)
                with self.assertRaises(RuntimeError):
                    plan.activate_next()

    def test_overlap_timeout_even_after_decision_cannot_confirm_delivery(self):
        with ThreadPoolExecutor(max_workers=1) as pool, runbooks_http.overlap_fixture() as plan:
            first = plan.profiles.first
            self.refresh(first, visible=True)
            self.receipt(self.read(first, 3, "initial"), first, 3)
            decided = Event()
            wait = plan.release.wait

            def expire_after_decision(timeout):
                # Exercise the timeout branch without racing the scheduling of activate_next.
                self.assertTrue(decided.wait(5))
                return wait(0)

            with patch.object(plan.release, "wait", side_effect=expire_after_decision) as release_wait:
                pending = pool.submit(self.read, first, 4, "held")
                try:
                    self.assertTrue(plan.held.wait(2))
                    plan.activate_next()
                finally:
                    decided.set()
                self.assertEqual(pending.result(timeout=2), (503, b""))
                release_wait.assert_called_once_with(runbooks_http._HOLD_TIMEOUT)
            self.assertFalse(plan.empty_reply_sent.is_set())
            self.assertFalse(first.valid)

    def test_overlap_duplicate_or_missing_tag_does_not_start_second_read(self):
        for tag in ("initial", "", None):
            with self.subTest(tag=tag), runbooks_http.overlap_fixture() as plan:
                first = plan.profiles.first
                self.refresh(first, visible=True)
                receipt = self.receipt(self.read(first, 3, "initial"), first, 3)
                self.assertEqual(self.read(first, 4, tag), (400, b""))
                self.assertFalse(plan.held.is_set())
                self.assertFalse(first.valid)
                self.assertEqual((first.calls, first.reads, first.receipt), (1, 1, receipt))
                with self.assertRaises(RuntimeError):
                    plan.activate_next()

    def test_overlap_decision_is_single_and_second_cannot_repeat_tag(self):
        with ThreadPoolExecutor(max_workers=3) as pool, runbooks_http.overlap_fixture() as plan:
            first, second = plan.profiles.first, plan.profiles.second
            self.refresh(first, visible=True)
            self.receipt(self.read(first, 3, "initial"), first, 3)
            pending = pool.submit(self.read, first, 4, "held")
            self.assertTrue(plan.held.wait(2))

            def decide():
                try:
                    plan.activate_next()
                    return "activated"
                except RuntimeError:
                    return "rejected"

            decisions = [pool.submit(decide) for _ in range(2)]
            self.assertCountEqual([decision.result(timeout=2) for decision in decisions],
                                  ["activated", "rejected"])
            self.refresh(second, visible=True)
            receipt = self.receipt(self.read(second, 3, "during"), second, 3)
            plan.release.set()
            self.assertEqual(pending.result(timeout=2), (404, b""))
            self.assertTrue(plan.empty_reply_sent.wait(1))
            self.refusal(first, 5, "withdrawn")
            self.refresh(first, visible=False)
            self.refresh(second, visible=True)
            self.assertEqual(self.read(second, 3, "during"), (400, b""))
            self.assertEqual((second.calls, second.reads, second.receipt), (1, 1, receipt))
            self.assertFalse(second.valid)
