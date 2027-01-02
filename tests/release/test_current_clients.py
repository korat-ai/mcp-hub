"""Keep the CLI and publisher SDK workflows on the pull request source."""

from pathlib import Path
import unittest

import yaml


WORKFLOWS = Path(__file__).resolve().parents[2] / ".github/workflows"


class CurrentClientWorkflowTests(unittest.TestCase):
    def current_steps(self, workflow):
        jobs = yaml.safe_load((WORKFLOWS / workflow).read_text())["jobs"]
        for name, job in jobs.items():
            with self.subTest(job=name):
                steps = job["steps"]
                checkouts = [
                    step for step in steps
                    if step.get("uses", "").startswith("actions/checkout@")
                ]
                self.assertEqual(len(checkouts), 1)
                self.assertEqual(checkouts[0].get("with"), {"persist-credentials": False})
                setup = [
                    step for step in steps
                    if step.get("uses", "").startswith("actions/setup-dotnet@")
                ]
                self.assertEqual(len(setup), 1)
                self.assertEqual(setup[0]["with"], {"global-json-file": "global.json"})
                self.assertNotIn("if", job)
                self.assertFalse(job.get("continue-on-error"))
                for step in steps:
                    self.assertFalse(step.get("continue-on-error"))
                    self.assertIn(step.get("if"), (None, "${{ !cancelled() }}"))
        return [step for job in jobs.values() for step in job["steps"]]

    def test_current_cli_checks(self):
        steps = self.current_steps("test-versions.yml")
        commands = [step["run"].strip() for step in steps if "run" in step]
        self.assertCountEqual(commands, [
            "dotnet build apps/Korat.Cloud\ndotnet build apps/Korat.Cli",
            "python3 -m unittest discover -s tests/versions",
            "python3 tests/versions/check_versions.py .",
            "python3 tests/versions/check_restart.py .",
            "python3 tests/versions/check_network.py .",
            "python3 tests/versions/check_service_and_up.py .",
        ])

    def test_current_publisher_package_consumer(self):
        steps = self.current_steps("test-dotnet-publisher-sdk.yml")
        commands = [step["run"].strip() for step in steps if "run" in step]
        self.assertEqual(commands, ["python3 -IB sdks/dotnet/conformance/check.py"])


if __name__ == "__main__":
    unittest.main()
