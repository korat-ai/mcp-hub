"""Validate final restart evidence with synthetic, in-memory observations."""

import json
from types import SimpleNamespace
import unittest

import codex_http_check as check
import codex_paired_read as paired
import codex_same_profile as same
import codex_service_restart as restart
import runbooks_http


def response(document):
    return {
        "content": [{"type": "text", "text": json.dumps(document)}],
        "structuredContent": dict(document),
        "_meta": {"sourceReceipt": document["sourceReceipt"]},
    }


class ChecklistTests(unittest.TestCase):
    def setUp(self):
        self.receipt = "receipt-6"
        self.document = {
            "title": "Release checklist",
            "marker": "SYNTHETIC-CHECKLIST-v1",
            "document": "# Release checklist\n\nFixture: SYNTHETIC-CHECKLIST-v1\n\nThis document is read-only.",
            "sourceReceipt": self.receipt,
        }

    def test_both_document_representations_match_the_new_receipt(self):
        result = response(self.document)
        self.assertEqual(restart.verify_checklist(result, self.receipt),
                         ("Release checklist", "SYNTHETIC-CHECKLIST-v1"))

    def test_text_structure_and_metadata_are_checked_independently(self):
        good = response(self.document)
        wrong = dict(self.document, document="different document")
        for fields in (
            {"content": response(wrong)["content"]},
            {"structuredContent": wrong},
            {"_meta": {"sourceReceipt": "receipt-5"}},
            {"_meta": None},
            {"isError": True},
        ):
            with self.subTest(field=tuple(fields)), self.assertRaises(check.CheckFailed):
                restart.verify_checklist({**good, **fields}, self.receipt)

    def test_rollback_even_with_fresh_receipt_is_not_checklist(self):
        rollback = {
            "title": "Synthetic release rollback runbook",
            "marker": "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1",
            "document": "# Synthetic release rollback runbook\n\nFixture: SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1"
                        "\n\nThis is a synthetic document. Reading it performs no rollback.",
            "sourceReceipt": self.receipt,
        }
        with self.assertRaises(check.CheckFailed):
            restart.verify_checklist(response(rollback), self.receipt)

    def test_other_document_cannot_ride_along_in_supplementary_fields(self):
        for part in ("result", "content"):
            observed = response(self.document)
            target = observed if part == "result" else observed["content"][0]
            target["_meta" if part == "content" else "extra"] = runbooks_http.load_contract()["result"]
            with self.subTest(part=part), self.assertRaises(check.CheckFailed):
                restart.verify_checklist(observed, self.receipt)

    def test_checklist_cannot_appear_in_any_tool_listing(self):
        names = [check.SERVER, check.SECOND_SERVER]
        titles = {name: "latest-" + name for name in names}
        tools = {runbooks_http.TOOL: {**runbooks_http.load_contract()["tool"], "name": runbooks_http.TOOL}}
        for empty in (False, True):
            listing = {"data": [
                {"name": name, "tools": {} if empty and name == check.SERVER else tools,
                 "authStatus": "unsupported", "serverInfo": {
                     "name": "synthetic-runbooks", "title": titles[name], "version": "1"}}
                for name in names]}
            same.verify_pair(listing, titles, first_empty=empty)
            listing["data"][1]["serverInfo"]["extra"] = self.document
            with self.subTest(empty=empty), self.assertRaises(check.CheckFailed):
                same.verify_pair(listing, titles, first_empty=empty)

    def test_listing_has_only_fixture_metadata_and_tool_definition(self):
        names = [check.SERVER, check.SECOND_SERVER]
        titles = {name: "latest-" + name for name in names}
        tool = {**runbooks_http.load_contract()["tool"], "name": runbooks_http.TOOL}
        for field in ("extra", "resources", "resourceTemplates", "description", "icons", "websiteUrl", "tool"):
            listing = {"data": [{"name": name, "tools": {runbooks_http.TOOL: dict(tool)},
                        "authStatus": "unsupported", "serverInfo": {
                            "name": "synthetic-runbooks", "title": titles[name], "version": "1"}}
                       for name in names]}
            server = listing["data"][1]
            if field == "extra":
                listing[field] = "Release checklist"
            elif field == "tool":
                server["tools"][runbooks_http.TOOL]["description"] = "Release checklist"
            elif field in ("resources", "resourceTemplates"):
                server[field] = [{"name": "Release checklist"}]
            else:
                server["serverInfo"][field] = "Release checklist"
            with self.subTest(field=field), self.assertRaises(check.CheckFailed):
                same.verify_pair(listing, titles)

    def test_duplicate_text_member_is_rejected_even_when_last_value_matches(self):
        result = response(self.document)
        text = result["content"][0]["text"]
        result["content"][0]["text"] = '{"title":"discarded",' + text[1:]
        with self.assertRaises(check.CheckFailed):
            restart.verify_checklist(result, self.receipt)


