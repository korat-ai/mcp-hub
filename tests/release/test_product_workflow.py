"""Exercise the product test job's shell steps and release workflow contract."""

import os
from pathlib import Path
import subprocess
import tempfile
import unittest

import yaml


WORKFLOWS = Path(__file__).resolve().parents[2] / ".github/workflows"
RELEASE = yaml.safe_load((WORKFLOWS / "publish-image.yml").read_text())
JOBS = RELEASE["jobs"]
PRODUCT = JOBS["product_tests"]


class ProductWorkflowTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.bin = self.root / "bin"
        self.bin.mkdir()
        self.env = {
            "PATH": f"{self.bin}{os.pathsep}{os.environ['PATH']}",
            "RUNNER_TEMP": str(self.root),
        }

    def fake(self, executable, script):
        path = self.bin / executable
        path.write_text("#!/bin/sh\nset -eu\n" + script + "\n")
        path.chmod(0o700)

    def step(self, name):
        return next(step for step in PRODUCT["steps"] if step["name"] == name)

    def run_script(self, script, **env):
        return subprocess.run(
            ["/bin/bash", "-c", script],
            cwd=self.root, env={**self.env, **env}, capture_output=True, text=True,
        )

    def test_release_job_contract(self):
        # The deployment verifier requires these four actual job names.
        self.assertEqual(set(JOBS), {"guard", "product_tests", "build", "publish"})
        for name, job in JOBS.items():
            with self.subTest(job=name):
                for field in ("name", "strategy", "uses"):
                    self.assertNotIn(field, job)
                self.assertFalse(job.get("continue-on-error"))
        self.assertEqual(PRODUCT["runs-on"], "ubuntu-24.04")
        self.assertEqual(PRODUCT["timeout-minutes"], 50)
        self.assertEqual(PRODUCT["permissions"], {"contents": "read"})
        self.assertEqual(PRODUCT["needs"], "guard")
        self.assertNotIn("if", PRODUCT)

        self.assertEqual([step["name"] for step in PRODUCT["steps"]], [
            "Check out reviewed source", "Install reviewed .NET SDK", "Install Node 24",
            "Prepare the test broker", "Test sharing, catalog and persistence", "Test frontend",
        ])
        for step in PRODUCT["steps"]:
            self.assertNotIn("if", step)
            self.assertFalse(step.get("continue-on-error"))
            if "uses" in step:
                self.assertRegex(step["uses"], r"^actions/(?:checkout|setup-dotnet|setup-node)@[a-f0-9]{40}$")
            self.assertNotIn("secrets.", repr(step))
            self.assertNotIn("--skip", step.get("run", ""))
        self.assertEqual(self.step("Check out reviewed source")["with"], {
            "ref": "${{ github.sha }}", "persist-credentials": False,
        })
        self.assertEqual(self.step("Install reviewed .NET SDK")["with"], {"global-json-file": "global.json"})
        self.assertEqual(self.step("Install Node 24")["with"], {"node-version": "24", "package-manager-cache": False})

    def test_product_checker_validates_sdk_and_propagates_failure(self):
        step = self.step("Test sharing, catalog and persistence")
        self.fake("dotnet", 'test "$*" = "--version"\necho "${SDK_VERSION:-10.0.100}"')
        self.fake("jq", 'test "$*" = "-er .sdk.version global.json"\necho 10.0.100')
        self.fake("python3", '''
printf '%s\\n' "$@" > "$RUNNER_TEMP/calls"
exit "${CHECK_EXIT:-0}"
''')
        for status in (0, 7):
            with self.subTest(checker_exit=status):
                result = self.run_script(step["run"], CHECK_EXIT=str(status))
                self.assertEqual(result.returncode, status, result.stderr)
                self.assertEqual((self.root / "calls").read_text().splitlines(), [
                    "tests/release/check_product_tests.py", str(self.root / "product-results"),
                    "--partition-auth", "--auth-postgres-bin", "/usr/lib/postgresql/16/bin",
                    "--persistence-postgres-bin", "/usr/lib/postgresql/16/bin",
                ])
        (self.root / "calls").unlink()
        self.assertNotEqual(self.run_script(step["run"], SDK_VERSION="10.0.200").returncode, 0)
        self.assertFalse((self.root / "calls").exists())

    def test_frontend_runs_existing_build_and_tests_and_propagates_failures(self):
        step = self.step("Test frontend")
        self.assertEqual(step["working-directory"], "apps/Korat.App")
        self.fake("npm", '''
printf '%s\\n' "$*" >> "$RUNNER_TEMP/calls"
if [ "$*" = "${FAILED_COMMAND:-}" ]; then exit 9; fi
''')
        expected = ["ci", "run build", "test -- --maxWorkers 4 --passWithNoTests=false"]
        for index, failed in enumerate([*expected, ""]):
            with self.subTest(failed=failed):
                (self.root / "calls").unlink(missing_ok=True)
                result = self.run_script(step["run"], FAILED_COMMAND=failed)
                self.assertEqual(result.returncode, 9 if failed else 0, result.stderr)
                self.assertEqual((self.root / "calls").read_text().splitlines(), expected[:index + 1])
                self.assertIn("Starting frontend", result.stdout)
                self.assertRegex(result.stdout, r"Finished frontend in [0-9]+s")


if __name__ == "__main__":
    unittest.main()
