"""Acceptance controls for the paired client without processes or network."""

from contextlib import contextmanager, nullcontext, redirect_stderr, redirect_stdout
import io
import json
import threading
import unittest
from types import SimpleNamespace
from unittest.mock import patch

import codex_http_check as check
import codex_paired_read as paired
import runbooks_http


class PairedReadTests(unittest.TestCase):
    def run_pair(self, fault=None, *, startup_discovery=False, empty_held_reply=False):
        contract = runbooks_http.load_contract()
        tool = dict(contract["tool"], name=runbooks_http.TOOL)
        listing = {"data": [{"name": check.SERVER, "authStatus": "unsupported",
                             "tools": {tool["name"]: tool}}]}
        document = contract["result"]

        def source(reader):
            return SimpleNamespace(reader=reader, methods=[], valid=True, calls=0,
                                   reads=0, receipt=None, call_tags=[])

        pair = SimpleNamespace(anna=source("anna"), boris=source("boris"),
                               held=threading.Event(), release=threading.Event(),
                               empty_reply_sent=threading.Event())
        anna_done = threading.Event()
        receipts = []
        delivered = []
        sent_tags = []
        overlap = []
        order = []
        injected = threading.Event()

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

                if recovery and fault == "recovery-reconnect":
                    injected.set()
                    current.methods.extend(["initialize", "notifications/initialized", "tools/list"])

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

        try:
            def exercise():
                return paired.exercise(pair, client(pair.anna), client(pair.boris),
                                       empty_held_reply=empty_held_reply)

            if fault:
                with self.assertRaises(check.CheckFailed):
                    exercise()
                self.assertTrue(injected.is_set(), "Check stopped before the intended fault.")
                if fault.startswith("refusal-"):
                    self.assertNotIn("boris-3", order, "Recovery began before verifying the refusal.")
            else:
                starts = exercise()
                self.assertEqual(starts, (2, 2) if startup_discovery else (1, 1))
                self.assertEqual(overlap, [(True, False, False)])
                self.assertCountEqual(order[:2], ["anna-discovery", "boris-discovery"])
                expected_order = ["anna-1", "boris-1", "anna-2", "boris-2"]
                if empty_held_reply:
                    expected_order.extend(["anna-refused", "boris-3"])
                self.assertEqual(order[2:], expected_order)
                self.assertEqual(len(receipts), 5 if empty_held_reply else 4)
                self.assertEqual(len(set(receipts)), len(receipts))
                self.assertEqual(len(sent_tags), len(receipts))
                self.assertEqual(len(set(sent_tags)), len(sent_tags))
                self.assertCountEqual(pair.anna.call_tags + pair.boris.call_tags, sent_tags)
                self.assertEqual(len(delivered), 4)
                expected_deliveries = set(receipts)
                if empty_held_reply:
                    self.assertTrue(pair.empty_reply_sent.is_set())
                    expected_deliveries.remove(pair.anna.receipt)
                self.assertCountEqual(delivered, expected_deliveries)
                self.assertEqual((pair.anna.calls, pair.anna.reads), (2, 2))
                peer_reads = 3 if empty_held_reply else 2
                self.assertEqual((pair.boris.calls, pair.boris.reads), (peer_reads, peer_reads))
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
