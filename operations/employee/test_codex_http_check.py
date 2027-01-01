"""Client acceptance checks without an installed client or a network connection."""

import copy
import io
import json
import unittest
from types import SimpleNamespace
from unittest.mock import patch

import codex_http_check as check
import runbooks_http


class CodexHttpCheckTests(unittest.TestCase):
    def setUp(self):
        contract = runbooks_http.load_contract()
        self.tool = dict(contract["tool"], name="runbooks__get_runbook")
        self.listing = {"data": [{"name": check.SERVER, "authStatus": "unsupported",
                                  "tools": {self.tool["name"]: self.tool}}]}
        self.success = {
            "content": [{"type": "text", "text": json.dumps(contract["result"])}],
            "structuredContent": contract["result"],
            "_meta": {"sourceReceipt": "only-this-read"},
        }
        self.unavailable = {
            "content": [{"type": "text", "text": "Synthetic runbook unavailable"}],
            "isError": True,
        }

    def test_discovery_only_accepts_the_single_qualified_read_before_any_call(self):
        check.verify_listing(self.listing)
        for field, wrong in [("name", "get_runbook"), ("annotations", {"readOnlyHint": 1}),
                             ("inputSchema", {"type": "object"})]:
            with self.subTest(field=field), self.assertRaises(check.CheckFailed):
                changed = copy.deepcopy(self.listing)
                changed["data"][0]["tools"]["runbooks__get_runbook"][field] = wrong
                check.verify_listing(changed)
        for changed in ({"data": []}, {**self.listing, "nextCursor": "another-page"},
                        {"data": self.listing["data"] * 2},
                        {**self.listing, "extra": self.success["structuredContent"]}):
            with self.assertRaises(check.CheckFailed):
                check.verify_listing(changed)
        self.listing["data"][0]["tools"]["extra"] = self.tool
        with self.assertRaises(check.CheckFailed):
            check.verify_listing(self.listing)

    def test_both_representations_and_matching_source_receipt_are_required(self):
        for flag in ({}, {"isError": False}, {"isError": None}):
            check.verify_read({**self.success, **flag}, "only-this-read")
        for field, wrong in [("content", []), ("content", self.success["content"] * 2),
                             ("content", [{"type": "text", "text": "not JSON"}]),
                             ("structuredContent", None), ("_meta", None),
                             ("_meta", {"sourceReceipt": "older-read"}),
                             ("isError", True), ("isError", 0)]:
            with self.subTest(field=field), self.assertRaises(check.CheckFailed):
                check.verify_read({**self.success, field: wrong}, "only-this-read")
        changed = dict(self.success["structuredContent"], document="wrong document")
        for bad in ({"structuredContent": changed}, {"content": [{"type": "text", "text": json.dumps(changed)}]}):
            with self.assertRaises(check.CheckFailed):
                check.verify_read({**self.success, **bad}, "only-this-read")
        duplicate = '{"document":"discarded",' + self.success["content"][0]["text"][1:]
        with self.assertRaises(check.CheckFailed):
            check.verify_read({**self.success, "content": [{"type": "text", "text": duplicate}]}, "only-this-read")
        with self.assertRaises(check.CheckFailed):
            check.verify_read({**self.success, "_meta": {"sourceReceipt": None}}, None)

    def test_another_read_cannot_hide_in_extra_fields_of_a_success(self):
        other = {**self.success["structuredContent"], "sourceReceipt": "other-reader"}
        for stamped in (False, True):
            clean = copy.deepcopy(self.success)
            receipt = clean["_meta"]["sourceReceipt"]
            if stamped:
                clean["structuredContent"]["sourceReceipt"] = receipt
                clean["content"][0]["text"] = json.dumps(clean["structuredContent"])
            check.verify_read(clean, receipt, stamped=stamped)
            for kind, value in (("document", other), ("receipt", other["sourceReceipt"])):
                for location, change in (
                    ("result", {"extra": value}),
                    ("metadata", {"_meta": {**clean["_meta"], "extra": value}}),
                    ("text block", {"content": [{**clean["content"][0], "extra": value}]}),
                ):
                    with self.subTest(stamped=stamped, kind=kind, location=location), \
                            self.assertRaises(check.CheckFailed):
                        check.verify_read({**clean, **change}, receipt, stamped=stamped)

    def test_unavailable_is_an_explicit_result_without_the_previous_document(self):
        check.verify_unavailable(self.unavailable)
        for bad in (self.success, {}, {"isError": 1}, {"isError": None},
                    {"_meta": self.success["_meta"]}, {"structuredContent": self.success["structuredContent"]},
                    {"content": self.success["content"]}, {"content": []}):
            candidate = {**self.unavailable, **bad} if bad else {}
            with self.subTest(keys=list(bad)), self.assertRaises(check.CheckFailed):
                check.verify_unavailable(candidate)

    def test_reply_cannot_be_attributed_to_another_request(self):
        for message in ({"id": 1, "result": {}, "error": {}}, {"id": True, "result": {}},
                        {"id": 2, "result": {}}, {"id": 1, "method": "other", "params": {}}):
            with self.assertRaises(check.CheckFailed):
                check.reply(message, 1)

    def test_split_reply_and_notifications_keep_their_request_ids(self):
        stream = io.BytesIO()
        client = check.Client(SimpleNamespace(stdin=stream, stdout=SimpleNamespace(fileno=lambda: 12)))
        chunks = [b'{"method":"event"}\n{"id":1,"res', b'ult":{"a":1}}\n{"method":"next"}\n',
                  b'{"id":2,"result":{"b":2}}\n']
        with patch.object(check.select, "select", return_value=([12], [], [])), \
             patch.object(check.os, "read", side_effect=chunks):
            self.assertEqual(client.rpc("first", {}), {"a": 1})
            self.assertEqual(client.rpc("second", {}), {"b": 2})
        messages = [json.loads(line) for line in stream.getvalue().splitlines()]
        self.assertEqual([(m["id"], m["method"]) for m in messages], [(1, "first"), (2, "second")])

    def test_only_the_two_expected_calls_in_the_original_thread_count(self):
        def run(fault):
            source = SimpleNamespace(valid=True, calls=0, reads=0, receipt=None, methods=[], call_tags=[])
            calls = []
            def rpc(method, params):
                if method == "thread/start":
                    return {"thread": {"id": "one"}}
                if method == "mcpServerStatus/list":
                    source.methods.extend(["initialize", "tools/list"])
                    if fault == "early":
                        source.calls = 1
                    return self.listing
                if method != "mcpServer/tool/call":
                    return {}
                tag = params.pop("_meta")["example.test/readCheck"]
                self.assertTrue(tag)
                self.assertNotIn(tag, source.call_tags)
                self.assertEqual(params, {"threadId": "one", "server": check.SERVER,
                                          "tool": "runbooks__get_runbook",
                                          "arguments": {"runbook_id": "release-rollback"}})
                calls.append(method)
                if fault != "no-call":
                    source.calls += 1
                    source.methods.append("tools/call")
                    source.call_tags.append(tag)
                if len(calls) == 1:
                    source.receipt, source.reads = "only-this-read", 1
                    return self.success
                if fault == "retry":
                    source.calls += 1
                if fault == "extra-read":
                    source.reads += 1
                if fault == "invalid":
                    source.valid = False
                if fault == "previous-request":
                    source.call_tags[-1] = source.call_tags[0]
                if fault == "no-tag":
                    source.call_tags[-1] = None
                return self.success if fault == "stale" else self.unavailable
            self.assertEqual(check.exercise(rpc, source), ("Synthetic release rollback runbook",
                                                           "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1"))
            self.assertEqual(len(calls), 2)
        run(None)
        for fault in ("early", "no-call", "retry", "extra-read", "invalid", "stale", "previous-request", "no-tag"):
            with self.subTest(fault=fault), self.assertRaises(check.CheckFailed):
                run(fault)

    def test_failure_prints_no_client_response_or_path(self):
        output = io.StringIO()
        with patch.object(check, "run", side_effect=OSError("synthetic-private-value")), \
             patch("sys.stderr", output), patch("sys.stdout", output):
            self.assertNotEqual(check.main(), 0)
        self.assertNotIn("synthetic-private-value", output.getvalue())
