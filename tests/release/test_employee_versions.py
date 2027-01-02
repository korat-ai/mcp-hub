"""Exercise the current-version restore driver with synthetic results, without .NET or a database."""
from contextlib import contextmanager, redirect_stdout
import io
import json
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import Mock, patch

import check_employee_versions as versions
from check_employee_versions import workers
from test_employee_processes import trx


OVERLAP = "OverlappingWithdrawalRejectsLateDecision"


class EmployeeVersionTests(unittest.TestCase):
    def test_restore_supervisor_names_only_the_current_case_and_preserves_child_diagnostics(self):
        with TemporaryDirectory() as folder:
            pair = Path(folder)
            marker = pair / "checking.restore"
            process = Mock()
            process.wait.return_value = 1
            env = {"LOCAL_PAIR_DIR": folder}
            with patch.object(workers, "start", return_value=process), patch.object(workers, "stop"):
                for method, role in (("PrepareWithdrawalRestore", "exit"), ("ResumeRestoredWithdrawal", "resume")):
                    for case in versions.RESTORE_OUTCOMES:
                        with self.subTest(method=method, case=case):
                            marker.write_text(case)
                            with self.assertRaises(RuntimeError) as error:
                                versions.run(["dotnet"], env, method, 300)
                            self.assertEqual(str(error.exception), f"{method} failed (case {case})")
                            for prefix, detail in (("failure", "assertion RecoveryExitChild.cs:42"),
                                                   ("checking", "incomplete unknown")):
                                child = pair / f"{prefix}.EmployeeProcessOperator"
                                line = f"recovery-{role}.{case} {detail}"
                                child.write_text(line)
                                with self.assertRaises(RuntimeError) as error:
                                    versions.run(["dotnet"], env, method, 300)
                                self.assertEqual(str(error.exception), f"{method} failed ({line})")
                                child.unlink()

    def test_restore_supervisor_preserves_recovery_exit_stage(self):
        with TemporaryDirectory() as folder:
            pair = Path(folder)
            env = {"LOCAL_PAIR_DIR": folder}
            (pair / "checking.restore").write_text("skipped")
            marker = "recovery-exit.skipped incomplete unknown stage=finish"
            (pair / "checking.EmployeeProcessOperator").write_text(marker)
            process = Mock()
            process.wait.return_value = 1
            with patch.object(workers, "start", return_value=process), patch.object(workers, "stop"):
                with self.assertRaises(RuntimeError) as error:
                    versions.run(["dotnet"], env, "PrepareWithdrawalRestore", 300)
                self.assertEqual(str(error.exception), f"PrepareWithdrawalRestore failed ({marker})")
                (pair / "failure.EmployeeProcessOperator").write_text(
                    "recovery-exit.skipped exception RecoveryExitChild.cs:41")
                with self.assertRaises(RuntimeError) as error:
                    versions.run(["dotnet"], env, "PrepareWithdrawalRestore", 300)
                self.assertEqual(str(error.exception),
                                 "PrepareWithdrawalRestore failed (recovery-exit.skipped exception RecoveryExitChild.cs:41 stage=finish)")

    def test_stage_must_belong_to_the_current_preparation_case(self):
        with TemporaryDirectory() as folder:
            pair = Path(folder)
            env = {"LOCAL_PAIR_DIR": folder}
            checking = pair / "checking.EmployeeProcessOperator"
            marker = pair / "checking.restore"
            detail = "recovery-exit.skipped incomplete unknown stage=finish"
            checking.write_text(detail)
            marker.write_text("pending")
            self.assertEqual(versions.worker_failure(env, "PrepareWithdrawalRestore"), " (case pending)")
            marker.write_text("skipped")
            self.assertEqual(versions.worker_failure(env, "ResumeRestoredWithdrawal"), " (case skipped)")
            marker.unlink()
            self.assertEqual(versions.worker_failure(env, "PrepareWithdrawalRestore"), "")
            for case in ("pending", "skipped", "owner-pending", "owner-skipped", "held-pending", "held-skipped"):
                with self.subTest(case=case):
                    marker.write_text(case)
                    detail = f"recovery-exit.{case} incomplete unknown stage=drain"
                    checking.write_text(detail)
                    self.assertEqual(versions.worker_failure(env, "PrepareWithdrawalRestore"), f" ({detail})")
                    self.assertEqual(versions.worker_failure(env, "ResumeRestoredWithdrawal"), f" (case {case})")
            # A rejected stage must not hide the original child's bounded failure.
            failure = "recovery-exit.held-skipped exception RecoveryExitChild.cs:41"
            (pair / "failure.EmployeeProcessOperator").write_text(failure)
            self.assertEqual(versions.worker_failure(env, "ResumeRestoredWithdrawal"), f" ({failure})")

    def test_overlap_diagnostics_report_only_the_pending_preparation_stage(self):
        with TemporaryDirectory() as folder:
            pair = Path(folder)
            env = {"LOCAL_PAIR_DIR": folder}
            checking = pair / "checking.EmployeeProcessOperator"
            for case in ("skipped", "owner-pending", "owner-skipped", "held-pending", "held-skipped"):
                with self.subTest(case=case):
                    checking.write_text(f"recovery-exit.{case} incomplete unknown stage=drain")
                    self.assertEqual(versions.worker_failure(env, OVERLAP), "")
            detail = "recovery-exit.pending incomplete unknown stage=drain"
            checking.write_text(detail)
            self.assertEqual(versions.worker_failure(env, OVERLAP), f" ({detail})")

    def test_restore_case_is_never_guessed_from_invalid_or_unrelated_metadata(self):
        with TemporaryDirectory() as folder:
            pair = Path(folder)
            marker = pair / "checking.restore"
            process = Mock()
            process.wait.return_value = 1
            env = {"LOCAL_PAIR_DIR": folder}
            method = "ResumeRestoredWithdrawal"
            with patch.object(workers, "start", return_value=process), patch.object(workers, "stop"):
                for data in (None, b"", b"pending\n", b"pending private", b"\xff", b"held-unknown", b"A" * 1025):
                    if data is not None:
                        marker.write_bytes(data)
                    with self.subTest(data=data), self.assertRaisesRegex(RuntimeError, "^ResumeRestoredWithdrawal failed$"):
                        versions.run(["dotnet"], env, method, 300)
                marker.write_text("pending")
                (pair / "failure.EmployeeProcessOperator").write_text("unrecognized private details")
                with self.assertRaisesRegex(RuntimeError, r"^ResumeRestoredWithdrawal failed \(case pending\)$"):
                    versions.run(["dotnet"], env, method, 300)
                process.wait.side_effect = subprocess.TimeoutExpired("private command", 300, output=b"private")
                with self.assertRaises(TimeoutError) as error:
                    versions.run(["dotnet"], env, method, 300)
                self.assertEqual(str(error.exception), "ResumeRestoredWithdrawal exceeded 300s (case pending)")
                marker.unlink()
                (pair / "unrelated").write_text("pending")
                marker.symlink_to(pair / "unrelated")
                with self.assertRaisesRegex(TimeoutError, "^ResumeRestoredWithdrawal exceeded 300s$"):
                    versions.run(["dotnet"], env, method, 300)

    def test_build_timeout_keeps_the_deadline_and_stops_the_process_group(self):
        process = Mock()
        process.wait.side_effect = subprocess.TimeoutExpired("private command", 420, output=b"private output")
        with patch.object(workers, "start", return_value=process), patch.object(workers, "stop") as stop:
            with self.assertRaisesRegex(TimeoutError, "^Build candidate employee test worker exceeded 420s$"):
                versions.build(workers.ROOT, Path("candidate"))
            process.wait.assert_called_once_with(timeout=420)
            stop.assert_called_once_with([process])

    def test_only_the_clean_current_checkout_can_supply_the_worker(self):
        with TemporaryDirectory() as folder:
            root = Path(folder).resolve()
            current = "a" * 40
            for top, revision, status in (
                (root, current, ""),
                (root.parent, current, ""),
                (root, "", ""),
                (root, "a" * 39, ""),
                (root, "z" * 40, ""),
                (root, current, " M source.cs"),
                (root, current, "?? extra.cs"),
                (root, current, "!! extra.cs"),
            ):
                commands = []

                def git(command, **options):
                    self.assertEqual(options["cwd"], root)
                    self.assertNotIn("GIT_DIR", options["env"])
                    self.assertEqual(options["stdin"], subprocess.DEVNULL)
                    self.assertEqual(options["stderr"], subprocess.DEVNULL)
                    self.assertTrue(options["text"])
                    self.assertEqual(options["timeout"], 30)
                    commands.append(tuple(command))
                    return {
                        ("git", "rev-parse", "--show-toplevel"): str(top),
                        ("git", "rev-parse", "HEAD"): revision,
                        ("git", "status", "--porcelain", "--ignored", "--untracked-files=all"): status,
                    }[tuple(command)] + "\n"

                with self.subTest(top=top, revision=revision, status=status), \
                        patch.object(workers, "ROOT", root), \
                        patch.object(subprocess, "check_output", side_effect=git):
                    if top == root and revision == current and status == "":
                        self.assertEqual(versions.current_revision(), current)
                        self.assertCountEqual(commands, [
                            ("git", "rev-parse", "--show-toplevel"),
                            ("git", "rev-parse", "HEAD"),
                            ("git", "status", "--porcelain", "--ignored", "--untracked-files=all"),
                        ])
                    else:
                        with self.assertRaises(ValueError):
                            versions.current_revision()

    def drive(self, *, missing=None, wrong_report=None, invalid_report=None, failed=None,
              missing_receipt=None, wrong_receipt=None):
        current = "a" * 40
        methods = []
        pairs = []
        targets = []
        builds = []
        artifacts_paths = []
        output = io.StringIO()
        # Keep the expected cases independent of the driver's restore table.
        fingerprints = {"pending": "A", "skipped": "B", "owner-pending": "C", "owner-skipped": "D",
                        "held-pending": "E", "held-skipped": "F"}
        names = {case: "korat_orleans_" + str(index) * 32 for index, case in enumerate(fingerprints, 1)}
        restored = []

        @contextmanager
        def database(_):
            with TemporaryDirectory() as folder:
                pair = Path(folder) / "pair"
                pair.mkdir()
                pairs.append(pair)
                yield str(pair)

        def start(command, env, *, output):
            self.assertNotIn("PGHOST", env)
            self.assertNotIn("KORAT_TEST_POSTGRES_SOCKET", env)
            result = Mock()
            result.wait.return_value = 0
            program = Path(command[0]).name
            if program in ("pg_dump", "pg_restore"):
                self.assertNotIn("KORAT_TEST_POSTGRES", env)
                self.assertEqual(command[command.index("--host") + 1], str(pairs[-1].parent))
                self.assertIn("--no-password", command)
                archive = Path(command[-1])
                self.assertEqual(archive.suffix, ".dump")
                name = command[command.index("--dbname") + 1]
                if program == "pg_dump":
                    self.assertEqual(name, names[archive.stem])
                    archive.write_text(name)
                else:
                    self.assertFalse(pairs[-2].exists())
                    self.assertIn("--exit-on-error", command)
                    self.assertIn("--create", command)
                    self.assertEqual(name, "postgres")
                    self.assertEqual(archive.read_text(), names[archive.stem])
                    restored.append((archive.stem, archive.read_text()))
                if failed == program:
                    result.wait.return_value = 1
                return result
            artifacts = Path(command[command.index("--artifacts-path") + 1])
            if command[1] == "build":
                self.assertGreaterEqual(output, 0)
                self.assertNotIn("KORAT_TEST_POSTGRES", env)
                builds.append(Path(command[2]))
                artifacts_paths.append(artifacts)
                self.assertEqual(artifacts.name, "candidate")
                artifacts.mkdir()
                return result

            self.assertEqual(command[1], "test")
            self.assertEqual(output, subprocess.DEVNULL)
            self.assertIn("--no-build", command)
            self.assertEqual(artifacts_paths, [artifacts])
            self.assertEqual(command[2], workers.PROJECT)
            pair = Path(env["LOCAL_PAIR_DIR"])
            self.assertEqual(pair, pairs[-1])
            self.assertEqual(str(pair), env["KORAT_TEST_POSTGRES"])
            test_filter = command[command.index("--filter") + 1]
            method = test_filter.rsplit(".", 1)[1]
            if method == "ResumeRestoredWithdrawal":
                self.assertCountEqual(restored, names.items())
                self.assertEqual({p.name for p in pair.iterdir()}, {
                    f"{prefix}.{case}{suffix}" for case in names
                    for prefix, suffix in (("recovery-exit", ".ready"), ("restore-snapshot", ""))
                })
            else:
                self.assertIn(method, (OVERLAP, "PrepareWithdrawalRestore"))
                self.assertFalse(list(pair.iterdir()))
            self.assertEqual(test_filter, f"FullyQualifiedName={workers.PILOT_WEB_CLASS}.{method}")
            methods.append(method)
            target = Path(command[command.index("--results-directory") + 1])
            targets.append(target)
            self.assertEqual(target.name, method)
            self.assertIn("trx;LogFileName=recovery.trx", command)
            self.assertFalse(list(target.iterdir()))
            report = target / "recovery.trx"
            if method != missing:
                other = "ResumeRestoredWithdrawal" if method == "PrepareWithdrawalRestore" else "PrepareWithdrawalRestore"
                report.write_text(trx(other if method == wrong_report else method,
                                      outcome="NotExecuted" if method == invalid_report else "Passed"))
            if method == OVERLAP:
                (pair / "revision-recovery-exit.pending").write_text(current)
                (pair / "revision-recovery-resume.pending").write_text(current)
                (pair / "recovery-overlap.pending").write_text("late-write-rejected")
            elif method == "PrepareWithdrawalRestore":
                for case, name in names.items():
                    (pair / f"revision-recovery-exit.{case}").write_text(current)
                    (pair / f"recovery-exit.{case}.ready").write_text(json.dumps({"Database": name}))
                    (pair / f"restore-snapshot.{case}").write_text(fingerprints[case] * 64)
                (pair / "recovery-exit.skipped").write_text("stale-receipt")
                (pair / "recovery-exit.held-skipped").write_text("expired-completed-once")
                (pair / "restore-expiry.held-skipped").write_text("late-writes-rejected")
            elif method == "ResumeRestoredWithdrawal":
                for case, name in names.items():
                    self.assertEqual(json.loads((pair / f"recovery-exit.{case}.ready").read_text())["Database"], name)
                    self.assertEqual((pair / f"restore-snapshot.{case}").read_text(), fingerprints[case] * 64)
                    (pair / f"revision-recovery-resume.{case}").write_text(current)
                (pair / "recovery-exit.pending").write_text("confirmation-required")
                (pair / "recovery-exit.skipped").write_text("completed-once")
                (pair / "recovery-exit.owner-pending").write_text("confirmation-required")
                (pair / "recovery-exit.owner-skipped").write_text("completed-once")
                (pair / "recovery-exit.held-pending").write_text("expired-confirmation-required")
                (pair / "recovery-exit.held-skipped").write_text("expired-completed-once")
                for held in ("held-pending", "held-skipped"):
                    (pair / f"restore-expiry.{held}").write_text("late-writes-rejected")
            if missing_receipt and missing_receipt[0] == method:
                (pair / missing_receipt[1]).unlink()
            if wrong_receipt and wrong_receipt[0] == method:
                (pair / wrong_receipt[1]).write_text(wrong_receipt[2])
            if method == failed:
                result.wait.return_value = 1
            return result

        postgres_bin = Path("/synthetic/pg")
        with patch.dict(os.environ, {"PGHOST": "external", "KORAT_TEST_POSTGRES": "external",
                                     "KORAT_TEST_POSTGRES_SOCKET": "external"}), \
                patch.object(versions, "current_revision", return_value=current) as verify, \
                patch.object(os, "geteuid", return_value=501), \
                patch.object(workers, "validate_postgres") as validate, patch.object(workers, "auth_postgres", database), \
                patch.object(workers, "private_pair", Path), patch.object(workers, "start", start), \
                patch.object(workers, "stop") as stop, redirect_stdout(output):
            try:
                versions.rehearse(postgres_bin)
            except RuntimeError:
                self.assertNotIn("Verified all six cases", output.getvalue())
                if methods == [OVERLAP]:
                    self.assertNotIn("Verified rejection", output.getvalue())
                raise
        verify.assert_called_once_with()
        validate.assert_called_once_with(postgres_bin)
        self.assertEqual(builds, [workers.ROOT / workers.PROJECT])
        self.assertEqual(methods, [OVERLAP, "PrepareWithdrawalRestore", "ResumeRestoredWithdrawal"])
        self.assertEqual(len(pairs), len(methods))
        self.assertEqual(len(set(pairs)), len(methods))
        self.assertEqual(len(set(targets)), len(methods))
        self.assertTrue(all(not pair.exists() for pair in pairs))
        self.assertEqual(stop.call_count, len(methods) + len(builds) + 2 * len(names))
        self.assertEqual(output.getvalue(), "Verified rejection of the late withdrawal decision\n"
                                           "Verified all six cases for employee withdrawal and owner revocation "
                                           "after logical restore to a fresh cluster\n")

    def test_all_phases_use_separate_databases_and_their_own_reports(self):
        self.drive()

    def test_each_phase_requires_its_own_successful_report_and_restore_requires_successful_archives(self):
        for method in (OVERLAP, "PrepareWithdrawalRestore", "ResumeRestoredWithdrawal"):
            for fault in ("missing", "wrong_report", "invalid_report", "failed"):
                with self.subTest(method=method, fault=fault), self.assertRaises(RuntimeError):
                    self.drive(**{fault: method})
        for program in ("pg_dump", "pg_restore"):
            with self.subTest(program=program), self.assertRaisesRegex(RuntimeError, f"^{program} failed"):
                self.drive(failed=program)

    def test_overlap_requires_each_exact_current_revision_and_rejected_write_receipt(self):
        for receipt, correct, wrong in (
            ("revision-recovery-exit.pending", "a" * 40, "b" * 40),
            ("revision-recovery-resume.pending", "a" * 40, "b" * 40),
            ("recovery-overlap.pending", "late-write-rejected", "late-write-accepted"),
        ):
            with self.subTest(receipt=receipt, fault="missing"), self.assertRaisesRegex(RuntimeError, "^Missing "):
                self.drive(missing_receipt=(OVERLAP, receipt))
            for value in (wrong, correct + "\n"):
                with self.subTest(receipt=receipt, value=value), self.assertRaisesRegex(RuntimeError, "^Unexpected "):
                    self.drive(wrong_receipt=(OVERLAP, receipt, value))

    def test_restore_refuses_missing_or_substituted_evidence(self):
        prepare, resume = "PrepareWithdrawalRestore", "ResumeRestoredWithdrawal"
        for case, wrong_outcome in (
            ("pending", "completed-once"),
            ("skipped", "confirmation-required"),
            ("owner-pending", "completed-once"),
            ("owner-skipped", "confirmation-required"),
            ("held-pending", "expired-completed-once"),
            ("held-skipped", "expired-confirmation-required"),
        ):
            for method, receipt, wrong in (
                (prepare, f"revision-recovery-exit.{case}", "b" * 40),
                (prepare, f"restore-snapshot.{case}", "not-a-snapshot"),
                (prepare, f"recovery-exit.{case}.ready", '{"Database":"postgres"}'),
                (resume, f"revision-recovery-resume.{case}", "b" * 40),
                (resume, f"recovery-exit.{case}", wrong_outcome),
            ):
                with self.subTest(receipt=receipt, fault="missing"), self.assertRaises(RuntimeError):
                    self.drive(missing_receipt=(method, receipt))
                with self.subTest(receipt=receipt, fault="wrong"), self.assertRaises(RuntimeError):
                    self.drive(wrong_receipt=(method, receipt, wrong))

    def test_restore_rejects_reuse_of_one_database_for_another_case(self):
        for case in ("skipped", "owner-pending", "owner-skipped", "held-pending", "held-skipped"):
            with self.subTest(case=case), self.assertRaisesRegex(RuntimeError, "Invalid withdrawal database"):
                self.drive(wrong_receipt=("PrepareWithdrawalRestore", f"recovery-exit.{case}.ready",
                                          json.dumps({"Database": "korat_orleans_" + "1" * 32})))

    def test_restore_requires_separate_rejection_of_expired_writes(self):
        for held in ("held-pending", "held-skipped"):
            evidence = ("ResumeRestoredWithdrawal", f"restore-expiry.{held}")
            with self.subTest(held=held, fault="absent"), self.assertRaisesRegex(RuntimeError, "^Missing restore expiry"):
                self.drive(missing_receipt=evidence)
            with self.subTest(held=held, fault="wrong"), self.assertRaisesRegex(RuntimeError, "^Unexpected restore expiry"):
                self.drive(wrong_receipt=(*evidence, "completed-once"))

    def test_restore_cannot_substitute_unheld_outcomes_for_expired_held_outcomes(self):
        for case in ("held-pending", "held-skipped"):
            for unheld_outcome in ("confirmation-required", "completed-once"):
                with self.subTest(case=case, outcome=unheld_outcome), self.assertRaisesRegex(
                        RuntimeError, "^Unexpected "):
                    self.drive(wrong_receipt=("ResumeRestoredWithdrawal", f"recovery-exit.{case}", unheld_outcome))

    def test_restore_requires_exact_revision_and_outcome_receipts(self):
        for case, outcome in (
            ("pending", "confirmation-required"),
            ("skipped", "completed-once"),
            ("owner-pending", "confirmation-required"),
            ("owner-skipped", "completed-once"),
            ("held-pending", "expired-confirmation-required"),
            ("held-skipped", "expired-completed-once"),
        ):
            for method, receipt, value in (
                ("PrepareWithdrawalRestore", f"revision-recovery-exit.{case}", "a" * 40),
                ("ResumeRestoredWithdrawal", f"revision-recovery-resume.{case}", "a" * 40),
                ("ResumeRestoredWithdrawal", f"recovery-exit.{case}", outcome),
            ):
                with self.subTest(receipt=receipt), self.assertRaisesRegex(RuntimeError, "^Unexpected "):
                    self.drive(wrong_receipt=(method, receipt, value + "\n"))

    def test_timeout_cleans_up_test_workers_without_forwarding_the_driver_output(self):
        process = Mock()
        process.wait.side_effect = subprocess.TimeoutExpired("private command", 7, output=b"private output")
        with patch.object(workers, "start", return_value=process), patch.object(workers, "stop") as stop:
            with self.assertRaisesRegex(TimeoutError, "^recovery exceeded 7s$"):
                versions.run(["dotnet"], {}, "recovery", 7)
            stop.assert_called_once_with([process])


if __name__ == "__main__":
    unittest.main()
