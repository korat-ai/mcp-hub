"""Drive the service-selection check through a simulated app-server RPC."""

from contextlib import contextmanager
import copy
import io
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import codex_http_check as check
import codex_service_selection as selection
import runbooks_http
import test_paired_runbooks_http as paired_http


class ServiceSelectionTests(unittest.TestCase):
    request = paired_http.PairedRunbooksHttpTests.request
    rpc = paired_http.PairedRunbooksHttpTests.rpc
    initialize = paired_http.PairedRunbooksHttpTests.initialize
    read = paired_http.PairedRunbooksHttpTests.read

    def exercise(self, fault=None, *, late=None):
        order = []
        injected = False
        status_count = 0
        names = ("original", "sibling", "south", "fresh")
        last_documents = {}
        last_refusals = {}
        first_titles = {}
        with runbooks_http.service_selection_fixture() as fixture:
            slots = fixture.slots

            def discover(name):
                source = slots[name]
                info = self.initialize(source)
                status, reply = self.rpc(source, "tools/list", request_id=2,
                                         headers={"MCP-Protocol-Version": "2025-11-25"})
                self.assertEqual(status, 200)
                return {"name": "synthetic_" + name, "authStatus": "unsupported",
                        "serverInfo": info, "tools": {t["name"]: t for t in reply["result"]["tools"]}}

            def dispatch(method, params):
                nonlocal status_count, injected
                if method == "thread/start":
                    self.assertEqual(params, {"ephemeral": True})
                    order.append("start")
                    for name in names:
                        first_titles[name] = discover(name)
                    return {"thread": {"id": "temporary-thread"}}

                self.assertEqual(params["threadId"], "temporary-thread")
                if method == "mcpServerStatus/list":
                    self.assertEqual(params["detail"], "toolsAndAuthOnly")
                    status_count += 1
                    order.append(f"status-{status_count}")
                    result = []
                    for name in reversed(names):
                        if fault == "missing-discovery" and status_count == 2 and name == "south":
                            entry = first_titles[name]
                            injected = True
                        else:
                            entry = discover(name)
                        if fault == "stale-title" and status_count == 2 and name == "original":
                            entry["serverInfo"] = first_titles[name]["serverInfo"]
                            injected = True
                        if status_count == 2 and name == "original":
                            if fault == "supplementary-list-row":
                                entry["extra"] = "Release checklist"
                                injected = True
                            if fault == "supplementary-server-info":
                                entry["serverInfo"]["description"] = "Release checklist"
                                injected = True
                            if fault == "supplementary-resources":
                                entry["resources"] = [{"name": "Release checklist"}]
                                injected = True
                        if status_count == 2 and name == "south" and fault == "supplementary-tool":
                            entry["tools"][runbooks_http.TOOL]["description"] = "Release checklist"
                            injected = True
                        result.append(entry)
                    if fault == "supplementary-list":
                        injected = True
                        return {"data": result, "extra": "Release checklist"}
                    if fault == "document-in-list" and status_count == 2:
                        injected = True
                        return {"data": result, "document": runbooks_http.load_contract()["result"]}
                    return {"data": result}

                self.assertEqual(method, "mcpServer/tool/call")
                self.assertEqual(params["tool"], runbooks_http.TOOL)
                self.assertEqual(params["arguments"], runbooks_http.load_contract()["arguments"])
                name = params["server"].removeprefix("synthetic_")
                self.assertIn(name, names)
                self.assertEqual(params["server"], "synthetic_" + name)
                source = slots[name]
                tag = params["_meta"][runbooks_http.REQUEST_TAG]
                order.append(name)
                if fault == "missing-request" and status_count == 2 and name == "sibling":
                    injected = True
                    return last_documents[name]
                status, reply = self.read(source, source.calls + 3, tag)
                self.assertEqual(status, 200)
                result = reply["result"]
                if fault == "crossed-namesake" and name == "south":
                    # Preserve this call's receipt everywhere. Only the document is from
                    # the other service, with the same title and a different marker/body.
                    payload = dict(last_documents["original"]["structuredContent"],
                                   sourceReceipt=source.receipt)
                    result["structuredContent"] = payload
                    result["content"][0]["text"] = json.dumps(payload)
                    injected = True
                if fault == "stale-receipt" and status_count == 2 and name == "sibling":
                    result = copy.deepcopy(last_documents[name])
                    injected = True
                if fault == "original-available" and status_count == 3 and name == "original":
                    result = copy.deepcopy(last_documents["fresh"])
                    injected = True
                if fault == "cached-after-refresh" and status_count == 2 and name == "original":
                    result = copy.deepcopy(last_documents["original"])
                    injected = True
                if fault == "stale-refusal" and status_count == 2 and name == "fresh":
                    result = copy.deepcopy(last_refusals[name])
                    injected = True
                if status_count == 2 and name == "original":
                    if fault == "document-in-refusal":
                        result["extra"] = last_documents["original"]["structuredContent"]
                        injected = True
                    if fault == "document-in-refusal-content":
                        result["content"][0]["extra"] = last_documents["original"]["structuredContent"]
                        injected = True
                    if fault == "document-in-refusal-metadata":
                        result["_meta"]["extra"] = last_documents["original"]["structuredContent"]
                        injected = True
                    if fault == "document-in-refusal-structure":
                        result["structuredContent"] = last_documents["original"]["structuredContent"]
                        injected = True
                if result.get("isError") is True:
                    last_refusals[name] = copy.deepcopy(result)
                else:
                    last_documents[name] = copy.deepcopy(result)
                return result

            def app(method, params, *, tool_reply=check.reply, regular_reply=check.reply):
                nonlocal injected
                result = dispatch(method, params)
                envelope = {"id": 1, "result": result}
                if fault == "document-in-refusal-envelope" and status_count == 2 and (
                        method == "mcpServer/tool/call" and params["server"] == "synthetic_original"):
                    envelope["extra"] = last_documents["original"]["structuredContent"]
                    injected = True
                if fault == "document-in-list-envelope" and status_count == 2 and method == "mcpServerStatus/list":
                    envelope["extra"] = last_documents["original"]["structuredContent"]
                    injected = True
                decode = tool_reply if method == "mcpServer/tool/call" else regular_reply
                return decode(envelope, 1)

            if late:
                def extra_read():
                    nonlocal injected
                    source = slots["south"]
                    self.assertEqual(sum(s.calls for s in slots.values()), 13)
                    self.assertEqual(sum(s.reads for s in slots.values()), 8)
                    status, reply = self.read(source, source.calls + 3, "late-shutdown")
                    self.assertEqual(status, 200)
                    self.assertEqual(reply["result"]["structuredContent"]["marker"], "SYNTHETIC-SOUTH-v1")
                    injected = True

                @contextmanager
                def source_context():
                    yield fixture
                    if late == "fixture":
                        extra_read()

                @contextmanager
                def profile(source, *, service_selection):
                    self.assertIs(source, slots["original"])
                    self.assertTrue(service_selection)
                    with tempfile.TemporaryDirectory() as directory:
                        path = Path(directory)

                        @contextmanager
                        def start():
                            yield SimpleNamespace(rpc=app), path
                            if late == "client":
                                extra_read()

                        yield start, path
                        if late == "profile":
                            extra_read()

                real_exercise = selection.exercise

                def exercise_then_read(*args):
                    result = real_exercise(*args)
                    if late == "exercise":
                        extra_read()
                    return result

                with patch.object(runbooks_http, "service_selection_fixture", source_context), \
                     patch.object(check, "isolated_profile", profile), \
                     patch.object(selection, "exercise", exercise_then_read):
                    with self.assertRaisesRegex(check.CheckFailed, "Unexpected activity"):
                        selection.run()
                self.assertTrue(injected, f"Late read did not reach the fixture: {late}")
                self.assertEqual(sum(s.calls for s in slots.values()), 14)
                self.assertEqual(sum(s.reads for s in slots.values()), 9)
                return

            if fault:
                expected_diagnostics = {
                    "crossed-namesake": "Expected a fresh control document.",
                    "stale-receipt": "Unexpected supplementary data in the checklist.",
                    "stale-title": "Expected an empty listing from the same fixture.",
                    "missing-discovery": "Missing or repeated fixture evidence.",
                    "missing-request": "Call did not match its HTTP request.",
                    "original-available": "Expected only the explicit unavailable result.",
                    "cached-after-refresh": "Expected only the explicit unavailable result.",
                    "document-in-list": "Unexpected document during discovery.",
                    "stale-refusal": "Expected only the explicit unavailable result.",
                    "supplementary-list": "Unexpected supplementary discovery data.",
                    "supplementary-list-row": "Unexpected supplementary discovery data.",
                    "supplementary-server-info": "Unexpected supplementary discovery data.",
                    "supplementary-resources": "Unexpected supplementary discovery data.",
                    "supplementary-tool": "Unexpected tool definition.",
                    "document-in-refusal": "Expected only the explicit unavailable result.",
                    "document-in-refusal-content": "Expected only the explicit unavailable result.",
                    "document-in-refusal-metadata": "Expected only the explicit unavailable result.",
                    "document-in-refusal-structure": "Expected only the explicit unavailable result.",
                    "document-in-refusal-envelope": "Unexpected service reply envelope.",
                    "document-in-list-envelope": "Unexpected service reply envelope.",
                }
                with self.assertRaisesRegex(check.CheckFailed, expected_diagnostics[fault]):
                    selection.exercise(fixture, app)
                self.assertTrue(injected, f"Fault did not reach the check: {fault}")
                return

            result, check_history = selection.exercise(fixture, app)
            check_history()
            self.assertEqual(result["documentsReceived"], 8)
            self.assertEqual(result["distinctHttpCalls"], 13)
            self.assertEqual(result["refusals"], 5)
            self.assertIs(result["signInTested"], False)
            self.assertIs(result["hubTested"], False)
            self.assertEqual(result["visible"], [
                ["original", "sibling", "south"], ["sibling", "south"], ["sibling", "south", "fresh"],
            ])
            self.assertEqual(result["refused"], ["fresh", "original", "original", "fresh", "original"])
            original = ("Synthetic release rollback runbook", "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1")
            sibling = ("Release checklist", "SYNTHETIC-CHECKLIST-v1")
            south = ("Synthetic release rollback runbook", "SYNTHETIC-SOUTH-v1")
            self.assertEqual(result["documents"], [
                ["original", *original], ["sibling", *sibling], ["south", *south],
                ["sibling", *sibling], ["south", *south],
                ["fresh", *original], ["sibling", *sibling], ["south", *south],
            ])
            self.assertEqual(order, [
                "start", "status-1", "original", "sibling", "south", "fresh", "original",
                "status-2", "original", "sibling", "south", "fresh",
                "status-3", "fresh", "original", "sibling", "south",
            ])
            expected = {"original": (4, 1, 2), "sibling": (3, 3, 0),
                        "south": (3, 3, 0), "fresh": (3, 1, 3)}
            for name, source in slots.items():
                self.assertTrue(source.valid)
                self.assertEqual((source.calls, source.reads, source.empty_listings), expected[name])
            self.assertEqual(len({tag for source in slots.values() for tag in source.call_tags}), 13)

    def test_client_decodes_the_full_service_reply_and_preserves_default_mode(self):
        result = {"isError": True, "content": [{"type": "text", "text": runbooks_http.UNAVAILABLE}]}
        envelope = {"id": 1, "result": result, "extra": runbooks_http.load_contract()["result"]}
        for method in ("mcpServerStatus/list", "mcpServer/tool/call"):
            def request(frame, **options):
                client = check.Client(SimpleNamespace(stdin=io.BytesIO()))
                client.pending = json.dumps(frame).encode() + b"\n"
                return client.rpc(method, {}, **options)

            with self.subTest(method=method):
                self.assertEqual(request(envelope), result)
                options = {"tool_reply": selection.verify_rpc_reply, "regular_reply": selection.verify_rpc_reply}
                self.assertEqual(request({"id": 1, "result": result}, **options), result)
                with self.assertRaisesRegex(check.CheckFailed, "Unexpected service reply envelope."):
                    request(envelope, **options)

    def test_success(self):
        self.exercise()

    def test_run_rejects_extra_read_after_exercise_and_during_shutdown(self):
        for late in ("exercise", "client", "profile", "fixture"):
            with self.subTest(late=late):
                self.exercise(late=late)

    def test_checks_reject_documents_in_supplementary_refusal_fields(self):
        for fault in ("document-in-refusal", "document-in-refusal-content", "document-in-refusal-metadata",
                      "document-in-refusal-structure", "document-in-refusal-envelope"):
            with self.subTest(fault=fault):
                self.exercise(fault)

    def test_checks_reject_supplementary_discovery_fields_without_document_markers(self):
        for fault in ("supplementary-list", "supplementary-list-row", "supplementary-server-info",
                      "supplementary-resources", "supplementary-tool", "document-in-list-envelope"):
            with self.subTest(fault=fault):
                self.exercise(fault)

    def test_checks_reject_inconsistent_client_results(self):
        for fault in ("crossed-namesake", "stale-receipt", "stale-title",
                      "missing-discovery", "missing-request", "original-available", "stale-refusal",
                      "cached-after-refresh", "document-in-list"):
            with self.subTest(fault=fault):
                self.exercise(fault)


if __name__ == "__main__":
    unittest.main()
