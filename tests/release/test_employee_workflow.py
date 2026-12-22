"""Verify the employee-workflow gate in PR and release jobs with synthetic commands."""

from pathlib import Path
import os
import re
import subprocess
import tempfile
import unittest

import yaml

from check_product_tests import AUTH_PROJECT, SUITES


WORKFLOWS = Path(__file__).resolve().parents[2] / ".github/workflows"
PR = yaml.safe_load((WORKFLOWS / "test-http-consumer.yml").read_text())
RELEASE = yaml.safe_load((WORKFLOWS / "publish-image.yml").read_text())
INTEGRATION_PROJECT = "Korat.Cloud.IntegrationTests"


class EmployeeWorkflowTests(unittest.TestCase):
    def test_employee_suites_are_part_of_the_product_checks(self):
        self.assertTrue({"OrganizationWorkProfileTests", "UserProvisioningTests"} <= set(SUITES[AUTH_PROJECT]))
        self.assertIn("SpaceMcpOAuth.KoratAuthorizeConsentPageTests", SUITES[INTEGRATION_PROJECT])

    def test_employee_inputs_trigger_the_pr_workflow(self):
        # PyYAML interprets YAML 1.1's `on` as a boolean.
        paths = (PR.get("on") or PR[True])["pull_request"]["paths"]
        patterns = [re.escape(path).replace(r"\*\*", ".*").replace(r"\*", "[^/]*") for path in paths]
        for path in (
            "apps/Korat.Cloud/Web/Auth/BrowserSignInRegistration.cs",
            "apps/Korat.Cloud/Web/Auth/CanonicalSigninHandler.cs",
            "apps/Korat.Cloud/Web/Auth/OrganizationSsoProof.cs",
            "apps/Korat.Cloud/Web/Auth/Services/AccountLabel.cs",
            "apps/Korat.Cloud/Web/Auth/Services/UserProvisioningService.cs",
            "apps/Korat.Cloud/Web/Auth/Endpoints/SigninInitiationEndpoints.cs",
            "apps/Korat.Cloud/Web/Auth/Security/IsSafeReturnUrl.cs",
            "apps/Korat.Cloud/Web/Oauth/KoratAuthorizeEndpoints.cs",
            "apps/Korat.Cloud/Web/Oauth/ConsentDocument.cs",
            "apps/Korat.Cloud/Web/Oauth/OwnerConsentFields.cs",
            "apps/Korat.Cloud/Web/WebLanguage.cs",
            "apps/Korat.Cloud/Web/Endpoints.cs",
            "apps/Korat.Cloud/Program.cs",
            "apps/Korat.Cloud/Korat.Cloud.csproj",
            "src/Korat.Domain/DisplayNameRules.cs",
            "src/Korat.Persistence/EfOrganizationSharing.cs",
            "tests/Korat.Auth.Tests/OrganizationWorkProfileTests.cs",
            "tests/Korat.Auth.Tests/OrganizationSsoHost.cs",
            "tests/Korat.Auth.Tests/UserProvisioningTests.cs",
            "tests/Korat.Cloud.IntegrationTests/Infrastructure/KoratTestHost.cs",
            "tests/Korat.Cloud.IntegrationTests/SpaceMcpOAuth/KoratAuthorizeConsentPageTests.cs",
            "tests/Korat.Cloud.IntegrationTests/Korat.Cloud.IntegrationTests.csproj",
            "tests/release/check_product_tests.py",
            "tests/release/test_employee_reports.py",
            "tests/release/test_employee_workflow.py",
        ):
            with self.subTest(path=path):
                self.assertTrue(any(re.fullmatch(pattern, path) for pattern in patterns))

    def test_pr_and_release_steps_run_the_checker_and_propagate_failure(self):
        pr_job = PR["jobs"]["http_consumer"]
        release_job = RELEASE["jobs"]["product_tests"]
        publish = RELEASE["jobs"]["publish"]
        self.assertIn("product_tests", publish["needs"])
        self.assertNotRegex(publish.get("if", ""), r"\b(?:always|failure|cancelled)\s*\(")
        self.assertEqual(PR["permissions"], {"contents": "read"})
        self.assertEqual(pr_job["timeout-minutes"], release_job["timeout-minutes"])

        for job, name, result_directory, arguments in (
            (pr_job, "Test HTTP consumer and Auth", "http-consumer-results", [
                "--project", AUTH_PROJECT, "--auth-postgres-bin", "/usr/lib/postgresql/16/bin",
            ]),
            (pr_job, "Test owner authorization consent", "authorization-consent-results", [
                "--project", INTEGRATION_PROJECT,
            ]),
            (release_job, "Test sharing, catalog and persistence", "product-results", [
                "--auth-postgres-bin", "/usr/lib/postgresql/16/bin",
                "--persistence-postgres-bin", "/usr/lib/postgresql/16/bin",
            ]),
        ):
            step = next(step for step in job["steps"] if step.get("name") == name)
            self.assertNotIn("if", job)
            self.assertFalse(job.get("continue-on-error"))
            self.assertFalse(step.get("continue-on-error"))
            self.assertNotIn("if", step)
            if result_directory == "authorization-consent-results":
                self.assertNotIn("env", step)

            for exit_code in (0, 7):
                with self.subTest(step=name, checker_exit=exit_code), tempfile.TemporaryDirectory() as temporary:
                    root = Path(temporary)
                    for command, script in {
                        "dotnet": 'test "$*" = "--version" && printf "10.0.100\\n"',
                        "jq": 'test "$*" = "-er .sdk.version global.json" && printf "10.0.100\\n"',
                        "python3": 'printf "%s\\n" "$@" >> "$RUNNER_TEMP/calls"\nexit "$CHECK_EXIT"',
                    }.items():
                        executable = root / command
                        executable.write_text("#!/bin/sh\n" + script + "\n")
                        executable.chmod(0o700)
                    result = subprocess.run(["/bin/bash", "-c", step["run"]], cwd=root, env={
                        "PATH": os.fspath(root), "RUNNER_TEMP": os.fspath(root), "CHECK_EXIT": str(exit_code),
                    }, capture_output=True, text=True)
                    self.assertEqual(result.returncode, exit_code, result.stderr)
                    self.assertEqual((root / "calls").read_text().splitlines(), [
                        "tests/release/check_product_tests.py", str(root / result_directory), *arguments,
                    ])


if __name__ == "__main__":
    unittest.main()