class RestartHistoryTests(unittest.TestCase):
    def setUp(self):
        discovery = paired.DISCOVERY
        calls = ["tools/call"]
        anna = runbooks_http._Evidence(
            "http://127.0.0.1:8080/mcp/test", 8080, reader="anna",
            methods=discovery * 2 + calls * 3 + discovery,
            call_tags=["a1", "a2", "a3"], reads=2, receipt="receipt-2",
            empty_listings=1, last_empty_title="a-empty-first", last_visible_title="a-visible-first",
        )
        boris = runbooks_http._Evidence(
            anna.url, anna.port, reader="boris",
            methods=discovery * 2 + calls * 2 + discovery + calls,
            call_tags=["b1", "b2", "b3"], reads=3, receipt="receipt-5",
            last_visible_title="b-visible-first",
        )
        self.pair = SimpleNamespace(anna=anna, boris=boris)
        self.before = same.activity(self.pair)
        self.receipts = {f"receipt-{n}" for n in range(1, 6)}
        for source, next_tag in ((anna, "a4"), (boris, "b4")):
            source.methods.extend(discovery * 2 + calls)
            source.call_tags.append(next_tag)
        anna.empty_listings += 2
        anna.last_empty_title = "a-empty-restarted"
        boris.reads += 1
        boris.receipt = "receipt-6"
        boris.last_visible_title = "b-visible-restarted"

    def verify(self):
        restart.verify_restart(self.pair, self.before, self.receipts)

    def simulate_restart(self, fault=None):
        a, b = self.pair.anna, self.pair.boris
        discovery = paired.DISCOVERY
        for source, row in zip((a, b), self.before):
            (source.valid, source.reads, source.receipt, tags, source.empty_listings,
             source.last_empty_title, source.last_visible_title, methods) = row
            source.call_tags = list(tags)
            source.methods = list(methods)
            source.first_list_sent.clear()

        tool = {**runbooks_http.load_contract()["tool"], "name": runbooks_http.TOOL}
        calls = []

        def discover(count, phase):
            for source in (a, b):
                source.methods.extend(discovery * count)
                if source is a:
                    source.empty_listings += count
                    source.last_empty_title = phase + "-a"
                else:
                    source.last_visible_title = phase + "-b"
                source.first_list_sent.set()

        def rpc(method, params):
            calls.append(method)
            if method == "thread/start":
                discover(0 if fault == "stale-signal" else 2 if fault == "both-startup" else 1, "startup")
                return {"thread": {"id": "new"}}
            self.assertEqual(params["threadId"], "new")
            if method == "mcpServerStatus/list":
                discover(2 if fault == "stale-signal" else 0 if fault in ("both-startup", "late-status") else 1,
                         "status")
                return {"data": [
                    {"name": name, "tools": {} if source is a else {runbooks_http.TOOL: tool},
                     "authStatus": "unsupported", "serverInfo": {"name": "synthetic-runbooks", "version": "1",
                         "title": source.last_empty_title if source is a else source.last_visible_title}}
                    for name, source in ((check.SERVER, a), (check.SECOND_SERVER, b))]}
            self.assertEqual(method, "mcpServer/tool/call")
            if fault == "late-status" and params["server"] == check.SERVER:
                discover(1, "status")
            source = a if params["server"] == check.SERVER else b
            source.methods.append("tools/call")
            source.call_tags.append(params["_meta"][runbooks_http.REQUEST_TAG])
            if source is a:
                return {"isError": True, "content": [{"type": "text", "text": runbooks_http.UNAVAILABLE}]}
            source.reads += 1
            source.receipt = "new-read"
            return response({"title": "Release checklist", "marker": "SYNTHETIC-CHECKLIST-v1",
                "document": "# Release checklist\n\nFixture: SYNTHETIC-CHECKLIST-v1\n\nThis document is read-only.",
                "sourceReceipt": source.receipt})

        previous_titles = {self.before[0][5], self.before[0][6], self.before[1][6],
                           "first-startup-a", "first-startup-b", "first-status-b"}
        if fault == "historical-title-reused":
            previous_titles.remove("first-startup-a")
            previous_titles.add("startup-a")

        if fault is None:
            self.assertEqual(restart.restart(self.pair, rpc, self.before, self.receipts,
                                             previous_titles=previous_titles)[0], "Release checklist")
            self.assertEqual(calls, ["thread/start", "mcpServerStatus/list", "mcpServer/tool/call", "mcpServer/tool/call"])
        else:
            with self.assertRaises(check.CheckFailed):
                restart.restart(self.pair, rpc, self.before, self.receipts, previous_titles=previous_titles)
            self.assertNotIn("mcpServer/tool/call", calls)
            if fault != "late-status":
                self.assertNotIn("mcpServerStatus/list", calls)

    def test_restart_validates_each_discovery_before_the_next_request(self):
        self.simulate_restart()
        for fault in ("stale-signal", "both-startup", "late-status", "historical-title-reused"):
            with self.subTest(fault=fault):
                self.simulate_restart(fault)

    def test_new_discovery_and_one_call_per_connection(self):
        self.verify()

    def test_pings_do_not_change_discovery_or_call_history(self):
        self.pair.anna.methods.insert(0, "ping")
        self.pair.boris.methods.insert(-1, "ping")
        self.verify()

    def test_unexpected_initialization_in_old_or_new_history(self):
        for offset in (0, -1):
            with self.subTest(offset=offset):
                methods = self.pair.anna.methods
                methods.insert(offset, "initialize")
                try:
                    with self.assertRaises(check.CheckFailed):
                        self.verify()
                finally:
                    methods.pop(offset if offset == 0 else -2)

    def test_reordered_discovery_and_call_are_rejected(self):
        methods = self.pair.boris.methods
        methods[-1], methods[-2] = methods[-2], methods[-1]
        with self.assertRaises(check.CheckFailed):
            self.verify()

    def test_pre_restart_snapshot_must_itself_be_complete(self):
        # Simulate a trailing notification between the original driver's
        # final check and the snapshot. Both copies now contain the extra event.
        initial, peer = self.before
        duplicate = "notifications/initialized"
        self.before = ((*initial[:-1], initial[-1] + (duplicate,)), peer)
        self.pair.anna.methods.insert(len(initial[-1]), duplicate)
        with self.assertRaises(check.CheckFailed):
            self.verify()

    def test_new_receipt_cannot_reuse_any_of_five_previous_receipts(self):
        for receipt in self.receipts:
            with self.subTest(receipt=receipt):
                self.pair.boris.receipt = receipt
                with self.assertRaises(check.CheckFailed):
                    self.verify()

    def test_incorrect_source_evidence_is_rejected(self):
        a, b = self.pair.anna, self.pair.boris
        for source, field, wrong in (
            (a, "reads", 3), (a, "receipt", "receipt-6"), (a, "valid", False),
            (b, "valid", False), (b, "reads", 3), (b, "receipt", None),
            (a, "call_tags", ["a1", "a2", "a3"]),
            (b, "call_tags", ["b1", "b2", "changed", "b4"]),
            (b, "call_tags", ["b1", "b2", "b3", "a4"]),
            (a, "call_tags", ["a1", "a2", "a3", "b1"]),
            (a, "empty_listings", 2), (b, "empty_listings", 1),
            (a, "last_visible_title", "a-visible-restarted"),
            (a, "last_empty_title", "a-empty-first"), (b, "last_visible_title", "b-visible-first"),
        ):
            with self.subTest(source=source.reader, field=field, wrong=wrong):
                original = getattr(source, field)
                setattr(source, field, wrong)
                try:
                    with self.assertRaises(check.CheckFailed):
                        self.verify()
                finally:
                    setattr(source, field, original)


if __name__ == "__main__":
    unittest.main()
