import http.client
import json
from concurrent.futures import ThreadPoolExecutor
from dataclasses import FrozenInstanceError
from pathlib import Path
import unittest
from unittest.mock import patch
from urllib.parse import urlsplit

import runbooks_source as source


CONTRACT = json.loads((Path(__file__).resolve().parents[2] /
                       "sdks/conformance/runbooks-v1.json").read_text(encoding="utf-8"))
VERSION = "2025-06-18"


class RunbooksSourceTests(unittest.TestCase):
    def rpc(self, service, method, params=None, *, request_id=1, headers=None):
        payload = {"jsonrpc": "2.0", "method": method}
        if request_id is not None:
            payload["id"] = request_id
        if params is not None:
            payload["params"] = params
        request_headers = {
            "Accept": "application/json, text/event-stream",
            "Content-Type": "application/json",
            **(headers or {}),
        }
        connection = http.client.HTTPConnection("127.0.0.1", service.port, timeout=10)
        try:
            connection.request("POST", urlsplit(service.url).path,
                               body=json.dumps(payload), headers=request_headers)
            response = connection.getresponse()
            body = response.read()
            if body and response.status == 200:
                self.assertEqual(response.getheader("Content-Type"), "application/json")
                body = json.loads(body)
            return response.status, body, response.getheader("Mcp-Session-Id")
        finally:
            connection.close()

    def session(self, service, *, notify=True, discover=True):
        status, reply, session_id = self.rpc(service, "initialize", {
            "protocolVersion": VERSION,
            "capabilities": {},
            "clientInfo": {"name": "korat-space", "version": "1"},
        })
        self.assertEqual(status, 200)
        self.assertEqual(reply["id"], 1)
        self.assertEqual(reply["result"]["protocolVersion"], VERSION)
        self.assertEqual(reply["result"]["capabilities"], {"tools": {}})
        self.assertTrue(session_id)
        headers = {"Mcp-Session-Id": session_id, "MCP-Protocol-Version": VERSION}
        if notify:
            self.assertEqual(self.rpc(service, "notifications/initialized", request_id=None,
                                      headers=headers)[:2], (202, b""))
        if discover:
            status, reply, _ = self.rpc(service, "tools/list", request_id=2, headers=headers)
            self.assertEqual(status, 200)
            self.assertEqual(reply, {"jsonrpc": "2.0", "id": 2,
                                     "result": {"tools": [CONTRACT["tool"]]}})
        return headers

    def call(self, service, headers, request_id=3, *, name="get_runbook"):
        return self.rpc(service, "tools/call", {
            "name": name,
            "arguments": CONTRACT["arguments"],
        }, request_id=request_id, headers=headers)

    def receipt(self, response, request_id):
        status, reply, _ = response
        self.assertEqual(status, 200)
        self.assertEqual(reply["jsonrpc"], "2.0")
        self.assertEqual(reply["id"], request_id)
        result = reply["result"]
        self.assertEqual(set(result), {"content", "structuredContent", "_meta"})
        self.assertEqual(result["structuredContent"], CONTRACT["result"])
        self.assertEqual(result["content"], [{"type": "text",
                                              "text": json.dumps(CONTRACT["result"])}])
        self.assertEqual(set(result["_meta"]), {"sourceReceipt"})
        receipt = result["_meta"]["sourceReceipt"]
        self.assertIsInstance(receipt, str)
        self.assertTrue(receipt)
        return receipt

    def rejected(self, response):
        self.assertIn(response[0], range(400, 500))

    def test_three_sessions_have_independent_reads_and_hold(self):
        with ThreadPoolExecutor(max_workers=3) as pool, source.fixture() as service:
            url = urlsplit(service.url)
            self.assertEqual((url.scheme, url.hostname, url.port), ("http", "127.0.0.1", service.port))
            self.assertTrue(url.path.startswith("/mcp/"))
            self.assertTrue(url.path.removeprefix("/mcp/"))
            sessions = [self.session(service) for _ in range(3)]
            self.assertEqual(len({h["Mcp-Session-Id"] for h in sessions}), 3)
            self.assertEqual(service.reads, [])
            receipts = [self.receipt(self.call(service, headers), 3) for headers in sessions]
            baseline = service.reads
            self.assertEqual([read.receipt for read in baseline], receipts)
            self.assertEqual([read.ordinal for read in baseline], [1, 1, 1])
            self.assertEqual(len({read.session for read in baseline}), 3)
            self.assertTrue(all(type(read.session) is int for read in baseline))
            with self.assertRaises(FrozenInstanceError):
                baseline[0].ordinal = 100

            service.hold_next(baseline[1].session)
            held = pool.submit(self.call, service, sessions[1], 4)
            try:
                self.assertTrue(service.held.wait(3))
                self.assertFalse(held.done())
                accepted = service.reads[-1]
                self.assertEqual((accepted.session, accepted.ordinal), (baseline[1].session, 2))
                others = [pool.submit(self.call, service, sessions[i], 4) for i in (0, 2)]
                for i, future in zip((0, 2), others):
                    receipt = self.receipt(future.result(timeout=3), 4)
                    self.assertEqual([r.receipt for r in service.reads if r.session == baseline[i].session],
                                     [receipts[i], receipt])
                    receipts.append(receipt)
                self.assertFalse(held.done())
                self.assertFalse(service.release.is_set())
                self.assertEqual(len(service.reads), 6)
            finally:
                service.release.set()
            self.assertEqual(self.receipt(held.result(timeout=3), 4), accepted.receipt)
            receipts.append(accepted.receipt)
            receipts.append(self.receipt(self.call(service, sessions[1], 5), 5))
            reads = service.reads
            self.assertEqual(len(set(receipts)), 7)
            self.assertEqual({read.receipt for read in reads}, set(receipts))
            self.assertEqual([read.ordinal for read in reads if read.session == baseline[1].session], [1, 2, 3])
            self.assertEqual([read.ordinal for read in reads if read.session == baseline[0].session], [1, 2])
            self.assertEqual([read.ordinal for read in reads if read.session == baseline[2].session], [1, 2])
            self.assertEqual(len(baseline), 3)
            self.assertTrue(service.valid)
        self.assertTrue(service.valid)

    def test_delay_requires_a_baseline_and_follows_only_the_selected_session(self):
        with ThreadPoolExecutor(max_workers=1) as pool, source.fixture() as service:
            one, two = self.session(service), self.session(service)
            with self.assertRaises(ValueError):
                service.hold_next(1)
            self.receipt(self.call(service, one), 3)
            self.receipt(self.call(service, two), 3)
            service.hold_next(service.reads[0].session)
            with self.assertRaises(ValueError):
                service.hold_next(service.reads[1].session)
            self.receipt(self.call(service, two, 4), 4)
            self.assertFalse(service.held.is_set())
            pending = pool.submit(self.call, service, one, 4)
            self.assertTrue(service.held.wait(3))
            self.assertFalse(pending.done())
            service.release.set()
            self.assertEqual(self.receipt(pending.result(timeout=3), 4), service.reads[-1].receipt)
            with self.assertRaises(ValueError):
                service.hold_next(service.reads[1].session)
            self.assertTrue(service.valid)

    def test_only_the_exact_document_request_advances_the_source(self):
        for args in ({"runbook_id": "other"}, {**CONTRACT["arguments"], "reader": "one"}):
            with self.subTest(args=args), source.fixture() as service:
                headers = self.session(service)
                self.rejected(self.rpc(service, "tools/call", {"name": "get_runbook", "arguments": args},
                                       request_id=3, headers=headers))
                self.assertEqual(service.reads, [])

    def test_failed_setup_cannot_record_reads(self):
        for failure in ("no_notification", "no_discovery", "no_session", "bad_session"):
            with self.subTest(failure=failure), source.fixture() as service:
                if failure == "no_notification":
                    headers = self.session(service, notify=False, discover=False)
                elif failure == "no_discovery":
                    headers = self.session(service, discover=False)
                else:
                    headers = self.session(service)
                    if failure == "no_session":
                        del headers["Mcp-Session-Id"]
                    else:
                        headers["Mcp-Session-Id"] = "unknown-session"
                self.assertTrue(service.valid)
                self.rejected(self.call(service, headers))
                self.assertEqual(service.reads, [])
                self.assertFalse(service.valid)

    def test_discovery_requires_its_own_initialized_notification(self):
        with source.fixture() as service:
            self.session(service)
            second = self.session(service, notify=False, discover=False)
            self.assertEqual(service.initializations, 2)
            self.assertTrue(service.valid)
            # A call here could fail just because discovery was skipped.
            self.assertEqual(self.rpc(service, "tools/list", request_id=2, headers=second)[:2],
                             (400, b""))
            self.assertEqual(service.reads, [])
            self.assertFalse(service.valid)

    def test_new_session_can_discover_and_read_while_an_earlier_reply_waits(self):
        with ThreadPoolExecutor(max_workers=1) as pool, source.fixture() as service:
            old = self.session(service)
            baseline = self.receipt(self.call(service, old), 3)
            first, = service.reads
            self.assertTrue(first.receipt == baseline)
            service.hold_next(first.session)
            pending = pool.submit(self.call, service, old, 4)
            try:
                self.assertTrue(service.held.wait(3))
                self.assertFalse(pending.done())
                held = service.reads[-1]
                self.assertEqual((held.session, held.ordinal), (first.session, 2))

                fresh = self.session(service)
                self.assertEqual(service.reads, [first, held])
                # Reuse the outstanding request ID in the new session.
                current = self.receipt(self.call(service, fresh, 4), 4)
                new = service.reads[-1]
                self.assertNotEqual(new.session, first.session)
                self.assertTrue(new.receipt == current)
                self.assertFalse(service.release.is_set())
                self.assertFalse(pending.done())
            finally:
                service.release.set()

            delayed = self.receipt(pending.result(timeout=3), 4)
            later = self.receipt(self.call(service, fresh, 5), 5)
            reads = service.reads
            self.assertEqual([(r.session, r.ordinal) for r in reads],
                             [(first.session, 1), (first.session, 2), (new.session, 1), (new.session, 2)])
            self.assertTrue([r.receipt for r in reads] == [baseline, delayed, current, later])
            self.assertEqual(len({r.receipt for r in reads}), 4)
        self.assertTrue(service.valid)

    def test_session_calls_use_the_negotiated_protocol_version(self):
        for version in (None, "2025-11-25"):
            with self.subTest(version=version), source.fixture() as service:
                headers = self.session(service)
                if version is None:
                    del headers["MCP-Protocol-Version"]
                else:
                    headers["MCP-Protocol-Version"] = version
                self.rejected(self.call(service, headers))
                self.assertEqual(service.reads, [])
                self.assertFalse(service.valid)

    def test_qualified_tool_and_reader_header_rejected(self):
        for header, tool in (({}, "runbooks__get_runbook"),
                             ({"X-Runbooks-Reader": "owner"}, "get_runbook")):
            with self.subTest(tool=tool, headers=header), source.fixture() as service:
                headers = self.session(service)
                self.rejected(self.call(service, {**headers, **header}, name=tool))
                self.assertEqual(service.reads, [])
                self.assertFalse(service.valid)

    def test_duplicate_call_id_does_not_record_another_read(self):
        with source.fixture() as service:
            headers = self.session(service)
            self.receipt(self.call(service, headers), 3)
            baseline = service.reads
            self.rejected(self.call(service, headers))
            self.assertEqual(service.reads, baseline)
            self.assertFalse(service.valid)

    def test_held_read_times_out_with_empty_503(self):
        with patch.object(source, "_HOLD_TIMEOUT", 0.2), source.fixture() as service:
            headers = self.session(service)
            self.receipt(self.call(service, headers), 3)
            service.hold_next(service.reads[0].session)
            self.assertEqual(self.call(service, headers, 4)[:2], (503, b""))
            self.assertTrue(service.held.is_set())
            self.assertFalse(service.valid)
            self.assertEqual([read.ordinal for read in service.reads], [1, 2])

    def test_context_exit_releases_held_read_with_empty_503(self):
        with ThreadPoolExecutor(max_workers=1) as pool:
            with source.fixture() as service:
                headers = self.session(service)
                self.receipt(self.call(service, headers), 3)
                service.hold_next(service.reads[0].session)
                held = pool.submit(self.call, service, headers, 4)
                self.assertTrue(service.held.wait(3))
                self.assertFalse(held.done())
            self.assertEqual(held.result(timeout=3)[:2], (503, b""))
            self.assertFalse(service.valid)
            self.assertEqual([read.ordinal for read in service.reads], [1, 2])


if __name__ == "__main__":
    unittest.main()
