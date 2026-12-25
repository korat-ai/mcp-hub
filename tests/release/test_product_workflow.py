"""Exercise the reusable product test workflow with synthetic runner processes."""

import os
from pathlib import Path
import subprocess
import tempfile
import unittest

import yaml

from check_product_tests import AUTH_PROJECT, PERSISTENCE_PROJECT, SUITES


WORKFLOW = Path(__file__).resolve().parents[2] / ".github/workflows/product-tests.yml"
PRODUCT = yaml.safe_load(WORKFLOW.read_text())
JOBS = PRODUCT["jobs"]
PARTS = [0, 1, 2, 3, 4]
FINGERPRINT = "0123456789abcdef" * 4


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
            "GITHUB_OUTPUT": str(self.root / "outputs"),
            "GITHUB_SHA": "0123456789abcdef0123456789abcdef01234567",
            "GITHUB_RUN_ID": "42",
        }
        self.fake("dotnet", 'test "$*" = "--version"\necho "${SDK_VERSION:-10.0.100}"')
        self.fake("jq", 'test "$*" = "-er .sdk.version global.json"\necho 10.0.100')

    def fake(self, executable, script):
        path = self.bin / executable
        path.write_text("#!/bin/sh\nset -eu\n" + script + "\n")
        path.chmod(0o700)

    def step(self, job, name):
        return next(step for step in JOBS[job]["steps"] if step["name"] == name)

    def run_script(self, script, **env):
        return subprocess.run(
            ["/bin/bash", "-c", script],
            cwd=self.root, env={**self.env, **env}, capture_output=True, text=True,
        )

    def test_same_reviewed_source_and_least_privilege_in_every_test_job(self):
        self.assertEqual(PRODUCT.get("on", PRODUCT.get(True)), {"workflow_call": None})
        self.assertEqual(PRODUCT["permissions"], {"contents": "read"})
        self.assertEqual(set(JOBS), {"auth", "other_projects", "frontend", "aggregate"})

        for name, job in JOBS.items():
            with self.subTest(job=name):
                self.assertEqual(job["runs-on"], "ubuntu-24.04")
                self.assertLessEqual(job["timeout-minutes"], 50)
                self.assertFalse(job.get("continue-on-error"))
                self.assertEqual(job.get("permissions", PRODUCT["permissions"]), {"contents": "read"})
                if name != "aggregate":
                    self.assertNotIn("needs", job)
                    self.assertNotIn("if", job)

                for step in job["steps"]:
                    self.assertNotIn("if", step)
                    self.assertFalse(step.get("continue-on-error"))
                    if "uses" in step:
                        self.assertRegex(step["uses"], r"^actions/(?:checkout|setup-dotnet|setup-node)@[a-f0-9]{40}$")
                    self.assertNotIn("secrets.", repr(step))
                    self.assertNotIn("--skip", step.get("run", ""))

                if name != "aggregate":
                    checkout = next(s for s in job["steps"] if s.get("uses", "").startswith("actions/checkout@"))
                    self.assertEqual(checkout["with"], {"ref": "${{ github.sha }}", "persist-credentials": False})
                if name in ("auth", "other_projects"):
                    sdk = next(s for s in job["steps"] if s.get("uses", "").startswith("actions/setup-dotnet@"))
                    self.assertEqual(sdk["with"], {"global-json-file": "global.json"})

        for caller in ("test-http-consumer.yml", "publish-image.yml"):
            with self.subTest(caller=caller):
                workflow = yaml.safe_load(WORKFLOW.with_name(caller).read_text())
                call = workflow["jobs"]["product_tests"]
                self.assertEqual(call["uses"], "./.github/workflows/product-tests.yml")
                self.assertNotIn("secrets", call)
                self.assertNotIn("with", call)
                self.assertFalse(call.get("continue-on-error"))
                self.assertNotIn("if", call)

    def test_auth_parts_have_five_distinct_matrix_outputs_and_validate_sdk(self):
        auth = JOBS["auth"]
        self.assertEqual(auth["strategy"], {"fail-fast": False, "matrix": {"part": PARTS}})
        self.assertEqual(auth["outputs"], {
            f"part_{part}": "${{ steps.check.outputs.part_" + str(part) + " }}" for part in PARTS
        })
        step = self.step("auth", "Test Auth part")
        self.assertEqual(step["id"], "check")
        self.fake("python3", '''
printf '%s\\n' "$@" > "$RUNNER_TEMP/calls"
exit "${CHECK_EXIT:-0}"
''')
        for part in PARTS:
            script = step["run"].replace("${{ matrix.part }}", str(part))
            for status in (0, 7):
                with self.subTest(part=part, checker_exit=status):
                    result = self.run_script(script, CHECK_EXIT=str(status))
                    self.assertEqual(result.returncode, status, result.stderr)
                    self.assertEqual((self.root / "calls").read_text().splitlines(), [
                        "tests/release/auth_parts.py", str(self.root / "auth-results"),
                        "--part", str(part), "--auth-postgres-bin", "/usr/lib/postgresql/16/bin",
                    ])
            (self.root / "calls").unlink()
            result = self.run_script(script, SDK_VERSION="10.0.200")
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse((self.root / "calls").exists())

    def test_aggregate_requires_every_part_and_successful_dependency(self):
        aggregate = JOBS["aggregate"]
        self.assertEqual(set(aggregate["needs"]), {"auth", "other_projects", "frontend"})
        self.assertEqual(aggregate["if"], "always()")
        step, = aggregate["steps"]
        self.assertNotIn("uses", step)
        dependencies = {
            "AUTH_RESULT": "auth", "OTHER_PROJECTS_RESULT": "other_projects", "FRONTEND_RESULT": "frontend",
        }
        expected_env = {
            var: "${{ needs." + job + ".result }}" for var, job in dependencies.items()
        }
        expected_env.update({
            f"PART_{part}": "${{ needs.auth.outputs.part_" + str(part) + " }}" for part in PARTS
        })
        self.assertEqual(step["env"], {**expected_env, "LC_ALL": "C"})

        # Model the output transport: distinct keys are combined from all jobs.
        outputs = {f"PART_{part}": FINGERPRINT for part in PARTS}
        status = dict.fromkeys(dependencies, "success")
        success = {**outputs, **status, "LC_ALL": "C"}
        result = self.run_script(step["run"], **success)
        self.assertEqual(result.returncode, 0, result.stderr)

        for index in PARTS:
            key = f"PART_{index}"
            other_key = f"PART_{(index + 1) % len(PARTS)}"
            for description, modified in (
                ("missing environment", {name: value for name, value in success.items() if name != key}),
                ("missing output", {**success, key: ""}),
                ("duplicate other part", {**success, key: "", other_key: FINGERPRINT}),
                ("different plan", {**success, key: "f" * 64}),
                ("too short", {**success, key: "a" * 63}),
                ("too long", {**success, key: "a" * 65}),
                ("uppercase", {**success, key: "A" * 64}),
                ("newline", {**success, key: FINGERPRINT + "\n"}),
                ("nonhex", {**success, key: "g" * 64}),
            ):
                with self.subTest(part=index, case=description):
                    result = self.run_script(step["run"], **modified)
                    self.assertNotEqual(result.returncode, 0, result.stdout)
        for key in dependencies:
            for value in ("failure", "cancelled", "skipped", ""):
                with self.subTest(dependency=key, status=value):
                    self.assertNotEqual(self.run_script(step["run"], **{**success, key: value}).returncode, 0)

        # All five malformed but identical values must still be rejected.
        self.assertNotEqual(self.run_script(step["run"], **status, **dict.fromkeys(outputs, " ")).returncode, 0)

    def test_other_projects_cover_all_non_auth_suites_and_propagate_each_failure(self):
        step = self.step("other_projects", "Test product projects")
        self.fake("python3", '''
test "$1" = tests/release/check_product_tests.py
test "$2" = "$RUNNER_TEMP/$4"
test "$3" = --project
shift 3
printf '%s\\n' "$*" >> "$RUNNER_TEMP/calls"
if [ "$1" = "${FAILED_PROJECT:-}" ]; then exit 9; fi
''')
        projects = [project for project in SUITES if project != AUTH_PROJECT]
        expected = [
            project + (" --persistence-postgres-bin /usr/lib/postgresql/16/bin" if project == PERSISTENCE_PROJECT else "")
            for project in projects
        ]
        for index, failed in enumerate([*projects, ""]):
            with self.subTest(failed=failed):
                (self.root / "calls").unlink(missing_ok=True)
                result = self.run_script(step["run"], FAILED_PROJECT=failed)
                self.assertEqual(result.returncode, 9 if failed else 0, result.stderr)
                self.assertEqual((self.root / "calls").read_text().splitlines(), expected[:index + 1])

        (self.root / "calls").unlink()
        self.assertNotEqual(self.run_script(step["run"], SDK_VERSION="10.0.200").returncode, 0)
        self.assertFalse((self.root / "calls").exists())

    def test_frontend_runs_existing_build_and_tests_and_propagates_failures(self):
        node = next(s for s in JOBS["frontend"]["steps"] if s.get("uses", "").startswith("actions/setup-node@"))
        self.assertEqual(node["with"], {"node-version": "24", "package-manager-cache": False})
        step = self.step("frontend", "Test frontend")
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
