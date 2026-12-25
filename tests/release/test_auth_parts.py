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

from auth_parts import PROJECT, verify_reports
from auth_plan import make_plan
from check_product_tests import AUTH_PROJECT, SUITES, main
from test_auth_plan import discovery, report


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
