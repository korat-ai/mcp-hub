"""Exercise the partitioned Auth release entry point at the process boundary."""
from contextlib import contextmanager, redirect_stdout
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

from auth_parts import PROJECT, _run_part, verify_reports
from auth_plan import make_plan
from check_product_tests import AUTH_PROJECT, SUITES, main
from test_auth_plan import THEORY, discovery, report


class AuthRunnerTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.rows = discovery()
        self.plan = make_plan(self.rows)
        self.broker = self.root / "test-broker"
        self.broker.touch()
        self.env = {
            "KORAT_TEST_NATS_SERVER": str(self.broker),
            "KORAT_TEST_POSTGRES_SOCKET": "unrelated",
            "KORAT_TEST_POSTGRES": "unrelated",
        }

    def execute(self, failure=None):
        # Require all workers to have their own live fixture at the same time.
        gate = threading.Barrier(len(self.plan.parts), timeout=10)
        workers, closed, commands, suites = {}, [], [], []
        directory = self.root / "run"

        @contextmanager
        def cluster(path):
            self.assertEqual(path, self.root)
            name = f"fixture-{threading.get_ident()}"
            try:
                yield name
            finally:
                closed.append(name)

        def invoke(command, **kwargs):
            commands.append(command[1])
            if command[1] == "run":
                self.assertEqual(command[-2], self.root / "target.dll")
                command[-1].write_text(json.dumps(self.rows))
            elif command[1] == "test":
                result_dir = command[command.index("--results-directory") + 1]
                part = int(result_dir.name.split("-")[-1])
                self.assertEqual(command[2], PROJECT)
                self.assertIn("--no-build", command)
                self.assertEqual(command[command.index("--filter") + 1], self.plan.test_filter(part))
                self.assertEqual(kwargs["env"]["KORAT_TEST_NATS_SERVER"], str(self.broker))
                self.assertNotIn("KORAT_TEST_POSTGRES_SOCKET", kwargs["env"])
                workers[part] = kwargs["env"]["KORAT_TEST_POSTGRES"]
                gate.wait()
                kwargs["stdout"].write(b"test-arguments-must-stay-private")
                expected = [row for row in self.rows if row["Id"] in self.plan.parts[part]]
                doc = report(expected[:-1] if failure == "missing" and part == 4 else expected)
                for entry in doc.find("Results"):
                    entry.set("duration", "00:00:00.1")
                ET.ElementTree(doc).write(result_dir / "auth.trx", encoding="utf-8")
                status = {"exit": 1, "terminated": -15}.get(failure, 0) if part == 0 else 0
                return subprocess.CompletedProcess(command, status)

        props = {"Properties": {"TargetPath": str(self.root / "target.dll"), "MSBuildToolsPath": str(self.root)}}
        with patch.dict(os.environ, self.env, clear=True), \
             patch("auth_parts.auth_postgres", side_effect=cluster), \
             patch("auth_parts.subprocess.check_output", return_value=json.dumps(props)), \
             patch("auth_parts.subprocess.run", side_effect=invoke), \
             patch("check_product_tests.run_suite", side_effect=lambda _, name, **kwargs: suites.append(name)), \
             redirect_stdout(io.StringIO()) as log:
            try:
                main(directory, partition_auth=True, auth_postgres_bin=self.root)
            finally:
                self.assertEqual(commands, ["build", "run"] + ["test"] * len(self.plan.parts))
                self.assertEqual(set(workers), set(range(len(self.plan.parts))))
                self.assertEqual(len(set(workers.values())), len(self.plan.parts))
                self.assertCountEqual(closed, workers.values())
                self.assertNotIn("test-arguments-must-stay-private", log.getvalue())
                self.assertNotIn("fixture-", log.getvalue())
                if failure:
                    self.assertNotIn("Verified all", log.getvalue())
                    self.assertFalse(suites)
        self.assertEqual(suites, [name for name in SUITES if name != AUTH_PROJECT])
        self.assertIn(f"Verified all {len(self.plan.cases)} selected Auth cases exactly once", log.getvalue())
        return [directory / "auth" / f"part-{p}" / "auth.trx" for p in sorted(workers)]

    def test_one_build_isolated_concurrent_parts_and_exact_coverage(self):
        paths = self.execute()
        for changed in (paths[:-1], paths[1:] + paths[:1], paths[:-1] + paths[:1]):
            with self.assertRaises(ValueError), redirect_stdout(io.StringIO()):
                verify_reports(self.plan, changed)

    def test_nonzero_exit_aborts_even_with_a_passing_report(self):
        with self.assertRaisesRegex(RuntimeError, "VSTest exit 1"):
            self.execute("exit")

    def test_failure_diagnostics_at_the_process_boundary(self):
        marker = "synthetic-private-diagnostic-marker"
        output_marker = "synthetic-private-process-output"
        argument_marker = "synthetic-private-theory-argument"
        report_marker = "synthetic-private-report-content"
        theory_rows = [row for row in self.rows if row["FullyQualifiedName"] == THEORY]
        for argument, row in enumerate(theory_rows):
            row["DisplayName"] = f'{THEORY}(value: "{argument_marker}-{argument}")'
        for index in range(100):
            method = f"{THEORY}Extra{index}"
            self.rows.append(dict(Id=f"extra-{index}", FullyQualifiedName=method, DisplayName=method))
        plan = make_plan(self.rows)
        part = next(i for i, ids in enumerate(plan.parts) if theory_rows[0]["Id"] in ids)
        selected = [row for row in self.rows if row["Id"] in plan.parts[part]]
        outside = next(row for row in self.rows if row["Id"] in plan.parts[4])
        methods = sorted({row["FullyQualifiedName"] for row in selected})
        self.assertGreater(len(methods), 20)

        @contextmanager
        def cluster(_):
            yield marker

        for mode, expected in (
            ("mixed", f"Failed test methods: {THEORY}"),
            ("bounded", "Failed test methods: " + ", ".join(methods[:20]) + " (additional methods omitted)"),
            ("outside", "TRX contains unknown or out-of-part IDs"),
            ("unknown", "TRX contains unknown or out-of-part IDs"),
            ("missing", "TRX missing"),
            ("malformed", "TRX unreadable or malformed"),
            ("incomplete", "TRX incomplete or ambiguous"),
            ("duplicate", "TRX incomplete or ambiguous"),
            ("inconclusive", "TRX contains inconclusive outcomes"),
            ("bad-summary", "TRX incomplete or inconsistent"),
            ("missing-definitions", "TRX incomplete or inconsistent"),
            ("swapped-result-ids", "TRX incomplete or inconsistent"),
            ("swapped-result-links", "TRX incomplete or inconsistent"),
            ("swapped-entry-executions", "TRX incomplete or inconsistent"),
            ("duplicate-executions", "TRX incomplete or inconsistent"),
            ("invalid-execution", "TRX incomplete or inconsistent"),
            ("summary-passed", "TRX incomplete or inconsistent"),
            ("summary-incomplete", "TRX incomplete or inconsistent"),
            ("missing-execution", "TRX incomplete or inconsistent"),
            ("missing-method", "TRX incomplete or inconsistent"),
            ("wrong-method", "TRX incomplete or inconsistent"),
            ("wrong-definition-name", "TRX incomplete or inconsistent"),
            ("nested-result", "TRX incomplete or ambiguous"),
        ):
            with self.subTest(mode=mode):
                directory = self.root / mode

                def invoke(command, **kwargs):
                    kwargs["stdout"].write(output_marker.encode())
                    trx = directory / "auth.trx"
                    if mode == "malformed":
                        trx.write_text(f"<{marker}")
                    elif mode != "missing":
                        doc = report(selected)
                        failed = [row for row in doc.find("Results") if row.get("testId") in
                                  {item["Id"] for item in theory_rows[:2]}]
                        self.assertEqual(2, len(failed))
                        if mode == "bounded":
                            failed = list(doc.find("Results"))
                        for row in failed:
                            row.set("outcome", "Failed")
                            ET.SubElement(row, "ErrorInfo").text = report_marker
                        counters = doc.find("ResultSummary/Counters")
                        doc.find("ResultSummary").set("outcome", "Failed")
                        counters.set("passed", str(len(selected) - len(failed)))
                        counters.set("failed", str(len(failed)))
                        if mode == "outside":
                            failed[0].set("testId", outside["Id"])
                            failed[0].set("testName", outside["FullyQualifiedName"])
                        elif mode == "unknown":
                            failed[0].set("testId", marker)
                        elif mode == "incomplete":
                            doc.find("Results").remove(failed[0])
                        elif mode == "duplicate":
                            failed[0].set("testId", failed[1].get("testId"))
                        elif mode == "inconclusive":
                            failed[0].set("outcome", "NotExecuted")
                        elif mode == "bad-summary":
                            doc.remove(doc.find("ResultSummary"))
                        elif mode == "missing-definitions":
                            doc.remove(doc.find("TestDefinitions"))
                        elif mode in {"swapped-result-ids", "swapped-result-links"}:
                            passed = next(row for row in doc.find("Results")
                                          if row not in failed and not row.get("testName").startswith(THEORY + "("))
                            attributes = ("testId", "executionId") if mode == "swapped-result-links" else ("testId",)
                            for attribute in attributes:
                                first_id, second_id = failed[0].get(attribute), passed.get(attribute)
                                failed[0].set(attribute, second_id)
                                passed.set(attribute, first_id)
                        elif mode == "swapped-entry-executions":
                            first, second = doc.find("TestEntries")[:2]
                            first_id, second_id = first.get("executionId"), second.get("executionId")
                            first.set("executionId", second_id)
                            second.set("executionId", first_id)
                        elif mode in {"duplicate-executions", "invalid-execution"}:
                            first, second = doc.find("TestDefinitions")[:2]
                            execution = first.find("Execution").get("id") if mode == "duplicate-executions" else marker
                            second.find("Execution").set("id", execution)
                            for section in ("TestEntries", "Results"):
                                linked = next(row for row in doc.find(section) if row.get("testId") == second.get("id"))
                                linked.set("executionId", execution)
                        elif mode == "summary-passed":
                            doc.find("ResultSummary").set("outcome", "Passed")
                        elif mode == "summary-incomplete":
                            counters.set("notExecuted", "1")
                        elif mode == "missing-execution":
                            node = doc.find("TestDefinitions/UnitTest")
                            node.remove(node.find("Execution"))
                        elif mode == "missing-method":
                            node = doc.find("TestDefinitions/UnitTest")
                            node.remove(node.find("TestMethod"))
                        elif mode == "wrong-method":
                            doc.find("TestDefinitions/UnitTest/TestMethod").set("name", marker)
                        elif mode == "wrong-definition-name":
                            doc.find("TestDefinitions/UnitTest").set("name", marker)
                        elif mode == "nested-result":
                            ET.SubElement(failed[0], "UnitTestResult", attrib=failed[1].attrib)
                        ET.ElementTree(doc).write(trx, encoding="utf-8")
                    return subprocess.CompletedProcess(command, 17)

                with patch("auth_parts.auth_postgres", side_effect=cluster), \
                     patch("auth_parts.subprocess.run", side_effect=invoke), \
                     redirect_stdout(io.StringIO()) as output, \
                     self.assertRaises(RuntimeError) as raised:
                    _run_part(directory, plan, part, self.root)
                self.assertEqual(str(raised.exception), f"Auth part {part} failed (VSTest exit 17): {expected}")
                for private in (marker, output_marker, argument_marker, report_marker):
                    self.assertNotIn(private, output.getvalue() + str(raised.exception))
                self.assertIn(output_marker, (directory / "vstest.log").read_text())
                if mode == "mixed":
                    private_report = (directory / "auth.trx").read_text()
                    self.assertIn(argument_marker, private_report)
                    self.assertIn(report_marker, private_report)

        with patch("auth_parts.auth_postgres", side_effect=cluster), \
             patch("auth_parts.subprocess.run", return_value=subprocess.CompletedProcess([], 17)), \
             patch("auth_parts._failure_summary", side_effect=RuntimeError(marker)), \
             redirect_stdout(io.StringIO()) as output, self.assertRaises(RuntimeError) as raised:
            _run_part(self.root / "diagnostic-error", plan, part, self.root)
        self.assertEqual(str(raised.exception), f"Auth part {part} failed (VSTest exit 17): TRX diagnostics unavailable")
        self.assertNotIn(marker, output.getvalue() + str(raised.exception))

    def test_an_execution_cannot_be_used_in_two_parts(self):
        paths = self.execute()
        execution = ET.parse(paths[0]).find(".//{*}Execution").get("id")
        second = ET.parse(paths[1])
        second.find(".//{*}Execution").set("id", execution)
        for tag in ("UnitTestResult", "TestEntry"):
            second.find(f".//{{*}}{tag}").set("executionId", execution)
        second.write(paths[1], encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "share an execution ID"), redirect_stdout(io.StringIO()):
            verify_reports(self.plan, paths)

    def test_terminated_worker_blocks_an_otherwise_passing_run(self):
        with self.assertRaisesRegex(RuntimeError, "VSTest exit -15"):
            self.execute("terminated")

    def test_missing_case_prevents_a_successful_release_check(self):
        with self.assertRaises(ValueError):
            self.execute("missing")

    def test_bad_selection_or_missing_fixtures_never_run_the_ordinary_suite(self):
        with patch.dict(os.environ, {}, clear=True), patch("check_product_tests.run_suite") as run:
            for i, options in enumerate(({}, {"project": "Korat.Cli.Tests", "auth_postgres_bin": self.root},
                                         {"auth_postgres_bin": self.root})):
                with self.assertRaises(ValueError), redirect_stdout(io.StringIO()):
                    main(self.root / str(i), partition_auth=True, **options)
            run.assert_not_called()
