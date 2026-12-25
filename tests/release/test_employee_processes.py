"""Validate the employee process rehearsal runner without starting .NET or PostgreSQL."""
from contextlib import redirect_stdout
import io
import os
from pathlib import Path
import socket
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

import check_employee_processes as runner


def trx(method, *, outcome="Passed", total=1, extra_result=False):
    name = f"{runner.PILOT_WEB_CLASS}.{method}"
    result = f'<UnitTestResult testId="id" testName="{name}" outcome="{outcome}"/>'
    return f"""<TestRun>
      <TestDefinitions>
        <UnitTest id="id" name="{name}">
          <TestMethod className="{runner.PILOT_WEB_CLASS}" name="{method}"/>
        </UnitTest>
      </TestDefinitions>
      <Results>{result}{result if extra_result else ""}</Results>
      <ResultSummary outcome="Completed">
        <Counters total="{total}" executed="1" passed="1" failed="0" notExecuted="0"/>
      </ResultSummary>
    </TestRun>"""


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
            for call, method in zip(start.call_args_list, runner.METHODS):
                command, env = call.args
                self.assertEqual(command[:4], ["dotnet", "test", runner.PROJECT, "--no-build"])
                self.assertIn(f"FullyQualifiedName={runner.PILOT_WEB_CLASS}.{method}", command)
                self.assertIn("/artifacts", command)
                self.assertEqual(env, {"PATH": "/bin"})
            self.assertEqual([call.args[1] for call in verify.call_args_list], list(runner.METHODS))
            stop.assert_called_once_with([])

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

    def test_timeout_and_launch_exception_clean_started_processes(self):
        process = Mock()
        with TemporaryDirectory() as directory:
            with patch.object(runner, "start", side_effect=[process, process]), \
                    patch.object(runner, "stop") as stop, patch.object(runner, "time") as clock:
                clock.monotonic.side_effect = [0, 300]
                with self.assertRaises(TimeoutError):
                    runner.run_tests(Path(directory), {}, [])
                stop.assert_called_once_with([process, process])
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
