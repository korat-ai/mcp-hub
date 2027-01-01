"""Validate the employee process rehearsal runner without starting .NET or PostgreSQL."""
from contextlib import nullcontext, redirect_stderr, redirect_stdout
import io
import json
import os
from pathlib import Path
import re
import socket
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

import check_employee_processes as runner


def trx(method, *, outcome="Passed", total=1, extra_result=False):
    name = f"{runner.PILOT_WEB_CLASS}.{method}"
    execution = "f9365159-e861-4396-a975-7a62494e1c38"
    result = f'<UnitTestResult testId="id" executionId="{execution}" testName="{name}" outcome="{outcome}"/>'
    return f"""<TestRun>
      <TestDefinitions>
        <UnitTest id="id" name="{name}">
          <Execution id="{execution}"/>
          <TestMethod className="{runner.PILOT_WEB_CLASS}" name="{method}"/>
        </UnitTest>
      </TestDefinitions>
      <TestEntries><TestEntry testId="id" executionId="{execution}"/></TestEntries>
      <Results>{result}{result if extra_result else ""}</Results>
      <ResultSummary outcome="Completed">
        <Counters total="{total}" executed="1" passed="1" failed="0" notExecuted="0"/>
      </ResultSummary>
    </TestRun>"""


def writer_exit_fixture(pair):
    for name, expected in {
        "pending.off": b"invocation-not-recorded",
        "pending.on": b"invocation-not-recorded",
        "invoked.off": b"progress-not-recorded",
        "invoked.on": b"progress-not-recorded",
        "returned.off": b"returned-pending",
        "returned.on": b"returned-pending",
        "confirmed.off": b"returned-confirmed",
        "confirmed.on": b"returned-confirmed",
    }.items():
        (pair / f"writer-exit.{name}").write_bytes(expected)


def start_exit_fixture(pair):
    for name, expected in {
        "reserved": b"pending-before-invocation",
        "invoked": b"pending-after-invocation",
        "committed": b"started-without-ack",
        "running": b"started-queued-peer-returned",
        "reconfirmed": b"started-one-call",
    }.items():
        (pair / f"start-exit.{name}").write_bytes(expected)


def recovery_exit_fixture(pair):
    for name, expected in {
        "pending": b"confirmation-required",
        "skipped": b"completed-once",
        "held-pending": b"expired-confirmation-required",
        "held-skipped": b"expired-completed-once",
    }.items():
        (pair / f"recovery-exit.{name}").write_bytes(expected)


def receiver_exit_fixture(pair):
    (pair / "receiver-exit.sibling").write_bytes(b"same-app-session-original-pending")
    (pair / "receiver-exit.before").write_bytes(b"confirmation-required")
    (pair / "receiver-exit.after").write_bytes(b"completed-once")
    (pair / "receiver-exit.neighbors").write_bytes(b"fresh-replies-original-pending")
    (pair / "receiver-exit.neighbors-withdraw").write_bytes(b"withdrawn-fresh-replies-original-pending")
    (pair / "receiver-exit.neighbors-rejoin").write_bytes(b"assignment-closed-fresh-replies-original-pending")
    (pair / "receiver-exit.open-index").write_bytes(b"rechecked-closed-index-confirmation-required")
    for item in pair.glob("receiver-exit.neighbors*"):
        stage = item.name.removeprefix("receiver-exit.")
        (pair / f"owner-replies.{stage}").write_bytes(f"{stage}:61626364".encode("ascii"))


def transfer_exit_fixture(pair):
    (pair / "transfer-exit.claimed").write_bytes(b"owner-revoked-first-unfinished-next-unclaimed-peer-and-fresh-replied")
    (pair / "transfer-exit.claimed-withdraw").write_bytes(b"withdrawn-first-unfinished-next-unclaimed-peer-and-fresh-replied")


def discovery_fixture(rounds):
    result = {"rounds": rounds}
    for mode in ("off", "on"):
        measurements = {}
        for name in ("busy", "quiet", "quiet_check", "held", "recovery"):
            listed = rounds * (8 if name == "busy" else 1)
            measurements[name] = {
                "listed": listed,
                "observed": listed if mode == "on" and name != "busy" else 0,
                "skipped": listed if mode == "on" and name == "busy" else 0,
                "p50_us": 1, "p95_us": 2, "max_us": 3,
            }
        for name in ("busy_store", "quiet_store"):
            count = 2 if name == "busy_store" else 1
            heads = int(mode == "on" and name == "busy_store")
            markers = count if mode == "on" else 0
            measurements[name] = {
                "payload_bytes": 42 if mode == "on" else 0,
                "receipts": count, "receipt_bytes": count * 12,
                "heads": heads, "head_bytes": heads * 64, "streams": markers, "stream_bytes": markers * 49,
                "gaps": 0, "gap_bytes": 0,
            }
        result[mode] = measurements
    return result


