"""Acceptance controls for the paired client without processes or network."""

from contextlib import contextmanager, nullcontext, redirect_stderr, redirect_stdout
import io
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import threading
import unittest
from types import SimpleNamespace
from unittest.mock import patch

import codex_http_check as check
import codex_paired_read as paired
import runbooks_http


class PairedReadTests(unittest.TestCase):
    def run_pair(self, fault=None, *, startup_discovery=False, empty_held_reply=False,
                 post_failure_call=False, local_error=False, reconnect=False, restore=False,
                 with_owner=False):
        contract = runbooks_http.load_contract()
        tool = dict(contract["tool"], name=runbooks_http.TOOL)
        listing = {"data": [{"name": check.SERVER, "authStatus": "unsupported",
                             "tools": {tool["name"]: tool}}]}
        document = contract["result"]

        def source(reader):
            return SimpleNamespace(reader=reader, methods=[], valid=True, calls=0,
                                   reads=0, receipt=None, call_tags=[], last_empty_title=None,
                                   last_visible_title=None, empty_listings=0,
                                   url="http://127.0.0.1:8080/mcp/test", port=8080)

        pair = SimpleNamespace(anna=source("anna"), boris=source("boris"),
                               marina=source("marina") if with_owner else None,
                               held=threading.Event(), release=threading.Event(),
                               empty_reply_sent=threading.Event(),
                               unavailable_reply_sent=threading.Event())
        if fault == "fresh-stale-title":
            pair.anna.last_empty_title = "previous-empty-title"
        anna_done = threading.Event()
        receipts = []
        delivered = []
        sent_tags = []
        overlap = []
        order = []
        injected = threading.Event()
        restored = source("anna")

        def client(current):
            thread_id = f"thread-{current.reader}"
            issued = []

            def rpc(method, params):
                if method == "thread/start":
                    if startup_discovery:
                        current.methods.extend(["initialize", "notifications/initialized", "tools/list"])
                    return {"thread": {"id": thread_id}}
                self.assertEqual(params["threadId"], thread_id)
                if method == "mcpServerStatus/list":
                    current.methods.extend(["initialize", "notifications/initialized", "tools/list"])
                    if current is pair.marina and fault == "peer-reopens-during-owner-startup":
                        injected.set()
                        pair.boris.methods.extend(["initialize", "notifications/initialized", "tools/list"])
                    order.append(f"{current.reader}-discovery")
                    return listing
                self.assertEqual(method, "mcpServer/tool/call")
                self.assertEqual(params["server"], check.SERVER)
                self.assertEqual(params["tool"], runbooks_http.TOOL)
                self.assertEqual(params["arguments"], {"runbook_id": "release-rollback"})
                tag = params["_meta"][runbooks_http.REQUEST_TAG]
                self.assertTrue(tag)
                sent_tags.append(tag)
                issued.append(tag)
                order.append(f"{current.reader}-{len(issued)}")
                receipt = f"{current.reader}-receipt-{len(issued)}"
                second = len(issued) == 2
                is_anna = current is pair.anna
                is_owner = with_owner and current is pair.marina
                rejected = empty_held_reply and second and is_anna
                recovery = empty_held_reply and len(issued) == 3 and not is_anna

                if post_failure_call and is_anna and len(issued) == 3:
                    self.assertTrue(anna_done.is_set() and pair.empty_reply_sent.is_set())
                    self.assertIn("anna-refused", order)
                    self.assertNotIn("boris-3", order)
                    if fault in ("new-reconnect", "new-local-reconnect"):
                        injected.set()
                        current.methods.extend(["initialize", "notifications/initialized", "tools/list"])
                    if fault == "new-rediscovery":
                        injected.set()
                        current.methods.append("tools/list")
                    if (not local_error and fault != "new-no-http") or fault == "new-local-with-http":
                        current.calls += 1
                        current.methods.append("tools/call")
                        current.call_tags.append(tag)
                        if fault == "new-repeat-tag":
                            injected.set()
                            current.call_tags[-1] = issued[1]
                        if fault == "new-extra-http":
                            injected.set()
                            current.calls += 1
                            current.methods.append("tools/call")
                            current.call_tags.append(tag)
                        if fault == "new-read":
                            injected.set()
                            current.reads += 1
                            current.receipt = receipt
                        if fault == "new-receipt":
                            injected.set()
                            current.receipt = receipt
                        if fault == "new-no-source-confirmation":
                            injected.set()
                        else:
                            pair.unavailable_reply_sent.set()
                    else:
                        if fault == "new-no-http":
                            injected.set()
                    if local_error:
                        if fault in ("new-local-with-http", "fresh-local-error"):
                            injected.set()
                        return check.ToolCallError(-32603)
                    result = {"isError": True, "content": [
                        {"type": "text", "text": runbooks_http.UNAVAILABLE}]}
                    if fault == "new-response-document":
                        injected.set()
                        result["structuredContent"] = {**document, "sourceReceipt": current.receipt}
                    if fault == "new-response-receipt":
                        injected.set()
                        result["_meta"] = {"sourceReceipt": current.receipt}
                    if fault == "new-response-numeric":
                        injected.set()
                        result["isError"] = 1
                    if fault == "new-response-text":
                        injected.set()
                        result["content"].append({"type": "text", "text": json.dumps(document)})
                    return result

                if recovery and fault == "new-local-late-http":
                    injected.set()
                    pair.anna.calls += 1
                    pair.anna.methods.append("tools/call")
                    pair.anna.call_tags.append(sent_tags[-2])

                if recovery and fault == "recovery-reconnect":
                    injected.set()
                    current.methods.extend(["initialize", "notifications/initialized", "tools/list"])

                if recovery and fault == "restored-late-http":
                    injected.set()
                    restored.calls += 1
                    restored.methods.append("tools/call")
                    restored.call_tags.append(restored.call_tags[0])

                if fault != "no-http" or not second or is_anna:
                    if not is_anna and ((fault == "reconnect" and second) or
                                        (fault == "reconnect-before-baseline" and not second)):
                        injected.set()
                        current.methods.extend(["initialize", "notifications/initialized", "tools/list"])
                    current.calls += 1
                    current.reads += 1
                    current.methods.append("tools/call")
                    if ((fault == "wrong-tag" and second) or
                            (rejected and fault == "refusal-wrong-tag")):
                        injected.set()
                        tag = issued[0]
                    current.call_tags.append(tag)
                    if ((fault == "source-repeat" and second) or
                            (rejected and fault == "refusal-repeat") or
                            (recovery and fault == "recovery-repeat")):
                        injected.set()
                        receipt = current.receipt
                    if ((fault == "source-cross" and second and not is_anna) or
                            (recovery and fault == "recovery-cross")):
                        injected.set()
                        receipt = pair.anna.receipt
                    if is_owner and len(issued) == 3 and fault in ("owner-repeat", "owner-cross"):
                        injected.set()
                        receipt = current.receipt if fault == "owner-repeat" else pair.boris.receipt
                    current.receipt = receipt
                    receipts.append(receipt)
                else:
                    injected.set()

                if second and is_anna:
                    if rejected and fault == "refusal-early":
                        injected.set()
                        pair.empty_reply_sent.set()
                    pair.held.set()
                    if not pair.release.wait(3):
                        raise check.CheckFailed("Test source was not released.")
                    anna_done.set()
                    if rejected:
                        if fault == "refusal-no-source":
                            injected.set()
                        else:
                            pair.empty_reply_sent.set()
                        order.append("anna-refused")
                        if fault != "refusal-success":
                            return paired.EMPTY_404
                        injected.set()
                elif second:
                    overlap.append((pair.held.is_set(), pair.release.is_set(), anna_done.is_set()))
                    if fault == "early-release" or (is_owner and fault == "owner-early-release"):
                        injected.set()
                        pair.release.set()
                        self.assertTrue(anna_done.wait(3))
                    if fault == "old-response":
                        injected.set()
                        receipt = "boris-receipt-1"
                    if fault == "cross-response":
                        injected.set()
                        receipt = pair.anna.receipt
                    if fault == "boris-failure":
                        injected.set()
                        receipt = None
                payload = {**document, "sourceReceipt": current.receipt}
                text, structured = payload, payload
                if is_owner and len(issued) == 3 and fault in ("owner-old-response", "owner-cross-response"):
                    injected.set()
                    receipt = "marina-receipt-2" if fault == "owner-old-response" else pair.boris.receipt
                if is_owner and len(issued) == 3 and fault in ("owner-old-body", "owner-cross-body"):
                    injected.set()
                    stale = "marina-receipt-2" if fault == "owner-old-body" else pair.boris.receipt
                    text = structured = {**document, "sourceReceipt": stale}
                if is_owner and second and fault == "owner-reinitialize":
                    injected.set()
                    current.methods.extend(["initialize", "notifications/initialized", "tools/list"])
                if is_owner and len(issued) == 4 and fault == "owner-extra-http":
                    injected.set()
                    current.calls += 1
                    current.methods.append("tools/call")
                    current.call_tags.append(tag)
                if is_owner and len(issued) == 4 and fault == "owner-extra-read":
                    injected.set()
                    current.reads += 1
                if is_owner and len(issued) == 4 and fault == "owner-rediscovery":
                    injected.set()
                    current.methods.append("tools/list")
                if second and not is_anna and fault in ("old-text", "old-structured", "old-body"):
                    injected.set()
                    old = {**document, "sourceReceipt": "boris-receipt-1"}
                    if fault != "old-structured":
                        text = old
                    if fault != "old-text":
                        structured = old
                if recovery and fault == "recovery-old-body":
                    injected.set()
                    text = structured = {**document, "sourceReceipt": "boris-receipt-2"}
                delivered.append(receipt)
                return {
                    "content": [{"type": "text", "text": json.dumps(text)}],
                    "structuredContent": structured,
                    "_meta": {"sourceReceipt": receipt},
                }
            return rpc

        def renew_anna():
            self.assertIn("anna-3", order)
            self.assertNotIn("boris-3", order)
            self.assertNotIn("anna-reconnect", order)
            self.assertTrue(pair.unavailable_reply_sent.is_set())
            self.assertEqual((pair.anna.calls, pair.anna.reads), (3, 2))
            self.assertEqual((pair.boris.calls, pair.boris.reads), (2, 2))
            if with_owner:
                self.assertEqual((pair.marina.calls, pair.marina.reads), (2, 2))
                self.assertNotIn("marina-3", order)
            order.append("anna-reconnect")
            methods = ["initialize", "notifications/initialized", "tools/list"]
            if startup_discovery or fault == "fresh-startup-visible":
                pair.anna.methods.extend(methods)
                if fault == "fresh-startup-visible":
                    injected.set()
                else:
                    pair.anna.empty_listings += 1
            if fault == "fresh-no-initialize":
                injected.set()
                methods.remove("initialize")
            if fault == "fresh-no-list":
                injected.set()
                methods.remove("tools/list")
            if fault == "fresh-repeated-list":
                injected.set()
                methods.append("tools/list")
            if fault == "fresh-out-of-order":
                injected.set()
                methods.reverse()
            if fault == "fresh-repeated-discovery":
                injected.set()
                methods *= 3
            pair.anna.methods.extend(methods)
            pair.anna.empty_listings += methods.count("tools/list")
            if fault == "fresh-peer-discovery":
                injected.set()
                pair.boris.methods.append("tools/list")
            if fault == "fresh-peer-initialize":
                injected.set()
                pair.boris.methods.append("initialize")
            if fault in ("fresh-stale-title", "fresh-no-title"):
                injected.set()
            else:
                pair.anna.last_empty_title = "new-empty-title"

        @contextmanager
        def restore_anna():
            self.assertIn("anna-reconnect", order)
            if with_owner:
                self.assertEqual((pair.boris.calls, pair.boris.reads), (3, 3))
                self.assertEqual((pair.marina.calls, pair.marina.reads), (3, 3))
                self.assertIn("marina-3", order)
                self.assertNotIn("marina-4", order)
                self.assertNotIn("boris-4", order)
            else:
                self.assertNotIn("boris-3", order)
            self.assertEqual((restored.calls, restored.reads, restored.methods), (0, 0, []))
            sequence = ["initialize", "notifications/initialized", "tools/list"]

            def rpc(method, params):
                if method == "thread/start":
                    if startup_discovery:
                        restored.methods.extend(sequence)
                        restored.last_visible_title = "startup-visible-title"
                    return {"thread": {"id": "restored-thread"}}
                self.assertEqual(params["threadId"], "restored-thread")
                if method == "mcpServerStatus/list":
                    order.append("anna-restored-discovery")
                    if fault != "restored-no-discovery":
                        restored.methods.extend(sequence)
                    restored.last_visible_title = "restored-visible-title"
                    info = {"name": "synthetic-runbooks", "version": "1",
                            "title": restored.last_visible_title}
                    tools = listing["data"][0]["tools"]
                    if fault == "restored-stale-title":
                        restored.last_visible_title = pair.anna.last_empty_title
                        info["title"] = restored.last_visible_title
                    if fault == "restored-cached-listing":
                        info["title"] = pair.anna.last_empty_title
                    if fault == "restored-empty-listing":
                        tools = {}
                        restored.empty_listings += 1
                    if fault in ("restored-stale-title", "restored-cached-listing",
                                 "restored-empty-listing", "restored-no-discovery"):
                        injected.set()
                    return {"data": [{**listing["data"][0], "serverInfo": info, "tools": tools}]}
                self.assertEqual(method, "mcpServer/tool/call")
                self.assertEqual(params["server"], check.SERVER)
                self.assertEqual(params["tool"], runbooks_http.TOOL)
                self.assertEqual(params["arguments"], {"runbook_id": "release-rollback"})
                tag = params["_meta"][runbooks_http.REQUEST_TAG]
                order.append("anna-restored-1")
                self.assertEqual(restored.calls, 0)
                sent_tags.append(tag)
                restored.call_tags.append(tag)
                restored.methods.append("tools/call")
                restored.calls = restored.reads = 1
                receipt = "restored-receipt-1"
                if fault == "restored-repeat-held":
                    receipt = pair.anna.receipt
                if fault == "restored-repeat-delivered":
                    receipt = pair.boris.receipt
                if fault == "restored-extra-http":
                    restored.calls += 1
                    restored.methods.append("tools/call")
                    restored.call_tags.append(tag)
                if fault == "restored-reinitialize":
                    restored.methods.extend(sequence)
                if fault in ("restored-repeat-held", "restored-repeat-delivered",
                             "restored-extra-http", "restored-reinitialize", "restored-stale-document",
                             "restored-repeat-tag"):
                    injected.set()
                if fault == "restored-repeat-tag":
                    restored.call_tags[0] = sent_tags[0]
                restored.receipt = receipt
                receipts.append(receipt)
                delivered.append(receipt)
                document_receipt = pair.anna.receipt if fault == "restored-stale-document" else receipt
                payload = {**document, "sourceReceipt": document_receipt}
                return {"content": [{"type": "text", "text": json.dumps(payload)}],
                        "structuredContent": payload, "_meta": {"sourceReceipt": receipt}}

            yield restored, rpc, check.start_thread(rpc)
            if with_owner and fault == "owner-changed-receipt-during-restore":
                injected.set()
                pair.marina.receipt = "unattributed-receipt"
            if with_owner and fault == "owner-discovery-during-restore":
                injected.set()
                pair.marina.methods.append("tools/list")
            if fault == "restored-teardown-discovery":
                injected.set()
                restored.methods.extend(sequence)

        try:
            def exercise():
                return paired.exercise(pair, client(pair.anna), client(pair.boris),
                                       empty_held_reply=empty_held_reply,
                                       post_failure_call=post_failure_call,
                                       reconnect=renew_anna if reconnect else None,
                                       restore=restore_anna if restore else None,
                                       **({"owner_rpc": client(pair.marina)} if with_owner else {}))

            if fault:
                with self.assertRaises(check.CheckFailed):
                    exercise()
                self.assertTrue(injected.is_set(), "Check stopped before the intended fault.")
                if fault in ("owner-reinitialize", "owner-early-release"):
                    self.assertNotIn("anna-3", order)
                if fault in ("owner-repeat", "owner-cross", "owner-old-body", "owner-cross-body",
                             "owner-old-response", "owner-cross-response"):
                    self.assertNotIn("anna-restored-discovery", order)
                if fault in ("owner-changed-receipt-during-restore", "owner-discovery-during-restore"):
                    self.assertNotIn("boris-4", order)
                    self.assertNotIn("marina-4", order)
                if fault == "fresh-local-error":
                    self.assertNotIn("anna-reconnect", order)
                    self.assertNotIn("boris-3", order)
                if fault.startswith("refusal-"):
                    self.assertNotIn("boris-3", order, "Recovery began before verifying the refusal.")
                    self.assertNotIn("anna-3", order, "New request began before verifying the refusal.")
                if restore and fault in ("fresh-local-error", "fresh-no-list", "restored-stale-title",
                                         "restored-cached-listing", "restored-empty-listing",
                                         "restored-no-discovery", "restored-repeat-held",
                                         "restored-repeat-delivered", "restored-stale-document"):
                    self.assertNotIn("boris-3", order, "Peer recovered before the restored read was verified.")
            else:
                starts = exercise()
                if post_failure_call:
                    starts, outcome = starts
                    self.assertEqual(outcome["outcome"], "clientErrorWithoutHttp" if local_error
                                     else "sourceUnavailable")
                    self.assertEqual(outcome["annaHttpCalls"], 2 if local_error else 3)
                    self.assertEqual(outcome["annaSourceReads"], 2)
                    self.assertEqual(outcome["borisHttpCalls"], 4 if with_owner else 3)
                    self.assertEqual(outcome["borisSourceReads"], 4 if with_owner else 3)
                    if with_owner:
                        self.assertEqual(outcome["marinaHttpCalls"], 4)
                        self.assertEqual(outcome["marinaSourceReads"], 4)
                    extra = 5 if with_owner else 0
                    self.assertEqual(outcome["distinctRequestTags"], 6 + int(restore) + extra)
                    self.assertEqual(outcome["distinctHttpTags"], (5 if local_error else 6) + int(restore) + extra)
                    self.assertEqual(outcome["distinctSourceReads"], 5 + int(restore) + extra)
                    self.assertEqual(outcome["documentsReceived"], 4 + int(restore) + extra)
                    self.assertEqual("error" in outcome, local_error)
                    self.assertIs(outcome["sourceRefusalConfirmed"], not local_error)
                    if local_error:
                        self.assertEqual(outcome["error"], {"code": -32603,
                                                            "message": paired.CLIENT_ERROR_DIAGNOSTIC})
                    self.assertEqual(outcome["documentTitle"], document["title"])
                    self.assertEqual(outcome["documentMarker"], document["marker"])
                    expected_steps = [
                        "anna-1:document", "boris-1:document", "anna-2:held", "boris-2:document",
                        "anna-2:emptyHttp404", f"anna-3:{outcome['outcome']}"]
                    if reconnect:
                        self.assertEqual(outcome["freshDiscoveries"], 2 if startup_discovery else 1)
                        expected_steps.append("anna:freshProfileEmpty")
                    if with_owner:
                        expected_steps.insert(2, "marina-1:document")
                        expected_steps.insert(5, "marina-2:document")
                        expected_steps.extend(["boris-3:document", "marina-3:document"])
                    if restore:
                        self.assertEqual(outcome["restoredDiscoveries"], 2 if startup_discovery else 1)
                        self.assertEqual(outcome["restoredAnnaHttpCalls"], 1)
                        self.assertEqual(outcome["restoredAnnaSourceReads"], 1)
                        expected_steps.extend(["anna:restoredProfileVisible", "anna-restored-1:document"])
                    expected_steps.extend(["boris-4:document", "marina-4:document"] if with_owner
                                          else ["boris-3:document"])
                    self.assertEqual(outcome["verifiedOrder"], expected_steps)
                starts_per_reader = 2 if startup_discovery else 1
                expected_starts = (starts_per_reader * (2 if reconnect else 1), starts_per_reader)
                expected_discovery = ["anna-discovery", "boris-discovery"]
                if with_owner:
                    expected_starts += (starts_per_reader,)
                    expected_discovery.append("marina-discovery")
                self.assertEqual(starts, expected_starts)
                self.assertEqual(overlap, [(True, False, False)] * (2 if with_owner else 1))
                self.assertCountEqual(order[:len(expected_discovery)], expected_discovery)
                expected_order = ["anna-1", "boris-1", "anna-2", "boris-2"]
                if with_owner:
                    expected_order.insert(2, "marina-1")
                    expected_order.append("marina-2")
                if empty_held_reply:
                    expected_order.append("anna-refused")
                    if post_failure_call:
                        expected_order.append("anna-3")
                        if reconnect:
                            expected_order.append("anna-reconnect")
                        if with_owner:
                            expected_order.extend(["boris-3", "marina-3"])
                        if restore:
                            expected_order.extend(["anna-restored-discovery", "anna-restored-1"])
                    expected_order.extend(["boris-4", "marina-4"] if with_owner else ["boris-3"])
                self.assertEqual(order[len(expected_discovery):], expected_order)
                self.assertEqual(len(receipts), (5 if empty_held_reply else 4) + int(restore)
                                 + (5 if with_owner else 0))
                self.assertEqual(len(set(receipts)), len(receipts))
                self.assertEqual(len(sent_tags), len(receipts) + int(post_failure_call))
                self.assertEqual(len(set(sent_tags)), len(sent_tags))
                http_tags = sent_tags[:-2] + sent_tags[-1:] if local_error else sent_tags
                owner_tags = pair.marina.call_tags if with_owner else []
                self.assertCountEqual(pair.anna.call_tags + pair.boris.call_tags + restored.call_tags + owner_tags,
                                      http_tags)
                self.assertEqual(pair.unavailable_reply_sent.is_set(), post_failure_call and not local_error)
                self.assertEqual(len(delivered), 4 + int(restore) + (5 if with_owner else 0))
                expected_deliveries = set(receipts)
                if empty_held_reply:
                    self.assertTrue(pair.empty_reply_sent.is_set())
                    expected_deliveries.remove(pair.anna.receipt)
                self.assertCountEqual(delivered, expected_deliveries)
                self.assertEqual((pair.anna.calls, pair.anna.reads),
                                 (3 if post_failure_call and not local_error else 2, 2))
                peer_reads = 4 if with_owner else 3 if empty_held_reply else 2
                if with_owner:
                    self.assertEqual((pair.marina.calls, pair.marina.reads), (4, 4))
                self.assertEqual((pair.boris.calls, pair.boris.reads), (peer_reads, peer_reads))
                self.assertEqual((restored.calls, restored.reads), (int(restore), int(restore)))
            if pair.held.is_set():
                self.assertTrue(pair.release.is_set(), "Anna was left blocked.")
                self.assertTrue(anna_done.wait(3), "Anna did not leave the held read.")
        finally:
            pair.release.set()

    def test_four_distinct_deliveries_and_held_read(self):
        self.run_pair()

    def test_empty_held_reply_and_continuous_peer_read(self):
        self.run_pair(empty_held_reply=True)
        self.run_pair(empty_held_reply=True, startup_discovery=True)

    def test_empty_held_reply_must_be_attributed_and_peer_read_must_be_fresh(self):
        for fault in ("refusal-success", "refusal-no-source", "refusal-wrong-tag", "refusal-early",
                      "refusal-repeat", "recovery-cross", "recovery-repeat",
                      "recovery-old-body", "recovery-reconnect"):
            with self.subTest(fault=fault):
                self.run_pair(fault, empty_held_reply=True)

    def test_additional_request_has_distinct_source_and_client_outcomes(self):
        for local_error in (False, True):
            with self.subTest(local_error=local_error):
                self.run_pair(empty_held_reply=True, post_failure_call=True, local_error=local_error)

    def test_additional_request_cannot_repeat_read_or_confuse_outcomes(self):
        for fault in ("new-no-http", "new-no-source-confirmation", "new-repeat-tag", "new-extra-http",
                      "new-read", "new-receipt", "new-response-document", "new-response-receipt",
                      "new-response-text", "new-response-numeric", "new-reconnect", "new-rediscovery"):
            with self.subTest(fault=fault):
                self.run_pair(fault, empty_held_reply=True, post_failure_call=True)
        for fault in ("new-local-with-http", "new-local-reconnect", "new-local-late-http"):
            with self.subTest(fault=fault):
                self.run_pair(fault, empty_held_reply=True, post_failure_call=True, local_error=True)

    def test_fresh_profile_discovers_empty_before_continuing_peer_read(self):
        for startup_discovery in (False, True):
            with self.subTest(startup_discovery=startup_discovery):
                self.run_pair(empty_held_reply=True, post_failure_call=True,
                              startup_discovery=startup_discovery, reconnect=True)

    def test_fresh_profile_requires_new_discovery_and_confirmed_refusal(self):
        for fault in ("fresh-no-initialize", "fresh-no-list", "fresh-peer-discovery",
                      "fresh-repeated-list", "fresh-out-of-order", "fresh-repeated-discovery", "fresh-startup-visible",
                      "fresh-peer-initialize", "fresh-stale-title", "fresh-no-title", "fresh-local-error"):
            with self.subTest(fault=fault):
                self.run_pair(fault, empty_held_reply=True, post_failure_call=True,
                              reconnect=True, local_error=fault == "fresh-local-error")

    def test_restored_profile_reads_after_empty_discovery_before_original_peer(self):
        for startup_discovery in (False, True):
            with self.subTest(startup_discovery=startup_discovery):
                self.run_pair(empty_held_reply=True, post_failure_call=True, reconnect=True,
                              restore=True, startup_discovery=startup_discovery)

    def test_restored_profile_requires_fresh_visible_discovery_and_new_read(self):
        for fault in ("restored-stale-title", "restored-cached-listing", "restored-empty-listing",
                      "restored-no-discovery", "restored-repeat-held", "restored-repeat-delivered",
                      "restored-repeat-tag", "restored-stale-document", "restored-extra-http",
                      "restored-late-http", "restored-reinitialize", "restored-teardown-discovery",
                      "fresh-local-error", "fresh-no-list"):
            with self.subTest(fault=fault):
                self.run_pair(fault, empty_held_reply=True, post_failure_call=True, reconnect=True,
                              restore=True, local_error=fault == "fresh-local-error")

    def test_owner_and_peer_read_during_hold_and_on_both_sides_of_restore(self):
        for startup_discovery in (False, True):
            with self.subTest(startup_discovery=startup_discovery):
                self.run_pair(empty_held_reply=True, post_failure_call=True, reconnect=True,
                              restore=True, with_owner=True, startup_discovery=startup_discovery)

    def test_owner_evidence_cannot_be_stale_or_cross_reader_or_include_extra_activity(self):
        for fault in ("peer-reopens-during-owner-startup", "owner-early-release", "owner-reinitialize",
                      "owner-repeat", "owner-cross",
                      "owner-old-body", "owner-cross-body", "owner-old-response", "owner-cross-response",
                      "owner-changed-receipt-during-restore", "owner-discovery-during-restore",
                      "owner-extra-http", "owner-extra-read", "owner-rediscovery"):
            with self.subTest(fault=fault):
                self.run_pair(fault, empty_held_reply=True, post_failure_call=True, reconnect=True,
                              restore=True, with_owner=True)

    def test_owner_mode_requires_every_restore_step_before_starting_client(self):
        def unexpected(*args, **kwargs):
            self.fail("Incomplete owner mode must be rejected before starting a client.")

        required = {"empty_held_reply": True, "post_failure_call": True,
                    "reconnect": unexpected, "restore": unexpected}
        for parameter in required:
            with self.subTest(parameter=parameter), self.assertRaises(check.CheckFailed):
                paired.exercise(SimpleNamespace(marina=object()), unexpected, unexpected, owner_rpc=unexpected,
                                **{name: value for name, value in required.items() if name != parameter})
        with patch.object(runbooks_http, "paired_fixture", unexpected), \
                patch.object(check, "isolated_client", unexpected), self.assertRaises(check.CheckFailed):
            paired.run(with_owner=True)

    def test_restore_requires_reconnect_after_refusal(self):
        def unexpected(*args):
            self.fail("Restore without reconnect must be rejected before starting a client.")

        with self.assertRaises(check.CheckFailed):
            paired.exercise(SimpleNamespace(), unexpected, unexpected,
                            empty_held_reply=True, post_failure_call=True, restore=unexpected)

    def test_overlapping_app_server_request_tags_are_rejected(self):
        with patch.object(check.secrets, "token_hex", return_value="same"), \
                self.assertRaisesRegex(check.CheckFailed, "Request tags overlapped"):
            self.run_pair(empty_held_reply=True, post_failure_call=True)

    def test_startup_can_discover_twice_but_reads_must_be_continuous(self):
        self.run_pair(startup_discovery=True)
        self.run_pair("reconnect-before-baseline", startup_discovery=True)
        self.run_pair("reconnect", startup_discovery=True)

    def test_fresh_metadata_cannot_stand_in_for_fresh_content(self):
        for fault in ("old-text", "old-structured", "old-body"):
            with self.subTest(fault=fault):
                self.run_pair(fault)

    def test_report_requires_both_rounds_in_order(self):
        for success in (True, False):
            out, err, rounds = io.StringIO(), io.StringIO(), []

            def scenario(*, empty_held_reply=False):
                rounds.append(empty_held_reply)
                if not empty_held_reply:
                    return {"distinctReceipts": 4}
                if not success:
                    raise check.CheckFailed("No confirmed empty reply.")
                return {"heldHttp404": True}

            with self.subTest(success=success), patch.object(paired, "run", scenario), \
                    redirect_stdout(out), redirect_stderr(err):
                status = paired.main()
                self.assertEqual(rounds, [False, True])
                if success:
                    self.assertEqual(status, 0)
                    self.assertEqual(json.loads(out.getvalue()), {
                        "distinctReceipts": 4, "emptyHeldReply": {"heldHttp404": True}})
                else:
                    self.assertEqual(status, 1)
                    self.assertFalse(out.getvalue())

    def test_opt_in_reports_only_the_separate_new_request_check(self):
        for outcome in ("clientErrorWithoutHttp", "sourceUnavailable"):
            confirmed = outcome == "sourceUnavailable"
            report = {"postFailureCall": {"outcome": outcome, "sourceRefusalConfirmed": confirmed}}
            output = io.StringIO()
            with self.subTest(outcome=outcome), patch.object(paired, "run", return_value=report) as run, \
                    redirect_stdout(output):
                self.assertEqual(paired.main(post_failure_call=True), 0 if confirmed else 1)
                run.assert_called_once_with(empty_held_reply=True, post_failure_call=True, reconnect=False,
                                            restore=False, with_owner=False)
                self.assertEqual(json.loads(output.getvalue()), report)

    def test_owner_opt_in_reports_only_full_restore_check(self):
        report = {"postFailureCall": {"sourceRefusalConfirmed": True}}
        output = io.StringIO()
        with patch.object(paired, "run", return_value=report) as run, redirect_stdout(output):
            self.assertEqual(paired.main(with_owner=True), 0)
            run.assert_called_once_with(empty_held_reply=True, post_failure_call=True,
                                        reconnect=True, restore=True, with_owner=True)
            self.assertEqual(json.loads(output.getvalue()), report)

    def test_client_rejects_thread_close_before_its_reply_but_ignores_other_threads(self):
        def client(closed):
            process = SimpleNamespace(stdin=io.BytesIO())
            value = check.Client(process)
            notice = {"method": "thread/closed", "params": {"threadId": closed}}
            value.pending = (json.dumps(notice) + '\n{"id":1,"result":{"ok":true}}\n').encode()
            return value

        for method in ("mcpServerStatus/list", "mcpServer/tool/call"):
            with self.subTest(method=method):
                self.assertEqual(client("other").rpc(method, {"threadId": "reader"}), {"ok": True})
                with self.assertRaises(check.CheckFailed):
                    client("reader").rpc(method, {"threadId": "reader"})

    def test_thread_start_rejects_an_already_closed_reader(self):
        for closed in ("reader", "other"):
            with self.subTest(closed=closed):
                client = check.Client(SimpleNamespace(stdin=io.BytesIO()))
                notice = {"method": "thread/closed", "params": {"threadId": closed}}
                client.pending = (json.dumps(notice) + '\n{"id":1,"result":{"thread":{"id":"reader"}}}\n').encode()
                if closed == "reader":
                    with self.assertRaises(check.CheckFailed):
                        check.start_thread(client.rpc)
                else:
                    self.assertEqual(check.start_thread(client.rpc), "reader")

    def test_another_thread_cannot_take_over_the_readers_calls(self):
        client = check.Client(SimpleNamespace(stdin=io.BytesIO()))
        client.pending = b'{"id":1,"result":{"thread":{"id":"reader"}}}\n{"id":2,"result":{}}\n'
        self.assertEqual(check.start_thread(client.rpc), "reader")
        with self.assertRaises(check.CheckFailed):
            client.rpc("mcpServer/tool/call", {"threadId": "replacement"})
        self.assertEqual(len(client.process.stdin.getvalue().splitlines()), 1)

    def finish_reader(self, *, buffered=b"", ready=b"", shutdown=b""):
        process = SimpleNamespace(stdin=io.BytesIO(), stdout=SimpleNamespace(fileno=lambda: 12), poll=lambda: None)
        client = check.Client(process)
        client.pending = (b'{"id":1,"result":{"thread":{"id":"reader"}}}\n'
                          b'{"id":2,"result":{"ok":true}}\n' + buffered)
        thread = check.start_thread(client.rpc)
        self.assertEqual(client.rpc("mcpServer/tool/call", {"threadId": thread}), {"ok": True})
        before = io.BytesIO(ready)
        after = io.BytesIO(shutdown)

        def readable(*_):
            return ([12] if process.stdin.closed or before.tell() < len(ready) else [], [], [])

        def read(fd, size):
            return before.read(size) or (after.read(size) if process.stdin.closed else b"")

        with patch.object(check.select, "select", side_effect=readable), \
                patch.object(check.os, "read", side_effect=read):
            client.finish()
        self.assertTrue(process.stdin.closed)

    def test_thread_closed_after_final_reply_invalidates_continuity(self):
        notice = b'{"method":"thread/closed","params":{"threadId":"reader"}}\n'
        for split in (0, 17, len(notice)):
            with self.subTest(split=split), self.assertRaises(check.CheckFailed):
                self.finish_reader(buffered=notice[:split], ready=notice[split:])

    def test_thread_closure_started_before_shutdown_cannot_be_hidden_by_chunking(self):
        self.assertRaises(check.CheckFailed, self.finish_reader,
                          buffered=b'{"method":"thread/closed",', shutdown=b'"params":{"threadId":"reader"}}\n')

    def test_other_threads_and_normal_shutdown_do_not_invalidate_continuity(self):
        self.finish_reader(buffered=b'{"method":"thread/closed","params":{"threadId":"other"}}\n',
                           ready=b'{"method":"thread/status/changed"}\n',
                           shutdown=b'{"method":"thread/closed","params":{"threadId":"reader"}}\n')

    def test_no_additional_result_before_exit_or_premature_client_exit(self):
        source = SimpleNamespace(url="http://127.0.0.1:8080/mcp/test", port=8080)
        notification = b'{"method":"thread/closed","params":{}}\n'
        extra = b'{"id":2,"result":{"content":["late document"]}}\n'

        def run(buffer, unread, exit_code=None):
            process = SimpleNamespace(stdin=io.BytesIO(), stdout=SimpleNamespace(fileno=lambda: 12),
                                      poll=lambda: exit_code, wait=lambda timeout: 0, returncode=0)
            frames = [b'{"id":1,"result":{}}\n', b'{"id":2,"result":{}}\n' + buffer, unread, b""]
            with patch.object(check.sys, "platform", "darwin"), patch.object(check.Path, "is_file", return_value=True), \
                    patch.object(check.shutil, "which", return_value="/tmp/unused"), \
                    patch.object(check.subprocess, "check_output", return_value=check.VERSION.encode()), \
                    patch.object(check.subprocess, "Popen", return_value=nullcontext(process)), \
                    patch.object(check.select, "select", return_value=([12], [], [])), \
                    patch.object(check.os, "read", side_effect=frames), \
                    check.isolated_client(source, reader="anna") as (client, _):
                self.assertEqual(client.rpc("mcpServer/tool/call", {}), {})

        run(notification, notification)
        for buffer, unread, already_exited in ((extra, b"", None), (notification, extra, None),
                                                (extra[:9], extra[9:], None), (b"", b"", 0)):
            with self.subTest(buffer=buffer, unread=unread), self.assertRaises(check.CheckFailed):
                run(buffer, unread, already_exited)

    def test_client_exception_does_not_print_rpc_or_report_success(self):
        out, err = io.StringIO(), io.StringIO()
        with patch.object(paired, "run", side_effect=ValueError("private RPC data")), \
                redirect_stdout(out), redirect_stderr(err):
            self.assertEqual(paired.main(), 1)
        self.assertEqual(out.getvalue(), "")
        self.assertEqual(err.getvalue(), "Could not verify the two local clients.\n")

    def reconnect_trial(self, fault, *, restore_tool=False, with_owner=False):
        # Isolate the process and profile boundary. run_pair covers the RPC order.
        def source(reader, count):
            return SimpleNamespace(url="same", reader=reader, methods=["initialize", "tools/list"],
                                   valid=True, calls=count, reads=2, receipt=reader + "-2",
                                   call_tags=list(range(count)), last_empty_title=None,
                                   first_list_sent=threading.Event())

        pair = SimpleNamespace(anna=source("anna", 3), boris=source("boris", 2),
                               marina=source("marina", 2) if with_owner else None,
                               unavailable_reply_sent=threading.Event())
        pair.unavailable_reply_sent.set()
        homes = []
        restored = source("anna", 1)
        restored.reads = 1
        fresh_index = 3 if with_owner else 2
        restored_index = fresh_index + 1
        original_homes = [False, True, True] if with_owner else [False, True]

        def restore_fixture():
            self.assertEqual([p.exists() for p in homes], original_homes + [False])
            self.assertEqual(pair.boris.receipt, "boris-3" if with_owner else "boris-2")
            if with_owner:
                self.assertEqual(pair.marina.receipt, "marina-3")
            return restored

        pair.restore_anna = restore_fixture

        @contextmanager
        def client(current, *, reader):
            i = len(homes)
            readers = ["anna", "boris"] + (["marina"] if with_owner else []) + ["anna", "anna"]
            self.assertEqual(reader, readers[i])
            self.assertIs(current, restored if i == restored_index else getattr(pair, reader))
            if i == fresh_index:
                self.assertEqual([p.exists() for p in homes], original_homes)

            def rpc(method, params):
                if method == "thread/start":
                    self.assertIn(i, (fresh_index, restored_index))
                    current.methods.extend(paired.DISCOVERY)
                    current.first_list_sent.set()
                    return {"thread": {"id": "fresh"}}
                self.assertEqual(i, fresh_index)
                self.assertEqual(method, "mcpServerStatus/list")
                self.assertEqual(params["threadId"], "fresh")
                current.methods.append("tools/list")
                current.last_empty_title = "fresh"
                info = {"name": "synthetic-runbooks", "version": "1",
                        "title": "old" if fault == "cached" else "fresh"}
                return {"data": [{"name": check.SERVER, "authStatus": "unsupported",
                                  "serverInfo": info, "tools": {}}]}

            if i == restored_index and fault == "retained-restored-home":
                retained = TemporaryDirectory()
                self.addCleanup(retained.cleanup)
                directory = nullcontext(retained.name)
            else:
                directory = TemporaryDirectory()
            with directory as tmp:
                homes.append(Path(tmp))
                pid = 1 if i == fresh_index and fault == "same-process" else i + 1
                if i == restored_index and fault == "reuse-empty-process":
                    pid = fresh_index + 1
                if with_owner and ((i == 2 and fault == "owner-same-process") or
                                   (i == fresh_index and fault == "fresh-owner-process") or
                                   (i == restored_index and fault == "restored-owner-process")):
                    pid = 2 if i == 2 else 3
                if i == restored_index and fault == "reuse-peer-home":
                    home = homes[1]
                elif with_owner and ((i == 2 and fault == "owner-same-home") or
                                     (i == fresh_index and fault == "fresh-owner-home") or
                                     (i == restored_index and fault == "restored-owner-home")):
                    home = homes[1 if i == 2 else 2]
                else:
                    home = homes[i]
                yield SimpleNamespace(process=SimpleNamespace(pid=pid), rpc=rpc), home
                if (i == 0 and fault == "late-old") or (i == fresh_index and fault == "late-fresh"):
                    current.methods.append("tools/list")
                if i == 1 and fault == "late-restored":
                    restored.methods.append("tools/list")
                if with_owner and i == 2 and fault == "late-owner":
                    current.methods.append("tools/list")

        def scenario(current, *args, reconnect, restore, **kwargs):
            if fault != "not-reopened":
                reconnect()
            if with_owner:
                current.boris.calls = current.boris.reads = 3
                current.boris.call_tags.append(2)
                current.boris.receipt = "boris-3"
                current.marina.calls = current.marina.reads = 3
                current.marina.call_tags.append(2)
                current.marina.receipt = "marina-3"
            if restore and fault != "missing-restore":
                with restore() as (source_after, _, thread):
                    self.assertEqual(thread, "fresh")
                    self.assertIs(source_after, restored)
                    self.assertEqual([p.exists() for p in homes], original_homes + [False, True])
                if fault != "retained-restored-home":
                    self.assertFalse(homes[restored_index].exists())
            current.boris.calls = current.boris.reads = 4 if with_owner else 3
            current.boris.call_tags.append(3 if with_owner else 2)
            if fault != "same-receipt":
                current.boris.receipt = "boris-4" if with_owner else "boris-3"
            outcome = {"annaHttpCalls": 3, "outcome": "sourceUnavailable",
                       "sourceRefusalConfirmed": True}
            if with_owner:
                current.marina.calls = current.marina.reads = 4
                current.marina.call_tags.append(3)
                current.marina.receipt = "marina-4"
                outcome.update(marinaHttpCalls=4, marinaSourceReads=4)
            return paired.initializations(current), outcome

        with patch.object(runbooks_http, "paired_fixture", return_value=nullcontext(pair)), \
                patch.object(check, "isolated_client", client), patch.object(paired, "exercise", scenario):
            report = paired.run(empty_held_reply=True, post_failure_call=True, reconnect=True,
                                restore=restore_tool, **({"with_owner": True} if with_owner else {}))
        self.assertTrue(report["freshProfileRelistedEmpty"] and report["peerReadAfterReconnect"])
        self.assertIs(report.get("peerReadAfterRestore", False), restore_tool)
        if with_owner:
            for field in ("ownerOriginalThread", "ownerReadWhileHeld", "ownerReadAfterRestore",
                          "bothReadWhileToolAbsent"):
                self.assertIs(report[field], True)
            self.assertEqual(len(report["initializations"]), 3)
        if fault != "retained-restored-home":
            self.assertFalse(any(home.exists() for home in homes))

    def test_reconnect_replaces_only_anna_and_requires_a_later_peer_receipt(self):
        self.reconnect_trial(None)
        self.reconnect_trial(None, restore_tool=True)
        self.reconnect_trial(None, restore_tool=True, with_owner=True)
        for fault in ("owner-same-process", "owner-same-home", "fresh-owner-process", "fresh-owner-home",
                      "restored-owner-process", "restored-owner-home", "late-owner"):
            with self.subTest(fault=fault), self.assertRaises(check.CheckFailed):
                self.reconnect_trial(fault, restore_tool=True, with_owner=True)
        for fault in ("reuse-empty-process", "reuse-peer-home", "missing-restore", "late-restored"):
            with self.subTest(fault=fault), self.assertRaises(check.CheckFailed):
                self.reconnect_trial(fault, restore_tool=True)
        for fault in ("cached", "same-process", "late-old", "late-fresh", "not-reopened", "same-receipt"):
            with self.subTest(fault=fault), self.assertRaises(check.CheckFailed):
                self.reconnect_trial(fault)

    def test_restored_profile_must_be_removed(self):
        self.reconnect_trial(None, restore_tool=True)
        with self.assertRaisesRegex(check.CheckFailed, "restored client's temporary profile remains"):
            self.reconnect_trial("retained-restored-home", restore_tool=True)

    def test_distinct_processes_and_profiles_are_required_before_discovery(self):
        source = SimpleNamespace(url="same")
        pair = SimpleNamespace(anna=source, boris=source)
        first = SimpleNamespace(process=SimpleNamespace(pid=1))
        for same_home, second_pid in ((True, 2), (False, 1)):
            with self.subTest(same_home=same_home, second_pid=second_pid):
                home = SimpleNamespace(samefile=lambda _: same_home)
                peer = SimpleNamespace(process=SimpleNamespace(pid=second_pid))
                clients = [nullcontext((first, home)), nullcontext((peer, object()))]
                with patch.object(runbooks_http, "paired_fixture", return_value=nullcontext(pair)), \
                        patch.object(check, "isolated_client", side_effect=clients):
                    with self.assertRaisesRegex(check.CheckFailed, "two separate clients"):
                        paired.run()

    def test_reinitializing_during_teardown_cannot_pass(self):
        def source():
            return SimpleNamespace(url="same", valid=True, calls=2, reads=2, methods=["initialize"])

        pair = SimpleNamespace(anna=source(), boris=source())

        @contextmanager
        def isolated(source, *, reader):
            home = SimpleNamespace(samefile=lambda _: False, exists=lambda: False)
            yield SimpleNamespace(process=SimpleNamespace(pid=reader), rpc=None), home
            if source is pair.boris:
                source.methods.append("initialize")

        with patch.object(runbooks_http, "paired_fixture", return_value=nullcontext(pair)), \
                patch.object(check, "isolated_client", isolated), patch.object(paired, "exercise", return_value=(1, 1)):
            with self.assertRaisesRegex(check.CheckFailed, "Unexpected source activity"):
                paired.run()

    def test_other_endpoints_and_unknown_readers_cannot_start_a_client(self):
        with patch.object(check.sys, "platform", "darwin"), patch.object(check.Path, "is_file", return_value=True), \
                patch.object(check.shutil, "which", return_value="codex"), patch.object(check.subprocess, "check_output") as run:
            for host, reader in (("example.invalid:8888", "anna"), ("127.0.0.1:8889", "anna"),
                                 ("127.0.0.1:8888", "other")):
                source = SimpleNamespace(url=f"http://{host}/mcp/test", port=8888)
                with self.subTest(host=host, reader=reader), self.assertRaises(check.CheckFailed):
                    with check.isolated_client(source, reader=reader):
                        self.fail("Unexpected profile")
            run.assert_not_called()

    def test_incomplete_or_misattributed_delivery_fails(self):
        for fault in ("no-http", "wrong-tag", "source-repeat", "source-cross",
                      "old-response", "cross-response", "early-release", "boris-failure"):
            with self.subTest(fault=fault):
                self.run_pair(fault)
