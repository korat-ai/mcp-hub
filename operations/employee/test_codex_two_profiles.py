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

    def simulate(self, *, reverse=False, selected=None, replacement=False, fault=None):
        started, delivered, injected = [], [], []
        prior, refusals, processes = {}, {}, {}
        decisions, stopped, listings = [], [], []
        original_fixture = fixture.two_profile_fixture
        active = None

        @contextmanager
        def fixture_context():
            nonlocal active
            with original_fixture() as active:
                yield active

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
                processes[reader] = process
                last = None

                def listing():
                    info = self.initialize(slot)
                    status, response = self.rpc(slot, "tools/list", request_id=2)
                    self.assertEqual(status, 200)
                    tools = {t["name"]: t for t in response["result"]["tools"]}
                    listings.append((reader, pid, len(delivered), fixture.TOOL in tools))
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
                    if replacement and reader == "second" and active.show_second.is_set() and alter("skipped second call"):
                        return refusals[reader]
                    body = {k: params[k] for k in ("tool", "arguments", "_meta")}
                    body["name"] = body.pop("tool")
                    delivered.append((reader, pid))
                    after_change = ((selected == reader and active.withdrawn[reader].is_set()) or
                                    (replacement and reader == "second" and active.show_second.is_set()))
                    destination = active.owner if after_change and alter("changed reader role") else slot
                    status, response = self.rpc(destination, "tools/call", body, request_id=len(delivered))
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
                        if selected and reader != selected and reader in prior and alter("stale survivor body"):
                            result["content"] = prior[reader]["content"]
                        if replacement and reader == "second" and reader in prior and alter("old second body"):
                            result["content"] = prior[reader]["content"]
                        if after_change and alter("incomplete second document"):
                            result["structuredContent"].pop("document")
                        prior[reader] = result
                    if restarted and alter("misattributed call"):
                        slot.call_tags[-1] = "another call"
                    return result

                yield SimpleNamespace(process=process, rpc=rpc), path
                stopped.append((reader, pid, len(delivered)))
                process.poll = lambda: 0
                if (selected == reader or (replacement and reader == "first")) and not restarted and alter("wrong process stopped"):
                    process.poll = lambda: None
                    processes["marina"].poll = lambda: 0
                if reader == "marina" and alter("extra call at shutdown"):
                    slot.methods.append("tools/call")
                if reader == ("first" if replacement else selected or "second") and not restarted and alter("recreated profile"):
                    for marker in path.iterdir():
                        marker.unlink()
                    path.rmdir()
                    path.mkdir()

            with TemporaryDirectory() as name:
                path = Path(name)
                yield start, path

        def decide(phase):
            decisions.append((phase, list(delivered)))
            self.assertEqual(started, ["first", "second", "marina"])
            self.assertFalse(stopped)
            self.assertTrue(all(process.poll() is None for process in processes.values()))
            if replacement:
                expected = {"revoke": "first", "approve": "second", "activate": "second"}[phase]
                self.assertFalse(active.show_second.is_set())
                self.assertEqual(active.withdrawn["first"].is_set(), phase != "revoke")
                self.assertFalse(active.withdrawn["second"].is_set())
                if alter(f"{phase} missing"):
                    return None
                if alter(f"{phase} wrong reader"):
                    return "second" if expected == "first" else "first"
                if ((phase == "approve" and alter("premature activation")) or
                        (phase == "revoke" and alter("early activation before approval"))):
                    active.show_second.set()
                return expected
            if phase == "cancel":
                return selected if alter("cancel accepted") else None
            self.assertEqual(phase, "confirm")
            if alter("wrong confirmation"):
                return "second" if selected == "first" else "first"
            if alter("confirmation missing"):
                return None
            return selected

        def execute():
            if replacement:
                return trial.run_replacement(decide)
            if selected is None:
                return trial.run(second_first=reverse)
            return trial.run_selective(selected, decide)

        with patch.object(check, "isolated_profile", profile), patch.object(fixture, "two_profile_fixture", fixture_context):
            if fault:
                with self.assertRaises(check.CheckFailed):
                    execute()
                self.assertIn(fault, injected)
                if fault in ("cancel accepted", "wrong confirmation", "confirmation missing"):
                    count = 3 if fault == "cancel accepted" else 6
                    self.assertEqual(len(delivered), count)
                    self.assertEqual(started, ["first", "second", "marina"])
                if replacement:
                    failed_phase = fault.split()[0]
                    if failed_phase in ("revoke", "approve", "activate"):
                        phases = ["revoke", "approve", "activate"]
                        self.assertEqual([phase for phase, _ in decisions], phases[:phases.index(failed_phase) + 1])
                        self.assertEqual(len(delivered), {"revoke": 3, "approve": 8, "activate": 11}[failed_phase])
                        self.assertEqual(started, ["first", "second", "marina"])
                    if fault == "premature activation":
                        self.assertEqual([phase for phase, _ in decisions], ["revoke", "approve"])
                        self.assertEqual(len(delivered), 8)
                    if fault == "early activation before approval":
                        self.assertEqual([phase for phase, _ in decisions], ["revoke"])
                        self.assertEqual(len(delivered), 5)
                return
            result = execute()
        if replacement:
            self.assert_replacement(result, started, delivered, decisions, stopped, listings)
            return
        if selected is not None:
            self.assert_selective(result, selected, started, delivered, decisions, stopped, listings)
            return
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

    def assert_selective(self, result, selected, started, delivered, decisions, stopped, listings):
        readers = ["first", "second", "marina"]
        self.assertEqual(started, [*readers, selected])
        original_pids = dict(zip(readers, (1, 2, 3)))
        initial = [(who, original_pids[who]) for who in readers]
        self.assertEqual(decisions, [("cancel", initial), ("confirm", initial * 2)])
        trace = []
        for phase in ("initial", "cancelled", "beforeRefresh", "afterRefresh", "stopped", "restart"):
            for reader in readers:
                if phase == "stopped" and reader == selected:
                    continue
                available = reader != selected or phase in ("initial", "cancelled")
                trace.append([phase, reader, "document" if available else "unavailable"])
        self.assertEqual(result["attempts"], trace)
        self.assertEqual(delivered, [(who, 4 if phase == "restart" and who == selected else original_pids[who])
                                     for phase, who, _ in trace])
        self.assertEqual(stopped[0], (selected, original_pids[selected], 12))
        for survivor in readers:
            if survivor != selected:
                self.assertEqual([(who, pid, count) for who, pid, count in stopped if who == survivor],
                                 [(survivor, original_pids[survivor], len(trace))])
        # Between the last pre-refresh call and the next read, all three
        # original clients must observe their own updated discovery result.
        updates = [entry for entry in listings if 9 <= entry[2] < 12]
        self.assertCountEqual(updates, [(who, original_pids[who], 9, who != selected) for who in readers])
        self.assertEqual(result["withdrawn"], selected)
        self.assertIs(result["signIn"], False)

    def assert_replacement(self, result, started, delivered, decisions, stopped, listings):
        readers = ["first", "second", "marina"]
        self.assertEqual(started, [*readers, "first"])
        original_pids = dict(zip(readers, (1, 2, 3)))
        initial = [(who, original_pids[who]) for who in readers]
        refreshed = initial + [initial[0], initial[2]] + initial
        self.assertEqual(decisions, [("revoke", initial), ("approve", refreshed), ("activate", refreshed + initial)])
        trace = []
        for phase in ("initial", "revoked", "refreshed", "approved", "activated", "stopped", "restart"):
            for reader in readers:
                if phase == "stopped" and reader == "first":
                    continue
                if phase == "revoked" and reader == "second":
                    continue
                available = reader == "marina" or (reader == "first" and phase == "initial") or (
                    reader == "second" and phase in ("activated", "stopped", "restart"))
                trace.append([phase, reader, "document" if available else "unavailable"])
        self.assertEqual(result, {"version": check.VERSION, "directFixture": True, "signIn": False,
                                  "title": fixture.load_contract()["result"]["title"], "attempts": trace})
        self.assertEqual(delivered, [(who, 4 if phase == "restart" and who == "first" else original_pids[who])
                                     for phase, who, _ in trace])
        self.assertEqual(stopped[0], ("first", 1, 14))
        for survivor in ("second", "marina"):
            self.assertEqual([(who, pid, count) for who, pid, count in stopped if who == survivor],
                             [(survivor, original_pids[survivor], len(trace))])
        # Both automatic discovery and the explicit status read must run
        # for each original profile and for the restarted one.
        expected = ([("first", 1, 0, True)] * 2 + [("second", 2, 0, False)] * 2
                    + [("marina", 3, 0, True)] * 2)
        for count in (5, 8, 11):
            expected.extend([("first", 1, count, False), ("second", 2, count, count == 11)])
        self.assertEqual(listings, expected + [("first", 4, 16, False)] * 2)

    def test_selective_withdrawal_preserves_other_clients_and_honors_decisions(self):
        for selected in ("first", "second"):
            with self.subTest(selected=selected):
                self.simulate(selected=selected)

    def test_selective_withdrawal_requires_decisions_and_independent_evidence(self):
        for selected in ("first", "second"):
            for fault in ("cancel accepted", "wrong confirmation", "confirmation missing",
                          "wrong process stopped", "stale empty list", "stale survivor body",
                          "no HTTP call", "previous refusal", "misattributed call",
                          "read during refusal", "document alongside refusal", "extra call at shutdown",
                          "changed reader role", "recreated profile"):
                with self.subTest(selected=selected, fault=fault):
                    self.simulate(selected=selected, fault=fault)

    def test_selective_reports_only_verified_diagnostics_without_partial_success(self):
        for error, expected in (
            (check.CheckFailed("Expected Codex CLI 0.144.5."), "Expected Codex CLI 0.144.5."),
            (OSError("private details"), "Two-profile Runbooks check incomplete."),
        ):
            with self.subTest(error=type(error).__name__):
                out, err = StringIO(), StringIO()
                with patch.object(trial, "run_selective", side_effect=[{"first": True}, error]), \
                        redirect_stdout(out), redirect_stderr(err):
                    self.assertEqual(trial.main(["--withdraw-one"]), 1)
                self.assertEqual(out.getvalue(), "")
                self.assertEqual(err.getvalue(), expected + "\n")

    def test_replacement_requires_activation_and_preserves_the_active_clients(self):
        self.simulate(replacement=True)

    def test_replacement_rejects_missing_and_wrong_decisions(self):
        for phase in ("revoke", "approve", "activate"):
            for reason in ("missing", "wrong reader"):
                with self.subTest(phase=phase, reason=reason):
                    self.simulate(replacement=True, fault=f"{phase} {reason}")

    def test_replacement_requires_independent_discovery_and_fresh_document_or_refusal(self):
        for fault in ("premature activation", "early activation before approval", "skipped second call",
                      "old second body", "old owner body", "wrong process stopped", "previous refusal",
                      "stale empty list", "recreated profile", "changed reader role", "incomplete second document",
                      "read during refusal", "document alongside refusal", "extra call at shutdown"):
            with self.subTest(fault=fault):
                self.simulate(replacement=True, fault=fault)

    def test_replacement_reports_only_a_verified_diagnostic_on_failure(self):
        for error, expected in (
            (check.CheckFailed("Expected Codex CLI 0.144.5."), "Expected Codex CLI 0.144.5."),
            (OSError("private details"), "Two-profile Runbooks check incomplete."),
        ):
            with self.subTest(error=type(error).__name__):
                out, err = StringIO(), StringIO()
                with patch.object(trial, "run_replacement", side_effect=error), \
                        redirect_stdout(out), redirect_stderr(err):
                    self.assertEqual(trial.main(["--replace-approval"]), 1)
                self.assertEqual(out.getvalue(), "")
                self.assertEqual(err.getvalue(), expected + "\n")

    def test_unknown_or_multiple_cli_modes_fail_without_opening_clients(self):
        for argv in (["--unknown"], ["--replace-approval", "--withdraw-one"]):
            with self.subTest(argv=argv):
                with patch.object(trial, "run") as run, patch.object(trial, "run_selective") as selective, \
                        patch.object(trial, "run_replacement") as replacement:
                    self.assertEqual(trial.main(argv), 2)
                    run.assert_not_called()
                    selective.assert_not_called()
                    replacement.assert_not_called()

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
