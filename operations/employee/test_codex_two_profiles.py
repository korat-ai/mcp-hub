"""Drive the real HTTP example, with the app-server boundary replaced in tests."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, redirect_stderr, redirect_stdout
from io import StringIO
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import codex_http_check as check
import codex_paired_read as read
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
                if restarted and alter("same process after restart"):
                    # A new thread alone is insufficient evidence of a new process.
                    process = processes[reader]
                    process.poll = lambda: None
                    pid = process.pid
                else:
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
                    if reader == "second" and len(delivered) == 2 and alter("same receipt for two readers"):
                        # Both documents are independently well formed. Only the
                        # repeated source receipt distinguishes this from two reads.
                        receipt = active.first.receipt
                        self.assertTrue(receipt.startswith("synthetic-read:"))
                        with patch.object(fixture, "secrets", wraps=fixture.secrets) as source:
                            source.token_urlsafe.return_value = receipt.removeprefix("synthetic-read:")
                            status, response = self.rpc(destination, "tools/call", body, request_id=len(delivered))
                        self.assertEqual(slot.receipt, receipt)
                        check.verify_read(response["result"], receipt, stamped=True)
                    else:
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
                with self.assertRaises(check.CheckFailed) as failure:
                    execute()
                self.assertIn(fault, injected)
                if fault == "same receipt for two readers":
                    self.assertEqual(str(failure.exception), "Missing or repeated test marker.")
                    self.assertEqual(delivered, [("first", 1), ("second", 2)])
                if fault == "same process after restart":
                    self.assertEqual(str(failure.exception), "Expected a new process.")
                    self.assertEqual(started, ["first", "second", "marina", selected])
                    self.assertEqual(len(delivered), 14)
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

    def test_initial_reads_from_two_profiles_require_distinct_source_receipts(self):
        self.simulate(selected="first", fault="same receipt for two readers")

    def test_selective_restart_requires_a_new_process_even_with_a_new_thread(self):
        for selected in ("first", "second"):
            with self.subTest(selected=selected):
                self.simulate(selected=selected, fault="same process after restart")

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
        for argv in (["--unknown"], ["--replace-approval", "--withdraw-one"],
                     ["--replace-while-held", "--replace-approval"]):
            with self.subTest(argv=argv):
                with patch.object(trial, "run") as run, patch.object(trial, "run_selective") as selective, \
                        patch.object(trial, "run_replacement") as replacement, \
                        patch.object(trial, "run_overlap") as overlap:
                    self.assertEqual(trial.main(argv), 2)
                    run.assert_not_called()
                    selective.assert_not_called()
                    replacement.assert_not_called()
                    overlap.assert_not_called()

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


class OverlapTests(unittest.TestCase):
    request = paired.PairedRunbooksHttpTests.request
    rpc = paired.PairedRunbooksHttpTests.rpc
    initialize = paired.PairedRunbooksHttpTests.initialize

    def simulate(self, fault=None):
        trace, injected, stopped = [], [], []
        slots, paths, processes = {}, {}, {}
        prior = {}
        plans, held_http = [], []
        original_fixture = fixture.overlap_fixture

        @contextmanager
        def capture_fixture():
            with original_fixture() as plan:
                plans.append(plan)
                yield plan

        def alter(name):
            if fault == name:
                injected.append(name)
                return True
            return False

        @contextmanager
        def profile(slot, *, reader):
            self.assertEqual(reader, slot.reader)
            self.assertNotIn(reader, slots)
            slots[reader] = slot

            @contextmanager
            def start():
                self.assertNotIn(reader, processes)
                pid = len(processes) + 1
                process = SimpleNamespace(pid=pid, poll=lambda: None)
                processes[reader] = process
                thread = f"dialog-{pid}"
                trace.append(("open", reader))
                last_listing = None
                count = 0

                def listing(phase):
                    nonlocal last_listing
                    if phase == "status" and reader == "first" and count == 3 and alter("missing empty discovery"):
                        return last_listing
                    info = self.initialize(slot)
                    status, response = self.rpc(slot, "tools/list", request_id=2)
                    self.assertEqual(status, 200)
                    tools = {t["name"]: t for t in response["result"]["tools"]}
                    trace.append((phase, reader, bool(tools)))
                    result = {"name": check.SERVER, "authStatus": "unsupported", "tools": tools, "serverInfo": info}
                    if phase == "status" and reader == "second" and alter("stale second discovery"):
                        result["serverInfo"] = last_listing["serverInfo"]
                    if phase == "status" and reader == "first" and count == 3 and alter("stale empty discovery"):
                        result["serverInfo"] = last_listing["serverInfo"]
                    last_listing = result
                    return result

                def rpc(method, params, *, tool_reply=check.reply, while_pending=None):
                    nonlocal count
                    if method == "thread/start":
                        if reader == "second" and alter("interrupt second startup"):
                            raise KeyboardInterrupt
                        self.assertEqual(params, {"ephemeral": True})
                        listing("startup")
                        return {"thread": {"id": thread}}
                    self.assertEqual(params["threadId"], thread)
                    if method == "mcpServerStatus/list":
                        self.assertEqual(params["detail"], "toolsAndAuthOnly")
                        return {"data": [listing("status")]}
                    self.assertEqual(method, "mcpServer/tool/call")
                    self.assertEqual(params["server"], check.SERVER)
                    count += 1
                    body = {k: params[k] for k in ("tool", "arguments", "_meta")}
                    body["name"] = body.pop("tool")
                    held = reader == "first" and count == 2
                    self.assertEqual(while_pending is not None, held)
                    if held:
                        self.assertIs(tool_reply, read.read_or_empty_404)
                    elif reader != "first" or count != 3:
                        self.assertIs(tool_reply, check.reply)

                    if reader == "second" and count == 1 and alter("interrupt second read"):
                        raise KeyboardInterrupt
                    if held and alter("missing held delivery"):
                        return read.EMPTY_404
                    if reader == "first" and count == 3 and alter("missing refusal delivery"):
                        return {"isError": True, "content": [{"type": "text", "text": fixture.UNAVAILABLE}],
                                "_meta": {fixture.REFUSAL_TAG: "simulated-refusal"}}
                    if reader == "second" and count == 2 and alter("missing final second delivery"):
                        return prior[reader]

                    trace.append(("send", reader, count))
                    if held:
                        with ThreadPoolExecutor(max_workers=1) as pool:
                            pending = pool.submit(self.rpc, slot, "tools/call", body, request_id=count + 2)
                            try:
                                with while_pending():
                                    self.assertEqual((slot.calls, slot.reads), (2, 2))
                                    self.assertFalse(pending.done())
                                    if alter("interrupt before release"):
                                        raise KeyboardInterrupt
                            finally:
                                held_http.append(pending.result(timeout=5))
                            self.assertEqual(held_http[-1], (404, b""))
                        trace.append(("receive", reader, "emptyHttp404"))
                        return prior[reader] if alter("document for empty reply") else read.EMPTY_404

                    status, response = self.rpc(slot, "tools/call", body, request_id=count + 2)
                    self.assertEqual(status, 200)
                    result = response["result"]
                    if result.get("isError"):
                        trace.append(("receive", reader, "unavailable"))
                        if alter("wrong refusal receipt"):
                            result = {**result, "_meta": {fixture.REFUSAL_TAG: prior[reader]["_meta"]["sourceReceipt"]}}
                        if alter("document alongside refusal"):
                            result = {**result, "structuredContent": prior[reader]["structuredContent"]}
                        envelope = {"id": count + 2, "result": result}
                        if alter("document outside refusal result"):
                            envelope["structuredContent"] = prior[reader]["structuredContent"]
                        return tool_reply(envelope, count + 2)
                    else:
                        trace.append(("receive", reader, "document"))
                        old = prior.get(reader)
                        prior[reader] = result
                        if ((reader == "boris" and count == 2 and alter("stale held peer body"))
                                or (reader == "marina" and count == 3 and alter("stale final owner body"))
                                or (reader == "second" and count == 2 and alter("stale final second body"))):
                            return {**result, "content": old["content"], "structuredContent": old["structuredContent"]}
                        if reader == "second" and count == 1 and alter("old generation body"):
                            return prior["first"]
                        if reader == "boris" and count == 2 and alter("peer profile was replaced"):
                            prior_home = path.rename(path.with_name("old"))
                            path.mkdir()
                            marker = ".direct-read-check"
                            (path / marker).write_bytes((prior_home / marker).read_bytes())
                        if reader == "marina" and count == 3 and alter("owner profile marker changed"):
                            (path / ".direct-read-check").write_text("different", encoding="ascii")
                        if reader == "second" and count == 1 and alter("old process stopped during hold"):
                            processes["first"].poll = lambda: 0
                        if reader == "boris" and count == 3 and alter("reader role changed"):
                            slot.reader = "marina"
                    return tool_reply({"id": count + 2, "result": result}, count + 2)

                try:
                    yield SimpleNamespace(process=process, rpc=rpc), path
                finally:
                    stopped.append((reader, len(trace)))
                    process.poll = lambda: 0

            with TemporaryDirectory() as name:
                path = Path(name) / "profile"
                path.mkdir()
                paths[reader] = path
                yield start, path

        with patch.object(check, "isolated_profile", profile), patch.object(fixture, "overlap_fixture", capture_fixture):
            if fault and fault.startswith("interrupt "):
                with self.assertRaises(KeyboardInterrupt):
                    trial.run_overlap()
                self.assertEqual(injected, [fault])
                self.assertEqual(held_http, [(503, b"")])
                self.assertTrue(plans[0].release.is_set())
                self.assertFalse(plans[0].empty_reply_sent.is_set())
                self.assertFalse(plans[0].profiles.first.valid)
                self.assertTrue(all(not path.exists() for path in paths.values()))
                self.assertCountEqual([reader for reader, _ in stopped], paths.keys())
                return
            if fault:
                with self.assertRaises(check.CheckFailed):
                    trial.run_overlap()
                self.assertEqual(injected, [fault])
                return
            result = trial.run_overlap()

        self.assertEqual(held_http, [(404, b"")])
        self.assertTrue(plans[0].empty_reply_sent.is_set())

        first, peer, owner, second = "first", "boris", "marina", "second"
        initial = [first, peer, owner]
        survivors = [second, peer, owner]

        def opened(reader):
            return [("open", reader), ("startup", reader, True), ("status", reader, True)]

        def received(reader, count, outcome="document"):
            return [("send", reader, count), ("receive", reader, outcome)]

        expected_trace = []
        for reader in initial:
            expected_trace.extend(opened(reader))
        for reader in initial:
            expected_trace.extend(received(reader, 1))
        expected_trace.extend([("send", first, 2), *opened(second)])
        for reader, count in zip(survivors, (1, 2, 2)):
            expected_trace.extend(received(reader, count))
        expected_trace.extend([("receive", first, "emptyHttp404"), *received(first, 3, "unavailable"),
                               ("status", first, False)])
        for reader, count in zip(survivors, (2, 3, 3)):
            expected_trace.extend(received(reader, count))
        self.assertEqual(trace, expected_trace)

        attempts = [["before", reader, "document"] for reader in initial]
        attempts.extend([["held", reader, "document"] for reader in survivors])
        attempts.extend([["released", first, "emptyHttp404"], ["released", first, "unavailable"]])
        attempts.extend([["after", reader, "document"] for reader in survivors])
        self.assertEqual(result, {"version": check.VERSION, "directFixture": True, "signIn": False,
                                  "hubTested": False, "firstRelistedEmpty": True,
                                  "title": fixture.load_contract()["result"]["title"], "attempts": attempts})
        self.assertCountEqual(stopped, [(reader, len(trace)) for reader in (*initial, second)])
        self.assertEqual(len(set(paths.values())), 4)
        self.assertTrue(all(not path.exists() for path in paths.values()))
        self.assertEqual(len({slot.url for slot in slots.values()}), 1)
        self.assertEqual([(slots[reader].calls, slots[reader].reads, slots[reader].empty_listings)
                          for reader in (first, peer, owner, second)], [(3, 2, 1), (3, 3, 0), (3, 3, 0), (2, 2, 0)])
        self.assertTrue(all(slot.valid for slot in slots.values()))
        tags = [tag for slot in slots.values() for tag in slot.call_tags]
        self.assertEqual(len(tags), 11)
        self.assertEqual(len(set(tags)), 11)

    def test_overlap_finishes_the_surviving_reads_before_the_empty_reply(self):
        self.simulate()

    def test_overlap_requires_fresh_independent_discovery(self):
        for fault in ("stale second discovery", "missing empty discovery", "stale empty discovery"):
            with self.subTest(fault=fault):
                self.simulate(fault)

    def test_overlap_rejects_missing_delivery_and_incorrect_refusal(self):
        for fault in ("missing held delivery", "document for empty reply", "missing refusal delivery",
                      "wrong refusal receipt", "document alongside refusal", "missing final second delivery"):
            with self.subTest(fault=fault):
                self.simulate(fault)

    def test_overlap_rejects_a_document_outside_the_refusal_result(self):
        self.simulate("document outside refusal result")

    def test_overlap_interruption_releases_the_handler_without_a_confirmed_404(self):
        for fault in ("interrupt second startup", "interrupt second read", "interrupt before release"):
            with self.subTest(fault=fault):
                self.simulate(fault)

    def test_overlap_rejects_replayed_documents_from_either_generation_or_survivors(self):
        for fault in ("old generation body", "stale held peer body", "stale final owner body", "stale final second body"):
            with self.subTest(fault=fault):
                self.simulate(fault)

    def test_overlap_requires_the_old_process_to_remain_running_during_the_hold(self):
        self.simulate("old process stopped during hold")

    def test_overlap_rejects_replacing_the_surviving_profiles(self):
        for fault in ("peer profile was replaced", "owner profile marker changed"):
            with self.subTest(fault=fault):
                self.simulate(fault)

    def test_overlap_requires_the_original_reader_role(self):
        self.simulate("reader role changed")

    def test_overlap_mode_dispatches_and_preserves_fixed_diagnostics(self):
        result = {"directFixture": True}
        out, err = StringIO(), StringIO()
        with patch.object(trial, "run_overlap", return_value=result) as run, \
                redirect_stdout(out), redirect_stderr(err):
            self.assertEqual(trial.main(["--replace-while-held"]), 0)
        run.assert_called_once_with()
        self.assertEqual(out.getvalue(), '{"directFixture": true}\n')
        self.assertEqual(err.getvalue(), "")
        for error, expected in (
            (check.CheckFailed("The held RPC began responding before release."),
             "The held RPC began responding before release."),
            (OSError("private details"), "Two-profile Runbooks check incomplete."),
        ):
            with self.subTest(error=type(error).__name__):
                out, err = StringIO(), StringIO()
                with patch.object(trial, "run_overlap", side_effect=error), \
                        redirect_stdout(out), redirect_stderr(err):
                    self.assertEqual(trial.main(["--replace-while-held"]), 1)
                self.assertEqual(out.getvalue(), "")
                self.assertEqual(err.getvalue(), expected + "\n")
