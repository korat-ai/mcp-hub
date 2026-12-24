"""Verify the employee-workflow gate in PR and release jobs with synthetic commands."""

from pathlib import Path
import os
import re
import shlex
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import yaml

from check_product_tests import AUTH_PROJECT, INTEGRATION_PROJECT, PRODUCT_CASES, SUITES, main


ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github/workflows"
PR = yaml.safe_load((WORKFLOWS / "test-http-consumer.yml").read_text())
RELEASE = yaml.safe_load((WORKFLOWS / "publish-image.yml").read_text())
INTEGRATION_SUITES = {
    "SpaceMcpOAuth.KoratAuthorizeConsentPageTests",
    "Auth.GitHubSigninFlowTests",
    "Auth.PendingLinkConfirmTests",
    "SpaceOverviewTests",
}


class EmployeeWorkflowTests(unittest.TestCase):
    def test_employee_suites_are_part_of_the_product_checks(self):
        self.assertTrue({"OrganizationWorkProfileTests", "UserProvisioningTests"} <= set(SUITES[AUTH_PROJECT]))
        self.assertLessEqual(INTEGRATION_SUITES, set(SUITES[INTEGRATION_PROJECT]))

    def test_pr_and_release_checker_select_and_require_all_integration_login_suites(self):
        required = {f"{INTEGRATION_PROJECT}.{suite}" for suite in SUITES[INTEGRATION_PROJECT]}
        for project in (INTEGRATION_PROJECT, None):
            with self.subTest(project=project), tempfile.TemporaryDirectory() as temporary:
                directory = Path(temporary) / "results"
                with patch("check_product_tests.subprocess.run") as run, patch("check_product_tests.check_trx") as check:
                    main(directory, project=project)
                commands = [call.args[0] for call in run.call_args_list
                            if call.args[0][2] == f"tests/{INTEGRATION_PROJECT}/{INTEGRATION_PROJECT}.csproj"]
                self.assertEqual(len(commands), 1)
                self.assertEqual(set(commands[0][4].split("|")), {f"FullyQualifiedName~{suite}." for suite in required})
                check.assert_any_call(directory / f"{INTEGRATION_PROJECT}.trx", required,
                                      required_cases=PRODUCT_CASES)

    def test_employee_inputs_trigger_the_pr_workflow(self):
        # PyYAML interprets YAML 1.1's `on` as a boolean.
        paths = (PR.get("on") or PR[True])["pull_request"]["paths"]
        patterns = [
            (not path.startswith("!"), re.escape(path.removeprefix("!")).replace(r"\*\*", ".*").replace(r"\*", "[^/]*"))
            for path in paths
        ]
        inputs = {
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
            "apps/Korat.Cloud/Web/Spaces/MemberEntryPilot.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Activation.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Requests.cs",
            "apps/Korat.Cloud/Web/Oauth/MemberConsentWorkflow.Activation.cs",
            "apps/Korat.Cloud/Program.cs",
            "apps/Korat.Cloud/Korat.Cloud.csproj",
            "apps/Korat.Cloud/Gateways/Admission/ISessionAdmission.cs",
            "apps/Korat.Cloud/Gateways/Admission/SessionAdmission.cs",
            "apps/Korat.Cloud/Observability/SentryScrub.cs",
            "src/Korat.GrainInterfaces/IGrains.cs",
            "src/Korat.GrainInterfaces/Korat.GrainInterfaces.csproj",
            "src/Korat.Grains/Korat.Grains.csproj",
            "src/Korat.Grains/SessionGrain.cs",
            "src/Korat.Grains/SpaceGrain.cs",
            "src/Korat.Grains/McpServerGrain.cs",
            "src/Korat.Grains/NodeGrain.cs",
            "src/Korat.Mcp/NewProtocol.cs",
            "src/Korat.Domain/DisplayNameRules.cs",
            "src/Korat.Domain/ISessionStateStore.cs",
            "src/Korat.Domain/IMetadataRepository.cs",
            "src/Korat.Domain/NodePresenceRules.cs",
            "src/Korat.Domain/Entities/Entities.cs",
            "src/Korat.Domain/Ids.cs",
            "src/Korat.Domain/States.cs",
            "src/Korat.Persistence/EfOrganizationSharing.cs",
            "src/Korat.Persistence/EntityMapping.cs",
            "tests/Korat.Auth.Tests/OrganizationWorkProfileTests.cs",
            "tests/Korat.Auth.Tests/OrganizationSsoHost.cs",
            "tests/Korat.Auth.Tests/UserProvisioningTests.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.MemberPilot.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.MemberPilotRead.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedRemoval.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedRemovalAccounts.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedRemovalCluster.cs",
            "tests/Korat.Cloud.IntegrationTests/Infrastructure/KoratTestHost.cs",
            "tests/Korat.Cloud.IntegrationTests/SpaceMcpOAuth/KoratAuthorizeConsentPageTests.cs",
            "tests/Korat.Cloud.IntegrationTests/Auth/GitHubSigninFlowTests.cs",
            "tests/Korat.Cloud.IntegrationTests/Auth/PendingLinkConfirmTests.cs",
            "tests/Korat.Cloud.IntegrationTests/SpaceOverviewTests.cs",
            "tests/Korat.Cloud.IntegrationTests/Korat.Cloud.IntegrationTests.csproj",
            "tests/release/check_product_tests.py",
            "tests/release/test_employee_reports.py",
            "tests/release/test_employee_workflow.py",
            "tests/release/test_publish_image.py",
            "tests/release/prepare-test-nats.sh",
            ".github/workflows/publish-image.yml",
            # Neighbouring files must also trigger the gate when added.
            "apps/Korat.Cloud/Web/Spaces/NewEndpoint.cs",
            "apps/Korat.Cloud/Web/Spaces/Services/NewService.cs",
            "apps/Korat.Cloud/Observability/MemberTelemetry.cs",
            "apps/Korat.Cloud/Gateways/SessionRoutingTable.New.cs",
            "src/Korat.Grains/SessionGrain.New.cs",
            "src/Korat.Grains/SpaceGrain.New.cs",
            "src/Korat.Grains/McpServerGrain.New.cs",
            "src/Korat.Grains/NodeGrain.New.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberNewService.cs",
            "apps/Korat.Cloud/Maintenance/MemberNewService.cs",
            "src/Korat.Domain/IMemberNewAuthority.cs",
            "src/Korat.Persistence/EfOrganizationDirectory.New.cs",
            "src/Korat.Persistence/OrganizationNewRecords.cs",
            "src/Korat.Persistence/SharingNewContracts.cs",
            "src/Korat.Persistence/MemberNewRecord.cs",
            "src/Korat.Persistence/PublicationNewRecord.cs",
            "src/Korat.Persistence/IMemberNewAuthority.cs",
            "src/Korat.Persistence/RecipientAssignmentNewRecord.cs",
            "tests/release/test_new_gate.py",
            "apps/Korat.Cloud/Web/Auth/Services/NewService.cs",
            "apps/Korat.Cloud/Web/Oauth/NewConsentPage.cs",
            "apps/Korat.Cloud/Web/Security/NewGuard.cs",
            "apps/Korat.Cloud/Web/Mcp/Space/NewEndpoint.cs",
            "apps/Korat.Cloud/appsettings.NewEnvironment.json",
            "src/Korat.Domain/Auth/NewIdentity.cs",
            "src/Korat.Domain/Organizations/NewRecord.cs",
            "src/Korat.Persistence/Migrations/NewMigration.cs",
            "tests/Korat.Auth.Tests/NewEmployeeTests.cs",
            "tests/Korat.Cloud.IntegrationTests/Auth/NewSigninTests.cs",
            "tests/Korat.Persistence.Tests/NewEmployeeTests.cs",
        }
        for family in (
            "apps/Korat.Cloud/Web/Auth/**/*.cs",
            "apps/Korat.Cloud/Web/Oauth/**/*.cs",
            "apps/Korat.Cloud/Web/Security/**/*.cs",
            "apps/Korat.Cloud/Web/Mcp/Space/**/*.cs",
            "apps/Korat.Cloud/Web/Spaces/**/*.cs",
            "apps/Korat.Cloud/Observability/*Telemetry*.cs",
            "apps/Korat.Cloud/Gateways/SessionRoutingTable*.cs",
            "apps/Korat.Cloud/Mcp/Space/**/*.cs",
            "apps/Korat.Cloud/Maintenance/Member*.cs",
            "src/Korat.Domain/Auth/**/*.cs",
            "src/Korat.Domain/Organizations/**/*.cs",
            "src/Korat.Grains/SessionGrain*.cs",
            "src/Korat.Grains/SpaceGrain*.cs",
            "src/Korat.Grains/McpServerGrain*.cs",
            "src/Korat.Grains/NodeGrain*.cs",
            "src/Korat.Mcp/**/*.cs",
            "src/Korat.Domain/IMember*.cs",
            "src/Korat.Persistence/EfOrganizationDirectory*.cs",
            "src/Korat.Persistence/Organization*.cs",
            "src/Korat.Persistence/Sharing*.cs",
            "src/Korat.Persistence/Member*.cs",
            "src/Korat.Persistence/Publication*.cs",
            "src/Korat.Persistence/IMember*.cs",
            "src/Korat.Persistence/RecipientAssignment*.cs",
        ):
            current = {path.relative_to(ROOT).as_posix() for path in ROOT.glob(family)}
            self.assertTrue(current, family)
            inputs.update(current)
        for path in sorted(inputs):
            with self.subTest(path=path):
                matches = [include for include, pattern in patterns if re.fullmatch(pattern, path)]
                self.assertTrue(matches and matches[-1], path)

    def test_pr_runs_all_release_validation_suites_and_propagates_failure(self):
        job = PR["jobs"]["http_consumer"]
        steps = job["steps"]
        step = next(step for step in steps if step.get("name") == "Test release report validation")
        self.assertNotIn("if", step)
        self.assertFalse(step.get("continue-on-error"))

        suites = ("test_employee_reports", "test_employee_workflow", "test_publish_image")
        for failing in (None, *suites):
            with self.subTest(failing=failing), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                release = root / "tests/release"
                release.mkdir(parents=True)
                # Invoke the same interpreter as this test, with its installed PyYAML.
                python = root / "release-tests-venv/bin/python"
                python.parent.mkdir(parents=True)
                python.write_text(f"#!/bin/sh\nexec {shlex.quote(sys.executable)} \"$@\"\n")
                python.chmod(0o700)
                for suite in suites:
                    (release / f"{suite}.py").write_text(f'''\
import unittest
from pathlib import Path
import yaml

class Fixture(unittest.TestCase):
    def test_gate(self):
        Path("{suite}.ran").touch()
        self.assertNotEqual({suite!r}, {failing!r})

if __name__ == "__main__":
    unittest.main()
''')
                result = subprocess.run(["/bin/bash", "-eu", "-c", step["run"]], cwd=root, env={
                    **os.environ, "RUNNER_TEMP": os.fspath(root),
                }, capture_output=True, text=True)
                if failing is None:
                    self.assertEqual(result.returncode, 0, result.stderr)
                else:
                    self.assertNotEqual(result.returncode, 0, result.stderr)
                self.assertCountEqual([path.stem for path in root.glob("*.ran")], suites)

    def test_pr_prepares_release_test_environment_before_validation(self):
        steps = PR["jobs"]["http_consumer"]["steps"]
        prepare = next(step for step in steps if step.get("name") == "Prepare release test environment")
        validation = next(step for step in steps if step.get("name") == "Test release report validation")
        self.assertLess(steps.index(prepare), steps.index(validation))
        self.assertNotIn("if", prepare)
        self.assertFalse(prepare.get("continue-on-error"))
        for venv_exit, pip_exit in ((0, 0), (7, 0), (0, 7)):
            with self.subTest(venv_exit=venv_exit, pip_exit=pip_exit), tempfile.TemporaryDirectory() as temporary:
                root = Path(temporary)
                venv = root / "release-tests-venv"
                (venv / "bin").mkdir(parents=True)
                for executable, command, exit_code in (
                    (root / "python3", "venv", venv_exit),
                    (venv / "bin/python", "pip", pip_exit),
                ):
                    executable.write_text(f'#!/bin/sh\nprintf "%s\\n" "$@" > "$RUNNER_TEMP/{command}-call"\nexit {exit_code}\n')
                    executable.chmod(0o700)
                result = subprocess.run(["/bin/bash", "-c", prepare["run"]], cwd=root, env={
                    "PATH": os.fspath(root), "RUNNER_TEMP": os.fspath(root),
                }, capture_output=True, text=True)
                self.assertEqual(result.returncode, venv_exit or pip_exit, result.stderr)
                self.assertEqual((root / "venv-call").read_text().splitlines(), ["-m", "venv", str(venv)])
                pip_call = root / "pip-call"
                if venv_exit:
                    self.assertFalse(pip_call.exists())
                else:
                    args = pip_call.read_text().splitlines()
                    self.assertEqual(args[:3], ["-m", "pip", "install"])
                    self.assertIn("--no-deps", args)
                    self.assertIn("--only-binary=:all:", args)
                    self.assertRegex(args[-1], r"^PyYAML==\d+\.\d+\.\d+$")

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
            (pr_job, "Test the personal Space, sign-in, account linking and owner consent", "space-overview-results", [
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
            if result_directory == "space-overview-results":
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
