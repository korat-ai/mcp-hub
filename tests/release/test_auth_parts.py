"""Exercise the real Auth entry point up to the .NET process boundary."""
from contextlib import nullcontext, redirect_stdout
from dataclasses import replace
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

from auth_parts import PROJECT, fingerprint, run_part
from auth_plan import make_plan
from test_auth_plan import discovery, report


class AuthRunnerTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.rows = discovery()
        self.plan = make_plan(self.rows)
        self.output = self.root / "outputs"
        self.context = ("a" * 40, "42", "1")
        self.env = {
            "GITHUB_ACTIONS": "true", "GITHUB_SHA": self.context[0],
            "GITHUB_RUN_ID": self.context[1], "GITHUB_RUN_ATTEMPT": self.context[2],
            "GITHUB_OUTPUT": str(self.output), "KORAT_TEST_POSTGRES_SOCKET": "unrelated",
        }

    def test_fingerprint_binds_assignment_cases_and_attempt_independently_of_order(self):
        key = fingerprint(self.plan, *self.context)
        self.assertEqual(key, fingerprint(make_plan(self.rows[::-1]), *self.context))
        for i in range(len(self.context)):
            context = list(self.context)
            context[i] += "1"
            self.assertNotEqual(key, fingerprint(self.plan, *context))
        swapped = replace(self.plan, parts=self.plan.parts[::-1])
        self.assertNotEqual(key, fingerprint(swapped, *self.context))
        test = next(iter(self.plan.cases))
        changed = replace(self.plan, cases={**self.plan.cases, test: ("changed", "changed")})
        self.assertNotEqual(key, fingerprint(changed, *self.context))

    def execute(self, part, failure=None):
        directory = self.root / f"part-{part}"
        calls = []
        expected = [row for row in self.rows if row["Id"] in self.plan.parts[part]]

        def invoke(command, **kwargs):
            calls.append(command[1])
            if command[1] == "run":
                self.assertEqual(command[-2], self.root / "target.dll")
                command[-1].write_text(json.dumps(self.rows))
            elif command[1] == "test":
                self.assertEqual(command[2], PROJECT)
                self.assertIn("--no-build", command)
                self.assertEqual(command[command.index("--filter") + 1], self.plan.test_filter(part))
                self.assertEqual(kwargs["env"]["KORAT_TEST_POSTGRES"], "temporary")
                self.assertNotIn("KORAT_TEST_POSTGRES_SOCKET", kwargs["env"])
                kwargs["stdout"].write(b"test-arguments-must-stay-private")
                doc = report(expected[:-1] if failure == "missing" else expected)
                for entry in doc.find("Results"):
                    entry.set("duration", "00:00:00.1")
                ET.ElementTree(doc).write(directory / "auth.trx", encoding="utf-8")
                return subprocess.CompletedProcess(command, 1 if failure == "exit" else 0)

        props = {"Properties": {"TargetPath": str(self.root / "target.dll"), "MSBuildToolsPath": str(self.root)}}
        with patch.dict(os.environ, self.env, clear=True), \
             patch("auth_parts.auth_postgres", return_value=nullcontext("temporary")), \
             patch("auth_parts.subprocess.check_output", return_value=json.dumps(props)), \
             patch("auth_parts.subprocess.run", side_effect=invoke), redirect_stdout(io.StringIO()) as log:
            run_part(directory, part, self.root)
        self.assertEqual(calls, ["build", "run", "test"])
        self.assertNotIn("test-arguments-must-stay-private", log.getvalue())

    def test_each_worker_exports_only_its_own_key_after_verification(self):
        for part in range(5):
            self.execute(part)
        key = fingerprint(self.plan, *self.context)
        self.assertEqual(self.output.read_text().splitlines(), [f"part_{p}={key}" for p in range(5)])

    def test_no_output_when_vstest_fails_or_a_passing_report_is_incomplete(self):
        with self.assertRaises(RuntimeError):
            self.execute(0, failure="exit")
        with self.assertRaises(ValueError):
            self.execute(4, failure="missing")
        self.assertFalse(self.output.exists())
