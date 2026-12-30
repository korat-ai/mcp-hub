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
    "Auth.EmailSignInPageTests",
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
            "apps/Korat.Cloud/Security/Audit/AuditVerifier.cs",
            "apps/Korat.Cloud/Security/Audit/AuditCanonical.cs",
            "apps/Korat.Cloud/Security/Audit/AuditLogger.cs",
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
            "tests/Korat.Cloud.IntegrationTests/Auth/EmailSignInPageTests.cs",
            "tests/Korat.Auth.Tests/MagicLinkReturnPathMigrationTests.cs",
            "tests/Korat.Auth.Tests/MagicLinkConcurrentIssueTests.cs",
            "tests/Korat.Cloud.IntegrationTests/SpaceOverviewTests.cs",
            "tests/Korat.Cloud.IntegrationTests/Korat.Cloud.IntegrationTests.csproj",
            "tests/release/check_product_tests.py",
            "tests/release/test_employee_reports.py",
            "tests/release/test_employee_workflow.py",
            "tests/release/test_publish_image.py",
            "tests/release/prepare-test-nats.sh",
            ".github/workflows/publish-image.yml",
            "tests/release/auth_parts.py",
            "tests/release/auth_plan.py",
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
        job = PR["jobs"]["release_validation"]
        steps = job["steps"]
        step = next(step for step in steps if step.get("name") == "Test release report validation")
        self.assertNotIn("if", step)
        self.assertFalse(step.get("continue-on-error"))

        suites = tuple(sorted(path.stem for path in (ROOT / "tests/release").glob("test_*.py")))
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
        steps = PR["jobs"]["release_validation"]["steps"]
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

    def test_recovery_requires_both_checkouts_and_candidate_sdk(self):
        jobs = PR["jobs"]
        recovery = jobs["recovery_versions"]
        candidate, previous, setup, check = recovery["steps"]
        self.assertEqual(recovery["runs-on"], "ubuntu-24.04")
        self.assertEqual(recovery["timeout-minutes"], 25)
        self.assertEqual(recovery["permissions"], {"contents": "read"})
        self.assertNotIn("needs", recovery)
        for node in (recovery, *recovery["steps"]):
            self.assertNotIn("if", node)
            self.assertFalse(node.get("continue-on-error"))
        for step, ref, directory in (
            (candidate, "${{ github.sha }}", "candidate"),
            (previous, "45ceec5e29b020c868af1285edc4b509d73baad7", "previous"),
        ):
            with self.subTest(directory=directory):
                self.assertEqual(step["uses"], jobs["product_tests"]["steps"][0]["uses"])
                self.assertEqual(step["with"], {
                    "ref": ref,
                    "path": directory,
                    "persist-credentials": False,
                })
        self.assertEqual(setup["uses"], jobs["product_tests"]["steps"][1]["uses"])
        self.assertEqual(setup["with"], {"global-json-file": "candidate/global.json"})
        self.assertEqual(check["working-directory"], "candidate")
        self.assertEqual(check["run"], (
            "python3 -B tests/release/check_employee_versions.py --previous ../previous "
            "--postgres-bin /usr/lib/postgresql/16/bin"
        ))

    def test_recovery_check_propagates_runner_failure(self):
        check, = [step for step in PR["jobs"]["recovery_versions"]["steps"] if "run" in step]
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            candidate = root / "candidate"
            candidate.mkdir()
            (root / "previous").mkdir()
            python = root / "python3"
            python.write_text(
                '#!/bin/sh\n'
                'printf "%s\\n" "$PWD" "$@" > "$CALLS"\n'
                'exit "$PYTHON_EXIT"\n'
            )
            python.chmod(0o700)
            calls = root / "calls"
            command = ["/bin/bash", "-c", check["run"]]
            for exit_code in (0, 7):
                with self.subTest(exit_code=exit_code):
                    result = subprocess.run(command, cwd=candidate, env={
                        "PATH": str(root), "CALLS": str(calls), "PYTHON_EXIT": str(exit_code),
                    }, capture_output=True)
                    self.assertEqual(result.returncode, exit_code, result.stderr)
                    self.assertEqual(calls.read_text().splitlines(), [
                        str(candidate.resolve()), "-B", "tests/release/check_employee_versions.py",
                        "--previous", "../previous", "--postgres-bin", "/usr/lib/postgresql/16/bin",
                    ])
            python.unlink()
            result = subprocess.run(command, cwd=candidate, env={"PATH": str(root)}, capture_output=True)
            self.assertNotEqual(result.returncode, 0, result.stderr)

    def test_pr_gate_depends_on_the_same_product_checks_as_release(self):
        pr_jobs = PR["jobs"]
        self.assertEqual(set(RELEASE["jobs"]), {"guard", "product_tests", "build", "publish"})
        release_product = RELEASE["jobs"]["product_tests"].copy()
        self.assertEqual(release_product.pop("needs"), "guard")
        self.assertEqual(release_product["timeout-minutes"], 70)
        release_steps = release_product.pop("steps")
        self.assertEqual([step["name"] for step in release_steps], [
            "Check out reviewed source",
            "Install reviewed .NET SDK",
            "Install Node 24",
            "Prepare the test broker",
            "Test sharing, catalog and persistence",
            "Test frontend",
        ])
        frontend_steps = {"Install Node 24", "Test frontend"}
        self.assertEqual(pr_jobs["product_tests"], {
            **release_product,
            "steps": [step for step in release_steps if step["name"] not in frontend_steps],
        })
        self.assertEqual(pr_jobs["frontend_tests"], {
            **release_product,
            "timeout-minutes": 15,
            "steps": [
                step for step in release_steps
                if step["name"] in frontend_steps | {"Check out reviewed source"}
            ],
        })
        self.assertIn("product_tests", RELEASE["jobs"]["publish"]["needs"])
        self.assertNotRegex(RELEASE["jobs"]["publish"].get("if", ""), r"\b(?:always|failure|cancelled)\s*\(")
        self.assertEqual(PR["permissions"], {"contents": "read"})
        gate = pr_jobs["http_consumer"]
        self.assertCountEqual(gate["needs"], [
            "product_tests", "frontend_tests", "publisher_contracts", "release_validation", "recovery_versions",
        ])
        self.assertEqual(gate["if"], "always()")
        self.assertFalse(gate.get("continue-on-error"))
        step, = gate["steps"]
        self.assertNotIn("if", step)
        self.assertFalse(step.get("continue-on-error"))
        self.assertEqual(step["env"], {
            "PRODUCT_TESTS": "${{ needs.product_tests.result }}",
            "FRONTEND_TESTS": "${{ needs.frontend_tests.result }}",
            "PUBLISHER_CONTRACTS": "${{ needs.publisher_contracts.result }}",
            "RELEASE_VALIDATION": "${{ needs.release_validation.result }}",
            "RECOVERY_VERSIONS": "${{ needs.recovery_versions.result }}",
        })
        success = dict.fromkeys(step["env"], "success")
        for key, bad_status in [(None, None), *(
            (key, status) for key in success for status in ("failure", "cancelled", "skipped", "", None)
        )]:
            with self.subTest(key=key, status=bad_status):
                env = success.copy()
                if key is not None:
                    if bad_status is None:
                        del env[key]
                    else:
                        env[key] = bad_status
                result = subprocess.run(["/bin/bash", "-c", step["run"]], env=env, capture_output=True)
                self.assertEqual(result.returncode, 0 if key is None else 1, result.stderr)


if __name__ == "__main__":
    unittest.main()