class EmployeeProcessTests(unittest.TestCase):
    def test_each_process_and_each_budget_order_requires_its_own_receipt(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            for role in ("recorder", "operator"):
                (pair / f"budget.{role}").write_bytes(b"verified")
            for name in ("control", "control-reverse"):
                (pair / f"budget.{name}").write_bytes(b"committed")
            admissions = ("admission-recorder-first", "admission-operator-first")
            with self.assertRaisesRegex(RuntimeError, "Missing"):
                runner.verify_budget(pair)
            for name in admissions:
                (pair / f"budget.{name}").write_bytes(b"saved-full")
            runner.verify_budget(pair)
            for name in ("recorder", "operator", "control", "control-reverse", *admissions):
                item = pair / f"budget.{name}"
                expected = item.read_bytes()
                item.unlink()
                with self.assertRaisesRegex(RuntimeError, "Missing"):
                    runner.verify_budget(pair)
                item.write_bytes(expected + b" unexpected value")
                with self.assertRaisesRegex(RuntimeError, "^Unexpected employee budget confirmation$"):
                    runner.verify_budget(pair)
                if name.startswith("control") or name in admissions:
                    item.write_bytes(b"committed" if name in admissions else b"saved-full")
                    with self.assertRaisesRegex(RuntimeError, "^Unexpected employee budget confirmation$"):
                        runner.verify_budget(pair)
                    kind = "shared table control" if name.startswith("control") else "budget admission"
                    for outcome in ("first-40001", "second-40001", "neighbor-40001"):
                        item.write_text(outcome)
                        with self.assertRaisesRegex(RuntimeError, f"Interrupted {kind} .* {outcome}"):
                            runner.verify_budget(pair)
                item.write_bytes(expected)

    def test_capacity_requires_both_hosts_every_order_and_recovery_after_exit(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            for host in ("operator", "recorder"):
                (pair / f"capacity.{host}").write_bytes(b"verified")
                for grant in ("same", "distinct"):
                    (pair / f"capacity.{grant}-{host}").write_bytes(b"isolated-fresh")
            (pair / "capacity.exit-child").write_bytes(b"stopped")
            (pair / "capacity.exit-recorder").write_bytes(b"fenced-fresh")
            runner.verify_capacity(pair)
            for item in sorted(pair.iterdir()):
                with self.subTest(receipt=item.name):
                    expected = item.read_bytes()
                    item.unlink()
                    with self.assertRaisesRegex(RuntimeError, "^Missing observation confirmation"):
                        runner.verify_capacity(pair)
                    for invalid in (b"", expected + b" trailing data", b"saved-full"):
                        item.write_bytes(invalid)
                        with self.assertRaisesRegex(RuntimeError, "^Unexpected observation confirmation for [a-z-]+$"):
                            runner.verify_capacity(pair)
                    item.write_bytes(expected)

    def test_writer_exit_requires_a_distinct_exact_receipt_for_each_stage_and_mode(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            writer_exit_fixture(pair)
            receipts = {item: item.read_bytes() for item in pair.iterdir()}
            runner.verify_writer_exit(pair)
            for item, expected in receipts.items():
                with self.subTest(receipt=item.name):
                    state = item.name.removeprefix("writer-exit.").replace(".", r"\.")
                    item.unlink()
                    ready = pair / f"{item.name}.ready"
                    ready.write_bytes(expected)
                    with self.assertRaisesRegex(RuntimeError, f"^Missing writer exit confirmation for {state}$"):
                        runner.verify_writer_exit(pair)
                    ready.unlink()
                    item.mkdir()
                    with self.assertRaisesRegex(RuntimeError, f"^Missing writer exit confirmation for {state}$"):
                        runner.verify_writer_exit(pair)
                    item.rmdir()
                    other_states = sorted(set(receipts.values()) - {expected})
                    for invalid in (b"", expected + b"\n", b"error", b"\xff", *other_states):
                        item.write_bytes(invalid)
                        with self.assertRaisesRegex(RuntimeError, f"^Unexpected writer exit confirmation for {state}$"):
                            runner.verify_writer_exit(pair)
                    item.write_bytes(expected)
            runner.verify_writer_exit(pair)

    def test_start_exit_requires_a_distinct_exact_receipt_for_every_stage(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            start_exit_fixture(pair)
            receipts = {item: item.read_bytes() for item in pair.iterdir()}
            runner.verify_start_exit(pair)
            for item, expected in receipts.items():
                with self.subTest(receipt=item.name):
                    state = item.name.removeprefix("start-exit.")
                    missing = f"^Missing start exit confirmation for {state}$"
                    unexpected = f"^Unexpected start exit confirmation for {state}$"
                    item.unlink()
                    ready = pair / f"{item.name}.ready"
                    ready.write_bytes(expected)
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_start_exit(pair)
                    # A link to a correct value still cannot substitute for the receipt.
                    item.symlink_to(ready)
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_start_exit(pair)
                    item.unlink()
                    os.link(ready, item)
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_start_exit(pair)
                    item.unlink()
                    ready.unlink()
                    item.mkdir()
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_start_exit(pair)
                    item.rmdir()
                    os.mkfifo(item)
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_start_exit(pair)
                    item.unlink()
                    other_states = sorted(set(receipts.values()) - {expected})
                    for invalid in (b"", expected + b"\n", b"error", b"\xff", *other_states):
                        item.write_bytes(invalid)
                        with self.assertRaisesRegex(RuntimeError, unexpected):
                            runner.verify_start_exit(pair)
                    item.write_bytes(expected)
            runner.verify_start_exit(pair)

    def test_recovery_exit_requires_all_four_exact_receipts_from_restarted_processes(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            recovery_exit_fixture(pair)
            receipts = {item: item.read_bytes() for item in pair.iterdir()}
            runner.verify_recovery_exit(pair)
            for item, expected in receipts.items():
                with self.subTest(receipt=item.name):
                    state = item.name.removeprefix("recovery-exit.")
                    missing = f"^Missing recovery exit confirmation for {state}$"
                    unexpected = f"^Unexpected recovery exit confirmation for {state}$"
                    item.unlink()
                    ready = pair / f"{item.name}.ready"
                    ready.write_bytes(expected)
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_recovery_exit(pair)
                    item.symlink_to(ready)
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_recovery_exit(pair)
                    item.unlink()
                    os.link(ready, item)
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_recovery_exit(pair)
                    item.unlink()
                    ready.unlink()
                    item.mkdir()
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_recovery_exit(pair)
                    item.rmdir()
                    os.mkfifo(item)
                    with self.assertRaisesRegex(RuntimeError, missing):
                        runner.verify_recovery_exit(pair)
                    item.unlink()
                    other_states = sorted(set(receipts.values()) - {expected})
                    for invalid in (b"", expected + b"\n", b"error", b"\xff", *other_states):
                        item.write_bytes(invalid)
                        with self.assertRaisesRegex(RuntimeError, unexpected):
                            runner.verify_recovery_exit(pair)
                    item.write_bytes(expected)
            runner.verify_recovery_exit(pair)

    def test_report_requires_exactly_one_passing_expected_method(self):
        method = runner.METHODS[0]
        with TemporaryDirectory() as directory:
            report = Path(directory) / "pair.trx"
            report.write_text(trx(method))
            output = io.StringIO()
            with redirect_stdout(output):
                runner.verify_report(report, method)
            self.assertEqual(output.getvalue(), "")
            for content in (
                trx(method, outcome="NotExecuted"),
                trx(method, outcome="Failed"),
                trx(method, total=2),
                trx(method, extra_result=True),
                trx(method).replace('<TestEntry testId="id"', '<TestEntry testId="other"'),
                trx(method).replace('executionId="f936', 'executionId="a123', 1),
                trx(method).replace('<Execution id="f936', '<Execution id="b456'),
                trx(method).replace('<UnitTestResult testId="id" executionId="f936',
                                    '<UnitTestResult testId="id" executionId="c789'),
                trx(runner.METHODS[1]),
                "<invalid",
            ):
                with self.subTest(content=content):
                    report.write_text(content)
                    with self.assertRaisesRegex(RuntimeError, "missing or unsuccessful"):
                        runner.verify_report(report, method)
            report.unlink()
            with self.assertRaisesRegex(RuntimeError, "missing or unsuccessful"):
                runner.verify_report(report, method)

    def test_child_environment_excludes_external_connections(self):
        with patch.dict(os.environ, {
            "PATH": "/bin",
            "KORAT_TEST_POSTGRES": "external",
            "KORAT_TEST_POSTGRES_SOCKET": "external",
            "ConnectionStrings__Auth": "external",
            "PGHOSTADDR": "external",
            "PGSERVICE": "external",
            "LOCAL_PAIR_DIR": "external",
            "LOCAL_PAIR_MODE": "external",
        }, clear=True):
            self.assertEqual(runner.child_environment(), {"PATH": "/bin"})
            with runner.without_postgres_environment():
                self.assertNotIn("PGHOSTADDR", os.environ)
                self.assertNotIn("PGSERVICE", os.environ)
            self.assertEqual(os.environ["PGHOSTADDR"], "external")
            self.assertEqual(os.environ["PGSERVICE"], "external")

    def test_pair_requires_private_fixture_socket(self):
        for database in (
            "Host=example.invalid;Port=5432;Username=postgres;Database=postgres",
            "Host=/tmp;Port=5432;Username=postgres;Database=postgres",
            "Host=/tmp/auth-pg-example;Port=5432;Username=postgres;Database=postgres;Host=example.invalid",
        ):
            with self.assertRaises(ValueError):
                runner.private_pair(database)

        with TemporaryDirectory(dir="/tmp", prefix="auth-pg-") as directory:
            root = Path(directory)
            database = f"Host={root};Port=5432;Username=postgres;Database=postgres"
            with self.assertRaises(ValueError):
                runner.private_pair(database)
            with socket.socket(socket.AF_UNIX) as server:
                server.bind(str(root / ".s.PGSQL.5432"))
                self.assertEqual(runner.private_pair(database), root / "pair")
                self.assertEqual((root / "pair").stat().st_mode & 0o777, 0o700)

    def test_both_processes_use_same_build_and_exact_methods(self):
        processes = [Mock(), Mock()]
        for process in processes:
            process.poll.return_value = 0
        with TemporaryDirectory() as directory:
            with patch.object(runner, "start", side_effect=processes) as start, \
                    patch.object(runner, "verify_report") as verify, patch.object(runner, "stop") as stop:
                runner.run_tests(Path(directory), {"PATH": "/bin"}, ["--artifacts-path", "/artifacts"])
            self.assertEqual(start.call_count, 2)
            methods = ("EmployeeProcessRecorder", "EmployeeProcessOperator")
            self.assertEqual(runner.METHODS, methods)
            for call, method in zip(start.call_args_list, methods):
                command, env = call.args
                self.assertEqual(command[:4], ["dotnet", "test", runner.PROJECT, "--no-build"])
                self.assertIn(f"FullyQualifiedName={runner.PILOT_WEB_CLASS}.{method}", command)
                self.assertIn("/artifacts", command)
                self.assertEqual(env, {"PATH": "/bin"})
            self.assertEqual([call.args[1] for call in verify.call_args_list], list(methods))
            stop.assert_called_once_with([])

    def test_optional_measurement_uses_single_exact_method(self):
        process = Mock()
        process.poll.return_value = 0
        with TemporaryDirectory() as directory:
            with patch.object(runner, "start", return_value=process) as start, \
                    patch.object(runner, "verify_report") as verify, patch.object(runner, "stop") as stop:
                runner.run_tests(Path(directory), {"PATH": "/bin"}, ["--artifacts-path", "/artifacts"],
                                 measure_discovery=True)
            start.assert_called_once()
            command, env = start.call_args.args
            self.assertEqual(command[:4], ["dotnet", "test", runner.PROJECT, "--no-build"])
            self.assertEqual(command[command.index("--filter") + 1],
                             f"FullyQualifiedName={runner.PILOT_WEB_CLASS}.EmployeeDiscoveryMeasurement")
            self.assertIn("/artifacts", command)
            self.assertEqual(env, {"PATH": "/bin"})
            verify.assert_called_once_with(Path(directory) / runner.MEASUREMENT_METHOD / "pair.trx",
                                           runner.MEASUREMENT_METHOD)
            stop.assert_called_once_with([])

    def test_discovery_receipt_requires_exact_aggregate_and_consistent_outcomes(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            receipt = pair / "discovery.json"
            for rounds in (3, 64):
                expected = discovery_fixture(rounds)
                receipt.write_text(json.dumps(expected))
                self.assertEqual(runner.verify_discovery(pair, rounds=rounds), expected)
            with self.assertRaisesRegex(RuntimeError, "^Missing or invalid employee discovery confirmation$"):
                runner.verify_discovery(pair, rounds=3)
            changes = [
                ((), "rounds", True),
                ((), "unknown", "private text"),
                (("on",), "held", None),
                (("off", "busy"), "observed", 1),
                (("on", "busy"), "skipped", 0),
                (("on", "quiet"), "listed", 0),
                (("on", "quiet"), "observed", 4),
                (("on", "quiet"), "skipped", 1),
                (("on", "quiet_check"), "observed", 2),
                (("off", "quiet_check"), "observed", 1),
                (("on", "quiet_check"), "skipped", 1),
                (("on", "quiet_check"), "listed", 2),
                (("on", "recovery"), "observed", 1),
                (("on", "busy"), "max_us", 1),
                (("off", "quiet"), "p50_us", 0),
                (("on", "quiet"), "p95_us", 2.0),
                (("on", "quiet"), "unknown", "private text"),
                (("off", "quiet_store"), "heads", 1),
                (("off", "quiet_store"), "payload_bytes", 1),
                (("on", "quiet_store"), "payload_bytes", 0),
                (("on", "quiet_store"), "receipt_bytes", 0),
                (("on", "busy_store"), "receipts", 1),
                (("on", "busy_store"), "heads", 2),
                (("on", "quiet_store"), "streams", 2),
                (("on", "busy_store"), "gap_bytes", 1),
                (("on", "busy_store"), "stream_bytes", -1),
            ]
            for path, key, value in changes:
                with self.subTest(path=path, key=key):
                    summary = discovery_fixture(3)
                    item = summary
                    for part in path:
                        item = item[part]
                    item[key] = value
                    receipt.write_text(json.dumps(summary))
                    with self.assertRaisesRegex(RuntimeError, "^Missing or invalid employee discovery confirmation$"):
                        runner.verify_discovery(pair, rounds=3)

    def test_quiet_first_attempt_can_miss_but_quiet_check_is_required_and_complete(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            receipt = pair / "discovery.json"
            for rounds in (3, 64):
                for observed in (0, rounds - 1, rounds):
                    with self.subTest(rounds=rounds, observed=observed):
                        summary = discovery_fixture(rounds)
                        summary["on"]["quiet"].update(observed=observed, skipped=rounds - observed)
                        receipt.write_text(json.dumps(summary))
                        self.assertEqual(runner.verify_discovery(pair, rounds=rounds), summary)
            for mode in ("off", "on"):
                summary = discovery_fixture(3)
                del summary[mode]["quiet_check"]
                receipt.write_text(json.dumps(summary))
                with self.assertRaisesRegex(RuntimeError, "^Missing or invalid employee discovery confirmation$"):
                    runner.verify_discovery(pair, rounds=3)

    def test_discovery_rejects_invalid_or_untrusted_files_without_leaking_data(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            receipt = pair / "discovery.json"
            message = "^Missing or invalid employee discovery confirmation$"
            with self.assertRaisesRegex(RuntimeError, message):
                runner.verify_discovery(pair, rounds=3)
            for data in (b"private text", b"\xff", b'{"private text":1,"private text":2}', b"x" * 8193):
                receipt.write_bytes(data)
                with self.assertRaisesRegex(RuntimeError, message):
                    runner.verify_discovery(pair, rounds=3)
            receipt.unlink()
            other = pair / "other"
            other.write_text(json.dumps(discovery_fixture(3)))
            receipt.symlink_to(other)
            with self.assertRaisesRegex(RuntimeError, message):
                runner.verify_discovery(pair, rounds=3)
            receipt.unlink()
            os.link(other, receipt)
            with self.assertRaisesRegex(RuntimeError, message):
                runner.verify_discovery(pair, rounds=3)
            receipt.unlink()
            os.mkfifo(receipt)
            with self.assertRaisesRegex(RuntimeError, message):
                runner.verify_discovery(pair, rounds=3)

    def test_overlapping_reservations_need_their_own_confirmation(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            with self.assertRaisesRegex(RuntimeError, "^Missing employee reservation confirmation$"):
                runner.verify_reservation_order(pair)
            receipt = pair / "reservation-order"
            for value in (b"verified", b"isolated-fresh", b"both-confirmed\n"):
                receipt.write_bytes(value)
                with self.assertRaisesRegex(RuntimeError, "^Unexpected employee reservation confirmation$"):
                    runner.verify_reservation_order(pair)
            receipt.write_bytes(b"both-confirmed")
            runner.verify_reservation_order(pair)

    def test_rehearsal_validates_both_modes_before_emitting_one_aggregate_line(self):
        for measure_discovery, rounds in ((False, 3), (True, 64)):
            with self.subTest(measure_discovery=measure_discovery), TemporaryDirectory() as directory:
                pair = Path(directory)
                expected = discovery_fixture(rounds)
                receipt = pair / "discovery.json"
                receipt.write_text(json.dumps(expected))
                if not measure_discovery:
                    writer_exit_fixture(pair)
                    start_exit_fixture(pair)
                    recovery_exit_fixture(pair)
                    receiver_exit_fixture(pair)
                    transfer_exit_fixture(pair)
                build = Mock()
                build.wait.return_value = 0
                output = io.StringIO()
                errors = io.StringIO()
                with patch.object(runner, "validate_postgres"), patch.object(runner.os, "geteuid", return_value=pair.stat().st_uid or 1000), \
                        patch.object(runner, "start", return_value=build), \
                        patch.object(runner, "auth_postgres", return_value=nullcontext("database")), \
                        patch.object(runner, "private_pair", return_value=pair), \
                        patch.object(runner, "run_tests") as run, \
                        patch.object(runner, "verify_budget") as budget, \
                        patch.object(runner, "verify_capacity") as capacity, \
                        patch.object(runner, "verify_writer_exit", wraps=runner.verify_writer_exit) as writer_exit, \
                        patch.object(runner, "verify_start_exit", wraps=runner.verify_start_exit) as start_exit, \
                        patch.object(runner, "verify_recovery_exit", wraps=runner.verify_recovery_exit) as recovery_exit, \
                        patch.object(runner, "verify_reservation_order") as reserved, \
                        patch.object(runner, "verify_discovery", return_value=expected) as discovery, \
                        redirect_stdout(output), redirect_stderr(errors):
                    runner.rehearse(Path("/bin"), measure_discovery=measure_discovery)
                self.assertEqual(run.call_args.kwargs, {"measure_discovery": measure_discovery})
                self.assertEqual(budget.call_count, int(not measure_discovery))
                self.assertEqual(capacity.call_count, int(not measure_discovery))
                if measure_discovery:
                    writer_exit.assert_not_called()
                    start_exit.assert_not_called()
                    recovery_exit.assert_not_called()
                    self.assertNotIn("Verified four action worker exits", errors.getvalue())
                    self.assertNotIn("Verified HTTP writer exit", errors.getvalue())
                    self.assertNotIn("Verified recovery in a new process", errors.getvalue())
                    self.assertNotIn("Verified receiver recovery", errors.getvalue())
                    self.assertNotIn("Verified recovery closed the lost receiver index", errors.getvalue())
                    self.assertNotIn("Verified fresh replies", errors.getvalue())
                    self.assertNotIn("Verified a fresh worker retried", errors.getvalue())
                    self.assertNotIn("Verified owner revocation and withdrawal during claimed transfer", errors.getvalue())
                else:
                    writer_exit.assert_called_once_with(pair)
                    start_exit.assert_called_once_with(pair)
                    recovery_exit.assert_called_once_with(pair)
                    self.assertIn("Verified four action worker exits and one lost acknowledgement without a repeated call\n", errors.getvalue())
                    self.assertIn("Verified HTTP writer exit at four checkpoints with telemetry off and on\n", errors.getvalue())
                    self.assertIn("Verified recovery in a new process for pending and skipped actions with released and expired claims\n", errors.getvalue())
                    self.assertIn("Verified receiver recovery before and after the original drain confirmation\n", errors.getvalue())
                    self.assertIn("Verified recovery closed the lost receiver index and kept confirmation pending\n", errors.getvalue())
                    self.assertIn("Verified a fresh worker retried the closed receiver at its due time without completing withdrawal\n", errors.getvalue())
                    self.assertIn("Verified fresh replies to the colleague and new approval after owner revocation, "
                                  "employee withdrawal and assignment closure followed by rejoin, while the original "
                                  "receiver stayed pending\n", errors.getvalue())
                    self.assertIn("Verified owner revocation and withdrawal during claimed transfer left the first unfinished "
                                  "and next unclaimed, with replies to the peer control and fresh request\n", errors.getvalue())
                reserved.assert_called_once_with(pair)
                discovery.assert_called_once_with(pair, rounds=rounds)
                self.assertEqual(output.getvalue(), json.dumps(expected, sort_keys=True, separators=(",", ":")) + "\n")

    def assert_rehearsal_rejects_receipt(self, pair, message):
        build = Mock()
        build.wait.return_value = 0
        output = io.StringIO()
        errors = io.StringIO()
        with patch.object(runner, "validate_postgres"), patch.object(runner.os, "geteuid", return_value=1000), \
                patch.object(runner, "start", return_value=build), \
                patch.object(runner, "auth_postgres", return_value=nullcontext("database")), \
                patch.object(runner, "private_pair", return_value=pair), \
                patch.object(runner, "run_tests") as run, \
                patch.object(runner, "verify_budget"), patch.object(runner, "verify_capacity"), \
                patch.object(runner, "verify_reservation_order") as reserved, \
                patch.object(runner, "verify_discovery", return_value={}) as discovery, \
                redirect_stdout(output), redirect_stderr(errors):
            with self.assertRaisesRegex(RuntimeError, message):
                runner.rehearse(Path("/bin"))
        run.assert_called_once()
        reserved.assert_not_called()
        discovery.assert_not_called()
        self.assertEqual(output.getvalue(), "")
        self.assertEqual(errors.getvalue(), "")

    def test_rehearsal_with_missing_writer_exit_receipt_emits_no_success(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            writer_exit_fixture(pair)
            start_exit_fixture(pair)
            for stage in ("pending.off", "pending.on", "confirmed.on"):
                with self.subTest(stage=stage):
                    receipt = pair / f"writer-exit.{stage}"
                    expected = receipt.read_bytes()
                    receipt.unlink()
                    self.assert_rehearsal_rejects_receipt(pair,
                        rf"^Missing writer exit confirmation for {re.escape(stage)}$")
                    receipt.write_bytes(expected)

    def test_rehearsal_with_invalid_start_exit_receipt_emits_no_success(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            writer_exit_fixture(pair)
            start_exit_fixture(pair)
            for stage in ("committed", "running"):
                receipt = pair / f"start-exit.{stage}"
                original = receipt.read_bytes()
                receipt.unlink()
                self.assert_rehearsal_rejects_receipt(pair, f"^Missing start exit confirmation for {stage}$")
                receipt.write_bytes(b"started-one-call")
                self.assert_rehearsal_rejects_receipt(pair, f"^Unexpected start exit confirmation for {stage}$")
                receipt.write_bytes(original)

    def test_rehearsal_without_all_four_valid_recovery_exit_receipts_emits_no_success(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            writer_exit_fixture(pair)
            start_exit_fixture(pair)
            recovery_exit_fixture(pair)
            receipts = {item: item.read_bytes() for item in pair.glob("recovery-exit.*")}
            for item, expected in receipts.items():
                with self.subTest(receipt=item.name):
                    state = item.name.removeprefix("recovery-exit.")
                    item.unlink()
                    self.assert_rehearsal_rejects_receipt(pair, f"^Missing recovery exit confirmation for {state}$")
                    other_states = sorted(set(receipts.values()) - {expected})
                    for other_state in other_states:
                        item.write_bytes(other_state)
                        self.assert_rehearsal_rejects_receipt(pair, f"^Unexpected recovery exit confirmation for {state}$")
                    item.write_bytes(expected)

    def test_owner_requires_four_fresh_replies_in_order(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            receiver_exit_fixture(pair)
            owners = list(pair.glob("owner-replies.*"))
            self.assertIn(pair / "owner-replies.neighbors", owners)
            for owner in owners:
                stage = owner.name.removeprefix("owner-replies.")
                expected = owner.read_bytes()
                owner.unlink()
                with self.assertRaisesRegex(RuntimeError, f"^Missing owner replies confirmation for {stage}$"):
                    runner.verify_receiver_exit(pair)
                wrong = [f"{stage}:{markers}".encode("ascii") for markers in ("616264", "61626264", "61636264")]
                wrong.append((pair / f"receiver-exit.{stage}").read_bytes())
                wrong.extend(other.read_bytes() for other in owners if other != owner)
                for reply in wrong:
                    with self.subTest(stage=stage, reply=reply):
                        owner.write_bytes(reply)
                        with self.assertRaisesRegex(RuntimeError, f"^Unexpected owner replies confirmation for {stage}$"):
                            runner.verify_receiver_exit(pair)
                owner.write_bytes(expected)
            runner.verify_receiver_exit(pair)

    def test_each_receiver_exit_stage_requires_its_own_result(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            writer_exit_fixture(pair)
            start_exit_fixture(pair)
            recovery_exit_fixture(pair)
            receiver_exit_fixture(pair)
            stages = ("before", "after", "neighbors", "open-index", "neighbors-withdraw", "neighbors-rejoin")
            for stage in stages:
                with self.subTest(stage=stage):
                    receipt = pair / f"receiver-exit.{stage}"
                    expected = receipt.read_bytes()
                    receipt.unlink()
                    (pair / f"receiver-exit.{stage}.ready").write_bytes(expected)
                    self.assert_rehearsal_rejects_receipt(pair, f"^Missing receiver exit confirmation for {stage}$")
                    for other in stages:
                        if other != stage:
                            receipt.write_bytes((pair / f"receiver-exit.{other}").read_bytes())
                            self.assert_rehearsal_rejects_receipt(pair, f"^Unexpected receiver exit confirmation for {stage}$")
                    receipt.write_bytes(expected)
            receipt = pair / "receiver-exit.open-index"
            receipt.write_bytes(b"recovery-closed-index-confirmation-required")
            self.assert_rehearsal_rejects_receipt(pair, "^Unexpected receiver exit confirmation for open-index$")
            receipt.write_bytes(b"rechecked-closed-index-confirmation-required")
            sibling = pair / "receiver-exit.sibling"
            sibling.unlink()
            self.assert_rehearsal_rejects_receipt(pair, "^Missing receiver exit confirmation for sibling$")
            sibling.write_bytes((pair / "receiver-exit.neighbors").read_bytes())
            self.assert_rehearsal_rejects_receipt(pair, "^Unexpected receiver exit confirmation for sibling$")
            sibling.write_bytes(b"same-app-session-original-pending")
            runner.verify_receiver_exit(pair)

    def test_claimed_transfer_exit_requires_its_own_result(self):
        with TemporaryDirectory() as directory:
            pair = Path(directory)
            writer_exit_fixture(pair)
            start_exit_fixture(pair)
            recovery_exit_fixture(pair)
            receiver_exit_fixture(pair)
            transfer_exit_fixture(pair)
            stages = ("claimed", "claimed-withdraw")
            for stage in stages:
                with self.subTest(stage=stage):
                    receipt = pair / f"transfer-exit.{stage}"
                    expected = receipt.read_bytes()
                    receipt.unlink()
                    self.assert_rehearsal_rejects_receipt(pair, f"^Missing transfer exit confirmation for {stage}$")
                    (pair / f"receiver-exit.{stage}.ready").write_bytes(expected)
                    self.assert_rehearsal_rejects_receipt(pair, f"^Missing transfer exit confirmation for {stage}$")
                    other = stages[1] if stage == stages[0] else stages[0]
                    for value in (expected + b"\n", (pair / f"transfer-exit.{other}").read_bytes(),
                                  (pair / "receiver-exit.neighbors").read_bytes()):
                        receipt.write_bytes(value)
                        self.assert_rehearsal_rejects_receipt(pair, f"^Unexpected transfer exit confirmation for {stage}$")
                    receipt.write_bytes(expected)

    def test_failure_cleans_both_processes_without_waiting(self):
        failed = Mock()
        failed.poll.return_value = 1
        waiting = Mock()
        waiting.poll.return_value = None
        with TemporaryDirectory() as directory:
            with patch.object(runner, "start", side_effect=[failed, waiting]), \
                    patch.object(runner, "stop") as stop, patch.object(runner, "time") as clock:
                clock.monotonic.return_value = 0
                with self.assertRaisesRegex(RuntimeError, "test failed"):
                    runner.run_tests(Path(directory), {}, [])
                stop.assert_called_once_with([failed, waiting])
                clock.sleep.assert_not_called()

    def test_failed_process_names_the_checkpoint_without_forwarding_output(self):
        failed = Mock()
        failed.poll.return_value = 1
        with TemporaryDirectory() as directory:
            root = Path(directory)
            detail = "writer-exit.returned.on assertion WriterExitChild.cs:68"
            (root / "failure.EmployeeProcessRecorder").write_text(detail)
            (root / "checking.EmployeeProcessRecorder").write_text("writer-exit.returned.on incomplete unknown")
            (root / "failure.EmployeeProcessOperator").write_text("private data")
            with patch.object(runner, "start", side_effect=[failed, Mock()]), patch.object(runner, "stop"), \
                    patch.object(runner, "time") as clock:
                clock.monotonic.side_effect = [0, 480]
                with self.assertRaises(RuntimeError) as error:
                    runner.run_tests(root, {"LOCAL_PAIR_DIR": directory}, [])
            self.assertEqual(str(error.exception), f"EmployeeProcessRecorder: employee process test failed ({detail})")

    def test_child_failure_requires_bounded_checkpoint_and_location(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            env = {"LOCAL_PAIR_DIR": directory}
            method = "EmployeeProcessOperator"
            path = root / f"failure.{method}"
            for detail in (b"start-exit.invoked timeout StartExitChild.cs:9",
                           b"receiver-exit.before timeout ReceiverExitChild.cs:43",
                           b"receiver-resume.after exception ReceiverExitChild.cs:89",
                           b"receiver-exit.neighbors assertion ReceiverExitChild.cs:26",
                           b"receiver-resume.neighbors timeout unknown",
                           b"receiver-exit.neighbors-withdraw assertion unknown",
                           b"receiver-resume.neighbors-withdraw timeout unknown",
                           b"receiver-exit.neighbors-rejoin incomplete unknown",
                           b"receiver-resume.neighbors-rejoin exception ReceiverExitChild.cs:26",
                           b"receiver-exit.open-index incomplete unknown",
                           b"receiver-resume.open-index exception ReceiverExitChild.cs:116",
                           b"receiver-retry.open-index incomplete unknown",
                           b"receiver-exit.claimed timeout TransferExitChild.cs:43",
                           b"receiver-resume.claimed assertion TransferExitChild.cs:89",
                           b"receiver-resume.claimed incomplete unknown",
                           b"receiver-exit.claimed-withdraw assertion TransferExitChild.cs:43",
                           b"receiver-resume.claimed-withdraw exception TransferExitChild.cs:89",
                           b"writer-exit.pending.off timeout WriterExitChild.cs:47",
                           b"start-exit.running assertion StartExitChild.cs:92",
                           b"recovery-exit.owner-pending assertion RecoveryExitChild.cs:21",
                           b"recovery-resume.owner-skipped timeout RecoveryExitChild.cs:82",
                           b"recovery-exit.pending cancelled unknown",
                           b"recovery-resume.held-pending.restored incomplete unknown",
                           b"recovery-resume.held-skipped.restored assertion RecoveryExitChild.cs:145",
                           b"recovery-resume.held-skipped exception RecoveryExitChild.cs:112"):
                path.write_bytes(detail)
                self.assertEqual(runner.child_failure(env, method), f" ({detail.decode()})")
            for invalid in (b"receiver-retry.before timeout unknown", b"receiver-retry.neighbors timeout unknown",
                            b"receiver-retry.after timeout unknown", b"receiver-retry.other timeout unknown",
                            b"receiver-retry.neighbors-withdraw timeout unknown",
                            b"receiver-retry.neighbors-rejoin timeout unknown",
                            b"receiver-exit.neighbors-withdrawn timeout unknown",
                            b"receiver-resume.neighbors-rejoins timeout unknown",
                            b"receiver-exit.neighbors-other timeout unknown",
                            b"receiver-resume.neighbors-withdraw.ready timeout unknown",
                            b"recovery-exit.held-pending.restored incomplete unknown",
                            b"recovery-resume.skipped.restored timeout unknown",
                            b"recovery-resume.held-other.restored timeout unknown",
                            b"receiver-retry.claimed timeout unknown", b"transfer-exit.claimed timeout unknown",
                            b"receiver-exit.claimed.other timeout unknown",
                            b"receiver-retry.claimed-withdraw timeout unknown",
                            b"receiver-exit.claimed-withdraw.other timeout unknown",
                            b"receiver-resume.claimed-withdrawn timeout unknown",
                            b"receiver-resume.claimed timeout /tmp/TransferExitChild.cs:43",
                            b"receiver-exit.claimed timeout TransferExitChild.cs:1234567",
                            b"receiver-exit.claimed timeout OtherExitChild.cs:43",
                            detail + b"\nprivate", b"private " + detail, detail + b"\xff",
                            detail.replace(b"112", b"1" * 100), detail.replace(b"exception", b"private"),
                            detail.replace(b"held-skipped", b"private"), detail.replace(b"Recovery", b"/tmp/Recovery")):
                path.write_bytes(invalid)
                self.assertEqual(runner.child_failure(env, method), "")
            path.write_bytes(detail)
            target = path.rename(root / "other")
            path.symlink_to(target)
            self.assertEqual(runner.child_failure(env, method), "")

    def test_recovery_exit_stage_names_are_validated_for_each_case(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            env = {"LOCAL_PAIR_DIR": directory}
            method = "EmployeeProcessOperator"
            checking = root / f"checking.{method}"
            failure = root / f"failure.{method}"
            for case in ("pending", "skipped", "held-pending", "held-skipped", "owner-pending", "owner-skipped"):
                detail = f"recovery-exit.{case} exception RecoveryExitChild.cs:41"
                for stage in ("fixture", "queue", "reserve", "drain", "finish", "save", "claim", "ready"):
                    with self.subTest(case=case, stage=stage):
                        valid = ((stage != "finish" or case.endswith("skipped"))
                                 and (stage != "claim" or case.startswith("held-")))
                        marker = f"recovery-exit.{case} incomplete unknown stage={stage}"
                        checking.write_text(marker)
                        self.assertEqual(runner.child_failure(env, method), f" ({marker})" if valid else "")
                        failure.write_text(detail)
                        expected = f"{detail} stage={stage}" if valid else detail
                        self.assertEqual(runner.child_failure(env, method), f" ({expected})")
                        failure.unlink()

    def test_recovery_exit_stage_never_replaces_or_extends_unrelated_diagnostics(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            env = {"LOCAL_PAIR_DIR": directory}
            method = "EmployeeProcessOperator"
            checking = root / f"checking.{method}"
            failure = root / f"failure.{method}"
            detail = b"recovery-exit.held-skipped exception RecoveryExitChild.cs:41"
            marker = b"recovery-exit.held-skipped incomplete unknown stage=claim"
            failure.write_bytes(detail)
            for invalid in (b"", marker + b"\n", marker + b" private", marker + b"\xff",
                            marker.replace(b"claim", b"private"), marker.replace(b"held-skipped", b"held-pending"),
                            marker.replace(b"held-skipped", b"missing"), marker.replace(b"exit", b"resume"),
                            marker.replace(b"incomplete", b"exception"), marker.replace(b"unknown", b"RecoveryExitChild.cs:1"),
                            marker.replace(b"claim", b"x" * 120)):
                with self.subTest(invalid=invalid):
                    checking.write_bytes(invalid)
                    self.assertEqual(runner.child_failure(env, method), f" ({detail.decode()})")
            checking.write_bytes(marker)
            for other in (b"recovery-resume.held-skipped exception RecoveryExitChild.cs:41",
                          b"recovery-exit.held-pending exception RecoveryExitChild.cs:41"):
                failure.write_bytes(other)
                self.assertEqual(runner.child_failure(env, method), f" ({other.decode()})")
            for invalid_failure in (b"", marker, b"private"):
                failure.write_bytes(invalid_failure)
                self.assertEqual(runner.child_failure(env, method), "")
            failure.unlink()
            for invalid in (marker.replace(b"exit", b"resume"), marker + b"\n", marker + b" private"):
                checking.write_bytes(invalid)
                self.assertEqual(runner.child_failure(env, method), "")
            checking.write_bytes(marker)
            (root / "checking.EmployeeProcessRecorder").write_bytes(marker)
            self.assertEqual(runner.child_failure(env, "EmployeeProcessRecorder"), "")
            (root / "failure.EmployeeProcessRecorder").write_bytes(detail)
            self.assertEqual(runner.child_failure(env, "EmployeeProcessRecorder"), f" ({detail.decode()})")
            failure.symlink_to(root / "missing")
            self.assertEqual(runner.child_failure(env, method), "")
            failure.unlink()
            checking.unlink()
            other = root / "other"
            other.write_bytes(marker)
            os.link(other, checking)
            self.assertEqual(runner.child_failure(env, method), "")
            checking.unlink()
            checking.symlink_to(other)
            self.assertEqual(runner.child_failure(env, method), "")
            failure.write_bytes(detail)
            self.assertEqual(runner.child_failure(env, method), f" ({detail.decode()})")
            checking.unlink()
            os.mkfifo(checking)
            self.assertEqual(runner.child_failure(env, method), f" ({detail.decode()})")

    def test_full_run_allows_slow_roles_but_still_stops_a_stalled_role(self):
        for detail in ("recovery-resume.held-pending incomplete unknown",
                       "recovery-exit.held-pending incomplete unknown stage=claim"):
            with self.subTest(detail=detail):
                done, waiting = Mock(), Mock()
                done.poll.return_value = 0
                waiting.poll.return_value = None
                with TemporaryDirectory() as directory:
                    (Path(directory) / "checking.EmployeeProcessOperator").write_text(detail)
                    with patch.object(runner, "start", side_effect=[done, waiting]), patch.object(runner, "verify_report"), \
                            patch.object(runner, "stop") as stop, patch.object(runner, "time") as clock:
                        clock.monotonic.side_effect = [0, 301, 480]
                        with self.assertRaises(TimeoutError) as error:
                            runner.run_tests(Path(directory), {"LOCAL_PAIR_DIR": directory}, [])
                        self.assertTrue(str(error.exception).endswith(f"480s waiting for EmployeeProcessOperator ({detail})"))
                        stop.assert_called_once_with([waiting])
                        self.assertEqual(waiting.poll.call_count, 2)

    def test_timeout_and_launch_exception_clean_started_processes(self):
        process = Mock()
        process.poll.return_value = None
        with TemporaryDirectory() as directory:
            with patch.object(runner, "start", return_value=process), \
                    patch.object(runner, "stop") as stop, patch.object(runner, "time") as clock:
                clock.monotonic.side_effect = [0, 300]
                with self.assertRaises(TimeoutError):
                    runner.run_tests(Path(directory), {}, [], measure_discovery=True)
                stop.assert_called_once_with([process])
        with TemporaryDirectory() as directory:
            with patch.object(runner, "start", side_effect=[process, OSError]), \
                    patch.object(runner, "stop") as stop:
                with self.assertRaises(OSError):
                    runner.run_tests(Path(directory), {}, [])
                stop.assert_called_once_with([process])

    def test_stop_kills_process_groups_and_reaps_all_drivers(self):
        failed = Mock(pid=11)
        running = Mock(pid=12)
        with patch.object(runner.os, "killpg", side_effect=[ProcessLookupError, None]) as kill:
            runner.stop([failed, running])
        self.assertEqual(kill.call_args_list[0].args, (11, runner.signal.SIGKILL))
        self.assertEqual(kill.call_args_list[1].args, (12, runner.signal.SIGKILL))
        failed.wait.assert_called_once_with()
        running.wait.assert_called_once_with()

    def test_every_postgres_binary_must_be_version_16(self):
        result = Mock(returncode=0)
        result.stdout = "postgres (PostgreSQL) 16.10"
        wrong = Mock(returncode=0, stdout="initdb (PostgreSQL) 15.1")
        with patch.object(runner.subprocess, "run", side_effect=[result, wrong]):
            with self.assertRaisesRegex(ValueError, "PostgreSQL 16"):
                runner.validate_postgres(Path("/bin"))


if __name__ == "__main__":
    unittest.main()
