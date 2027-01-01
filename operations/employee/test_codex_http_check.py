"""Client acceptance checks without an installed client or a network connection."""

import copy
from contextlib import contextmanager, nullcontext
import io
import json
from threading import Event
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
        self.empty = {"data": [{"name": check.SERVER, "authStatus": "unsupported", "tools": {},
                                "serverInfo": {"name": "synthetic-runbooks", "version": "1",
                                               "title": "current"}}]}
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

    def test_disappearance_requires_a_complete_listing_from_the_original_source(self):
        check.verify_listing(self.empty, empty_title="current")
        server = self.empty["data"][0]
        for listing in (self.listing, {"data": []}, {**self.empty, "nextCursor": "next"},
                        {"data": [{**server, "tools": []}]},
                        {"data": [{**server, "serverInfo": None}]},
                        {"data": [{**server, "serverInfo": {"name": "other", "version": "1"}}]},
                        {"data": [{**server, "authStatus": "notLoggedIn"}]},
                        {**self.empty, "extra": self.success["structuredContent"]}):
            with self.assertRaises(check.CheckFailed):
                check.verify_listing(listing, empty_title="current")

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
                    {"document": self.success["structuredContent"]},
                    {"error": {"data": self.success["structuredContent"]}},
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

    def test_only_the_paired_read_can_accept_the_pinned_clients_empty_404(self):
        import codex_paired_read as paired

        # Shape observed with the installed CLI 0.144.5 for an empty HTTP 404.
        message = (
            "tool call failed for `synthetic_runbooks/runbooks__get_runbook`: Transport send error: "
            "Transport [rmcp::transport::worker::WorkerTransport<rmcp::transport::"
            "streamable_http_client::StreamableHttpClientWorker<codex_rmcp_client::"
            "http_client_adapter::StreamableHttpClientAdapter>>] error: unexpected server response: HTTP 404: "
        )
        error = {"code": -32603, "message": message}
        reply = {"id": 1, "error": error}

        def request(frame, method="mcpServer/tool/call", **options):
            client = check.Client(SimpleNamespace(stdin=io.BytesIO(), stdout=SimpleNamespace(fileno=lambda: 12)))
            client.pending = json.dumps(frame).encode() + b"\n"
            return client.rpc(method, {}, **options)

        with self.assertRaises(check.CheckFailed):
            request(reply)
        decoder = paired.read_or_empty_404
        self.assertIs(request(reply, tool_reply=decoder), paired.EMPTY_404)
        with self.assertRaises(check.CheckFailed):
            request(reply, "mcpServerStatus/list", tool_reply=decoder)
        self.assertEqual(request({"id": 1, "result": self.success}, tool_reply=decoder), self.success)
        for changed in (dict(reply, id=True), dict(reply, id=2), dict(reply, result=self.success),
                        dict(reply, error=dict(error, data=self.success)),
                        dict(reply, error=dict(error, code=-32603.0)),
                        dict(reply, error=dict(error, message=message.replace("404", "503"))),
                        dict(reply, error=dict(error, message=message + "unexpected document")),
                        dict(reply, error=dict(error, message="timed out on request 404"))):
            with self.subTest(frame=changed), self.assertRaises(check.CheckFailed):
                request(changed, tool_reply=decoder)

    def test_additional_request_decoder_distinguishes_client_error_from_document(self):
        import codex_paired_read as paired

        decoder = paired.read_or_client_error
        diagnostic = f"tool call failed for `{check.SERVER}/{runbooks_http.TOOL}`: Connection closed"
        error = {"code": -32603, "message": diagnostic}
        reply = {"id": 1, "error": error}
        self.assertEqual(decoder(reply, 1), check.ToolCallError(-32603))
        arbitrary_suffix = " opaque unrelated diagnostic text"
        self.assertEqual(decoder(dict(reply, error=dict(error, message=diagnostic + arbitrary_suffix)), 1),
                         check.ToolCallError(-32603))
        self.assertEqual(decoder({"id": 1, "result": self.success}, 1), self.success)
        for changed in (dict(reply, id=True), dict(reply, id=2), dict(reply, result=self.success),
                        dict(reply, error=dict(error, data=self.success)),
                        dict(reply, error=dict(error, code=-32603.0)),
                        dict(reply, error=dict(error, message="Unrelated client error")),
                        dict(reply, error=dict(error, message=diagnostic + " synthetic-read:unexpected")),
                        dict(reply, error=dict(error, message=diagnostic + " SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1")),
                        dict(reply, error=dict(error, message=diagnostic + " /tmp/private"))):
            with self.subTest(frame=changed), self.assertRaises(check.CheckFailed):
                decoder(changed, 1)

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

    def held_replies(self, *, overlap=True, buffered=b"", ready=b"", released=b"", first_id=1, second_id=2):
        commands = io.BytesIO()
        output = SimpleNamespace(fileno=lambda: 12)
        client = check.Client(SimpleNamespace(stdin=commands, stdout=output))
        params = {"threadId": "original"}
        method = "mcpServer/tool/call"
        peer = json.dumps({"id": second_id, "result": {"other": 1}}).encode() + b"\n"
        first = json.dumps({"id": first_id, "result": {"first": 1}}).encode() + b"\n"
        chunks = []

        @contextmanager
        def while_pending():
            self.assertEqual(json.loads(commands.getvalue())["id"], 1)
            if overlap:
                chunks.extend([peer[:4], peer[4:] + buffered])
                self.assertEqual(client.rpc(method, params), {"other": 1})
            else:
                client.pending = buffered
            if ready:
                chunks.append(ready)
            yield
            chunks.append(released or first)

        def select_output(*args):
            self.assertTrue(chunks or args[-1] == 0)
            return ([output] if chunks else [], [], [])

        with patch.object(check.select, "select", side_effect=select_output), \
             patch.object(check.os, "read", side_effect=lambda *_: chunks.pop(0)):
            self.assertEqual(client.rpc(method, params, while_pending=while_pending), {"first": 1})
        ids = [json.loads(line)["id"] for line in commands.getvalue().splitlines()]
        self.assertEqual(ids, [1, 2] if overlap else [1])
        self.assertEqual(client.pending, b"")
        self.assertFalse(chunks)

    def test_held_call_keeps_its_id_when_the_next_reply_arrives_first(self):
        self.held_replies()
        for overlap in (False, True):
            with self.subTest(overlap=overlap):
                self.held_replies(overlap=overlap, buffered=b'{"method":"event"}\r\n{"meth', ready=b'od":',
                                  released=b'"next"}\n{"id":1,"result":{"first":1}}\n')

    def test_held_and_later_reply_must_match_their_own_call_in_order(self):
        for first, second in ((2, 1), (2, 2), (3, 2), (1, True)):
            with self.subTest(first=first, second=second), self.assertRaises(check.CheckFailed):
                self.held_replies(first_id=first, second_id=second)

    def test_any_part_of_first_reply_before_release_fails_even_after_a_notification(self):
        first = b'{"id":1,"result":{"first":1}}\n'
        for overlap in (False, True):
            for prefix, available in ((first, b""), (b"", first), (first[:1], b""),
                                      (b"", first[:1]), (first[:2], first[2:-1])):
                with self.subTest(overlap=overlap, in_buffer=len(prefix), readable=len(available)):
                    with self.assertRaisesRegex(check.CheckFailed, "before release"):
                        self.held_replies(overlap=overlap, buffered=b'{"method":"event"}\r\n' + prefix,
                                          ready=available, released=first[len(prefix)+len(available):])

    def test_only_the_two_expected_calls_in_the_original_thread_count(self):
        def run(fault):
            source = SimpleNamespace(valid=True, calls=0, reads=0, receipt=None, methods=[], call_tags=[],
                                     last_empty_title=None)
            calls = []
            statuses = []
            def rpc(method, params):
                if method == "thread/start":
                    return {"thread": {"id": "one"}}
                if method == "mcpServerStatus/list":
                    statuses.append(params["threadId"])
                    if calls:
                        if fault != "cached":
                            source.last_empty_title = "current"
                        return self.listing if fault == "still-listed" else self.empty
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
            self.assertEqual(statuses, ["one", "one"])
        run(None)
        for fault in ("early", "no-call", "retry", "extra-read", "invalid", "stale", "previous-request",
                      "no-tag", "cached", "still-listed"):
            with self.subTest(fault=fault), self.assertRaises(check.CheckFailed):
                run(fault)

    def test_new_profile_cannot_reuse_the_original_discovery_or_read_again(self):
        def run(fault):
            source = SimpleNamespace(valid=True, calls=2, reads=1, methods=["initialize", "tools/list"],
                                     first_list_sent=Event(), last_empty_title="current" if fault == "no-list" else "previous")
            profiles = []

            def rpc(method, params):
                if method == "thread/start":
                    if fault != "no-init":
                        source.methods.extend(["initialize", "notifications/initialized", "tools/list"])
                    # A signal without the new process's full history must not count.
                    source.first_list_sent.set()
                    return {"thread": {"id": "fresh"}}
                self.assertEqual(method, "mcpServerStatus/list")
                self.assertEqual(params["threadId"], "fresh")
                if fault != "no-list":
                    # With a simultaneous lookup, the source sees a new list
                    # even if the CLI returns a cached status from another one.
                    source.last_empty_title = "another" if fault == "overlap" else "current"
                if fault == "extra-read":
                    source.reads += 1
                return self.listing if fault == "stale" else self.empty

            @contextmanager
            def client(current):
                self.assertIs(current, source)
                self.assertFalse(any(p.exists() for p in profiles))
                profile = SimpleNamespace(exists=lambda: True)
                profiles.append(profile)
                yield SimpleNamespace(rpc=rpc), profile
                profile.exists = lambda: False

            with patch.object(runbooks_http, "fixture", return_value=nullcontext(source)), \
                 patch.object(check, "isolated_client", client), \
                 patch.object(check, "exercise", return_value=("title", "marker")):
                result = check.run()
            self.assertEqual(len(profiles), 2)
            self.assertTrue(result["freshProfileRelistedEmpty"])

        run(None)
        for fault in ("no-init", "no-list", "extra-read", "stale", "overlap"):
            with self.subTest(fault=fault), self.assertRaises(check.CheckFailed):
                run(fault)

    def test_failure_prints_no_client_response_or_path(self):
        output = io.StringIO()
        with patch.object(check, "run", side_effect=OSError("synthetic-private-value")), \
             patch("sys.stderr", output), patch("sys.stdout", output):
            self.assertNotEqual(check.main(), 0)
        self.assertNotIn("synthetic-private-value", output.getvalue())
