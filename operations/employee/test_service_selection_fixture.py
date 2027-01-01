"""Verify service selection and withdrawal at the loopback HTTP boundary."""

import json
import unittest

import runbooks_http
import test_paired_runbooks_http as paired


class ServiceSelectionFixtureTests(unittest.TestCase):
    request = paired.PairedRunbooksHttpTests.request
    rpc = paired.PairedRunbooksHttpTests.rpc
    initialize = paired.PairedRunbooksHttpTests.initialize
    discover = paired.PairedRunbooksHttpTests.discover
    read = paired.PairedRunbooksHttpTests.read

    def refresh(self, source, *, visible):
        previous = (source.last_empty_title, source.last_visible_title)
        title = self.initialize(source)["title"]
        self.assertTrue(title and title not in previous)
        if visible:
            self.discover(source)
            self.assertEqual(source.last_visible_title, title)
        else:
            self.discover(source, expected_tools=[])
            self.assertEqual(source.last_empty_title, title)

    def fresh_read(self, source, request_id, tag):
        expected = runbooks_http.load_contract()["result"]
        if source.reader == "sibling":
            expected = {
                "title": "Release checklist",
                "marker": "SYNTHETIC-CHECKLIST-v1",
                "document": "# Release checklist\n\nFixture: SYNTHETIC-CHECKLIST-v1\n\nThis document is read-only.",
            }
        elif source.reader == "south":
            expected = {
                "title": expected["title"],
                "marker": "SYNTHETIC-SOUTH-v1",
                "document": f'# {expected["title"]}\n\nFixture: SYNTHETIC-SOUTH-v1\n\nThis document is read-only.',
            }
        previous_reads, previous_calls = source.reads, source.calls
        status, body = self.read(source, request_id, tag)
        self.assertEqual(status, 200)
        receipt = source.receipt
        self.assertTrue(receipt)
        payload = {**expected, "sourceReceipt": receipt}
        self.assertEqual(body, {
            "jsonrpc": "2.0", "id": request_id,
            "result": {"content": [{"type": "text", "text": json.dumps(payload)}],
                       "structuredContent": payload, "_meta": {"sourceReceipt": receipt}},
        })
        self.assertEqual((source.reads, source.calls), (previous_reads + 1, previous_calls + 1))
        self.assertEqual(source.call_tags[-1], tag)
        return receipt

    def refusal(self, source, request_id, tag):
        previous_reads, previous_calls = source.reads, source.calls
        previous_receipt, previous_refusal = source.receipt, source.refusal
        status, body = self.read(source, request_id, tag)
        self.assertEqual(status, 200)
        self.assertTrue(source.refusal and source.refusal != previous_refusal)
        self.assertEqual(body, {
            "jsonrpc": "2.0", "id": request_id,
            "result": {"isError": True, "_meta": {runbooks_http.REFUSAL_TAG: source.refusal},
                       "content": [{"type": "text", "text": runbooks_http.UNAVAILABLE}]},
        })
        self.assertEqual((source.reads, source.calls), (previous_reads, previous_calls + 1))
        self.assertEqual(source.receipt, previous_receipt)
        self.assertEqual(source.call_tags[-1], tag)

    def test_withdrawal_and_new_approval_keep_other_slots_independent(self):
        with runbooks_http.service_selection_fixture() as fixture:
            self.assertEqual(set(fixture.slots), {"original", "sibling", "south", "fresh"})
            original, sibling, south, fresh = (
                fixture.slots[name] for name in ("original", "sibling", "south", "fresh"))
            self.assertEqual([s.reader for s in (original, sibling, south, fresh)],
                             ["original", "sibling", "south", "fresh"])
            self.assertEqual(len({slot.url for slot in fixture.slots.values()}), 1)
            with self.assertRaises(ValueError):
                fixture.approve_new()
            receipts = set()

            def read_new(source, request_id, tag):
                receipt = self.fresh_read(source, request_id, tag)
                self.assertNotIn(receipt, receipts)
                receipts.add(receipt)

            for slot in (original, sibling, south):
                self.refresh(slot, visible=True)
                read_new(slot, 3, "initial")
            self.refresh(fresh, visible=False)
            self.refusal(fresh, 3, "initial")
            self.assertIsNone(fresh.receipt)

            fixture.withdraw()
            with self.assertRaises(ValueError):
                fixture.withdraw()
            # A call against the last visible listing must already be refused.
            self.refusal(original, 4, "stale")
            self.refresh(original, visible=False)
            self.refusal(original, 3, "withdrawn")
            self.refresh(fresh, visible=False)
            self.refusal(fresh, 3, "waiting")
            for slot in (sibling, south):
                read_new(slot, 4, "withdrawn")
                self.refresh(slot, visible=True)

            fixture.approve_new()
            with self.assertRaises(ValueError):
                fixture.approve_new()
            with self.assertRaises(ValueError):
                fixture.withdraw()
            self.refresh(fresh, visible=True)
            read_new(fresh, 3, "approved")
            self.refresh(original, visible=False)
            self.refusal(original, 3, "after-approval")
            for slot in (sibling, south, fresh):
                read_new(slot, 4, "after-approval")
            self.assertEqual((original.calls, original.reads, original.empty_listings), (4, 1, 2))
            self.assertEqual((fresh.calls, fresh.reads, fresh.empty_listings), (4, 2, 2))
            for slot in (sibling, south):
                self.assertEqual((slot.calls, slot.reads, slot.empty_listings), (3, 3, 0))
            self.assertEqual(len(receipts), 9)
            self.assertTrue(all(slot.valid for slot in fixture.slots.values()))
        with self.assertRaises(ValueError):
            fixture.withdraw()
        with self.assertRaises(ValueError):
            fixture.approve_new()

    def test_every_slot_rejects_duplicate_and_missing_tags_even_after_refresh(self):
        for name in ("original", "sibling", "south", "fresh"):
            for invalid in ("initial", "", None):
                with self.subTest(slot=name, invalid=invalid), runbooks_http.service_selection_fixture() as fixture:
                    slot = fixture.slots[name]
                    self.refresh(slot, visible=name != "fresh")
                    if name == "fresh":
                        self.refusal(slot, 3, "initial")
                    else:
                        self.fresh_read(slot, 3, "initial")
                    fixture.withdraw()
                    fixture.approve_new()
                    self.refresh(slot, visible=name != "original")
                    previous = (slot.calls, slot.reads, slot.receipt, slot.refusal)
                    self.assertEqual(self.read(slot, 3, invalid), (400, b""))
                    self.assertEqual((slot.calls, slot.reads, slot.receipt, slot.refusal), previous)
                    self.assertEqual(slot.call_tags, ["initial"])
                    self.assertFalse(slot.valid)
