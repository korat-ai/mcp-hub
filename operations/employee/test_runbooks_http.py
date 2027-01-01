import contextlib
import http.client
import io
import json
import unittest
from unittest.mock import patch
from urllib.parse import urlsplit

import codex_http_check as check
import runbooks_http


def initialize_params(version="2025-11-25"):
    return {"protocolVersion": version, "capabilities": {},
            "clientInfo": {"name": "fixture-test", "version": "1"}}


class RunbooksHttpTests(unittest.TestCase):
    def request(self, service, method, payload=None, *, path=None, headers=None, body=None):
        if path is None:
            path = urlsplit(service.url).path
        defaults = {
            "Accept": "application/json, text/event-stream",
            "Content-Type": "application/json",
        }
        defaults.update(headers or {})
        wire = json.dumps(payload).encode("utf-8") if body is None and payload is not None else body
        connection = http.client.HTTPConnection("127.0.0.1", service.port, timeout=5)
        try:
            connection.request(method, path, body=wire, headers=defaults)
            response = connection.getresponse()
            data = response.read()
            if data:
                self.assertEqual(response.getheader("Content-Type"), "application/json")
                data = json.loads(data)
            return response.status, data
        finally:
            connection.close()

    def rpc(self, service, method, params=None, *, request_id=1, headers=None):
        message = {"jsonrpc": "2.0", "method": method}
        if request_id is not None:
            message["id"] = request_id
        if params is not None:
            message["params"] = params
        return self.request(service, "POST", message, headers=headers)

    def initialize(self, service, version="2025-11-25"):
        status, reply = self.rpc(service, "initialize", initialize_params(version))
        self.assertEqual(status, 200)
        self.assertEqual(reply["id"], 1)
        self.assertEqual(reply["result"]["protocolVersion"], version)
        self.assertEqual(reply["result"]["capabilities"], {"tools": {}})
        self.assertEqual(self.rpc(service, "notifications/initialized", request_id=None), (202, b""))
        return reply["result"]["serverInfo"]

    def discover(self, service, expected_tools=None):
        status, reply = self.rpc(service, "tools/list", request_id=2,
                                 headers={"MCP-Protocol-Version": "2025-11-25"})
        self.assertEqual(status, 200)
        self.assertEqual(reply["id"], 2)
        expected_tool = runbooks_http.load_contract()["tool"]
        if expected_tools is None:
            expected_tools = [{**expected_tool, "name": "runbooks__get_runbook"}]
        self.assertEqual(reply["result"], {"tools": expected_tools})
        return reply

    def call(self, service, request_id=3, *, name="runbooks__get_runbook", arguments=None):
        if arguments is None:
            arguments = {"runbook_id": "release-rollback"}
        return self.rpc(service, "tools/call", {"name": name, "arguments": arguments},
                        request_id=request_id, headers={"MCP-Protocol-Version": "2025-11-25"})

    def test_success_then_unavailable(self):
        with runbooks_http.fixture() as service:
            self.assertTrue(service.valid)
            self.assertIsNone(service.receipt)
            self.assertEqual(urlsplit(service.url).hostname, "127.0.0.1")
            self.assertEqual(urlsplit(service.url).port, service.port)
            self.assertEqual(self.request(service, "GET"), (405, b""))
            self.assertEqual(self.rpc(service, "ping"), (200, {"jsonrpc": "2.0", "id": 1, "result": {}}))
            self.initialize(service, "2025-06-18")
            self.initialize(service)
            self.discover(service)
            self.discover(service)
            self.assertEqual((service.calls, service.reads), (0, 0))
            self.assertEqual(service.methods, [
                "ping", "initialize", "notifications/initialized", "initialize",
                "notifications/initialized", "tools/list", "tools/list",
            ])

            status, reply = self.call(service)
            self.assertEqual(status, 200)
            self.assertEqual(reply["id"], 3)
            result = reply["result"]
            self.assertEqual(set(result), {"content", "structuredContent", "_meta"})
            expected = runbooks_http.load_contract()["result"]
            self.assertEqual(result["structuredContent"], expected)
            self.assertEqual(expected["title"], "Synthetic release rollback runbook")
            self.assertEqual(expected["marker"], "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1")
            self.assertIn("Reading it performs no rollback.", expected["document"])
            self.assertEqual(len(result["content"]), 1)
            self.assertEqual(result["content"][0]["type"], "text")
            self.assertEqual(json.loads(result["content"][0]["text"]), expected)
            self.assertTrue(service.receipt and isinstance(service.receipt, str))
            self.assertTrue(result["_meta"] == {"sourceReceipt": service.receipt})
            receipt = service.receipt
            self.assertEqual((service.calls, service.reads), (1, 1))
            self.assertTrue(service.valid)

            status, reply = self.call(service, request_id=4)
            self.assertEqual(status, 200)
            self.assertEqual(reply["id"], 4)
            self.assertEqual(reply["result"], {
                "content": [{"type": "text", "text": "Synthetic runbook unavailable"}],
                "isError": True,
            })
            self.assertEqual((service.calls, service.reads), (2, 1))
            self.assertEqual(service.methods[-2:], ["tools/call", "tools/call"])
            self.assertTrue(service.receipt == receipt)
            self.assertTrue(service.valid)

        with runbooks_http.fixture() as service:
            self.initialize(service)
            self.discover(service)
            self.assertEqual(self.call(service)[0], 200)
            self.assertTrue(service.receipt != receipt)

    def test_unavailable_removes_tool_and_survives_reinitialization(self):
        with runbooks_http.fixture() as service:
            self.initialize(service)
            self.discover(service)
            self.assertEqual(self.call(service)[0], 200)
            self.discover(service)
            status, reply = self.call(service, request_id=4)
            self.assertEqual(status, 200)
            self.assertEqual(reply["result"], {
                "content": [{"type": "text", "text": "Synthetic runbook unavailable"}],
                "isError": True,
            })
            self.discover(service, expected_tools=[])
            previous = None
            for _ in range(2):
                title = self.initialize(service)["title"]
                self.assertTrue(title)
                self.assertNotEqual(title, previous)
                self.assertEqual(service.last_empty_title, previous)
                self.discover(service, expected_tools=[])
                self.assertEqual(service.last_empty_title, title)
                previous = title
            self.assertEqual((service.calls, service.reads), (2, 1))

    def test_pending_empty_discovery_cannot_be_reassigned_to_another_initialization(self):
        with runbooks_http.fixture() as service:
            self.initialize(service)
            self.discover(service)
            self.assertEqual(self.call(service)[0], 200)
            self.assertTrue(self.call(service, request_id=4)[1]["result"]["isError"])
            self.initialize(service)
            self.assertEqual(self.rpc(service, "initialize", initialize_params()), (400, b""))
            self.assertFalse(service.valid)
            self.assertIsNone(service.last_empty_title)

    def test_extra_call_and_duplicate_call_id_cannot_count_as_new_read(self):
        with runbooks_http.fixture() as service:
            self.initialize(service)
            self.discover(service)
            self.assertEqual(self.call(service)[0], 200)
            self.assertEqual(self.call(service), (400, b""))
            self.assertFalse(service.valid)
            self.assertEqual((service.calls, service.reads), (1, 1))
            self.assertEqual(self.call(service, request_id=4)[0], 200)
            self.assertEqual(self.call(service, request_id=5), (400, b""))
            self.assertFalse(service.valid)
            self.assertEqual((service.calls, service.reads), (2, 1))
            self.assertEqual(service.methods.count("tools/call"), 2)

    def test_call_requires_discovery(self):
        with runbooks_http.fixture() as service:
            self.initialize(service)
            self.assertEqual(self.call(service), (400, b""))
            self.assertEqual((service.calls, service.reads), (0, 0))
            self.assertFalse(service.valid)
            self.assertNotIn("tools/call", service.methods)

    def test_a_reply_received_before_the_second_request_does_not_count(self):
        with runbooks_http.fixture() as service:
            cached = []
            sent = []
            verify = check.verify_read

            def prefetch(*args):
                verified = verify(*args)
                status, reply = self.call(service, request_id=4)
                self.assertEqual(status, 200)
                cached.append(reply["result"])
                return verified

            def rpc(method, params):
                if method == "thread/start":
                    self.initialize(service)
                    return {"thread": {"id": "thread"}}
                if method == "mcpServerStatus/list":
                    tool, = self.discover(service)["result"]["tools"]
                    return {"data": [{"name": check.SERVER, "authStatus": "unsupported",
                                      "tools": {tool["name"]: tool}}]}
                sent.append(service.calls)
                if cached:
                    return cached[0]
                body = {k: v for k, v in params.items() if k in ("tool", "arguments", "_meta")}
                body["name"] = body.pop("tool")
                return self.rpc(service, "tools/call", body, request_id=3)[1]["result"]

            with patch.object(check, "verify_read", side_effect=prefetch):
                with self.assertRaises(check.CheckFailed):
                    check.exercise(rpc, service)
            self.assertEqual((service.calls, service.reads), (2, 1))
            self.assertTrue(service.valid)
            self.assertEqual(sent, [0])

    def test_a_new_initialization_needs_its_own_discovery(self):
        with runbooks_http.fixture() as service:
            self.initialize(service)
            self.discover(service)
            self.initialize(service)
            self.assertEqual(self.call(service), (400, b""))
            self.assertFalse(service.valid)
            self.assertEqual(service.reads, 0)

    def test_no_other_tool_or_arguments(self):
        with runbooks_http.fixture() as service:
            self.initialize(service)
            self.discover(service)
            for arguments in ({}, {"runbook_id": "another"}, {"runbook_id": "release-rollback", "x": 1},
                              {"runbook_id": False}, ["release-rollback"]):
                self.assertEqual(self.call(service, arguments=arguments), (400, b""))
            self.assertEqual(self.call(service, name="get_runbook"), (400, b""))
            self.assertEqual(self.rpc(service, "resources/read"), (400, b""))
            self.assertEqual((service.calls, service.reads), (0, 0))
            self.assertIsNone(service.receipt)
            self.assertNotIn("tools/call", service.methods)
            self.assertFalse(service.valid)

    def test_only_observed_metadata_probes_return_neutral_empty_404(self):
        with runbooks_http.fixture() as service:
            path = urlsplit(service.url).path
            probes = (
                "/.well-known/oauth-protected-resource",
                "/.well-known/oauth-protected-resource" + path,
                path + "/.well-known/oauth-protected-resource",
                "/.well-known/oauth-authorization-server",
                "/.well-known/oauth-authorization-server" + path,
                "/.well-known/openid-configuration" + path,
                path + "/.well-known/openid-configuration",
            )
            for probe in probes:
                self.assertEqual(self.request(service, "GET", path=probe), (404, b""))
                self.assertTrue(service.valid)
            self.assertEqual(service.methods, [])
            self.assertEqual((service.calls, service.reads), (0, 0))
            self.assertIsNone(service.receipt)

        for suffix in ("/", "?ignored", "/other"):
            with runbooks_http.fixture() as service:
                target = "/.well-known/oauth-protected-resource" + suffix
                self.assertEqual(self.request(service, "GET", path=target), (404, b""))
                self.assertFalse(service.valid)
        with runbooks_http.fixture() as service:
            self.assertEqual(self.request(service, "GET", path="/.well-known/openid-configuration"), (404, b""))
            self.assertFalse(service.valid)
        with runbooks_http.fixture() as service:
            self.assertEqual(self.request(service, "GET", path="/.well-known/oauth-protected-resource",
                                          headers={"Origin": "https://browser.example.invalid"}), (403, b""))
            self.assertFalse(service.valid)
        with runbooks_http.fixture() as service:
            self.assertEqual(self.request(service, "GET", path="/.well-known/oauth-authorization-server",
                                          headers={"Host": "example.invalid"}), (403, b""))
            self.assertFalse(service.valid)
        with runbooks_http.fixture() as service:
            self.assertEqual(self.request(service, "POST", path="/.well-known/oauth-protected-resource"),
                             (404, b""))
            self.assertFalse(service.valid)
            self.assertEqual(service.methods, [])

    def test_origin_host_and_path_rejected_without_logging(self):
        with contextlib.redirect_stdout(io.StringIO()) as out, contextlib.redirect_stderr(io.StringIO()) as err:
            with runbooks_http.fixture() as service:
                for headers in (
                    {"Origin": "https://browser.example.invalid"},
                    {"Origin": "null"},
                    {"Sec-Fetch-Site": "same-origin"},
                    {"Host": "example.invalid"},
                    {"Host": "localhost:" + str(service.port)},
                    {"Host": "127.0.0.1"},
                ):
                    self.assertEqual(self.request(service, "GET", headers=headers), (403, b""))
                    self.assertEqual(self.rpc(service, "ping", headers=headers), (403, b""))
                for path in ("/mcp", urlsplit(service.url).path + "?extra",
                             "/" + urlsplit(service.url).path):
                    self.assertEqual(self.request(service, "GET", path=path), (404, b""))
                self.assertEqual(service.methods, [])
                self.assertEqual((service.calls, service.reads), (0, 0))
                self.assertFalse(service.valid)
        self.assertEqual(out.getvalue(), "")
        self.assertEqual(err.getvalue(), "")

    def test_bad_protocol_rejected_without_recording_payload(self):
        with runbooks_http.fixture() as service:
            for body in (
                b"", b"not JSON", b"[]",
                b'{"jsonrpc":"2.0","id":1,"method":"ping","method":"tools/list"}',
                b'{"jsonrpc":"2.0","id":true,"method":"ping"}',
                b'{"jsonrpc":"2.0","id":1,"method":"ping","params":null}',
                b'{"jsonrpc":"2.0","id":1,"method":"ping","params":{"n":NaN}}',
            ):
                self.assertEqual(self.request(service, "POST", body=body), (400, b""))
            self.assertEqual(self.rpc(service, "ping", headers={"Content-Type": "text/plain"}), (400, b""))
            self.assertEqual(self.rpc(service, "ping", headers={"Accept": "text/plain"}), (400, b""))
            self.assertEqual(self.rpc(service, "ping", headers={"MCP-Protocol-Version": "unknown"}), (400, b""))
            self.assertEqual(self.rpc(service, "notifications/initialized", request_id=2), (400, b""))
            self.assertEqual(service.methods, [])
            self.assertFalse(service.valid)
            self.initialize(service)
            self.discover(service)
            self.assertEqual(self.call(service)[0], 200)
            self.assertFalse(service.valid)


if __name__ == "__main__":
    unittest.main()
