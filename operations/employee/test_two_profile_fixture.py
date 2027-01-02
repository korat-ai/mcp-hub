"""Verify the read-only two-profile rehearsal at the fixture HTTP boundary."""

import unittest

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
