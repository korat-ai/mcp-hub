"""Drive the real HTTP example, with the app-server boundary replaced in tests."""

from contextlib import contextmanager, redirect_stderr, redirect_stdout
from io import StringIO
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import codex_http_check as check
import codex_two_profiles as trial
import runbooks_http as fixture
import test_paired_runbooks_http as paired


class TwoProfileTests(unittest.TestCase):
    request = paired.PairedRunbooksHttpTests.request
    rpc = paired.PairedRunbooksHttpTests.rpc
    initialize = paired.PairedRunbooksHttpTests.initialize

    def simulate(self, *, reverse=False, fault=None):
        started, delivered, injected = [], [], []
        prior, refusals = {}, {}

        def alter(name):
            if fault == name:
                injected.append(name)
                return True
            return False

        @contextmanager
        def profile(slot, *, reader):
            self.assertEqual(slot.reader, reader)

            @contextmanager
            def start():
                started.append(reader)
                pid = len(started)
                thread = "dialog-" + str(pid)
                restarted = started.count(reader) > 1
                process = SimpleNamespace(pid=pid, poll=lambda: None)
                last = None

                def listing():
                    info = self.initialize(slot)
                    status, response = self.rpc(slot, "tools/list", request_id=2)
                    self.assertEqual(status, 200)
                    tools = {t["name"]: t for t in response["result"]["tools"]}
                    return {"name": check.SERVER, "authStatus": "unsupported", "tools": tools, "serverInfo": info}

                def rpc(method, params):
                    nonlocal last
                    if method == "thread/start":
                        last = listing()
                        return {"thread": {"id": thread}}
                    self.assertEqual(params["threadId"], thread)
                    if method == "mcpServerStatus/list":
                        found = listing()
                        if restarted and alter("stale empty list"):
                            found = last
                        last = found
                        return {"data": [found]}
                    self.assertEqual(method, "mcpServer/tool/call")
                    self.assertEqual(params["server"], check.SERVER)
                    if restarted and alter("no HTTP call"):
                        return {"isError": True, "content": [{"type": "text", "text": fixture.UNAVAILABLE}]}
                    body = {k: params[k] for k in ("tool", "arguments", "_meta")}
                    body["name"] = body.pop("tool")
                    delivered.append((reader, pid))
                    status, response = self.rpc(slot, "tools/call", body, request_id=len(delivered))
                    self.assertEqual(status, 200)
                    result = response["result"]
                    if result.get("isError"):
                        if restarted and alter("previous refusal"):
                            return refusals[reader]
                        refusals[reader] = result
                        if alter("read during refusal"):
                            slot.reads += 1
                        if alter("document alongside refusal"):
                            result["extra"] = fixture.load_contract()["result"]
                        if restarted and alter("revived tool"):
                            return prior[reader]
                    else:
                        if reader == "marina" and reader in prior and alter("old owner body"):
                            result["content"] = prior[reader]["content"]
                        prior[reader] = result
                    if restarted and alter("misattributed call"):
                        slot.call_tags[-1] = "another call"
                    return result

                yield SimpleNamespace(process=process, rpc=rpc), path
                process.poll = lambda: 0
                if reader == "marina" and alter("extra call at shutdown"):
                    slot.methods.append("tools/call")
                if reader == "second" and not restarted and alter("recreated profile"):
                    for marker in path.iterdir():
                        marker.unlink()
                    path.rmdir()
                    path.mkdir()

            with TemporaryDirectory() as name:
                path = Path(name)
                yield start, path

        with patch.object(check, "isolated_profile", profile):
            if fault:
                with self.assertRaises(check.CheckFailed):
                    trial.run(second_first=reverse)
                self.assertIn(fault, injected)
                return
            result = trial.run(second_first=reverse)
        order = ["second", "first"] if reverse else ["first", "second"]
        self.assertEqual(started, ["first", "second", "marina", *order])
        trace = [("initial", "first"), ("initial", "second"), ("initial", "marina")]
        for phase in ("bothVisible", "beforeRefresh", "afterRefresh"):
            trace.extend((phase, who) for who in (*order, "marina"))
        for i in (1, 2):
            trace.append((f"stopped{i}", "marina"))
            trace.extend((f"restart{i}", who) for who in (*order, "marina"))
        self.assertEqual([(phase, who) for phase, who, _ in result["attempts"]], trace)
        self.assertEqual([who for _, who, _ in result["attempts"]], [r for r, _ in delivered])
        for reader, expected in (("first", "YYNNNN"), ("second", "NYNNNN"), ("marina", "YYYYYYYY")):
            self.assertEqual([kind for _, who, kind in result["attempts"] if who == reader],
                             ["document" if flag == "Y" else "unavailable" for flag in expected])
        self.assertEqual([pid for r, pid in delivered if r == "marina"], [3] * 8)
        self.assertEqual([pid for r, pid in delivered if r == order[0]][-2:], [4, 4])
        self.assertEqual([pid for r, pid in delivered if r == order[1]][-1], 5)
        self.assertFalse(result["signIn"])

    def test_reports_only_a_verified_diagnostic_if_the_second_order_fails(self):
        for error, expected in (
            (check.CheckFailed("Expected Codex CLI 0.144.5."), "Expected Codex CLI 0.144.5."),
            (OSError("private details"), "Two-profile Runbooks check incomplete."),
        ):
            with self.subTest(error=type(error).__name__):
                out, err = StringIO(), StringIO()
                with patch.object(trial, "run", side_effect=[{"first": True}, error]), \
                        redirect_stdout(out), redirect_stderr(err):
                    self.assertEqual(trial.main(), 1)
                self.assertEqual(out.getvalue(), "")
                self.assertEqual(err.getvalue(), expected + "\n")

    def test_separate_restarts_and_an_uninterrupted_control_reader(self):
        for reverse in (True, False):
            with self.subTest(reverse=reverse):
                self.simulate(reverse=reverse)

    def test_missing_or_misleading_evidence_cannot_complete_a_run(self):
        for fault in ("stale empty list", "no HTTP call", "read during refusal", "document alongside refusal",
                      "revived tool", "old owner body", "misattributed call", "extra call at shutdown",
                      "recreated profile", "previous refusal"):
            with self.subTest(fault=fault):
                self.simulate(fault=fault)
