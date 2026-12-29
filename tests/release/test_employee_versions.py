"""Exercise the two-version driver with synthetic results, without .NET or a database."""
from contextlib import contextmanager, redirect_stdout
import io
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

import check_employee_versions as versions
from check_employee_versions import workers
from test_employee_processes import recovery_exit_fixture, trx


class EmployeeVersionTests(unittest.TestCase):
    def test_build_timeout_keeps_the_deadline_and_stops_the_process_group(self):
        process = Mock()
        process.wait.side_effect = subprocess.TimeoutExpired("private command", 420, output=b"private output")
        with patch.object(workers, "start", return_value=process), patch.object(workers, "stop") as stop:
            with self.assertRaisesRegex(TimeoutError, "^Build baseline employee test worker exceeded 420s$"):
                versions.build(Path("old"), Path("baseline"))
            process.wait.assert_called_once_with(timeout=420)
            stop.assert_called_once_with([process])

    def test_only_a_separate_clean_pinned_checkout_can_supply_the_old_worker(self):
        with TemporaryDirectory() as folder:
            previous = Path(folder).resolve()
            current = "a" * 40
            for top, before, status, after in (
                (previous.parent, versions.PREVIOUS, "", current),
                (previous, current, "", current),
                (previous, versions.PREVIOUS, " M old.cs", current),
                (previous, versions.PREVIOUS, "!! extra.cs", current),
                (previous, versions.PREVIOUS, "", versions.PREVIOUS),
            ):
                with self.subTest(top=top, before=before, status=status, after=after), \
                        patch.object(subprocess, "check_output", side_effect=[str(top), before, status, after]):
                    with self.assertRaises(ValueError):
                        versions.verify_sources(previous)
            with self.assertRaises(ValueError):
                versions.verify_sources(workers.ROOT)

    def drive(self, *, incomplete=None, missing=None, wrong_report=None, failed=None, wrong_role=None):
        current = "a" * 40
        methods = []
        pairs = []
        builds = []
        output = io.StringIO()

        @contextmanager
        def database(_):
            with TemporaryDirectory() as folder:
                pair = Path(folder)
                pairs.append(pair)
                yield str(pair)

        def start(command, env, *, output):
            self.assertNotIn("PGHOST", env)
            self.assertNotIn("KORAT_TEST_POSTGRES_SOCKET", env)
            artifacts = Path(command[command.index("--artifacts-path") + 1])
            binary = artifacts / versions.BUILD_OUTPUT
            result = Mock()
            result.wait.return_value = 0
            if command[1] == "build":
                self.assertGreaterEqual(output, 0)
                self.assertNotIn("KORAT_TEST_POSTGRES", env)
                builds.append(Path(command[2]))
                binary.mkdir(parents=True)
                (binary / "worker").write_text(artifacts.name)
                return result

            self.assertEqual(command[1], "test")
            self.assertEqual(output, subprocess.DEVNULL)
            self.assertIn("--no-build", command)
            self.assertEqual((binary / "worker").read_text(), "candidate")
            self.assertEqual((binary / "previous-worker" / "worker").read_text(), "baseline")
            pair = Path(env["LOCAL_PAIR_DIR"])
            self.assertEqual(pair, pairs[-1])
            self.assertEqual(str(pair), env["KORAT_TEST_POSTGRES"])
            self.assertFalse(list(pair.iterdir()))
            method = command[command.index("--filter") + 1].rsplit(".", 1)[1]
            methods.append(method)
            target = Path(command[command.index("--results-directory") + 1])
            report = target / "recovery.trx"
            if method != missing:
                report.write_text(trx("AnotherMethod" if method == wrong_report else method))
            recovery_exit_fixture(pair)
            writer, reader = {
                "OlderStartNewerRecovery": (versions.PREVIOUS, current),
                "NewerStartOlderRecovery": (current, versions.PREVIOUS),
            }[method]
            for role, revision in (("exit", writer), ("resume", reader)):
                for case in ("pending", "skipped", "held-pending", "held-skipped"):
                    receipt = pair / f"revision-recovery-{role}.{case}"
                    receipt.write_text(revision)
                    if wrong_role == (method, role, case):
                        receipt.write_text(reader if role == "exit" else writer)
            if incomplete and incomplete[0] == method:
                (pair / f"recovery-exit.{incomplete[1]}").unlink()
            if method == failed:
                result.wait.return_value = 1
            return result

        previous = Path("/synthetic/previous")
        with patch.dict(os.environ, {"PGHOST": "external", "KORAT_TEST_POSTGRES": "external",
                                     "KORAT_TEST_POSTGRES_SOCKET": "external"}), \
                patch.object(versions, "verify_sources", return_value=current) as verify, \
                patch.object(os, "geteuid", return_value=501), \
                patch.object(workers, "validate_postgres"), patch.object(workers, "auth_postgres", database), \
                patch.object(workers, "private_pair", Path), patch.object(workers, "start", start), \
                patch.object(workers, "stop") as stop, redirect_stdout(output):
            versions.rehearse(previous, Path("/synthetic/pg"))
        verify.assert_called_once_with(previous)
        self.assertEqual(builds, [previous / workers.PROJECT, workers.ROOT / workers.PROJECT])
        self.assertEqual(methods, ["OlderStartNewerRecovery", "NewerStartOlderRecovery"])
        self.assertEqual(len(set(pairs)), 2)
        self.assertTrue(all(not pair.exists() for pair in pairs))
        self.assertEqual(stop.call_count, 4)
        self.assertNotIn("external", output.getvalue())

    def test_both_directions_use_separate_databases_and_their_own_reports(self):
        self.drive()

    def test_no_direction_can_reuse_a_result_or_omit_its_own_receipts(self):
        for method in versions.DIRECTIONS:
            for case in ("pending", "skipped", "held-pending", "held-skipped"):
                with self.subTest(method=method, case=case), self.assertRaisesRegex(RuntimeError, "Missing recovery"):
                    self.drive(incomplete=(method, case))
            for fault in ("missing", "wrong_report", "failed"):
                with self.subTest(method=method, fault=fault), self.assertRaises(RuntimeError):
                    self.drive(**{fault: method})

    def test_reusing_one_revision_for_both_roles_fails_each_case(self):
        for method in versions.DIRECTIONS:
            for role in ("exit", "resume"):
                for case in ("pending", "skipped", "held-pending", "held-skipped"):
                    with self.subTest(method=method, role=role, case=case), self.assertRaisesRegex(
                            RuntimeError, "Unexpected revision"):
                        self.drive(wrong_role=(method, role, case))

    def test_timeout_cleans_up_test_workers_without_forwarding_the_driver_output(self):
        process = Mock()
        process.wait.side_effect = subprocess.TimeoutExpired("private command", 7, output=b"private output")
        with patch.object(workers, "start", return_value=process), patch.object(workers, "stop") as stop:
            with self.assertRaisesRegex(TimeoutError, "^recovery exceeded 7s$"):
                versions.run(["dotnet"], {}, "recovery", 7)
            stop.assert_called_once_with([process])


if __name__ == "__main__":
    unittest.main()
