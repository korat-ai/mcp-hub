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
                 post_failure_call=False, local_error=False, reconnect=False, restore=False):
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
                    if fault == "early-release":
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
            if fault == "restored-teardown-discovery":
                injected.set()
                restored.methods.extend(sequence)

        try:
            def exercise():
                return paired.exercise(pair, client(pair.anna), client(pair.boris),
                                       empty_held_reply=empty_held_reply,
                                       post_failure_call=post_failure_call,
                                       reconnect=renew_anna if reconnect else None,
                                       restore=restore_anna if restore else None)

            if fault:
                with self.assertRaises(check.CheckFailed):
                    exercise()
                self.assertTrue(injected.is_set(), "Check stopped before the intended fault.")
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
                    self.assertEqual(outcome["borisHttpCalls"], 3)
                    self.assertEqual(outcome["borisSourceReads"], 3)
                    self.assertEqual(outcome["distinctRequestTags"], 6 + int(restore))
                    self.assertEqual(outcome["distinctHttpTags"], (5 if local_error else 6) + int(restore))
                    self.assertEqual(outcome["distinctSourceReads"], 5 + int(restore))
                    self.assertEqual(outcome["documentsReceived"], 4 + int(restore))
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
                    if restore:
                        self.assertEqual(outcome["restoredDiscoveries"], 2 if startup_discovery else 1)
                        self.assertEqual(outcome["restoredAnnaHttpCalls"], 1)
                        self.assertEqual(outcome["restoredAnnaSourceReads"], 1)
                        expected_steps.extend(["anna:restoredProfileVisible", "anna-restored-1:document"])
                    expected_steps.append("boris-3:document")
                    self.assertEqual(outcome["verifiedOrder"], expected_steps)
                starts_per_reader = 2 if startup_discovery else 1
                self.assertEqual(starts, (starts_per_reader * (2 if reconnect else 1), starts_per_reader))
                self.assertEqual(overlap, [(True, False, False)])
                self.assertCountEqual(order[:2], ["anna-discovery", "boris-discovery"])
                expected_order = ["anna-1", "boris-1", "anna-2", "boris-2"]
                if empty_held_reply:
                    expected_order.append("anna-refused")
                    if post_failure_call:
                        expected_order.append("anna-3")
                        if reconnect:
                            expected_order.append("anna-reconnect")
                        if restore:
                            expected_order.extend(["anna-restored-discovery", "anna-restored-1"])
                    expected_order.append("boris-3")
                self.assertEqual(order[2:], expected_order)
                self.assertEqual(len(receipts), (5 if empty_held_reply else 4) + int(restore))
                self.assertEqual(len(set(receipts)), len(receipts))
                self.assertEqual(len(sent_tags), len(receipts) + int(post_failure_call))
                self.assertEqual(len(set(sent_tags)), len(sent_tags))
                http_tags = sent_tags[:-2] + sent_tags[-1:] if local_error else sent_tags
                self.assertCountEqual(pair.anna.call_tags + pair.boris.call_tags + restored.call_tags, http_tags)
                self.assertEqual(pair.unavailable_reply_sent.is_set(), post_failure_call and not local_error)
                self.assertEqual(len(delivered), 4 + int(restore))
                expected_deliveries = set(receipts)
                if empty_held_reply:
                    self.assertTrue(pair.empty_reply_sent.is_set())
                    expected_deliveries.remove(pair.anna.receipt)
                self.assertCountEqual(delivered, expected_deliveries)
                self.assertEqual((pair.anna.calls, pair.anna.reads),
                                 (3 if post_failure_call and not local_error else 2, 2))
                peer_reads = 3 if empty_held_reply else 2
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
                                            restore=False)
                self.assertEqual(json.loads(output.getvalue()), report)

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

    def reconnect_trial(self, fault, *, restore_tool=False):
        # Isolate the process and profile boundary. run_pair covers the RPC order.
        def source(reader, count):
            return SimpleNamespace(url="same", reader=reader, methods=["initialize", "tools/list"],
                                   valid=True, calls=count, reads=2, receipt=reader + "-2",
                                   call_tags=list(range(count)), last_empty_title=None,
                                   first_list_sent=threading.Event())

        pair = SimpleNamespace(anna=source("anna", 3), boris=source("boris", 2),
                               unavailable_reply_sent=threading.Event())
        pair.unavailable_reply_sent.set()
        homes = []
        restored = source("anna", 1)
        restored.reads = 1

        def restore_fixture():
            self.assertEqual([p.exists() for p in homes], [False, True, False])
            self.assertEqual(pair.boris.receipt, "boris-2")
            return restored

        pair.restore_anna = restore_fixture

        @contextmanager
        def client(current, *, reader):
            i = len(homes)
            self.assertEqual(reader, ["anna", "boris", "anna", "anna"][i])
            self.assertIs(current, restored if i == 3 else getattr(pair, reader))
            if i == 2:
                self.assertFalse(homes[0].exists())
                self.assertTrue(homes[1].exists())

            def rpc(method, params):
                if method == "thread/start":
                    self.assertIn(i, (2, 3))
                    current.methods.extend(paired.DISCOVERY)
                    current.first_list_sent.set()
                    return {"thread": {"id": "fresh"}}
                self.assertEqual(i, 2)
                self.assertEqual(method, "mcpServerStatus/list")
                self.assertEqual(params["threadId"], "fresh")
                current.methods.append("tools/list")
                current.last_empty_title = "fresh"
                info = {"name": "synthetic-runbooks", "version": "1",
                        "title": "old" if fault == "cached" else "fresh"}
                return {"data": [{"name": check.SERVER, "authStatus": "unsupported",
                                  "serverInfo": info, "tools": {}}]}

            if i == 3 and fault == "retained-restored-home":
                retained = TemporaryDirectory()
                self.addCleanup(retained.cleanup)
                directory = nullcontext(retained.name)
            else:
                directory = TemporaryDirectory()
            with directory as tmp:
                homes.append(Path(tmp))
                pid = 1 if i == 2 and fault == "same-process" else i + 1
                if i == 3 and fault == "reuse-empty-process":
                    pid = 3
                home = homes[1] if i == 3 and fault == "reuse-peer-home" else homes[i]
                yield SimpleNamespace(process=SimpleNamespace(pid=pid), rpc=rpc), home
                if (i == 0 and fault == "late-old") or (i == 2 and fault == "late-fresh"):
                    current.methods.append("tools/list")
                if i == 1 and fault == "late-restored":
                    restored.methods.append("tools/list")

        def scenario(current, *args, reconnect, restore, **kwargs):
            if fault != "not-reopened":
                reconnect()
            if restore and fault != "missing-restore":
                with restore() as (source_after, _, thread):
                    self.assertEqual(thread, "fresh")
                    self.assertIs(source_after, restored)
                    self.assertEqual([p.exists() for p in homes], [False, True, False, True])
                if fault != "retained-restored-home":
                    self.assertFalse(homes[3].exists())
            current.boris.calls = current.boris.reads = 3
            current.boris.call_tags.append(2)
            if fault != "same-receipt":
                current.boris.receipt = "boris-3"
            return paired.initializations(current), {"annaHttpCalls": 3, "outcome": "sourceUnavailable",
                                                     "sourceRefusalConfirmed": True}

        with patch.object(runbooks_http, "paired_fixture", return_value=nullcontext(pair)), \
                patch.object(check, "isolated_client", client), patch.object(paired, "exercise", scenario):
            report = paired.run(empty_held_reply=True, post_failure_call=True, reconnect=True, restore=restore_tool)
        self.assertTrue(report["freshProfileRelistedEmpty"] and report["peerReadAfterReconnect"])
        self.assertIs(report.get("peerReadAfterRestore", False), restore_tool)
        if fault != "retained-restored-home":
            self.assertFalse(any(home.exists() for home in homes))

    def test_reconnect_replaces_only_anna_and_requires_a_later_peer_receipt(self):
        self.reconnect_trial(None)
        self.reconnect_trial(None, restore_tool=True)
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
