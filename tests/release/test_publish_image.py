"""Exercise the release workflow's actual bash gates. Requires Python 3 and PyYAML."""
from contextlib import ExitStack, redirect_stdout
from fnmatch import fnmatchcase
import hashlib
import io
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch
import xml.etree.ElementTree as ET
from xml.sax.saxutils import quoteattr

import yaml

from test_employee_reports import ASSIGNMENT_ROWS
from check_product_tests import (
    AUTH_PROJECT, INTEGRATION_PROJECT, PERSISTENCE_PROJECT, PILOT_WEB_CASES, PILOT_WEB_CLASS,
    MEMBER_IMPACT_CASES, MEMBER_PILOT_CASES, OWNER_RECOVERY_CASES, OWNER_REVOCATION_CASES,
    PRODUCT_CASES, QUEUED_REMOVAL_CASES, REMOVAL_CONFIRMATION_CASES, WITHDRAWAL_CASES, SUITES, check_trx, main,
)


WORKFLOW = Path(__file__).resolve().parents[2] / ".github/workflows/publish-image.yml"
JOBS = yaml.safe_load(WORKFLOW.read_text())["jobs"]
SHA = "0123456789abcdef0123456789abcdef01234567"
IMAGE = "ghcr.io/korat-ai/mcp-hub"
MANIFEST = b'{"schemaVersion":2}'
DIGEST = "sha256:" + hashlib.sha256(MANIFEST).hexdigest()
RUN_URL = "https://github.com/korat-ai/mcp-hub/actions/runs/42/attempts/1"


class ProductSuiteTests(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.results = Path(tmp.name) / "results"
        self.pg_bin = Path(tmp.name).resolve() / "postgres-bin"
        self.pg_root = None
        self.pg_roots = []
        self.pg_version = "16"
        self.pg_usernames = []
        self.persistence_env = None
        self.use_persistence_cluster = False
        self.events = []
        self.auth_env = None
        self.fail_command = None
        self.server = Mock()
        self.server.poll.return_value = None
        self.server.send_signal.side_effect = lambda _: self.events.append("stop postgres")
        self.spawn = stack.enter_context(patch("check_product_tests.subprocess.Popen", return_value=self.server))
        stack.enter_context(patch("check_product_tests.subprocess.run", side_effect=self.run_command))
        self.check_report = stack.enter_context(patch("check_product_tests.check_trx", side_effect=self.check))
        stack.enter_context(patch.dict(os.environ, {
            "KORAT_TEST_POSTGRES": "caller-fixture",
            "KORAT_TEST_POSTGRES_SOCKET": "/tmp/caller-fixture",
            "USER": "different-caller-user",
            "LOGNAME": "another-caller-user",
        }))
        self.output = stack.enter_context(redirect_stdout(io.StringIO()))

    def run_command(self, command, *, check, env=None, stdout=None):
        executable = Path(command[0]).name
        if executable == "initdb":
            data = command[2]
            for previous in self.pg_roots:
                self.assertFalse(previous.exists())
            self.pg_root = data.parent
            self.pg_roots.append(self.pg_root)
            username = "test-os-user" if self.pg_root.name.startswith("persistence-pg-") else "postgres"
            self.pg_usernames.append(username)
            self.assertEqual(self.pg_root.stat().st_mode & 0o777, 0o700)
            self.assertEqual(self.pg_root.parent, Path("/tmp"))
            self.assertEqual(command[3:], [
                f"--username={username}", "--encoding=UTF8", "--locale=C", "--auth-local=trust", "--auth-host=reject",
            ])
            data.mkdir()
            (data / "PG_VERSION").write_text(self.pg_version + "\n")
        if executable == "pg_isready":
            self.assertEqual(command[1:], [
                "-h", self.pg_root, "-p", "5432", "-U", self.pg_usernames[-1],
                "-d", "postgres", "-t", "1", "-q",
            ])
        if executable == "dotnet":
            project = Path(command[2]).stem
            self.events.append(project)
            self.assertTrue(check)
            self.assertEqual(os.environ["KORAT_TEST_POSTGRES"], "caller-fixture")
            if project == AUTH_PROJECT:
                self.auth_env = env
                for name in (
                    "NatsUrlTests", "HttpDispatchTests", "OrganizationPublicationWebTests",
                    "SpaceMcp.MemberToolSnapshotTests", "HttpMcpClientNotificationTests",
                    "SpaceMcp.SpaceMcpTelemetryTests", "SpaceMcp.SpaceMcpToolLogTelemetryTests",
                ):
                    self.assertIn(f"FullyQualifiedName~{AUTH_PROJECT}.{name}.", command[4].split("|"))
            elif project == PERSISTENCE_PROJECT and self.use_persistence_cluster:
                self.persistence_env = env
                self.persistence_filter = command[4].split("|")
                self.assertTrue(self.pg_root.exists())
                self.assertEqual(os.environ["KORAT_TEST_POSTGRES_SOCKET"], "/tmp/caller-fixture")
            else:
                self.assertIsNone(env)
                if self.pg_root is not None:
                    self.assertFalse(self.pg_root.exists())
        else:
            self.events.append(executable)
            self.assertEqual(Path(command[0]).parent, self.pg_bin)
            self.assertIsNone(env)
        if executable == self.fail_command:
            raise subprocess.CalledProcessError(1, command)
        return subprocess.CompletedProcess(command, 0)

    def check(self, path, required, *, required_cases):
        self.events.append(f"check {path.stem}")
        if self.pg_root is not None:
            self.assertFalse(self.pg_root.exists())

    def test_private_database_is_used_only_for_auth_then_cleaned_before_other_suites(self):
        main(self.results, auth_postgres_bin=self.pg_bin)
        self.assertEqual(self.events, [
            "initdb", "pg_isready", AUTH_PROJECT, "stop postgres", f"check {AUTH_PROJECT}",
            "Korat.Cli.Tests", "check Korat.Cli.Tests",
            "Korat.Protocol.Tests", "check Korat.Protocol.Tests",
            "Korat.Cloud.ContractTests", "check Korat.Cloud.ContractTests",
            INTEGRATION_PROJECT, f"check {INTEGRATION_PROJECT}",
            "Korat.Persistence.Tests", "check Korat.Persistence.Tests",
        ])
        self.assertEqual(self.auth_env, {
            **{k: v for k, v in os.environ.items() if k != "KORAT_TEST_POSTGRES_SOCKET"},
            "KORAT_TEST_POSTGRES": f"Host={self.pg_root};Port=5432;Username=postgres;Database=postgres",
        })
        self.spawn.assert_called_once()
        self.assertEqual(self.spawn.call_args.args[0], [
            self.pg_bin / "postgres", "-D", self.pg_root / "data", "-c", "listen_addresses=",
            "-c", f"unix_socket_directories={self.pg_root}", "-c", "unix_socket_permissions=0700",
            "-p", "5432",
        ])
        self.server.send_signal.assert_called_once_with(signal.SIGINT)
        self.server.wait.assert_called_once_with(timeout=10)
        self.assertNotIn(str(self.pg_root), self.output.getvalue())
        self.check_report.assert_any_call(
            self.results / f"{AUTH_PROJECT}.trx",
            {f"{AUTH_PROJECT}.{name}" for name in SUITES[AUTH_PROJECT]},
            required_cases=PRODUCT_CASES,
        )
        for project in SUITES:
            self.assertIn(f"Starting {project}", self.output.getvalue())
            self.assertIn(f"Finished {project} in ", self.output.getvalue())

    def enable_persistence_cluster(self):
        self.use_persistence_cluster = True
        patch_uid = patch("os.geteuid", return_value=42)
        patch_user = patch("pwd.getpwuid", return_value=Mock(pw_name="test-os-user"))
        patch_uid.start()
        self.addCleanup(patch_uid.stop)
        user_lookup = patch_user.start()
        self.addCleanup(patch_user.stop)
        return user_lookup

    @unittest.skipUnless(os.name == "posix", "requires Unix PostgreSQL sockets")
    def test_both_options_use_separate_private_clusters_and_scope_their_environments(self):
        user_lookup = self.enable_persistence_cluster()
        main(self.results, auth_postgres_bin=self.pg_bin, persistence_postgres_bin=self.pg_bin)

        user_lookup.assert_called_once_with(42)
        auth_root, persistence_root = self.pg_roots
        self.assertNotEqual(auth_root, persistence_root)
        self.assertEqual(self.auth_env["KORAT_TEST_POSTGRES"],
                         f"Host={auth_root};Port=5432;Username=postgres;Database=postgres")
        self.assertNotIn("KORAT_TEST_POSTGRES_SOCKET", self.auth_env)
        expected_persistence_env = os.environ.copy()
        expected_persistence_env.pop("KORAT_TEST_POSTGRES")
        expected_persistence_env["KORAT_TEST_POSTGRES_SOCKET"] = str(persistence_root)
        self.assertEqual(self.persistence_env, expected_persistence_env)
        self.assertEqual(self.events[-5:], [
            "initdb", "pg_isready", PERSISTENCE_PROJECT, "stop postgres", f"check {PERSISTENCE_PROJECT}",
        ])
        self.assertEqual(self.spawn.call_count, 2)
        for call, root in zip(self.spawn.call_args_list, self.pg_roots):
            self.assertEqual(call.args[0], [
                self.pg_bin / "postgres", "-D", root / "data", "-c", "listen_addresses=",
                "-c", f"unix_socket_directories={root}", "-c", "unix_socket_permissions=0700",
                "-p", "5432",
            ])
            self.assertFalse(root.exists())

    @unittest.skipUnless(os.name == "posix", "requires Unix PostgreSQL sockets")
    def test_selecting_persistence_only_checks_every_required_class(self):
        self.enable_persistence_cluster()
        main(self.results, project=PERSISTENCE_PROJECT, persistence_postgres_bin=self.pg_bin)
        self.assertEqual(self.events, [
            "initdb", "pg_isready", PERSISTENCE_PROJECT, "stop postgres", f"check {PERSISTENCE_PROJECT}",
        ])
        required = {f"{PERSISTENCE_PROJECT}.{suite}" for suite in (
            "DbEnforcedInvariantsTests", "GrantRepositoryTests", "McpServerHttpCloudPostgresTests",
            "MemberActivationStorageTests", "OrganizationDirectoryTests", "SpaceMcpSentinelReaperPostgresTests",
        )}
        self.assertCountEqual(self.persistence_filter, [f"FullyQualifiedName~{name}." for name in required])
        self.check_report.assert_called_once_with(
            self.results / f"{PERSISTENCE_PROJECT}.trx", required, required_cases=PRODUCT_CASES,
        )
        self.server.wait.assert_called_once_with(timeout=10)

    @unittest.skipUnless(os.name == "posix", "requires Unix PostgreSQL sockets")
    def test_persistence_test_failure_stops_database(self):
        self.enable_persistence_cluster()
        self.fail_command = "dotnet"
        with self.assertRaises(subprocess.CalledProcessError):
            main(self.results, project=PERSISTENCE_PROJECT, persistence_postgres_bin=self.pg_bin)
        self.assertEqual(self.events, ["initdb", "pg_isready", PERSISTENCE_PROJECT, "stop postgres"])
        self.server.wait.assert_called_once_with(timeout=10)
        self.assertFalse(self.pg_root.exists())
        self.check_report.assert_not_called()

    @unittest.skipUnless(os.name == "posix", "requires Unix PostgreSQL sockets")
    def test_persistence_rejects_wrong_postgres_version_before_launch(self):
        self.enable_persistence_cluster()
        self.pg_version = "17"
        with self.assertRaisesRegex(RuntimeError, "Persistence tests require PostgreSQL 16"):
            main(self.results, project=PERSISTENCE_PROJECT, persistence_postgres_bin=self.pg_bin)
        self.assertEqual(self.events, ["initdb"])
        self.assertFalse(self.pg_root.exists())
        self.spawn.assert_not_called()
        self.check_report.assert_not_called()

    def test_no_option_keeps_the_caller_environment(self):
        main(self.results)
        self.assertIsNone(self.auth_env)
        self.spawn.assert_not_called()
        self.assertEqual(self.check_report.call_count, len(SUITES))

    def test_selecting_cli_runs_only_cli_and_requires_all_publisher_classes(self):
        project = "Korat.Cli.Tests"
        self.assertCountEqual(PRODUCT_CASES[f"{project}.ConnectorOutputTests"], (
            ("Output_reports_a_closed_reader_while_input_is_still_open", "closeReader: True"),
            ("Output_reports_a_closed_reader_while_input_is_still_open", "closeReader: False"),
        ))
        self.assertCountEqual(PRODUCT_CASES[f"{project}.UnixConnectorOutputTests"], (
            ("Nonblocking_output_handles_backpressure_and_reader_disconnect", "closeReader: True"),
            ("Nonblocking_output_handles_backpressure_and_reader_disconnect", "closeReader: False"),
        ))
        required = {
            f"{project}.MemberPublisherDispatchTests",
            f"{project}.SessionBridgeRoutingTests",
            f"{project}.ResolvedSpaceIdTests",
            f"{project}.PublisherProcessExitTests",
            f"{project}.ConnectorOutputTests",
            f"{project}.ToolMetadataTests",
        }
        if sys.platform in ("linux", "darwin"):
            required.add(f"{project}.UnixConnectorOutputTests")
        with patch("check_product_tests.subprocess.run") as run:
            main(self.results, project=project, persistence_postgres_bin=self.pg_bin)
        self.spawn.assert_not_called()
        run.assert_called_once_with([
            "dotnet", "test", f"tests/{project}/{project}.csproj", "--filter",
            "|".join(f"FullyQualifiedName~{name}." for name in sorted(required)),
            "--logger", f"trx;LogFileName={project}.trx", "--results-directory", str(self.results),
        ], check=True, env=None)
        self.check_report.assert_called_once_with(
            self.results / f"{project}.trx", required, required_cases=PRODUCT_CASES,
        )

    def test_selecting_integration_requires_space_overview_signin_and_http_delivery(self):
        project = INTEGRATION_PROJECT
        required = {
            f"{project}.SpaceOverviewTests", f"{project}.SpaceMcpOAuth.KoratAuthorizeConsentPageTests",
            f"{project}.Auth.GitHubSigninFlowTests", f"{project}.Auth.PendingLinkConfirmTests",
            f"{project}.Auth.EmailSignInPageTests", f"{project}.HttpMcpProxyGrainTests",
        }
        with patch("check_product_tests.subprocess.run") as run:
            main(self.results, project=project)
        self.spawn.assert_not_called()
        run.assert_called_once_with([
            "dotnet", "test", f"tests/{project}/{project}.csproj", "--filter",
            "|".join(f"FullyQualifiedName~{name}." for name in sorted(required)),
            "--logger", f"trx;LogFileName={project}.trx", "--results-directory", str(self.results),
        ], check=True, env=None)
        self.check_report.assert_called_once_with(
            self.results / f"{project}.trx", required, required_cases=PRODUCT_CASES,
        )

    def test_failed_auth_stops_database_and_blocks_remaining_suites(self):
        self.fail_command = "dotnet"
        with self.assertRaises(subprocess.CalledProcessError):
            main(self.results, auth_postgres_bin=self.pg_bin)
        self.assertEqual(self.events, ["initdb", "pg_isready", AUTH_PROJECT, "stop postgres"])
        self.server.wait.assert_called_once_with(timeout=10)
        self.assertFalse(self.pg_root.exists())
        self.check_report.assert_not_called()
        self.assertIn(f"Finished {AUTH_PROJECT} in ", self.output.getvalue())

    def test_failed_postgres_start_stops_database_and_blocks_auth(self):
        self.server.poll.return_value = 1
        with self.assertRaisesRegex(RuntimeError, "PostgreSQL exited during startup"):
            main(self.results, auth_postgres_bin=self.pg_bin)
        self.assertEqual(self.events, ["initdb", "stop postgres"])
        self.server.wait.assert_called_once_with(timeout=10)
        self.assertFalse(self.pg_root.exists())
        self.check_report.assert_not_called()

    def test_failed_initdb_cleans_partial_cluster(self):
        self.fail_command = "initdb"
        with self.assertRaises(subprocess.CalledProcessError):
            main(self.results, auth_postgres_bin=self.pg_bin)
        self.assertEqual(self.events, ["initdb"])
        self.assertFalse(self.pg_root.exists())
        self.spawn.assert_not_called()

    def test_postgres_shutdown_timeout_kills_and_reaps_before_cleanup(self):
        self.server.wait.side_effect = [subprocess.TimeoutExpired("postgres", 10), 0]
        main(self.results, auth_postgres_bin=self.pg_bin)
        self.server.kill.assert_called_once()
        self.assertEqual(self.server.wait.call_count, 2)
        self.assertFalse(self.pg_root.exists())


class PublishImageTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.bin = self.root / "bin"
        self.bin.mkdir()
        transfer = self.root / "transfer"
        transfer.mkdir()
        self.archive = transfer / "image.tar"
        self.archive.write_bytes(b"fixture for transfer checksum")
        (self.root / "manifest").write_bytes(MANIFEST)
        self.env = {
            "PATH": f"{self.bin}{os.pathsep}{os.environ['PATH']}",
            "RUNNER_TEMP": str(self.root),
            "GITHUB_ENV": str(self.root / "env"),
            "DOCKER_CONFIG": str(self.root / "registry-auth" / ".docker"),
            "GH_TOKEN": "fixture-only",
            "GITHUB_EVENT_NAME": "workflow_dispatch",
            "GITHUB_REPOSITORY": "korat-ai/mcp-hub",
            "GITHUB_SERVER_URL": "https://github.com",
            "GITHUB_REF": "refs/heads/main",
            "GITHUB_SHA": SHA,
            "GITHUB_ACTOR": "test",
            "GITHUB_RUN_ID": "42",
            "GITHUB_RUN_ATTEMPT": "1",
            "CONFIRM": "PUBLISH",
            "REVIEWED_SHA": SHA,
            "CURRENT_MAIN": SHA,
            "IMAGE": IMAGE,
            "DIGEST": DIGEST,
            "ARCHIVE_SHA256": hashlib.sha256(self.archive.read_bytes()).hexdigest(),
        }
        # The fake registry accepts only a digest-preserving copy of our validated archive.
        self.fake("gh", 'test "$*" = "api repos/korat-ai/mcp-hub/git/ref/heads/main --jq .object.sha"\necho "$CURRENT_MAIN"')
        self.fake("docker", 'test "$*" = "login ghcr.io -u test --password-stdin"\ncat >/dev/null')
        self.fake("skopeo", '''
case "$1" in
  inspect)
    case "$*" in
      "inspect --raw oci-archive:image.tar"|"inspect --raw --authfile $DOCKER_CONFIG/config.json docker://$IMAGE@$DIGEST")
        cat "$RUNNER_TEMP/manifest" ;;
      *) exit 4 ;;
    esac ;;
  copy)
    test "$*" = "copy --preserve-digests --authfile $DOCKER_CONFIG/config.json --digestfile $RUNNER_TEMP/pushed-digest oci-archive:$RUNNER_TEMP/transfer/image.tar docker://$IMAGE:sha-$GITHUB_SHA-42-1"
    echo "${REGISTRY_DIGEST:-$DIGEST}" > "$RUNNER_TEMP/pushed-digest" ;;
  *) exit 4 ;;
esac''')

    def fake(self, name, script):
        path = self.bin / name
        path.write_text("#!/bin/sh\nset -eu\n" + script + "\n")
        path.chmod(0o755)

    def step(self, job, name, **changes):
        script = next(s["run"] for s in JOBS[job]["steps"] if s["name"] == name)
        return subprocess.run(
            ["bash", "-c", script], env={**self.env, **changes}, cwd=self.root,
            capture_output=True, text=True, check=False,
        )

    def assert_passes(self, result):
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_dispatch(self):
        self.assert_passes(self.step("guard", "Validate dispatch"))
        for key, value in [
            ("REVIEWED_SHA", SHA[:7]), ("REVIEWED_SHA", SHA.upper()), ("REVIEWED_SHA", SHA + "\n"),
            ("REVIEWED_SHA", "a" * 40), ("CONFIRM", "publish"), ("CONFIRM", ""),
            ("GITHUB_REF", "refs/tags/main"), ("GITHUB_REF", "refs/heads/feature"),
            ("GITHUB_REPOSITORY", "other/mcp-hub"), ("GITHUB_EVENT_NAME", "push"),
        ]:
            with self.subTest(key=key, value=value):
                self.assertNotEqual(self.step("guard", "Validate dispatch", **{key: value}).returncode, 0)

    def test_current_main(self):
        self.assert_passes(self.step("guard", "Verify current main"))
        self.assertNotEqual(self.step("guard", "Verify current main", CURRENT_MAIN="a" * 40).returncode, 0)

    def test_schema_validation_is_required_before_transfer_and_exercised_on_pull_requests(self):
        build = JOBS["build"]
        steps = build["steps"]
        sdk, = [s for s in JOBS["product_tests"]["steps"] if s["name"] == "Install reviewed .NET SDK"]
        validate, = [s for s in steps if s.get("id") == "validate"]
        upload, = [s for s in steps if s.get("id") == "upload"]
        self.assertLess(steps.index(sdk), steps.index(validate))
        self.assertLess(steps.index(validate), steps.index(upload))
        self.assertFalse(build.get("continue-on-error"))
        for step in (sdk, validate, upload):
            self.assertNotIn("if", step)
            self.assertFalse(step.get("continue-on-error"))

        workflow = yaml.safe_load(WORKFLOW.with_name("test-http-consumer.yml").read_text())
        paths = workflow[True]["pull_request"]["paths"]
        for path in ("src/Korat.Persistence/Migrations/20261130120000_Example.cs",
                     "apps/Korat.Cloud/Clustering/Sql/PostgreSQL-Main.sql",
                     "tests/release/PackagedSchema/Program.cs"):
            self.assertTrue(any(fnmatchcase(path, pattern) for pattern in paths), path)
        checks = workflow["jobs"]["publisher_contracts"]["steps"]
        test, = [s for s in checks if s.get("name") == "Test packaged schema reader"]
        compile_step = next(s for s in checks if "Korat.Cloud.ContractTests" in s.get("run", ""))
        self.assertLess(checks.index(compile_step), checks.index(test))
        self.assertNotIn("if", test)
        self.assertFalse(test.get("continue-on-error"))
        self.assertEqual(test["run"], "python3 -B tests/release/PackagedSchema/test_assemblies.py")

    def test_image_validation(self):
        output = self.root / "output"
        removed = self.root / "container-removed"
        web_copy = self.root / "web-copy"
        web = self.root / "packaged-web"
        (self.root / "Dockerfile").write_text("ARG ASPNET_RUNTIME_VERSION=10.0.16\n")
        (self.root / "image.tar").write_bytes(self.archive.read_bytes())
        config_path = self.root / "config.json"
        self.fake("dotnet", """
test "$#" -eq 6
test "$1 $2 $3 $4" = "run --project tests/release/PackagedSchema --"
test "$5" = "$RUNNER_TEMP"
test "$6" = "."
test -s "$5/Korat.Cloud.dll"
test "$(cat "$5/Korat.Persistence.dll")" = persistence
test "$(cat "$5/Korat.Persistence.pdb")" = symbols
exit "${SCHEMA_EXIT:-0}"
""")
        config = {
            "os": "linux", "architecture": "amd64",
            "config": {
                "Entrypoint": ["dotnet", "Korat.Cloud.dll"],
                "User": "1654",
                "Labels": {"org.opencontainers.image.revision": SHA},
                "Env": ["KORAT_GIT_SHA=" + SHA],
            },
        }
        self.fake("skopeo", """
case "$*" in
  "inspect --config oci-archive:$RUNNER_TEMP/image.tar") cat "$RUNNER_TEMP/config.json" ;;
  "inspect --raw oci-archive:$RUNNER_TEMP/image.tar") cat "$RUNNER_TEMP/manifest" ;;
  "copy oci-archive:$RUNNER_TEMP/image.tar docker-daemon:reviewed-image:check") ;;
  *) exit 1 ;;
esac""")
        self.fake("docker", """
if [ "$1" = cp ]; then
    case "$2" in
      stopped:/app/Korat.Persistence.dll|stopped:/app/Korat.Persistence.pdb)
        test "$2" != "${MISSING:-}"
        test "$3" = "$RUNNER_TEMP/${2##*/}"
        case "$2" in
          *.dll) echo persistence > "$3" ;;
          *.pdb) echo symbols > "$3" ;;
        esac
        exit 0 ;;
    esac
fi
case "$1" in
  run)
    test "$*" = "run --rm --read-only --network none --entrypoint dotnet reviewed-image:check --list-runtimes"
    printf 'Microsoft.AspNetCore.App %s [/dotnet]\n' "${RUNTIME:-10.0.16}" ;;
  create) test "$*" = "create reviewed-image:check" && echo stopped ;;
  cp)
    test "$2" != "${MISSING:-}"
    case "$2" in
      stopped:/app/Korat.Cloud.dll)
        test "$3" = "$RUNNER_TEMP/Korat.Cloud.dll"
        printf '%s' "${DLL-content}" > "$3" ;;
      stopped:/app/wwwroot/app)
        test "$3" = "$RUNNER_TEMP/packaged-web"
        touch "$RUNNER_TEMP/web-copy"
        test ! -e "$3"
        test ! -L "$3"
        mkdir -p "$3/assets"
        printf '%s' "${INDEX-content}" > "$3/index.html"
        echo bundle > "$3/assets/catalog.js" ;;
      *) exit 4 ;;
    esac ;;
  rm) test "$*" = "rm stopped" && touch "$RUNNER_TEMP/container-removed" ;;
  *) exit 1 ;;
esac""")

        def run(*, fresh_web=True, **extra):
            config_path.write_text(json.dumps(config))
            output.unlink(missing_ok=True)
            removed.unlink(missing_ok=True)
            web_copy.unlink(missing_ok=True)
            if fresh_web and web.exists():
                shutil.rmtree(web)
            return self.step("build", "Validate image and publish payload", GITHUB_OUTPUT=str(output), **extra)

        for name in ("Korat.Persistence.dll", "Korat.Persistence.pdb"):
            with self.subTest(missing=name):
                self.assertNotEqual(run(MISSING=f"stopped:/app/{name}").returncode, 0)
                self.assertFalse(output.exists())
        self.assertEqual(run(SCHEMA_EXIT="7").returncode, 7)
        self.assertFalse(output.exists())
        self.assert_passes(run())
        self.assertEqual(output.read_text().splitlines(), [
            "digest=" + DIGEST, "archive_sha256=" + self.env["ARCHIVE_SHA256"],
        ])
        self.assertTrue(removed.exists())
        self.assertTrue(web_copy.exists())
        self.assertTrue((web / "index.html").stat().st_size)
        self.assertEqual((web / "assets/catalog.js").read_text(), "bundle\n")
        (web / "stale.js").write_text("stale")
        self.assertNotEqual(run(fresh_web=False).returncode, 0)
        self.assertEqual((web / "stale.js").read_text(), "stale")
        self.assertTrue(removed.exists())
        self.assertFalse(web_copy.exists())
        self.assertFalse(output.exists())
        self.assertNotEqual(run(RUNTIME="10.0.160").returncode, 0)
        for missing in ["stopped:/app/Korat.Cloud.dll", "stopped:/app/wwwroot/app"]:
            with self.subTest(missing=missing):
                self.assertNotEqual(run(MISSING=missing).returncode, 0)
                self.assertTrue(removed.exists())
                self.assertFalse(output.exists())
        for empty in ["DLL", "INDEX"]:
            with self.subTest(empty=empty):
                self.assertNotEqual(run(**{empty: ""}).returncode, 0)
                self.assertTrue(removed.exists())
                self.assertFalse(output.exists())
        for key, invalid in [
            ("Entrypoint", ["dotnet", "Other.dll"]),
            ("User", ""),
            ("User", "0"),
            ("User", "app"),
            ("Labels", {"org.opencontainers.image.revision": "a" * 40}),
            ("Env", ["KORAT_GIT_SHA=dev"]),
        ]:
            with self.subTest(key=key):
                expected = config["config"][key]
                config["config"][key] = invalid
                self.assertNotEqual(run().returncode, 0)
                config["config"][key] = expected

        web.symlink_to(self.root / "missing-web")
        self.assertNotEqual(run(fresh_web=False).returncode, 0)
        self.assertTrue(web.is_symlink())
        self.assertTrue(removed.exists())
        self.assertFalse(web_copy.exists())
        self.assertFalse(output.exists())

    def test_packaged_catalog_is_required_before_image_transfer(self):
        build = JOBS["build"]
        steps = build["steps"]
        names = [step.get("name") for step in steps]
        validate = names.index("Validate image and publish payload")
        setup = names.index("Install Node 24")
        catalog = names.index("Test packaged catalog")
        uploads = [i for i, step in enumerate(steps) if step.get("uses", "").startswith("actions/upload-artifact@")]
        self.assertEqual(len(uploads), 1)
        upload = uploads[0]
        self.assertLess(validate, setup)
        self.assertLess(setup, catalog)
        self.assertLess(catalog, upload)
        self.assertEqual(steps[upload]["with"]["path"], "${{ runner.temp }}/image.tar")
        self.assertEqual(steps[upload]["with"]["if-no-files-found"], "error")
        self.assertFalse(build.get("continue-on-error"))
        for index in (validate, setup, catalog, upload):
            step = steps[index]
            self.assertNotIn("if", step)
            self.assertFalse(step.get("continue-on-error"))
        install, = [step for step in JOBS["product_tests"]["steps"] if step["name"] == "Install Node 24"]
        self.assertEqual(steps[setup], install)
        self.assertRegex(install["uses"], r"^actions/setup-node@[0-9a-f]{40}$")
        self.assertEqual(install["with"]["node-version"], "24")
        self.assertEqual(steps[catalog]["working-directory"], "apps/Korat.App")
        self.assertEqual(steps[catalog]["shell"], "bash")

    def test_packaged_catalog_runs_against_extracted_web_and_propagates_failures(self):
        steps = JOBS["build"]["steps"]
        catalog = [step for step in steps if step["name"] == "Test packaged catalog"]
        self.assertEqual(len(catalog), 1)
        catalog = catalog[0]
        app = self.root / catalog["working-directory"]
        app.mkdir(parents=True)
        web = self.root / "packaged-web"
        web.mkdir()
        (web / "index.html").write_text("packaged index")
        calls = self.root / "catalog-calls"
        self.fake("npm", '''
echo npm >> "$RUNNER_TEMP/catalog-calls"
test "$PWD" -ef "$RUNNER_TEMP/apps/Korat.App"
test "$*" = "ci --ignore-scripts --no-audit --no-fund"
exit "$NPM_STATUS"''')
        self.fake("node", '''
echo node >> "$RUNNER_TEMP/catalog-calls"
test "$PWD" -ef "$RUNNER_TEMP/apps/Korat.App"
test "$#" = 2
test "$1" = tests/browser/catalog-search.mjs
test "$2" = "$RUNNER_TEMP/packaged-web"
test "$(cat "$2/index.html")" = 'packaged index'
test "$VITE_COMMIT_SHA" = "$GITHUB_SHA"
exit "$NODE_STATUS"''')

        for sha, npm_status, node_status, expected_status, expected_calls in [
            (SHA, 0, 0, 0, ["npm", "node"]),
            ("a" * 40, 0, 9, 9, ["npm", "node"]),
            (SHA, 7, 0, 7, ["npm"]),
            (SHA[:7], 0, 0, 1, []),
            (SHA.upper(), 0, 0, 1, []),
            (SHA + "\n", 0, 0, 1, []),
        ]:
            with self.subTest(sha=sha, npm_status=npm_status, node_status=node_status):
                calls.write_text("")
                result = subprocess.run(["bash", "-c", catalog["run"]], cwd=app, env={
                    **self.env, "GITHUB_SHA": sha, "NPM_STATUS": str(npm_status), "NODE_STATUS": str(node_status),
                }, capture_output=True, text=True, check=False)
                self.assertEqual(result.returncode, expected_status, result.stdout + result.stderr)
                self.assertEqual(calls.read_text().splitlines(), expected_calls)

    def test_product_tests_gate_the_publisher(self):
        self.assertEqual(set(JOBS), {"guard", "product_tests", "build", "publish"})
        self.assertEqual(set(JOBS["publish"]["needs"]), {"build", "product_tests"})
        for job in ["build", "product_tests"]:
            self.assertEqual(JOBS[job]["needs"], "guard")
            self.assertEqual(JOBS[job]["permissions"], {"contents": "read"})
            checkout = next(s for s in JOBS[job]["steps"] if s.get("uses", "").startswith("actions/checkout@"))
            self.assertEqual(checkout["with"]["ref"], "${{ github.sha }}")
        self.assertFalse(JOBS["product_tests"].get("continue-on-error"))
        self.assertFalse(any(s.get("continue-on-error") for s in JOBS["product_tests"]["steps"]))
        product = JOBS["product_tests"]
        self.assertEqual(product["runs-on"], "ubuntu-24.04")
        self.assertEqual(product["timeout-minutes"], 70)
        backend = next(s["run"] for s in product["steps"] if s["name"] == "Test sharing, catalog and persistence")
        self.assertIn("--partition-auth", backend)
        self.assertIn("--auth-postgres-bin /usr/lib/postgresql/16/bin", backend)
        self.assertIn("MemberPublisherDispatchTests", SUITES["Korat.Cli.Tests"])
        self.assertIn("SessionBridgeRoutingTests", SUITES["Korat.Cli.Tests"])
        self.assertIn("RelayFrameLegacyCompatTests", SUITES["Korat.Protocol.Tests"])
        self.assertIn("MemberPublisherContractTests", SUITES["Korat.Cloud.ContractTests"])
        self.assertIn("PublisherRegistrationTests", SUITES["Korat.Cloud.ContractTests"])
        self.assertIn("SessionRoutingTableTests", SUITES[AUTH_PROJECT])
        self.assertIn("NatsRecipientIntegrationTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.ToolMetadataTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.MemberToolDefinitionTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.MemberToolSnapshotTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.MemberToolComparisonTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.MemberActionPolicyTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.MemberActionRulesTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.EmployeeActionComparisonTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.EmployeeActionFieldsTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.MemberToolWitnessTests", SUITES[AUTH_PROJECT])
        self.assertIn("MemberToolWorkerTests", SUITES[AUTH_PROJECT])
        self.assertIn("MagicLinkReturnPathMigrationTests", SUITES[AUTH_PROJECT])
        self.assertIn("MagicLinkConcurrentIssueTests", SUITES[AUTH_PROJECT])
        self.assertIn("PendingLinkBrowserTests", SUITES[AUTH_PROJECT])
        self.assertIn("SpaceMcp.MemberCatalogTests", SUITES[AUTH_PROJECT])
        self.assertIn("ToolMetadataTests", SUITES["Korat.Cli.Tests"])

    def test_observation_changes_trigger_http_consumer_checks(self):
        workflow = yaml.safe_load(WORKFLOW.with_name("test-http-consumer.yml").read_text())
        paths = workflow[True]["pull_request"]["paths"]
        for changed in [
            "apps/Korat.Cloud/Mcp/Space/MemberToolObserver.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberToolSnapshot.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberToolComparison.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberToolComparisonTests.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberActionPolicy.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberActionRules.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberActionPolicyTests.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberActionRulesTests.cs",
            "apps/Korat.Cloud/Web/Spaces/MemberActionDecisions.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionReview.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionStore.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Opening.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.SessionWrite.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ExchangeLocks.cs",
            "apps/Korat.Cloud/Security/Audit/AuditActions.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.MemberActionPolicy.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.MemberActionPolicy.Races.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.MemberActionPolicy.Isolation.cs",
            "apps/Korat.Cloud/Web/Spaces/MemberActionReader.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionReadSnapshot.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionReader.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionReader.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionReader.Evidence.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionReader.Fixture.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionReader.Isolation.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionReader.Limits.cs",
            "apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.MemberActions.cs",
            "apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.MemberTools.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpNotifications.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.InstalledActions.Cold.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.InstalledActions.Lifecycle.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.InstalledActions.Snapshot.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.WitnessedDispatch.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.InstalledActions.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.InstalledLifecycle.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.ActionPolicy.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberCatalogTests.ToolReopen.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeCatalog.Public.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeCatalog.Lifecycle.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeCatalog.Reopen.cs",
            "src/Korat.Persistence/MemberActionPolicyRecord.cs",
            "src/Korat.Persistence/KoratDbContext.cs",
            "src/Korat.Persistence/Migrations/20261226034456_AddMemberActionPolicies.cs",
            "src/Korat.Persistence/Migrations/20261226034456_AddMemberActionPolicies.Designer.cs",
            "tests/Korat.Persistence.Tests/MemberActionPolicyMigrationTests.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Activation.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Requests.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.MemberActionEnrollment.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActivationAuthorization.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.Activation.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActivationStore.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ConfirmationHost.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.Issuer.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.Renewal.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EnrolledActions.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.MemberEnrollment.cs",
            "src/Korat.Persistence/Migrations/20261226070000_AddMemberActionEnrollment.cs",
            "src/Korat.Persistence/Migrations/20261226070000_AddMemberActionEnrollment.Designer.cs",
            "tests/Korat.Persistence.Tests/MemberActionEnrollmentMigrationTests.cs",
            "apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.Notifications.cs",
            "apps/Korat.Cloud/Gateways/MemberActionRelease.cs",
            "apps/Korat.Cloud/Gateways/CallbackServerStreamWriter.cs",
            "apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.ActionCancellation.cs",
            "apps/Korat.Cloud/Gateways/MemberActionReceipt.cs",
            "apps/Korat.Cloud/Mcp/Space/IMemberActionReceiverGrain.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberActionResult.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberReceiverReservation.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberServicePolicy.Actions.cs",
            "apps/Korat.Cloud/Mcp/Space/SpaceBackendSession.Actions.cs",
            "apps/Korat.Cloud/Mcp/Space/SpaceBackendSession.cs",
            "apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.ActionReplies.cs",
            "apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.ActionRequests.cs",
            "apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.Member.cs",
            "apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActionReceipt.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionCancellation.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberServicePolicy.ActionHttp.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberServicePolicy.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberToolDispatch.cs",
            "apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpAuth.cs",
            "apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpDispatcher.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActionReservation.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActionHttp.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.Response.cs",
            "src/Korat.Persistence/Migrations/20261226153000_AddMemberActionHttpOutputs.Designer.cs",
            "src/Korat.Persistence/Migrations/20261226153000_AddMemberActionHttpOutputs.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpAcknowledgement.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpEntry.Fixture.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpConcurrent.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpContention.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpEntry.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpOrder.Capacity.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpOrder.Commit.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpOrder.LastRead.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpOrder.Receiver.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpOrder.Write.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpOrder.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpRpc.Ordinary.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionHttpRpc.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.Continuity.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OwnerRecoveryRead.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/ConsumerDeliveryLegTests.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/SpaceMcpTelemetryTests.cs",
            "tests/Korat.Persistence.Tests/MemberActionHttpOutputMigrationTests.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.Acknowledgement.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.Evidence.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.Lifetime.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.Ordering.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.Size.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.cs",
            "tests/Korat.Auth.Tests/SessionRoutingTableTests.ActionReceipt.Rpc.cs",
            "tests/Korat.Auth.Tests/SessionRoutingTableTests.ActionReceipt.cs",
            "tests/Korat.Auth.Tests/SessionRoutingTableTests.PersonalApproval.cs",
            "apps/Korat.Cloud/Gateways/MemberActionReply.cs",
            "apps/Korat.Cloud/Gateways/SessionRoutingTable.ActionReply.cs",
            "apps/Korat.Cloud/Gateways/SessionRoutingTable.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberOpeningRecovery.Completion.cs",
            "apps/Korat.Cloud/Gateways/NatsRelayBackplane.cs",
            "apps/Korat.Cloud/Gateways/NatsRelayBackplane.ActionSubscription.cs",
            "apps/Korat.Cloud/Gateways/NatsSubjects.cs",
            "apps/Korat.Cloud/Gateways/MemberReplyPacket.cs",
            "apps/Korat.Cloud/Gateways/SessionRoutingTable.ActionSubscription.cs",
            "apps/Korat.Cloud/Gateways/SessionRoutingTable.ActionTransfer.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberTransferStore.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberTransferStore.Action.cs",
            "src/Korat.Persistence/MemberTransferAttempt.cs",
            "src/Korat.Persistence/Migrations/20261226115818_AddMemberActionTransfers.cs",
            "src/Korat.Persistence/Migrations/20261226115818_AddMemberActionTransfers.Designer.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionTransfer.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionTransfer.Close.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionTransfer.Fixture.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionTransfer.Finish.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionTransfer.Contention.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionTransfer.Ordering.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferRoutes.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.TransferMigration.cs",
            "tests/Korat.Auth.Tests/SessionRoutingTableTests.ActionSubscription.cs",
            "tests/Korat.Persistence.Tests/MemberActionTransferMigrationTests.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActionOutput.cs",
            "src/Korat.Persistence/MemberActionOutput.cs",
            "src/Korat.Persistence/Migrations/20261226103000_AddMemberActionOutputs.Designer.cs",
            "src/Korat.Persistence/Migrations/20261226103000_AddMemberActionOutputs.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionOutput.Colleague.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionOutput.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionOutputCompletion.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionOutputOrdering.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ServiceHttpReceipt.cs",
            "tests/Korat.Persistence.Tests/MemberActionOutputMigrationTests.cs",
            "src/Korat.Persistence/MemberActionStart.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActionStart.cs",
            "apps/Korat.Cloud/Gateways/MemberActionOffer.cs",
            "src/Korat.GrainInterfaces/MemberActionDispatch.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Interruption.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Retirement.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Ordering.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Drain.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionStart.Colleague.cs",
            "src/Korat.Persistence/Migrations/20261226091700_AddMemberActionStarts.cs",
            "src/Korat.Persistence/Migrations/20261226091700_AddMemberActionStarts.Designer.cs",
            "tests/Korat.Persistence.Tests/MemberActionStartMigrationTests.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedActions.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedActions.Fixture.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.QueuedActions.Isolation.cs",
            "tests/Korat.Auth.Tests/SessionRoutingTableTests.MemberActionRoute.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberToolStreams.cs",
            "apps/Korat.Cloud/Mcp/Http/HttpMcpClient.cs",
            "apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberToolWatch.cs",
            "apps/Korat.Cloud/Mcp/Space/MemberToolWitness.cs",
            "apps/Korat.Cloud/Mcp/Space/ISpaceMcpAggregatorGrain.cs",
            "apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.ToolWorkers.cs",
            "src/Korat.GrainInterfaces/IGrains.cs",
            "src/Korat.Domain/IMemberHttpExecutionStore.cs",
            "src/Korat.Persistence/EfMetadataRepository.HttpExecution.cs",
            "tests/Korat.Auth.Tests/MemberToolWorkerTests.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberToolWitnessTests.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolWitness.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeListStatus.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeListStatusFixture.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.RegisteredHost.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeReviewAge.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeReviewLimits.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceGate.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceOwner.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceOrganizations.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenancePolicy.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceRaces.cs",
            "apps/Korat.Cloud/Web/Spaces/MemberToolMaintenanceGate.cs",
            "apps/Korat.Cloud/Web/Spaces/MemberToolMaintenanceSession.cs",
            "apps/Korat.Cloud/Web/Spaces/MemberToolBudget.cs",
            "apps/Korat.Cloud/Web/Spaces/MemberToolObservationCapacity.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceBudget.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceBudgetFixture.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceBudgetOwner.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceCapacity.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceCapacityFixture.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceCapacityRecovery.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceCapacityStamp.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberToolDefinitionTests.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceCapacityStream.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceCoordination.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeMaintenanceSibling.cs",
            "tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj",
            "tests/release/check_employee_processes.py",
            "tests/release/check_employee_versions.py",
            "tests/release/test_employee_versions.py",
            "tests/release/EmployeeProcesses/RecoveryOverlap.cs",
            "tests/release/employee_discovery.py",
            "tests/release/test_employee_processes.py",
            "tests/release/EmployeeProcesses/DiscoveryInventory.cs",
            "tests/release/EmployeeProcesses/DiscoveryLoad.cs",
            "tests/release/EmployeeProcesses/ReservationOrder.cs",
            "tests/release/EmployeeProcesses/Recorder.cs",
            "tests/release/EmployeeProcesses/Operator.cs",
            "tests/release/EmployeeProcesses/WorkerExit.cs",
            "tests/release/EmployeeProcesses/BudgetLocks.cs",
            "tests/release/EmployeeProcesses/BudgetRace.cs",
            "tests/release/EmployeeProcesses/BudgetWriter.cs",
            "tests/release/EmployeeProcesses/WriterPair.cs",
            "tests/release/EmployeeProcesses/CapacityOrders.cs",
            "tests/release/EmployeeProcesses/CapacityExit.cs",
            "tests/release/EmployeeProcesses/CapacityExitChild.cs",
            "apps/Korat.Cloud/Web/Spaces/MemberToolRetirement.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationReviewAge.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationReservation.cs",
            "apps/Korat.Cloud/Web/Spaces/MemberToolReviewLimits.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeListCommit.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ToolObservations.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeGrants.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeLists.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.EmployeeActions.cs",
            "apps/Korat.Cloud/Web/Spaces/EmployeeActionComparisonDto.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActions.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionSearch.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionTitles.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionTitlesPaging.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeActionFields.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.EmployeeGrantRequest.cs",
            "apps/Korat.Cloud/Observability/SentryScrub.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/EmployeeActionComparisonTests.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/EmployeeActionFieldsTests.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationPublications.LiveBinding.cs",
            "apps/Korat.Cloud/Web/Spaces/OrganizationSharingEndpoints.EmployeeGrants.cs",
            "apps/Korat.Cloud/Web/Auth/Endpoints/AuthApiEndpoints.cs",
            "src/Korat.Persistence/MemberToolObservation.cs",
            "src/Korat.Persistence/MemberToolStream.cs",
            "src/Korat.Persistence/Migrations/20261222033840_AddMemberToolObservations.cs",
            "src/Korat.Persistence/Migrations/20261222033840_AddMemberToolObservations.Designer.cs",
            "src/Korat.Persistence/Migrations/20261223062304_AddMemberToolObservationCompletionTime.cs",
            "src/Korat.Persistence/Migrations/20261223062304_AddMemberToolObservationCompletionTime.Designer.cs",
            "src/Korat.Persistence/Migrations/20261225083948_AddMemberToolCaptureTimes.cs",
            "src/Korat.Persistence/Migrations/20261225083948_AddMemberToolCaptureTimes.Designer.cs",
            "src/Korat.Persistence/Migrations/20261227134743_AddEncryptedConnections.cs",
            "src/Korat.Persistence/Migrations/KoratDbContextModelSnapshot.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationCompletion.cs",
            "tests/Korat.Persistence.Tests/MemberToolCompletionMigrationTests.cs",
            "tests/Korat.Persistence.Tests/MemberToolCaptureMigrationTests.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationEntry.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationAttempts.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationScopes.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservationStream.cs",
            "tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ToolObservations.cs",
            "tests/Korat.Auth.Tests/SpaceMcp/MemberToolSnapshotTests.cs",
            "tests/Korat.Persistence.Tests/MemberToolObservationMigrationTests.cs",
            "tests/Korat.Persistence.Tests/MemberCombinedRollbackTests.cs",
            "tests/Korat.Persistence.Tests/MemberRollbackIdentityIsolationTests.cs",
            "tests/Korat.Persistence.Tests/MemberActionInventoryTests.cs",
            "tests/Korat.Persistence.Tests/MemberActionInventoryHttpTests.cs",
            "operations/employee/action-inventory.sql",
            "operations/employee/action-receiver-inventory.sql",
            "tests/Korat.Persistence.Tests/MemberActionReceiverInventoryTests.cs",
            "operations/employee/action-transfer-inventory.sql",
            "tests/Korat.Persistence.Tests/MemberActionTransferInventoryReader.cs",
            "tests/Korat.Persistence.Tests/MemberActionTransferInventoryTests.cs",
            "operations/employee/action-history-size.sql",
            "tests/Korat.Persistence.Tests/MemberActionHistorySizeReader.cs",
            "tests/Korat.Persistence.Tests/MemberActionHistorySizeTests.cs",
            "tests/Korat.Persistence.Tests/MemberToolInventoryTests.cs",
            "operations/employee/observation-inventory.sql",
            "operations/employee/pilot-setup.sql",
            "operations/employee/check_pilot_setup.py",
            "operations/employee/check-pilot-setup.psql",
            "tests/release/check_pilot_setup_command.py",
            "operations/employee/request-transfers.sql",
            "tests/Korat.Persistence.Tests/MemberRequestTransferTests.cs",
            "tests/release/check_product_tests.py",
            "tests/release/test_publish_image.py",
        ]:
            with self.subTest(changed=changed):
                self.assertTrue(any(fnmatchcase(changed, pattern) for pattern in paths))

    def test_pilot_setup_command_runs_on_disposable_postgres(self):
        workflow = yaml.safe_load(WORKFLOW.with_name("test-http-consumer.yml").read_text())
        job = workflow["jobs"]["publisher_contracts"]
        step, = (s for s in job["steps"] if "check_pilot_setup_command.py" in s.get("run", ""))
        for entry in (job, step):
            self.assertNotIn("if", entry)
            self.assertFalse(entry.get("continue-on-error"))
        self.assertEqual(
            step["run"],
            "python3 -B tests/release/check_pilot_setup_command.py --postgres-bin /usr/lib/postgresql/16/bin",
        )

    def test_space_response_and_contract_changes_run_the_integration_check(self):
        workflow = yaml.safe_load(WORKFLOW.with_name("test-http-consumer.yml").read_text())
        paths = workflow[True]["pull_request"]["paths"]
        for change in ["apps/Korat.Cloud/Web/Endpoints.cs", "tests/Korat.Cloud.IntegrationTests/SpaceOverviewTests.cs"]:
            self.assertTrue(any(fnmatchcase(change, pattern) for pattern in paths))
        # PR will run the same unscoped product checker as release, including integration.
        job = workflow["jobs"]["product_tests"]
        step = next(s for s in job["steps"] if s.get("name") == "Test sharing, catalog and persistence")
        self.assertFalse(job.get("continue-on-error") or step.get("continue-on-error"))
        self.fake("dotnet", 'test "$*" = "--version"\necho 10.0.100')
        (self.root / "global.json").write_text('{"sdk":{"version":"10.0.100"}}')
        self.fake("python3", 'echo "$*" > "$RUNNER_TEMP/calls"\nexit 9')
        result = subprocess.run(["bash", "-c", step["run"]], env=self.env, cwd=self.root)
        self.assertEqual(result.returncode, 9)
        self.assertEqual((self.root / "calls").read_text().split(), [
            "tests/release/check_product_tests.py", str(self.root / "product-results"), "--partition-auth",
            "--auth-postgres-bin", "/usr/lib/postgresql/16/bin",
            "--persistence-postgres-bin", "/usr/lib/postgresql/16/bin",
        ])
        self.assertIn(INTEGRATION_PROJECT, SUITES)

    def test_pr_runs_release_validation_and_propagates_setup_and_test_failures(self):
        workflow = yaml.safe_load(WORKFLOW.with_name("test-http-consumer.yml").read_text())
        steps = workflow["jobs"]["release_validation"]["steps"]
        prepare = next(s for s in steps if s.get("name") == "Prepare release test environment")
        validation = next(s for s in steps if s.get("name") == "Test release report validation")
        self.assertLess(steps.index(prepare), steps.index(validation))
        for step in (prepare, validation):
            self.assertNotIn("if", step)
            self.assertFalse(step.get("continue-on-error"))

        venv = self.root / "release-tests-venv"
        python = venv / "bin/python"
        python.parent.mkdir(parents=True)
        self.fake("python3", 'printf "%s\\n" "$@" > "$RUNNER_TEMP/venv-call"\nexit "$VENV_EXIT"')
        python.write_text('''#!/bin/sh
printf "%s\\n" "$@" > "$RUNNER_TEMP/python-call"
exit "$PYTHON_EXIT"
''')
        python.chmod(0o700)
        python_call = self.root / "python-call"
        for venv_exit, pip_exit in ((0, 0), (7, 0), (0, 8)):
            with self.subTest(venv_exit=venv_exit, pip_exit=pip_exit):
                python_call.unlink(missing_ok=True)
                result = subprocess.run(["bash", "-c", prepare["run"]], cwd=self.root, env={
                    **self.env, "VENV_EXIT": str(venv_exit), "PYTHON_EXIT": str(pip_exit),
                })
                self.assertEqual(result.returncode, venv_exit or pip_exit)
                self.assertEqual((self.root / "venv-call").read_text().splitlines(), ["-m", "venv", str(venv)])
                if venv_exit:
                    self.assertFalse(python_call.exists())
                else:
                    self.assertEqual(python_call.read_text().splitlines(), [
                        "-m", "pip", "install", "--disable-pip-version-check", "--only-binary=:all:",
                        "--no-deps", "PyYAML==6.0.3",
                    ])
        for exit_code in (0, 9):
            with self.subTest(exit_code=exit_code):
                result = subprocess.run(["bash", "-c", validation["run"]], cwd=self.root, env={
                    **self.env, "PYTHON_EXIT": str(exit_code),
                })
                self.assertEqual(result.returncode, exit_code)
                self.assertEqual(python_call.read_text().splitlines(), ["-B", "-m", "unittest", "discover", "-s", "tests/release"])

    def test_employee_process_step_is_required_and_propagates_failures(self):
        jobs = yaml.safe_load(WORKFLOW.with_name("test-http-consumer.yml").read_text())["jobs"]
        self.assertIn("publisher_contracts", jobs["http_consumer"]["needs"])
        job = jobs["publisher_contracts"]
        self.assertFalse(job.get("if"))
        step, = [s for s in job["steps"] if "check_employee_processes.py" in s.get("run", "")]
        self.assertFalse(step.get("if"))
        self.assertFalse(step.get("continue-on-error"))
        self.fake("python3", 'echo "$*" > "$RUNNER_TEMP/call"\nexit "$PYTHON_EXIT"')
        for code in (0, 7):
            with self.subTest(exit_code=code):
                result = subprocess.run(["bash", "-c", step["run"]], cwd=self.root, env={
                    **self.env, "PYTHON_EXIT": str(code),
                })
                self.assertEqual(result.returncode, code)
                self.assertEqual((self.root / "call").read_text().strip(),
                                 "-B tests/release/check_employee_processes.py --postgres-bin /usr/lib/postgresql/16/bin")

    def test_linux_jobs_require_a_private_storage_cluster_and_propagate_failures(self):
        pull_request = yaml.safe_load(WORKFLOW.with_name("test-http-consumer.yml").read_text())
        checks = pull_request["jobs"]["publisher_contracts"]
        self.assertFalse(checks.get("continue-on-error"))
        self.assertFalse(any(step.get("continue-on-error") for step in checks["steps"]))
        self.fake("dotnet", 'test "$*" = "--version"\necho 10.0.100')
        (self.root / "global.json").write_text('{"sdk":{"version":"10.0.100"}}')
        self.fake("python3", '''
test "$1" = tests/release/check_product_tests.py
shift 2
echo "$*" >> "$RUNNER_TEMP/calls"
case "$*" in *--persistence-postgres-bin*) exit 7 ;; esac''')
        storage = "--persistence-postgres-bin /usr/lib/postgresql/16/bin"
        for job, step_name, expected in [
            (checks, "Test publisher protocol, gateway and PostgreSQL persistence", [
                "--project Korat.Protocol.Tests",
                "--project Korat.Cloud.ContractTests",
                f"--project Korat.Persistence.Tests {storage}",
            ]),
            (JOBS["product_tests"], "Test sharing, catalog and persistence", [
                f"--partition-auth --auth-postgres-bin /usr/lib/postgresql/16/bin {storage}",
            ]),
        ]:
            with self.subTest(step=step_name):
                calls = self.root / "calls"
                calls.write_text("")
                script = next(s["run"] for s in job["steps"] if s.get("name") == step_name)
                result = subprocess.run(["bash", "-c", script], env=self.env, cwd=self.root)
                self.assertEqual(result.returncode, 7)
                self.assertEqual(calls.read_text().splitlines(), expected)

    def test_linux_auth_jobs_prepare_their_own_test_broker(self):
        checks = yaml.safe_load(WORKFLOW.with_name("test-http-consumer.yml").read_text())
        for job in [checks["jobs"]["product_tests"], JOBS["product_tests"]]:
            steps = job["steps"]
            prepare = next(i for i, s in enumerate(steps) if "prepare-test-nats.sh" in s.get("run", ""))
            test = next(i for i, s in enumerate(steps) if "--auth-postgres-bin" in s.get("run", ""))
            self.assertLess(prepare, test)
            self.assertFalse(steps[prepare].get("continue-on-error"))
            self.assertEqual(steps[prepare]["run"], 'bash tests/release/prepare-test-nats.sh "$RUNNER_TEMP/test-nats"')
            self.assertEqual(steps[test]["env"]["KORAT_TEST_NATS_SERVER"],
                             "${{ runner.temp }}/test-nats/nats-server")

    def test_bad_broker_archive_stops_before_extraction(self):
        self.fake("curl", 'printf "incomplete"')
        self.fake("tar", 'touch "$RUNNER_TEMP/extracted"')
        directory = self.root / "test-nats"
        script = Path(__file__).with_name("prepare-test-nats.sh")
        result = subprocess.run(["bash", script, directory], env=self.env, cwd=self.root, capture_output=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual((directory / "server.tar.gz").read_bytes(), b"incomplete")
        self.assertFalse((self.root / "extracted").exists())
        self.assertFalse((directory / "nats-server").exists())

    def test_required_product_results(self):
        report = self.root / "suite.trx"
        required = {"Example.AuthTests", "Example.PersistenceTests"}
        definitions = "".join(
            f'<UnitTest id="{name}"><TestMethod className="{name}, Example.Tests" /></UnitTest>'
            for name in sorted(required)
        )
        def write(results):
            rows = "".join(f'<UnitTestResult testId="{k}" outcome="{v}" />' for k, v in results)
            report.write_text(
                f'<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
                f'<TestDefinitions>{definitions}</TestDefinitions><Results>{rows}</Results></TestRun>'
            )
        write([(name, "Passed") for name in required])
        check_trx(report, required)
        for rows in [[], [("Example.AuthTests", "Passed")],
                     [("Example.AuthTests", "Passed"), ("Example.PersistenceTests", "NotExecuted")],
                     [(name, "Passed") for name in required] + [("Example.AuthTests", "Failed")]]:
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                write(rows)
                check_trx(report, required)

    def test_pilot_requires_each_web_scenario_in_the_right_class(self):
        report = self.root / "pilot.trx"
        other = "Example.Unrelated"
        required = {PILOT_WEB_CLASS, other}
        handoff, removal, withdrawal = PILOT_WEB_CASES
        self.assertEqual(withdrawal, "PilotWebWithdrawalKeepsOnlyTheOtherOpenConfirmation")
        cases = {
            "open": (PILOT_WEB_CLASS, handoff), "close": (PILOT_WEB_CLASS, removal),
            "withdrawal": (PILOT_WEB_CLASS, withdrawal),
            "wrong_class": (other, withdrawal),
            "wrong_name": (PILOT_WEB_CLASS, withdrawal + "Renamed"),
            "other": (other, handoff), "ordinary": (PILOT_WEB_CLASS, "AnotherPassingTest"),
        }

        def verify(*keys):
            root = ET.Element("TestRun")
            definitions = ET.SubElement(root, "TestDefinitions")
            results = ET.SubElement(root, "Results")
            for index, key in enumerate(keys):
                owner, method = cases[key]
                display = f"{owner}.{method}"
                test = ET.SubElement(definitions, "UnitTest", id=str(index), name=display)
                ET.SubElement(test, "TestMethod", className=f"{owner}, Example.Tests", name=method)
                ET.SubElement(results, "UnitTestResult", testId=str(index), testName=display, outcome="Passed")
            summary = ET.SubElement(root, "ResultSummary", outcome="Completed")
            total = str(len(keys))
            ET.SubElement(summary, "Counters", total=total, executed=total, passed=total)
            ET.ElementTree(root).write(report)
            check_trx(report, required)

        verify("open", "close", "withdrawal", "ordinary", "other")
        for keys in [
            ("close", "withdrawal", "other"), ("open", "withdrawal", "other"),
            ("open", "close", "other"), ("open", "close", "wrong_class", "other"),
            ("open", "close", "wrong_name", "other"),
            ("open", "open", "close", "withdrawal", "other"),
            ("open", "close", "withdrawal", "withdrawal", "other"),
        ]:
            with self.subTest(keys=keys), self.assertRaisesRegex(ValueError, "expected one passing result|duplicate result"):
                verify(*keys)

    def test_full_product_gate_requires_every_tool_log_result(self):
        report = self.root / "tool-logs.trx"
        logs = f"{AUTH_PROJECT}.SpaceMcp.SpaceMcpToolLogTelemetryTests"
        metrics = f"{AUTH_PROJECT}.SpaceMcp.SpaceMcpTelemetryTests"
        required = {logs, metrics}
        # Exact argument display strings from the xUnit VSTest report on the combined source.
        gate = "DedicatedProviderRequiresBothOptInsAndCollector"
        setup = "InvalidLogBatchSettingsLeaveToolOutcomesEnabled"
        listeners = "FailureInOneObservationPathDoesNotPreventTheOther"
        cases = [
            (gate, '(collector: null, outcomes: "true", logs: "true", expected: False)'),
            (gate, '(collector: " ", outcomes: "true", logs: "true", expected: False)'),
            (gate, '(collector: "http://127.0.0.1:1", outcomes: null, logs: "true", expected: False)'),
            (gate, '(collector: "http://127.0.0.1:1", outcomes: "false", logs: "true", expected: False)'),
            (gate, '(collector: "http://127.0.0.1:1", outcomes: "invalid", logs: "true", expected: False)'),
            (gate, '(collector: "http://127.0.0.1:1", outcomes: "true", logs: null, expected: False)'),
            (gate, '(collector: "http://127.0.0.1:1", outcomes: "true", logs: "false", expected: False)'),
            (gate, '(collector: "http://127.0.0.1:1", outcomes: "true", logs: "invalid", expected: False)'),
            (gate, '(collector: "http://127.0.0.1:1", outcomes: "true", logs: "true", expected: True)'),
            (setup, "(withLogger: False, throwOnWarning: False)"),
            (setup, "(withLogger: True, throwOnWarning: False)"),
            (setup, "(withLogger: True, throwOnWarning: True)"),
            (listeners, "(failLog: True, failMeter: False)"),
            (listeners, "(failLog: False, failMeter: True)"),
            ("LoggerCreationFailureDisposesThePrivateFactory", ""),
            ("CompletedAndDeniedAndFailedRecordsUseExactlyTheSafeAttributesWhenSpansAreSampledOut", ""),
            ("DefaultTelemetryAndMemberResponseCounterDoNotEmitToolLogs", ""),
        ]

        def row(index, owner, method, arguments=""):
            name = f"{owner}.{method}{arguments}"
            return dict(id=str(index), owner=owner, method=method, name=name, test_name=name, outcome="Passed")

        log_rows = [row(i, logs, method, arguments) for i, (method, arguments) in enumerate(cases)]
        metric_row = row(len(cases), metrics, "LegacyRelayHasNoMetricDimensionsOrRawToolAndDirectionFields")
        rows = log_rows + [metric_row]

        def verify(entries):
            root = ET.Element("TestRun", xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
            definitions = ET.SubElement(root, "TestDefinitions")
            results = ET.SubElement(root, "Results")
            defined = set()
            for entry in entries:
                key = entry["id"]
                if key not in defined:
                    definition = ET.SubElement(definitions, "UnitTest", id=key, name=entry["name"])
                    ET.SubElement(definition, "TestMethod", className=entry["owner"], name=entry["method"])
                    defined.add(key)
                result = ET.SubElement(results, "UnitTestResult", testId=key, outcome=entry["outcome"])
                if entry["test_name"] is not None:
                    result.set("testName", entry["test_name"])
            summary = ET.SubElement(root, "ResultSummary", outcome="Completed")
            total = str(len(entries))
            ET.SubElement(summary, "Counters", total=total, executed=total, passed=total)
            ET.ElementTree(root).write(report)
            check_trx(report, required, required_cases=PRODUCT_CASES)

        with redirect_stdout(io.StringIO()):
            verify(rows)
            with self.assertRaisesRegex(ValueError, "lacks passing results.*SpaceMcpToolLogTelemetryTests"):
                verify([metric_row])
            for index, entry in enumerate(log_rows):
                remaining = rows[:index] + rows[index + 1:]
                # For theory rows the replacement retains the exact same class and method counts.
                sibling = next((other for other in log_rows if other != entry and other["method"] == entry["method"]),
                               log_rows[0])
                invalid = [
                    ("missing", remaining),
                    ("repeated", rows + [entry]),
                    ("replacement with duplicate", remaining + [sibling]),
                    ("different test ID with repeated case", rows + [{**entry, "id": "duplicate"}]),
                    ("wrong class", remaining + [{**entry, "owner": metrics}]),
                    ("wrong method", remaining + [{**entry, "method": "UnrelatedPassingTest"}]),
                    ("another case's test ID", remaining + [{**entry, "id": sibling["id"]}]),
                    ("skipped", remaining + [{**entry, "outcome": "NotExecuted"}]),
                ]
                if cases[index][1]:
                    invalid.extend([
                        ("wrong result name", remaining + [{**entry, "test_name": entry["name"] + " changed"}]),
                        ("sibling result name", remaining + [{**entry, "test_name": sibling["test_name"]}]),
                        ("missing result name", remaining + [{**entry, "test_name": None}]),
                    ])
                for change, changed_rows in invalid:
                    with self.subTest(case=entry["test_name"], change=change), self.assertRaises(ValueError):
                        verify(changed_rows)

    def test_full_product_gate_requires_observation_scenarios_in_their_own_classes(self):
        report = self.root / "observations.trx"
        web = f"{AUTH_PROJECT}.OrganizationPublicationWebTests"
        snapshot = f"{AUTH_PROJECT}.SpaceMcp.MemberToolSnapshotTests"
        storage = f"{PERSISTENCE_PROJECT}.MemberActivationStorageTests"
        grants = f"{PERSISTENCE_PROJECT}.GrantRepositoryTests"
        prompts = f"{AUTH_PROJECT}.PendingLinkBrowserTests"
        migration = f"{AUTH_PROJECT}.MagicLinkReturnPathMigrationTests"
        concurrent = f"{AUTH_PROJECT}.MagicLinkConcurrentIssueTests"
        email = f"{INTEGRATION_PROJECT}.Auth.EmailSignInPageTests"
        events = f"{AUTH_PROJECT}.HttpMcpClientNotificationTests"
        worker = f"{AUTH_PROJECT}.MemberToolWorkerTests"
        witness = f"{AUTH_PROJECT}.SpaceMcp.MemberToolWitnessTests"
        comparison = f"{AUTH_PROJECT}.SpaceMcp.MemberToolComparisonTests"
        display = f"{AUTH_PROJECT}.SpaceMcp.EmployeeActionComparisonTests"
        fields = f"{AUTH_PROJECT}.SpaceMcp.EmployeeActionFieldsTests"
        overview = f"{INTEGRATION_PROJECT}.SpaceOverviewTests"
        proxy = f"{INTEGRATION_PROJECT}.HttpMcpProxyGrainTests"
        catalog = f"{AUTH_PROJECT}.SpaceMcp.MemberCatalogTests"
        definitions_class = f"{AUTH_PROJECT}.SpaceMcp.MemberToolDefinitionTests"
        http = f"{AUTH_PROJECT}.HttpDispatchTests"
        routing = f"{AUTH_PROJECT}.SessionRoutingTableTests"
        recipient = f"{AUTH_PROJECT}.NatsRecipientIntegrationTests"
        policy = f"{AUTH_PROJECT}.SpaceMcp.MemberActionPolicyTests"
        rules = f"{AUTH_PROJECT}.SpaceMcp.MemberActionRulesTests"
        required = {web, snapshot, storage, grants, worker, events, witness, comparison, display, fields, overview, proxy,
                    catalog, http, routing, recipient, policy, rules, definitions_class, migration, concurrent, email, prompts}
        critical = [
            *((web, label) for label in ASSIGNMENT_ROWS),
            (proxy, 'EvictAsync_KeepsAChangeAndTheReplyOfTheRunningRequest'),
            (migration, 'ALinkSentBeforeAnUpdateOrARollbackStillWorks'),
            (concurrent, 'ConcurrentRequestsForOneMailboxKeepFirstPageAndReleaseLockBeforeDelivery'),
            (prompts, 'OpeningAnotherPageBeforeOrAfterADecisionKeepsItsOwnPrompt(provider: GitHub)'),
            (prompts, 'OpeningAnotherPageBeforeOrAfterADecisionKeepsItsOwnPrompt(provider: KoratSso)'),
            (prompts, 'AnExistingOrdinaryPromptStillOpensAndCanBeDismissed'),
            (prompts, 'UpgradedConsoleIdentifiesThePreUpgradeQuestionAcrossRequests'),
            (prompts, 'ADelayedResponseFromBeforeTheUpgradeCannotClearANewQuestion'),
            (prompts, 'AQuestionWithTheOriginalPointerNameSurvivesAnUpgrade'),
            (prompts, 'AnOrdinaryAnswerDoesNotCarryOverToAnApplicationQuestion'),
            (prompts, 'ConsecutiveQuestionsForTheSamePageHaveIndependentAnswers'),
            (email, 'TheLinkOpensThePageInAnotherBrowser'),
            (email, 'AnyOtherAddressLeadsToTheOverview(page: null)'),
            (email, 'AnyOtherAddressLeadsToTheOverview(page: "https://evil.example/app/")'),
            (email, 'AnyOtherAddressLeadsToTheOverview(page: "/connect/authorize?client_id=somebody-elses-app")'),
            (email, 'AProviderSignInKeepsThePageThroughThatStepToo(provider: GitHub, page: "/app/approve/r1", expected: "/app/approve/r1")'),
            (email, 'AProviderSignInKeepsThePageThroughThatStepToo(provider: Google, page: "/app/approve/r1", expected: "/app/approve/r1")'),
            (email, 'AProviderSignInKeepsThePageThroughThatStepToo(provider: GitHub, page: "/connect/authorize?client_id=app", expected: "/connect/authorize?client_id=app")'),
            (email, 'AProviderSignInKeepsThePageThroughThatStepToo(provider: Google, page: "/connect/authorize?client_id=app", expected: "/connect/authorize?client_id=app")'),
            (email, 'AProviderSignInKeepsThePageThroughThatStepToo(provider: GitHub, page: "https://evil.example/app/", expected: "/app/")'),
            (email, 'OlderConsoleCanStillAnswerWithoutSendingAnIdentifier(decision: "confirm")'),
            (email, 'OlderConsoleCanStillAnswerWithoutSendingAnIdentifier(decision: "cancel")'),
            (email, 'ALateDecisionResponseKeepsTheNewerPage(decision: "confirm", beforeUpgrade: False)'),
            (email, 'ALateDecisionResponseKeepsTheNewerPage(decision: "cancel", beforeUpgrade: False)'),
            (email, 'ALateDecisionResponseKeepsTheNewerPage(decision: "confirm", beforeUpgrade: True)'),
            (email, 'ALateDecisionResponseKeepsTheNewerPage(decision: "cancel", beforeUpgrade: True)'),
            (email, 'ThePageSurvivesTheStepThatLinksTwoAccounts'),
            (email, 'RefusingThatStepLinksNothing_AndTheNextLetterOpensItsOwnPage'),
            (email, 'APageTooLongForTheCookieIsDroppedAndTheStepStillWorks'),
            (email, 'ADecisionInAnOlderTabLeavesTheNewerPageAlone(decision: "cancel", beforeUpgrade: False)'),
            (email, 'ADecisionInAnOlderTabLeavesTheNewerPageAlone(decision: "confirm", beforeUpgrade: False)'),
            (email, 'ADecisionInAnOlderTabLeavesTheNewerPageAlone(decision: "cancel", beforeUpgrade: True)'),
            (email, 'ADecisionInAnOlderTabLeavesTheNewerPageAlone(decision: "confirm", beforeUpgrade: True)'),
            (web, 'RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody(telemetry: False, afterUpdate: False, transient: False)'),
            (web, 'RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody(telemetry: False, afterUpdate: True, transient: False)'),
            (web, 'RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody(telemetry: True, afterUpdate: False, transient: False)'),
            (web, 'RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody(telemetry: True, afterUpdate: True, transient: False)'),
            (web, 'RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody(telemetry: False, afterUpdate: False, transient: True)'),
            (web, 'RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody(telemetry: False, afterUpdate: True, transient: True)'),
            (web, 'RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody(telemetry: True, afterUpdate: False, transient: True)'),
            (web, 'RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody(telemetry: True, afterUpdate: True, transient: True)'),
            (web, 'RegisteredActionHttpDelayedReturnConfirmationKeepsExactOutstandingWrite(telemetry: False, timeOut: False)'),
            (web, 'RegisteredActionHttpDelayedReturnConfirmationKeepsExactOutstandingWrite(telemetry: False, timeOut: True)'),
            (web, 'RegisteredActionHttpDelayedReturnConfirmationKeepsExactOutstandingWrite(telemetry: True, timeOut: False)'),
            (web, 'RegisteredActionHttpDelayedReturnConfirmationKeepsExactOutstandingWrite(telemetry: True, timeOut: True)'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: False, change: "worker")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: False, change: "withdraw")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: False, change: "close")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: False, change: "invalidate")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: False, change: "late-withdraw")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: False, change: "late-close")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: False, change: "late-invalidate")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: True, change: "worker")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: True, change: "withdraw")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: True, change: "close")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: True, change: "invalidate")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: True, change: "late-withdraw")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: True, change: "late-close")'),
            (web, 'RegisteredActionHttpRejectsStaleWitnessBeforeWrite(telemetry: True, change: "late-invalidate")'),
            (web, 'RegisteredActionHttpWithholdsAfterInvalidationDuringFinalBinding(telemetry: False)'),
            (web, 'RegisteredActionHttpWithholdsAfterInvalidationDuringFinalBinding(telemetry: True)'),
            (web, 'RegisteredActionHttpCancellationAtDispatchNeverBecomesAServerError(telemetry: False)'),
            (web, 'RegisteredActionHttpCancellationAtDispatchNeverBecomesAServerError(telemetry: True)'),
            (web, 'RegisteredActionHttpLosesBothInvocationAcknowledgements(telemetry: False, afterUpdate: False)'),
            (web, 'RegisteredActionHttpLosesBothInvocationAcknowledgements(telemetry: False, afterUpdate: True)'),
            (web, 'RegisteredActionHttpLosesBothInvocationAcknowledgements(telemetry: True, afterUpdate: False)'),
            (web, 'RegisteredActionHttpLosesBothInvocationAcknowledgements(telemetry: True, afterUpdate: True)'),
            (web, 'RegisteredActionHttpLosesBothReturnProgressAcknowledgementsWithoutInventingConfirmation(telemetry: False, afterUpdate: False)'),
            (web, 'RegisteredActionHttpLosesBothReturnProgressAcknowledgementsWithoutInventingConfirmation(telemetry: False, afterUpdate: True)'),
            (web, 'RegisteredActionHttpLosesBothReturnProgressAcknowledgementsWithoutInventingConfirmation(telemetry: True, afterUpdate: False)'),
            (web, 'RegisteredActionHttpLosesBothReturnProgressAcknowledgementsWithoutInventingConfirmation(telemetry: True, afterUpdate: True)'),
            (web, 'RegisteredActionHttpNextCallWaitsForFirstWriteDecision(telemetry: False)'),
            (web, 'RegisteredActionHttpConcurrentReturnsEachAuthorizedResultExactlyOnce(telemetry: False, width: 2)'),
            (web, 'RegisteredActionHttpConcurrentReturnsEachAuthorizedResultExactlyOnce(telemetry: False, width: 4)'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: False, stage: "local")'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: False, stage: "http")'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: False, stage: "remove")'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: False, stage: "cancel")'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: False, stage: "expire")'),
            (web, 'RegisteredActionHttpNextCallWaitsForFirstWriteDecision(telemetry: True)'),
            (web, 'RegisteredActionHttpConcurrentReturnsEachAuthorizedResultExactlyOnce(telemetry: True, width: 2)'),
            (web, 'RegisteredActionHttpConcurrentReturnsEachAuthorizedResultExactlyOnce(telemetry: True, width: 4)'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: True, stage: "local")'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: True, stage: "http")'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: True, stage: "remove")'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: True, stage: "cancel")'),
            (web, 'RegisteredActionHttpRechecksOwnerAfterNeighborSettles(telemetry: True, stage: "expire")'),
            (web, 'RegisteredActionHttpPeerAppKeepsItsOwnResponseAfterTargetedRevocation(telemetry: False)'),
            (web, 'RegisteredActionHttpPeerAppKeepsItsOwnResponseAfterTargetedRevocation(telemetry: True)'),
            (web, 'RegisteredActionHttpReceiverRejectsRestoredDecisionBeforeHttp(telemetry: False)'),
            (web, 'RegisteredActionHttpReceiverRejectsRestoredDecisionBeforeHttp(telemetry: True)'),
            (web, 'RegisteredActionHttpReplacementGrantCannotInheritAReadyResponse(telemetry: False, originalFirst: False)'),
            (web, 'RegisteredActionHttpReplacementGrantCannotInheritAReadyResponse(telemetry: False, originalFirst: True)'),
            (web, 'RegisteredActionHttpReplacementGrantCannotInheritAReadyResponse(telemetry: True, originalFirst: False)'),
            (web, 'RegisteredActionHttpReplacementGrantCannotInheritAReadyResponse(telemetry: True, originalFirst: True)'),
            (web, 'RegisteredActionHttpReopenKeepsOldReplyOutOfNewSession(telemetry: False, originalFirst: False)'),
            (web, 'RegisteredActionHttpReopenKeepsOldReplyOutOfNewSession(telemetry: False, originalFirst: True)'),
            (web, 'RegisteredActionHttpReopenKeepsOldReplyOutOfNewSession(telemetry: True, originalFirst: False)'),
            (web, 'RegisteredActionHttpReopenKeepsOldReplyOutOfNewSession(telemetry: True, originalFirst: True)'),
            (web, 'RegisteredActionHttpReturnsExactSelectedBytesInBothTelemetryModes(telemetry: False)'),
            (web, 'RegisteredActionHttpReturnsExactSelectedBytesInBothTelemetryModes(telemetry: True)'),
            (web, 'RegisteredActionHttpPreservesErrorDataAndDistinguishesRefusal(telemetry: False)'),
            (web, 'RegisteredActionHttpPreservesErrorDataAndDistinguishesRefusal(telemetry: True)'),
            (web, 'RegisteredActionHttpKeepsHiddenAndOrdinaryCallsAndNotificationsSeparate(telemetry: False)'),
            (web, 'RegisteredActionHttpKeepsHiddenAndOrdinaryCallsAndNotificationsSeparate(telemetry: True)'),
            (web, 'RegisteredActionHttpRemainsClosedWithoutDeliveryOptIn(telemetry: False)'),
            (web, 'RegisteredActionHttpRemainsClosedWithoutDeliveryOptIn(telemetry: True)'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: False, outcome: "return")'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: True, outcome: "return")'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: False, outcome: "lost-commit")'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: True, outcome: "lost-commit")'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: False, outcome: "cancel")'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: True, outcome: "cancel")'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: False, outcome: "expire")'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: True, outcome: "expire")'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: False, outcome: "withdraw")'),
            (web, 'RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap(telemetry: True, outcome: "withdraw")'),
            (web, 'RegisteredActionHttpStopsBeforeSendingTheAnswer(telemetry: False, stage: "binding")'),
            (web, 'RegisteredActionHttpStopsBeforeSendingTheAnswer(telemetry: True, stage: "binding")'),
            (web, 'RegisteredActionHttpStopsBeforeSendingTheAnswer(telemetry: False, stage: "admission")'),
            (web, 'RegisteredActionHttpStopsBeforeSendingTheAnswer(telemetry: True, stage: "admission")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: False, outcome: "stop")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: True, outcome: "stop")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: False, outcome: "stop-partial")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: True, outcome: "stop-partial")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: False, outcome: "return")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: True, outcome: "return")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: False, outcome: "withdraw")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: True, outcome: "withdraw")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: False, outcome: "partial")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: True, outcome: "partial")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: False, outcome: "cancel")'),
            (web, 'RegisteredActionHttpOrdersTheEditWithWriterInvocation(telemetry: True, outcome: "cancel")'),
            (web, 'RegisteredActionHttpFullHistoryKeepsTheAdmittedReplyAndRefusesTheNextStart(telemetry: False)'),
            (web, 'RegisteredActionHttpFullHistoryKeepsTheAdmittedReplyAndRefusesTheNextStart(telemetry: True)'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: False, change: "remove")'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: True, change: "remove")'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: False, change: "restore")'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: True, change: "restore")'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: False, change: "close")'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: True, change: "close")'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: False, change: "withdraw")'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: True, change: "withdraw")'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: False, change: "generation")'),
            (web, 'RegisteredActionHttpRejectsAChangedDecisionBeforeReservation(telemetry: True, change: "generation")'),
            (catalog, 'ActionHttpRpcOrdinaryCallSelectsOnceAndRechecksTheOriginalTicket'),
            (catalog, 'ActionHttpRpcCancelledAuthorityReadDoesNotWaitForProviderOrStartTheTool'),
            (web, 'ServiceDeliveryChecksDirectoryDeadlineAcrossTheFinalBindingRead(expired: False)'),
            (web, 'ServiceDeliveryChecksDirectoryDeadlineAcrossTheFinalBindingRead(expired: True)'),
            (web, 'ActionHttpRpcApprovedReplyUsesItsOwnWindowAfterAQueuedWrite'),
            (web, 'ActionHttpRpcStoppingTheAggregatorCancelsTheSourceWhileTheCallerRemainsLive'),
            (web, 'ActionHttpRpcPreservesOneSelectedCallAndValidatesBothWireForms'),
            (web, 'ActionHttpRpcHiddenAndUnknownAreIdenticalAndNotificationHasNoWrite'),
            (grants, "ApproveAccessRequest_ReplacesAGrantOfAnotherDefinition_InPostgres"),
            (storage, 'MemberCombinedLatestMigrationTargetMatchesSnapshot'),
            (storage, 'MagicLinkReturnPathPreservesEmployeeActionAndTransferHistory'),
            (storage, 'MemberCombinedUpgradePreservesActionHistoryAndSupportsBothFlags'),
            (storage, 'MemberCombinedUpgradeAcceptsOldAndNewPublisherRows'),
            (storage, 'MemberCombinedUpgradePreservesExistingOwnerFlagsWhenAddingEarlierEmployeeMigrations'),
            (storage, 'MemberCombinedUpgradePreservesExistingPublisherWhenAddingEarlierEmployeeMigrations'),
            (storage, 'MemberCombinedRefusedRollbackKeepsOwnerDecisionsAndOriginalActionIdentities'),
            (storage, 'MemberCombinedRollbackOrdersEachOwnerFlagBeforeDroppingColumns(server: True, session: False)'),
            (storage, 'MemberCombinedRollbackOrdersEachOwnerFlagBeforeDroppingColumns(server: False, session: True)'),
            (storage, 'MemberCombinedRollbackOrdersEachOwnerFlagBeforeDroppingColumns(server: False, session: False)'),
            (storage, 'MemberCombinedRollbackRefusesAnOutdatedViewOfOwnerSettings'),
            (storage, 'MemberActionHttpOutputUpgradePreservesOrdinaryWritesAndLocalHistory'),
            (storage, 'MemberActionHttpOutputBindsOneWriteAndRollsBackMismatchesAndCoverage'),
            (storage, 'MemberActionHttpOutputRequiresReceiverInvocationAndNeverConfirmsSkipOrUncertainty'),
            (rules, "ServiceWideIsExplicitAndDistinctFromRestrictedWithNoSelections"),
            (rules, "CanonicalBytesPreserveOrdinalNamesAndDotNetGuidLayoutWithoutSharingBuffers"),
            (rules, "OnlyTheOriginalScopeAndEveryExactSelectedGenerationMatch"),
            (rules, "InvalidEditsAndIncoherentScopesNeverBecomePolicies"),
            (rules, "RejectNoncanonicalDuplicateTruncatedAndCorruptStorageAsAWhole"),
            (rules, "BothLimitsAreInclusiveAndAnUnboundedSourceStopsAtTheFirstExcessRule"),
            (recipient, 'TransferInboxReceivesImmediatelyAfterSubscription'),
            (recipient, 'ObservedConnectionInboxReceivesImmediatelyAfterSubscription'),
            (recipient, 'TransferFramesShareTheOrderedConnectionInbox'),
            (recipient, 'TransferInboxSkipsIneligibleEnvelopesAndKeepsReading'),
            (routing, 'HttpReplyWaitingForASiblingStaysWithItsOriginalReceiver(outcome: "withdraw")'),
            (routing, 'HttpReplyWaitingForASiblingStaysWithItsOriginalReceiver(outcome: "replace")'),
            (routing, 'HttpReplyWaitingForASiblingStaysWithItsOriginalReceiver(outcome: "stop")'),
            (routing, 'NatsEmployeeRegistrationWaitsForConfirmationAndCancelsOnlyItsOwnInboxes(stage: "connection")'),
            (routing, 'NatsEmployeeRegistrationWaitsForConfirmationAndCancelsOnlyItsOwnInboxes(stage: "transfer")'),
            (routing, 'NatsEmployeeRegistrationWaitsForConfirmationAndCancelsOnlyItsOwnInboxes(stage: "reply")'),
            (routing, 'NatsEmployeeRegistrationWaitsForConfirmationAndCancelsOnlyItsOwnInboxes(stage: "readiness")'),
            (routing, 'NatsEmployeeRegistrationRejectsAnInboxClosedDuringFinalConfirmation(closed: "transfer")'),
            (routing, 'NatsEmployeeRegistrationRejectsAnInboxClosedDuringFinalConfirmation(closed: "reply")'),
            (routing, 'NatsEmployeeRegistrationRejectsAnInboxClosedDuringFinalConfirmation(closed: "readiness")'),
            (routing, 'NatsObservedInboxClosedDuringConfirmationIsRejected'),
            (routing, 'NatsObservedConfirmationTimeoutAwaitsUnsubscribe'),
            (routing, 'NatsObservedConfirmationFailureSurfacesFailedCleanup'),
            (routing, 'TransferCloseCanceledSetupDoesNotReportUnreadTransfers'),
            (routing, 'ActionSubscriptionDrainsOnlyExactBufferedPacketsWithLiveDeadline'),
            (routing, 'ActionSubscriptionRecoversAfterReadinessReplyFailure(replyCanceled: False)'),
            (routing, 'ActionSubscriptionRecoversAfterReadinessReplyFailure(replyCanceled: True)'),
            (routing, 'ActionSubscriptionLateSetupWaitsForBothInboxes'),
            (routing, 'ActionSubscriptionPublishesOnceAndPropagatesUncertainty'),
            (routing, 'ActionSubscriptionReadinessRequiresOriginalBoundReceiver'),
            (web, 'ActionCancellationAfterInvocationCannotSettleAnOutstandingCallback'),
            (web, 'ActionCancellationAfterStartPreservesTheSecondWaiterAndTracksSourceReturn(ignoresCancellation: False)'),
            (web, 'ActionCancellationAfterStartPreservesTheSecondWaiterAndTracksSourceReturn(ignoresCancellation: True)'),
            (web, 'ActionCancellationAtCapacityNeverReopensAnUntrackedAttempt'),
            (web, 'ActionCancellationBeforeRegistrationConsumesOnlyTheExactAttempt'),
            (web, 'ActionCancellationDuringCommittedStartReservationRecordsASkip'),
            (web, 'ActionCancellationDuringReceiverAdmissionWithholdsWithoutClosingTheSession'),
            (web, 'ActionCancellationLeavesThePushQueueWithoutWaitingForAnotherWriter'),
            (web, 'ActionWaiterStopsDuringDelayedAcknowledgementWithoutStallingTheNextRead(expire: False)'),
            (web, 'ActionWaiterStopsDuringDelayedAcknowledgementWithoutStallingTheNextRead(expire: True)'),
            (web, 'ActionWaiterCloseAfterReplyInterruptsTheDelayedAcknowledgement'),
            (web, 'ActionWaiterAcceptsOnlyTypedSourceAndBindsTheClientId'),
            (web, 'ActionWaiterAcceptsTheClaimedRemoteReplyOnce'),
            (web, 'ActionWaiterBindsTheRewrittenResourceAndPreservesTheReceipt'),
            (web, 'ActionWaiterCancellationDuringSelectionDoesNotInvalidateItsOpening'),
            (web, 'ActionWaiterCancelsOnlyTheQueuedOrAlreadyRunningRead(cancelRunning: False)'),
            (web, 'ActionWaiterCancelsOnlyTheQueuedOrAlreadyRunningRead(cancelRunning: True)'),
            (web, 'ActionWaiterCloseRetiresTheOldCallBeforeAReplacementCanRead'),
            (web, 'ActionWaiterDeadlineAlsoCoversTheLastPermissionRead'),
            (web, 'ActionWaiterExactLocalLimitStillRequiresRoomForTheTransferHeader'),
            (web, 'ActionWaiterIgnoresFragmentsOrdinaryResponsesAndWrongReceipts'),
            (web, 'ActionWaiterLeavesThePublicDispatchersClosedAndRejectsInvalidRequests'),
            (web, 'ActionWaiterLosingTheOriginalWorkerStampCannotAdmitAnOldReply'),
            (web, 'ActionWaiterOversizedReplyCompletesWithOnlyTheMatchingRefusal(lineBytes: 1048577)'),
            (web, 'ActionWaiterOversizedReplyCompletesWithOnlyTheMatchingRefusal(lineBytes: 2097152)'),
            (web, 'ActionWaiterPreservesTheExactErrorData(kind: "absent")'),
            (web, 'ActionWaiterPreservesTheExactErrorData(kind: "nested")'),
            (web, 'ActionWaiterPreservesTheExactErrorData(kind: "null")'),
            (web, 'ActionWaiterRechecksAfterTheCallbackAndTheForwardingDecision(callbackAccepted: False)'),
            (web, 'ActionWaiterRechecksAfterTheCallbackAndTheForwardingDecision(callbackAccepted: True)'),
            (web, 'ActionWaiterRemoteOversizeDoesNotPublishARefusalOrReserveOutput'),
            (web, 'ActionWaiterSameClientIdOnTwoApplicationsCannotCrossComplete'),
            (web, 'ActionWaiterSkippedLocalOutputOnlyReleasesTheGenericRefusal'),
            (web, 'ActionWaiterWaitsForInvocationAndRetainsUnconfirmedHistory(recovered: False)'),
            (web, 'ActionWaiterWaitsForInvocationAndRetainsUnconfirmedHistory(recovered: True)'),
            (routing, 'ActionReceiptCallbackPreservesTrackedOrdinaryDeliveryAndTypedRpcOutcome'),
            (routing, 'ActionReceiptPreservesDispatchBytesDigestAndRefusalAcrossOrleansSerialization(scenario: "error-absent")'),
            (routing, 'ActionReceiptPreservesDispatchBytesDigestAndRefusalAcrossOrleansSerialization(scenario: "error-nested")'),
            (routing, 'ActionReceiptPreservesDispatchBytesDigestAndRefusalAcrossOrleansSerialization(scenario: "error-null")'),
            (routing, 'ActionReceiptPreservesDispatchBytesDigestAndRefusalAcrossOrleansSerialization(scenario: "null-result")'),
            (routing, 'ActionReceiptPreservesDispatchBytesDigestAndRefusalAcrossOrleansSerialization(scenario: "ok")'),
            (routing, 'ActionReceiptPreservesDispatchBytesDigestAndRefusalAcrossOrleansSerialization(scenario: "refusal")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "batch")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "both")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "duplicate-data")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "duplicate-id")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "duplicate-result")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "method")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "null-message")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "other-id")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "text-code")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "text-id")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "trailing")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "version")'),
            (routing, 'ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest(scenario: "whitespace")'),
            (routing, 'ActionReceiptRejectsWrongDigestIncompleteIdentityOversizeAndFalseRefusal'),
            (routing, 'ActionReceiptRpcUsesOneGrainIdentityAndPreservesCompleteReply'),
            (routing, 'ActionSubscriptionRequiresCanonicalCompletePacket'),
            (storage, 'MemberActionTransferBindsOnePublicationAndRejectsOldClaimsAndMixedReceipts'),
            (storage, 'MemberActionTransferHasOneInitialRouteEvenAfterThePendingHoldClears'),
            (storage, 'MemberActionTransferSerializesReceiverAdmissionAndWithholdingInBothOrders'),
            (storage, 'MemberActionTransferUpgradePreservesOldWritersAndLocalHistory'),
            (web, 'ActionTransferASecondCompanyCanReturnWhileFirstReceiverWaits'),
            (web, 'ActionTransferOverflowKeepsMissingReplyPendingAfterDrain'),
            (web, 'ActionTransferWaitsForNeighborWithoutRepeatingDelivery(stage: "publication")'),
            (web, 'ActionTransferWaitsForNeighborWithoutRepeatingDelivery(stage: "receiver")'),
            (web, 'ActionTransferEarlyReceiptWaitsForPublicationInvocation'),
            (web, 'ActionTransferEditBeforePublicationDoesNotSendOrFallback(sourceError: False)'),
            (web, 'ActionTransferEditBeforePublicationDoesNotSendOrFallback(sourceError: True)'),
            (web, 'ActionTransferExactAndAlteredPacketsCannotRepeatCallback'),
            (web, 'ActionTransferRetriesOnlyTheOriginalFinishAfterAStorageFailure(loss: "before")'),
            (web, 'ActionTransferRetriesOnlyTheOriginalFinishAfterAStorageFailure(loss: "after")'),
            (web, 'ActionTransferRetriesOnlyTheOriginalFinishAfterAStorageFailure(loss: "both")'),
            (web, 'ActionTransferFaultedReceiverCannotRepeatOrSettleFromPublisherReturn'),
            (web, 'ActionTransferIncompatibleRemotePeerCannotReceiveRestrictedReply(target: "ordinary")'),
            (web, 'ActionTransferIncompatibleRemotePeerCannotReceiveRestrictedReply(target: "unbound")'),
            (web, 'ActionTransferLostReturnLeavesOnlyTheOriginalObligation(stage: "publication")'),
            (web, 'ActionTransferLostReturnLeavesOnlyTheOriginalObligation(stage: "receiver")'),
            (web, 'ActionTransferMissingReservationReplyProvesSkipBeforeInvocation(stage: "publication")'),
            (web, 'ActionTransferMissingReservationReplyProvesSkipBeforeInvocation(stage: "receiver")'),
            (web, 'ActionTransferPublicationExcludesLocalAndOrdinaryCompletion'),
            (web, 'ActionTransferRetainsUnchargedAttemptsAtCapacityWithoutEviction'),
            (web, 'ActionTransferNewLocalRoutePreventsPublicationWithoutFallback'),
            (web, 'ActionTransferClosingDuringAdmissionWithholdsTheClaimedReply(withdraw: False)'),
            (web, 'ActionTransferClosingDuringAdmissionWithholdsTheClaimedReply(withdraw: True)'),
            (web, 'ActionTransferLocalCallbackUnregisterDoesNotCloseReplacement'),
            (web, 'ActionTransferMismatchedReceiptCannotTakeTheFirstClaim'),
            (web, 'ActionTransferPublicationMayReturnButReceiverWithholdsAfterPolicyEdit(sourceError: False, restore: False)'),
            (web, 'ActionTransferPublicationMayReturnButReceiverWithholdsAfterPolicyEdit(sourceError: False, restore: True)'),
            (web, 'ActionTransferPublicationMayReturnButReceiverWithholdsAfterPolicyEdit(sourceError: True, restore: True)'),
            (web, 'ActionTransferReservationOrdersTheEditUntilItsInvocation(stage: "publication")'),
            (web, 'ActionTransferReservationOrdersTheEditUntilItsInvocation(stage: "receiver")'),
            (web, 'ActionTransferTypedReceiverInvokedBeforeEditMayReturnAfterEdit(sourceError: False)'),
            (web, 'ActionTransferTypedReceiverInvokedBeforeEditMayReturnAfterEdit(sourceError: True)'),
            (web, 'ActionTransferWithdrawInsideCallbackDrainsOnlyOriginalRegistration'),
            (web, 'ActionOutputBindsOnlyOneCompleteResponseAndFreezesErrorData'),
            (web, 'ActionOutputIncompatibleReceiverCannotReceiveResultOrRefusal(target: "missing", sourceRefused: False)'),
            (web, 'ActionOutputIncompatibleReceiverCannotReceiveResultOrRefusal(target: "missing", sourceRefused: True)'),
            (web, 'ActionOutputIncompatibleReceiverCannotReceiveResultOrRefusal(target: "ordinary", sourceRefused: False)'),
            (web, 'ActionOutputIncompatibleReceiverCannotReceiveResultOrRefusal(target: "ordinary", sourceRefused: True)'),
            (web, 'ActionOutputIncompatibleReceiverCannotReceiveResultOrRefusal(target: "unbound", sourceRefused: False)'),
            (web, 'ActionOutputIncompatibleReceiverCannotReceiveResultOrRefusal(target: "unbound", sourceRefused: True)'),
            (web, 'ActionOutputInvokedBeforeEditMayReturnAfterEdit(sourceError: False)'),
            (web, 'ActionOutputInvokedBeforeEditMayReturnAfterEdit(sourceError: True)'),
            (web, "ActionOutputGrainLimitAppliesOnlyToTheAdmittedReply(remove: False)"),
            (web, "ActionOutputGrainLimitAppliesOnlyToTheAdmittedReply(remove: True)"),
            (web, "ActionOutputExactRetryCannotRepeatAResultOrFailedRefusal(refusal: False)"),
            (web, "ActionOutputExactRetryCannotRepeatAResultOrFailedRefusal(refusal: True)"),
            (web, 'ActionOutputLimitSendsBothControlMessagesAfterReleasingTheWriter'),
            (web, 'ActionOutputNoCompletionBeforeReturnEvenAfterTheReceiverDrains'),
            (web, 'ActionOutputNoRetryAfterUncertainOrDeclinedCallback(outcome: "decline")'),
            (web, 'ActionOutputNoRetryAfterUncertainOrDeclinedCallback(outcome: "fault")'),
            (web, 'ActionOutputNoRetryAfterUncertainOrDeclinedCallback(outcome: "throw")'),
            (web, 'ActionOutputReservationHoldsEditOnlyUntilInvocation(change: "lost-commit")'),
            (web, 'ActionOutputReservationHoldsEditOnlyUntilInvocation(change: "observation")'),
            (web, 'ActionOutputReservationHoldsEditOnlyUntilInvocation(change: "unbound")'),
            (web, 'ActionOutputReservationHoldsEditOnlyUntilInvocation(change: "unchanged")'),
            (web, 'ActionOutputWaitingForAnnaReceiverDoesNotDelayBorisOnTheSameProxy'),
            (web, 'ActionOutputWithheldContentDoesNotUseTheRefusalsByteBudget'),
            (web, 'ActionOutputWithholdsAfterReceiverWaitWhenPolicyChanges(sourceError: False, restoreWhileWaiting: False)'),
            (web, 'ActionOutputWithholdsAfterReceiverWaitWhenPolicyChanges(sourceError: False, restoreWhileWaiting: True)'),
            (web, 'ActionOutputWithholdsAfterReceiverWaitWhenPolicyChanges(sourceError: True, restoreWhileWaiting: False)'),
            (web, 'ActionOutputWithholdsAfterReceiverWaitWhenPolicyChanges(sourceError: True, restoreWhileWaiting: True)'),
            (web, "ActionStartFailedAcknowledgementsKeepWorkerUntilHttpReturns(committed: False)"),
            (web, "ActionStartFailedAcknowledgementsKeepWorkerUntilHttpReturns(committed: True)"),
            (web, "ActionStartReservationAndPolicyEditSerializeAtCommit(editFirst: False)"),
            (web, "ActionStartReservationAndPolicyEditSerializeAtCommit(editFirst: True)"),
            (web, "ActionStartPendingAnnaDoesNotDelayBorisOnTheSameProxy"),
            (web, "ActionStartWithholdsAReplyToAnotherRequestWithoutClosingTheService"),
            (web, "ActionStartLostCommitAcknowledgementNeverGrantsPermissionToSend"),
            (web, "ActionStartPendingWorkerCannotInstallAReplacementOrUseRetiredEvidence"),
            (web, "ActionStartExpiredReviewCannotBeRenewedByAQueuedRequest"),
            (web, "ActionStartRetirementWaitsForOriginalWorkerDespiteOtherwiseCompleteHistory"),
            (web, "ActionStartUnresolvedAttemptBlocksOnlyAConflictingEditWithoutWritingAReceipt"),
            (web, "ActionStartCannotSubstituteDecisionOrObservationWhileKeepingAValidWorker"),
            (web, 'ActionStartDatabaseInterruptionNeverConfirmsOrReplaysTheCall(phase: "before")'),
            (web, 'ActionStartDatabaseInterruptionNeverConfirmsOrReplaysTheCall(phase: "after")'),
            (web, 'ActionStartFinalGateDistinguishesSkipFromUncertainInvocation(reason: "cancel")'),
            (web, 'ActionStartFinalGateDistinguishesSkipFromUncertainInvocation(reason: "stale")'),
            (web, 'ActionStartFinalGateDistinguishesSkipFromUncertainInvocation(reason: "throw")'),
            (web, "QueuedActionRestoringTheSameNameCannotReviveAnOldReadOrItsReply"),
            (web, 'QueuedActionRechecksAfterWaitingAndAllowsAFreshRead(changed: "cancel")'),
            (web, 'QueuedActionRechecksAfterWaitingAndAllowsAFreshRead(changed: "observation")'),
            (web, 'QueuedActionRechecksAfterWaitingAndAllowsAFreshRead(changed: "notification")'),
            (web, 'QueuedActionRechecksAfterWaitingAndAllowsAFreshRead(changed: "generation")'),
            (web, "QueuedActionLostHttpReplyCannotReplayTheAttemptOrReuseItsBackendId"),
            (web, "QueuedActionWorkerStopDrainsTheQueueWithoutStartingItOnReconnect"),
            (web, "QueuedActionAnotherEmployeeAppAndOrganizationProgressWhileAnnaWaits"),
            (web, "QueuedActionOrganizationBurstPreservesEachAttemptAndIndependentReplies"),
            (web, "QueuedActionAReplacementGrantCannotInheritTheWithdrawnQueue"),
            (storage, "MemberActionOutputUpgradeAndEmptyRollbackPreserveStartHistory"),
            (storage, "MemberActionOutputBindsStartedAttemptAndPreservesInvocationHistory"),
            (storage, "MemberActionStartUpgradeAndEmptyRollbackPreserveExistingApprovals"),
            (storage, "MemberActionStartRequiresOriginalExecutionAndSingleUseReservation"),
            (storage, "MemberActionStartRefusedRollbackPreservesCrossOrganizationIdentities"),
            (storage, "MemberActionCapacitySeedsRetainedStartsAndPreservesPriorGrant"),
            (storage, "MemberActionCapacityKeepsAnotherOrganizationMovingUnderRepeatedContention"),
            (storage, "MemberActionCapacityKeepsPriorRepliesAndRejectsUnsafeRollback"),
            (storage, "MemberActionCapacityIncludesWritersAroundUpgradeAndRejectsStaleSnapshots"),
            (storage, "MemberActionCapacityOrdersTwoGrantsWithoutDelayingAnotherOrganization(commit: True)"),
            (storage, "MemberActionCapacityOrdersTwoGrantsWithoutDelayingAnotherOrganization(commit: False)"),
            (storage, "MemberActionCapacityOrdersFirstLimitBeforeRollback(commit: True)"),
            (storage, "MemberActionCapacityOrdersFirstLimitBeforeRollback(commit: False)"),
            (web, "MemberActionPolicyDecisionCommitsOnceAndRejectsStaleChoices"),
            (web, "MemberActionPolicyConcurrentEditorsHaveOneWinner"),
            (web, "MemberActionPolicyIsBoundToOneOrganizationAppAndGrantAcrossRestart"),
            (web, "MemberActionPolicyWithdrawalPreservesAnotherEmployeeOnTheSameAppAndService"),
            (web, "MemberActionPolicyDetectsAReadStartingDuringSave"),
            (web, 'MemberActionPolicyRejectsSaveWhenReviewChanges(change: "withdrawal")'),
            (web, 'MemberActionPolicyRejectsSaveWhenReviewChanges(change: "publication")'),
            (web, 'MemberActionPolicyRejectsSaveWhenReviewChanges(change: "owner")'),
            (web, 'MemberActionPolicyRejectsSaveWhenReviewChanges(change: "expiry")'),
            (web, 'MemberActionPolicyRejectsSaveWhenReviewChanges(change: "observation")'),
            (web, "MemberActionPolicyRejectsExpiryWhileWaitingForAudit"),
            (web, "MemberActionPolicyWaitsForSessionClosureWithoutBlockingIt"),
            (web, "MemberActionPolicyResolvesTenThousandActionsInBoundedReads"),
            (web, "MemberActionPolicyRequiresFreshEvidenceButKeepsAnAuthorizedReceipt"),
            (web, "EmployeeActionReaderDirectSelectionAndCatalogExposeOnlySelectedOriginalDefinitions"),
            (web, "EmployeeActionReaderPendingSelectionCannotResumeAfterDecisionIsRestored"),
            (web, "EmployeeActionReaderRequiresExplicitCompatibilityAndCurrentAuthority"),
            (web, "EmployeeActionReaderBindsTheOriginalAdmissionWithoutAnOwnerSession"),
            (web, "EmployeeActionReaderEmptyRestrictedChoiceDoesNotFallBackToServiceWide"),
            (web, "EmployeeActionReaderWithholdsDamagedMissingAndUnreadablePolicy"),
            (web, "EmployeeActionReaderRequiresFiniteObservationLifetime"),
            (web, 'EmployeeActionReaderRechecksAfterTheLastWorkerRead(change: "head")'),
            (web, 'EmployeeActionReaderRechecksAfterTheLastWorkerRead(change: "gap")'),
            (web, 'EmployeeActionReaderRechecksAfterTheLastWorkerRead(change: "pending")'),
            (web, 'EmployeeActionReaderRechecksAfterTheLastWorkerRead(change: "disconnected")'),
            (web, 'EmployeeActionReaderRechecksAfterTheLastWorkerRead(change: "finished")'),
            (web, 'EmployeeActionReaderRechecksAfterTheLastWorkerRead(change: "expiry")'),
            (web, 'EmployeeActionReaderRechecksAfterTheLastWorkerRead(change: "employee")'),
            (web, 'EmployeeActionReaderRechecksAfterTheLastWorkerRead(change: "owner")'),
            (web, 'EmployeeActionReaderRechecksAfterTheLastWorkerRead(change: "source")'),
            (web, "EmployeeActionReaderKeepsTwoEmployeesOnTheSameServiceIndependent"),
            (web, "EmployeeActionReaderKeepsOtherOrganizationAppAndReplacementAdmissionIndependent"),
            (web, "EmployeeActionReaderCatalogAndDirectSelectionHaveBoundedReads"),
            (web, "EmployeeActionReaderUsesTwoSnapshotsAndReleasesConnectionsBeforeWorkerReads"),
            (web, "EmployeeActionReaderRequiresMatchingExecutionAndChangeVersionAcrossWaits"),
            (web, "EmployeeActionReaderStopsWaitingForAnUnresponsiveWorkerAndPropagatesCallerCancellation"),
            (web, "EmployeeActionReaderReevaluatesTheGenerationAfterACompleteObservation"),
            (web, "EmployeeCatalogColdConfirmationDistinguishesEmptyChoicesFromLostEvidence"),
            (web, "EmployeeCatalogDirectCallsAndPublicListShareTheDurableChoice"),
            (web, "EmployeeCatalogIdleReopenRequiresItsOwnOrdinaryRegistration"),
            (web, "EmployeeCatalogTwoApplicationsForOneEmployeeKeepIndependentChoices"),
            (web, "EmployeeCatalogIdleReopenRejectsExplicitEnrollmentAndRestrictedChoiceOnCompatibleApproval(enrolled: False)"),
            (web, "EmployeeCatalogIdleReopenRejectsExplicitEnrollmentAndRestrictedChoiceOnCompatibleApproval(enrolled: True)"),
            (web, "EmployeeCatalogSelectionCannotSurviveAChangedDecisionDuringWorkerWait(attributed: False)"),
            (web, "EmployeeCatalogSelectionCannotSurviveAChangedDecisionDuringWorkerWait(attributed: True)"),
            (web, "EmployeeCatalogSelectionCannotSurviveLostConfirmationDuringWait(attributed: False, list: False)"),
            (web, "EmployeeCatalogSelectionCannotSurviveLostConfirmationDuringWait(attributed: True, list: False)"),
            (web, "EmployeeCatalogSelectionCannotSurviveLostConfirmationDuringWait(attributed: False, list: True)"),
            (web, "EmployeeCatalogWorkerChangePrecedesAggregatorNotification"),
            (web, "EmployeeCatalogChangedDefinitionOrRenameMustBeApprovedAgain(rename: False)"),
            (web, "EmployeeCatalogChangedDefinitionOrRenameMustBeApprovedAgain(rename: True)"),
            (web, "EmployeeCatalogReconnectUsesFreshConfirmationForTheSameGrant"),
            (web, "EmployeeCatalogWithdrawalAndReapprovalPreserveIndependentColleagueAndOrganization"),
            (web, "EnrolledActionsFirstChoiceAndWithdrawalRemainRestrictedAcrossHosts"),
            (web, "EnrolledActionsRequireTheStoredApprovalForBothReadersAndOwnerReplay"),
            (web, "EnrolledActionsReissueStartsEmptyAndPreservesColleagueAndOtherOrganization"),
            (web, "MemberEnrollmentApprovalRequiresOwnerAndAtomicAudit"),
            (web, "MemberEnrollmentOlderSchemaAllowsOnlyOrdinaryIssuanceUntilUpgrade"),
            (web, "MemberEnrollmentEmptyPolicySharesTheActivationCommit"),
            (web, "MemberEnrollmentConcurrentIssuanceCommitsOnlyOneEmptyPolicy"),
            (web, 'MemberEnrollmentFailedOrUncertainCommitNeverReissuesThePolicy(fault: "Deferred")'),
            (web, 'MemberEnrollmentFailedOrUncertainCommitNeverReissuesThePolicy(fault: "Unacknowledged")'),
            (web, 'MemberEnrollmentFailedOrUncertainCommitNeverReissuesThePolicy(fault: "ReadFailed")'),
            (web, "InstalledActionsFirstPublicationServesOnlyPermittedChoicesUntilNotification"),
            (web, "InstalledActionsReorderKeepsAcceptedBytesAndChangedDefinitionLosesPermission"),
            (web, "InstalledActionsPartialRefreshCannotAuthorizeTheFirstPage"),
            (web, "InstalledActionsOrdinaryAccessNeedsTheOriginalAdmissionButNoObservation"),
            (web, "InstalledActionsWorkerChangeIsVisibleBeforeLocalNotification"),
            (web, 'InstalledActionsLateWorkerResultCannotMoveToAReplacement(changed: "receiver")'),
            (web, 'InstalledActionsLateWorkerResultCannotMoveToAReplacement(changed: "delivery")'),
            (web, 'InstalledActionsLateWorkerResultCannotMoveToAReplacement(changed: "closed")'),
            (web, 'InstalledActionsLateWorkerResultCannotMoveToAReplacement(changed: "missing")'),
            (web, 'InstalledActionsLateWorkerResultCannotMoveToAReplacement(changed: "forgotten")'),
            (web, 'InstalledActionsLateWorkerResultCannotMoveToAReplacement(changed: "refresh")'),
            (web, "InstalledActionsCallerCancellationReachesThePendingWorker"),
            (web, "InstalledActionsNotificationDuringFinalWorkerWaitStopsRecheck"),
            (web, "InstalledActionsCaptureExpiryOverridesMatchingLiveEvidence"),
            (web, "InstalledActionsAnotherConnectionCannotResumeAnEarlierSelection"),
            (web, "InstalledActionsRevokingOneEmployeeLeavesTheColleaguesCatalogCurrent"),
            (web, "InstalledActionsSnapshotWitnessUsesTheAcceptedBytesAcrossReordering"),
            (web, "InstalledActionsSnapshotCommitFaultCannotSupplyEvidence(committed: False)"),
            (web, "InstalledActionsSnapshotCommitFaultCannotSupplyEvidence(committed: True)"),
            (web, "InstalledActionsSnapshotOnlyConfirmedCompleteAttemptSuppliesEvidence"),
            (web, "InstalledActionsSnapshotUsesReplayedBytesAndWithholdsRejectedBudget"),
            (storage, "MemberActionPolicyMigrationInitializesOnlyMemberPairsAndAllowsPristineRollback"),
            (storage, "MemberActionPolicyNeverRepairsAnUninitializedGrantByDowngrade"),
            (storage, "MemberActionPolicyRejectsMalformedStateOrUnpairedChanges"),
            (storage, "MemberActionPolicyTransitionsKeepImmutableReceiptsAndBlockDestructiveRollback"),
            (storage, "MemberActionEnrollmentUpgradeAndRollbackPreserveCompatibleDecisions"),
            (storage, "MemberActionEnrollmentApprovalIsImmutableAndDowngradePreservesWithdrawnApproval"),
            (storage, "MemberActionEnrollmentRestrictedPolicyAppearsAtomicallyAndCannotWiden"),
            (storage, "MemberActionEnrollmentRejectsIncompleteRestrictedIssuanceIncludingLegacyGrantLink"),
            (policy, "ExplicitServiceWideEmptyRestrictedAndUnavailablePoliciesAreDistinct"),
            (policy, "DiscoveryAndDirectEvaluationUseOriginalOrdinalNameAndHideAbsentAndDeniedActions"),
            (policy, "SeparateGrantsCanSelectDifferentActionsOnOneService"),
            (policy, "IncoherentServiceScopeCannotAuthorizeEvenServiceWideMode"),
            (policy, "MissingDuplicateMalformedAndInconsistentRulesFailWholePolicyClosed"),
            (policy, "InvalidUnicodeInOneRuleInvalidatesItsSiblingsWithoutChangingValidNames"),
            (policy, "RulesMustFitOneSharedUtf8NameBudget"),
            (policy, "RestrictedDecisionRequiresCompleteCurrentObservationAndValidName"),
            (policy, "ChangedRemovedRestoredAndDiscontinuousDefinitionsNeedFreshDecisions"),
            (policy, "UnrelatedEditDoesNotInvalidateUnchangedSelectedActionOrPendingSelection"),
            (policy, "PendingSelectionIsBoundToPolicyRevisionScopeGenerationAndActualName"),
            (policy, "CompiledPolicyAndSnapshotIgnoreMutationsOfTheirInputCollections"),
            (policy, "TenThousandRulesAreCompiledFromOneEnumerationAndAllActionsEvaluated"),
            (policy, "DecisionsAndPendingSelectionsHaveBoundedDiagnosticsWithoutSourceOrCallerDetails"),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "activation")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "authorization")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "account")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "application")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "client")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "consumer")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "space")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "server")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "grant")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "owner")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "stamp")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "organization")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "activation version")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "publication")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "source revision")'),
            (policy, 'EveryScopeFieldMustMatchPolicyAndObservation(field: "execution binding")'),
            (overview, "Get_ReturnsOnlyTheCallersOwnSpaceContents"),
            (overview, "Get_CarriesThePresenceContract_TheConsoleComputesFrom"),
            (overview, "Get_Unauthenticated_Returns401"),
            (web, "PilotWebAnOpenConfirmationSurvivesHostReplacementWithoutReissuingPeerAccess"),
            (web, "PilotWebOwnerSeesOneCompletionAfterMissedStopAndInterruptedConfirmation"),
            (web, "PilotWebWithdrawalKeepsOnlyTheOtherOpenConfirmation"),
            (web, "RequestAfterOwnerDenialNeedsANewRequestAndEmployeeConfirmation"),
            (web, 'ServiceHttpNotificationsClosesOnlyTheSessionDeniedAtDispatch(stage: "notifications/initialized")'),
            (web, 'ServiceHttpNotificationsClosesOnlyTheSessionDeniedAtDispatch(stage: "GET")'),
            (web, 'ServiceHttpNotificationsClosesOnlyTheSessionDeniedAtDispatch(stage: "reconnect")'),
            (web, 'ServiceHttpWithoutAStreamKeepsWorkingUntilAccessIsWithdrawn(withdrawn: "during the pause")'),
            (web, 'ServiceHttpWithoutAStreamKeepsWorkingUntilAccessIsWithdrawn(withdrawn: "before the ping")'),
            (web, 'ServiceHttpSessionEndedByTheServerSendsNothingMore(endedOn: "notifications/initialized")'),
            (web, 'ServiceHttpSessionEndedByTheServerSendsNothingMore(endedOn: "tools/list")'),
            (web, 'ServiceHttpSessionEndedByTheServerSendsNothingMore(endedOn: "ping")'),
            *((web, f'ServiceHttpFinalReplyUsesItsOwnPermissionDuringNotificationDrain(scenario: "{value}")')
              for value in ("reading", "released late", "expired reply", "withdrawn", "live")),
            (web, 'ServiceHttpFinalReplyCancelsPendingNotificationOutput'),
            (web, 'ServiceHttpFinalReplyRefusesAnEndedActionOnceAfterTheGetWindowExpires'),
            *((web, f'ServiceHttpFinalReplyLeavesTheAdmittedLocalWriteAlone(owner: {value})') for value in (True, False)),
            (web, 'ServiceHttpReplyKeepsItsTurnBehindAnotherSession(owner: False, ended: False)'),
            (web, 'ServiceHttpReplyKeepsItsTurnBehindAnotherSession(owner: False, ended: True)'),
            (web, 'ServiceHttpReplyKeepsItsTurnBehindAnotherSession(owner: True, ended: False)'),
            (web, 'ServiceHttpReplyKeepsItsTurnBehindAnotherSession(owner: True, ended: True)'),
            (web, 'ServiceHttpOwnerReceivesFinalReplyDuringNotificationDrain'),
            *((web, f'ServiceHttpEndedRequestTakesBackAChangeThatWaitsForItsTurn(owner: {value})') for value in (True, False)),
            *((web, f'ServiceHttpNotificationWaitIsBoundedWhileRepliesKeepTheirTurn(post: {value})') for value in (True, False)),
            *((web, f'ServiceHttpEndedNotificationLetsAStartedChangeFinish(owner: {value})') for value in (True, False)),
            (web, "ServiceHttpEndedRequestTakesBackAChangeInsideAPing"),
            *((web, f'ServiceHttpEndedPingLetsAStartedReplyFinish(local: {value})') for value in (True, False)),
            *((web, f'ServiceHttpEndedRequestConfirmsItsStopAfterALatePing(outcome: "{outcome}")')
              for outcome in ("broken", "error", "ended", "answer")),
            (web, "ServiceHttpEndedRequestSendsNoGetWhileItsCancellationStillSpreads"),
            (web, "ServiceHttpEndedRequestDiscardsAnInFlightRenewal"),
            *((web, f'ServiceHttpEndedNotificationClosesTheSessionWithoutAReply(draining: {value})') for value in (True, False)),
            *((web, f'ServiceHttpEndedRequestDropsALateNotificationAndKeepsItsReply(late: "{late}")')
              for late in ("withdrawn", "own deadline", "stream deadline", "renewal due", "in time")),
            (events, 'Sse_ReportsTransportAndLoopOwnershipIndependently(operation: "get", expectedOfLoop: True)'),
            (events, 'Sse_ReportsTransportAndLoopOwnershipIndependently(operation: "app-read", expectedOfLoop: False)'),
            (events, 'Sse_ReportsTransportAndLoopOwnershipIndependently(operation: "loop-ping", expectedOfLoop: True)'),
            (events, 'Sse_ReportsTransportAndLoopOwnershipIndependently(operation: "app-ping", expectedOfLoop: False)'),
            (web, 'ServiceHttpEndedRequestChecksItsReplyIndependentlyOfTheFinishedStream'),
            (web, 'ServiceHttpEndedRequestKeepsItsFinalReplyWhileOpeningNotifications'),
            (web, 'ServiceHttpEndedRequestStopsNotificationsBeforeTheLastReplyReturns'),
            (web, 'ServiceHttpReconnectInvalidatesThePreviousToolList'),
            (web, 'ServiceHttpEndedActionRefusesOnceAndClosesItsOriginalSession'),
            (web, 'ServiceHttpEndedRequestKeepsTheLastReplyWhileLinkedCancellationPropagates'),
            (web, 'ServiceHttpWithdrawnActionStillClosesItsEndedOriginalSession'),
            (web, "WithdrawalCheckKeepsTheInboxReadableAcrossHistoryUpgradeAndRollback"),
            (web, "ConnectionAttemptRecordsOnlyTheExactConfirmedRequestForBothInboxReaders"),
            (web, "RequestReferenceRemainsTheSameWhenApprovalBecomesReadyAndIsConsumed"),
            (web, "ReceiverBrokerRestartWaitsForTheOriginalWriteAcrossRoutingTables"),
            (web, "ReceiverFrameChecksTheOriginalReceiverAndItsOwnBackendAcrossReapproval"),
            *((web, f'ReceiverFrameOrdersAdmissionBeforeConcurrentCloseAndRechecksExpiry(change: "{change}")')
              for change in ("withdraw", "index", "cleanup", "expiry")),
            (web, "ReceiverFrameOwnerRemovalWithholdsQueuedDataWhilePeerContinuesOverNats"),
            *((web, f'ReceiverRegistrationKeepsRemovalPendingUntilTheOriginalInboxReturns(self: {self_removal}, setup: "{setup}")')
              for self_removal in (False, True)
              for setup in ("before stop", "after stop", "failed unsubscribe", "cancelled registration")),
            (web, "RequestReturnStopsShowingApprovalAtItsOriginalDeadlineWithoutExpiringTheRowOnGet"),
            (web, "EmployeeGrantReviewKeepsIndependentAppsWithoutAnOpenSessionAndClosesExactOldCards"),
            (web, "EmployeeGrantReviewRequiresTheExactRegisteredPilotScope"),
            (web, "EmployeeGrantRequestKeepsSameNameDecisionsSeparateAcrossWithdrawalAndReissue"),
            (web, "EmployeeGrantRequestClosesAtTheDecisionDeadlineWithAnActiveStoredGrant"),
            (web, "EmployeeGrantRequestRequiresOnlyTheOriginalRequestAndOneExpectedAccount"),
            (web, "EmployeeGrantRequestDiscardsTheCardWhenWithdrawalCommitsDuringTheRead"),
            (web, "EmployeeGrantReviewPagesRecheckAccessAndAuditOnlyDisclosedPermissions"),
            (web, "EmployeeGrantReviewWithholdsDetailsUntilAuditCanCommit"),
            (web, "EmployeeGrantReviewDiscardsTheCardWhenWithdrawalCommitsDuringTheRead"),
            (web, "EmployeeGrantReviewRejectsPartialPagesWhenTheRegistrationReadFails"),
            (web, "EmployeeGrantReviewShowsOnlyTheVerifiedLocalExecutionRevision"),
            (web, "EmployeeActionsExposeOnlyTheComparedFieldsAndAuditTheDisclosure"),
            (web, "EmployeeActionsBoundTheEntireEscapedResponse"),
            (web, "EmployeeActionsRejectOversizedResponsesEvenWhenUtf16TextFits"),
            (web, "EmployeeActionsRecheckEachPageAndRejectStaleVersionsAndWithdrawal"),
            (web, "EmployeeActionsRejectPageWhenPreviousContentChangesUnderTheSameId"),
            (web, "EmployeeActionsDistinguishCompleteRemovalFromUnreadableHistory"),
            (web, "EmployeeActionsNeverListDuringAnInterruptedRead"),
            (web, "EmployeeActionsWithholdAllRowsWhenOwnerLosesAccessDuringTheCheck"),
            (web, "EmployeeActionsRequireTheOriginalAccountAndServerSelectedEvidence"),
            (web, "EmployeeActionsSignOutBeforeAuditDiscardsTheSerializedPage"),
            (web, "EmployeeActionSearchFindsTheFullAuthorizedUnionBeforePaging"),
            (web, "EmployeeActionSearchRejectsMalformedRequestsAndStaleContinuations"),
            (web, "EmployeeActionSearchDistinguishesAnEmptyListFromUnavailableEvidence"),
            (web, "EmployeeActionSearchWithholdsRowsWhenAccessChangesDuringRead"),
            (web, "EmployeeActionSearchDoesNotLogSearchText"),
            (web, "EmployeeActionSearchKeepsSameNamedGrantsIndependent"),
            (web, "EmployeeActionChangesOnlyFindsAllDifferencesAndCombinesDisplayedTextBeforePaging"),
            (web, "EmployeeActionChangesOnlyRevalidatesAndRejectsIncompatibleContinuations"),
            (web, "EmployeeActionChangesOnlyReportsMissingBaselineWithoutReclassifyingRows"),
            (web, "EmployeeActionChangesOnlyDistinguishesCompleteRemovalsFromDamagedEvidence"),
            (web, "EmployeeActionChangesOnlyWithholdsRowsWhenAccessChangesDuringRead"),
            (web, "EmployeeActionTitlesPreserveLegacyAndExposeIndependentNullableFields"),
            (web, "EmployeeActionTitlesDistinguishEmptyHeaderFromAbsence"),
            (web, "EmployeeActionTitlesRejectInvalidNegotiationOnGetAndSearch"),
            (web, "EmployeeActionTitlesBoundActualEscapedPagesAndKeepContinuationsSeparate"),
            (web, "EmployeeActionTitlesSearchBothVersionsBeforePagingAndExcludeHiddenText"),
            (web, "EmployeeActionFieldsCompareBothSidesWithoutChangingSearchOrAudit"),
            (web, "EmployeeActionFieldsRequireUnambiguousHeadersAndTwoEligibleVersions"),
            (web, "EmployeeActionFieldsBoundEscapedPagesAndRejectReusedOrStalePositions"),
            (fields, "ReportsAddedRemovedAndDefinitionChangesWithExactWireShape"),
            (fields, "CountsOmittedChangesAndKeepsOnlyOrdinalDisplayableIdentifiers"),
            (fields, "ReportsRequiredMembershipAndIndependentOtherChanges"),
            (fields, "ComparesImmediateDefinitionsAndExternalConstraintsWithoutExposingTheirContents"),
            (fields, "MalformedOrMissingEvidenceReturnsOnlyUnavailable"),
            (fields, "AcceptsExactly256PropertiesAndRequiredEntries"),
            (fields, "NumericComparisonFailureAfterParentShortCircuitIsLocallyUnavailable"),
            (fields, "SupportsSupplementaryIdentifiersAndExactUtf16Limit"),
            (display, "ProjectsStatusesChangesAndOnlyPresentSources"),
            (display, "DistinguishesEmptyBaselineFromNoBaseline"),
            (display, "PagePositionsIncludeSuppressedNamesAndRejectInvalidOffsets"),
            (display, "LastPageOfMaximumUnionHasNoContinuation"),
            (display, "AllowsOnlyExplicitDisplayFieldsWithoutDecodingOrCoercion"),
            (display, "KeepsExactTextAtLimitsAndSuppressesOverLimitWithoutTruncation"),
            (display, "DiagnosticsOmitAllSourceTextAndContinuation"),
            (display, "ComparisonFailureAfterFirstPageDoesNotProducePartialResultOrCursor"),
            (display, "SeparateTitlesWireShapeIncludesBothNullableTitlesAndMetadata"),
            (display, "SeparateTitlesValidateIndependentlyAndLegacyKeepsOriginalPrecedence"),
            (display, "SeparateTitlesKeepExactUnicodeLimitsAndSuppressEachOverLimitField"),
            (display, "SearchesOnlyTitlesVisibleInThatProjectionAndPreservesChangesFilter(separateTitles: False)"),
            (display, "SearchesOnlyTitlesVisibleInThatProjectionAndPreservesChangesFilter(separateTitles: True)"),
            (display, "PositionAndSearchPageBoundariesDependOnTheProjection(separateTitles: False, pageSize: 20)"),
            (display, "PositionAndSearchPageBoundariesDependOnTheProjection(separateTitles: True, pageSize: 10)"),
            (web, "EmployeeListStatusVerifiesOnlyTheExactAlternatingWitnesses"),
            (web, "EmployeeListStatusKeepsAnObservationWithoutAStreamHistorical"),
            (web, "EmployeeListStatusBoundsAnUnresponsiveWorker"),
            (web, "EmployeeListStatusWithdrawalFinishesWhileWorkerIsSuspended"),
            (web, "EmployeeListStatusDropsTheCardIfOwnerSignsOutDuringTheCheck"),
            (web, "EmployeeListStatusSignOutBeforeAuditWithholdsVerifiedDetails"),
            (web, "EmployeeListStatusSignOutBeforeAuditWithholdsHistoricalDetails"),
            (web, "EmployeeListStatusConcurrentSessionRefreshDoesNotRepeatRemoteWork"),
            (web, "EmployeeListStatusCannotCommitWithAnUnresolvedSignOut"),
            (web, "EmployeeListStatusRetryCannotExtendTheOriginalDeadline"),
            (web, "EmployeeListStatusRetryCannotReuseProofAcrossAStreamGap"),
            (web, "EmployeeReviewLimitsAreExplicitScopedAndFrozenAtStartup"),
            (web, "EmployeeReviewLimitsRejectMalformedSettingsWithoutEnablingCapture"),
            (web, "EmployeeReviewLimitsExcludeUnknownFutureInfiniteAndExpiredDates"),
            (web, "EmployeeReviewLimitsApplyTheAuthorizedOrganizationsOverride(shorter: False)"),
            (web, "EmployeeReviewLimitsApplyTheAuthorizedOrganizationsOverride(shorter: True)"),
            (web, "EmployeeReviewLimitsSlowApplicationClockCannotExtendDatabaseLifetime"),
            (web, "EmployeeReviewLimitsSeparateTwoOrganizationsOnOneHost"),
            (web, 'ServiceHttpQueueRechecksAfterWithdrawalAndPreservesSeparateConnections(hold: "initialize")'),
            (web, 'ServiceHttpQueueRechecksAfterWithdrawalAndPreservesSeparateConnections(hold: "tools/call")'),
            (web, "TransferDeliveryLosingConfirmationNeverReplaysTheCallback(before: False)"),
            (web, "TransferDeliveryLosingConfirmationNeverReplaysTheCallback(before: True)"),
            (web, "TransferDeliveryLosingTheReservationOrClaimReplyLeavesUnknownWork(reservation: False)"),
            (web, "TransferDeliveryLosingTheReservationOrClaimReplyLeavesUnknownWork(reservation: True)"),
            (web, "TransferDeliveryRefusalBeforePublishNeverClaimsToBeAReceiver(cancel: False)"),
            (web, "TransferDeliveryRefusalBeforePublishNeverClaimsToBeAReceiver(cancel: True)"),
            (web, "TransferDeliveryUsesNoRemoteAttemptForDirectWritesAndRequiresOriginalIdentityAcrossNodes"),
            (web, "TransferDeliveryWorkerKeepsTheOriginalRunbookWithItsReceiver"),
            (web, "TransferDeliveryTracksAnErrorWhenTheHttpWorkerCannotAcceptARequest"),
            (web, "TransferDeliveryWithholdsTheQueuedHttpErrorAcrossReapproval(self: False)"),
            (web, "TransferDeliveryWithholdsTheQueuedHttpErrorAcrossReapproval(self: True)"),
            (web, "TransferDeliveryWithholdsTheQueuedHttpErrorAfterOwnerRevokesOneApproval"),
            (web, "EmployeeMaintenanceGateAllowsConcurrentObserversAndSkipsTheirActivation"),
            (web, "EmployeeMaintenanceGateCancellationLeavesNoObservationOrMaintenanceLease"),
            (web, "EmployeeMaintenanceGateCancellationRacingMaintenanceReleaseHasNoLeakedLease"),
            (web, "EmployeeMaintenanceGateDoesNotRetainCompletedActivations"),
            (web, "EmployeeMaintenanceGateNeverOverlapsMaintenanceWithObservation"),
            (web, "EmployeeMaintenanceGateObservationsWaitOnlyForTheirOwnMaintenance"),
            (web, "EmployeeMaintenanceGateReleasesAfterAnException"),
            (web, "EmployeeMaintenanceGateRepeatedConcurrentDisposeReleasesExactlyOnce"),
            (web, "EmployeeMaintenanceOrganizationsScopeTheWindowAndLetTheirNeighborFinish"),
            (web, "EmployeeMaintenanceOwnerReviewSurvivesRetirement"),
            (web, "EmployeeMaintenanceBudgetCancellationRollsBackPairChargeAndDecision"),
            (web, "EmployeeMaintenanceBudgetChargesFinalPairAfterRotationAndExpiryDuringSave"),
            (web, "EmployeeMaintenanceBudgetOwnerLostRefusalReplyCannotChargeOnReplay"),
            (web, "EmployeeMaintenanceBudgetOwnerRefusalWithholdsAllComparisonViews"),
            (web, "EmployeeMaintenanceBudgetRejectsCopiedOrganizationAndSlotChanges"),
            (web, "EmployeeMaintenanceBudgetRejectsFirstCaptureAndFencesItsRetry"),
            (web, "EmployeeMaintenanceBudgetReturnsExpiredBytesOnlyOnCommittedRetirement"),
            (web, "EmployeeMaintenanceCapacityBusySessionPreservesDiscoveryAndWithholdsOwnerComparison"),
            (web, "EmployeeMaintenanceCapacityFailedStreamRetryReleasesPermitAndReturnsOriginalDefinitions"),
            (web, "EmployeeMaintenanceCapacityFinishWaitsForAnUnresolvedSlotCommit"),
            (web, "EmployeeMaintenanceCapacityFirstStreamRetryKeepsOnePermitAndLateFinishCannotReleaseNextRead"),
            (web, 'EmployeeMaintenanceCapacityInterruptedReadHoldsPermitUntilItsCallbackReturns(interruption: "change")'),
            (web, 'EmployeeMaintenanceCapacityInterruptedReadHoldsPermitUntilItsCallbackReturns(interruption: "close")'),
            (web, 'EmployeeMaintenanceCapacityInterruptedReadHoldsPermitUntilItsCallbackReturns(interruption: "cancel")'),
            (web, 'EmployeeMaintenanceCapacityInterruptedReadHoldsPermitUntilItsCallbackReturns(interruption: "exception")'),
            (web, "EmployeeMaintenanceCapacityLostBeginReplyRecoversWhenFinishStoreReturns"),
            (web, "EmployeeMaintenanceCapacityLostFinishReplyCannotReleaseReplacement"),
            (web, "EmployeeMaintenanceCapacityShutdownJoinsPendingRecoveryAndRetainsUnconfirmedSlot"),
            (web, "EmployeeMaintenanceCapacityUnavailableStoreKeepsTheListingAndClosesEarlierEvidence"),
            (web, "EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing(delayed: 1, retry: False)"),
            (web, "EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing(delayed: 2, retry: False)"),
            (web, "EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing(delayed: 1, retry: True)"),
            (web, "EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing(delayed: 3, retry: True)"),
            (web, "EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing(delayed: 4, retry: True)"),
            (web, "EmployeeMaintenanceCapacityWithdrawalDuringDiscoveryKeepsTheGrantRevoked"),
            (web, "EmployeeMaintenanceCoordinationCancellationReleasesWaitingRecorder"),
            (web, "EmployeeMaintenanceCoordinationPinsBothWritesAndRejectsLossAfterReservation"),
            (web, "EmployeeMaintenanceCoordinationRejectsMissingSlotsForRecorderAndRetirement"),
            (web, "EmployeeMaintenanceSiblingLostChangeSurvivesRetirementRetry"),
            (web, "EmployeeMaintenancePolicyDoesNotChangeAWithdrawnGrantOrReopenAccess"),
            (web, "EmployeeMaintenancePolicyDoesNotInferAgeOrTrustCopiedOwnership"),
            (web, "EmployeeMaintenancePolicyIsAbsentOnOrdinaryCaptureHosts"),
            (web, "EmployeeMaintenancePolicyRejectsUnknownInstallationPolicyAndSchemaDrift"),
            (web, "EmployeeMaintenancePolicyRequiresAnExplicitLifetime"),
            (web, "EmployeeMaintenancePolicyRequiresBoundedInputsAndBothClocks"),
            (web, "EmployeeMaintenanceRacesCancellationRollsBackAndRetryPreservesTheWinningAttempt"),
            (web, "EmployeeMaintenanceRacesPreserveAConcurrentStreamInvalidation"),
            (web, "EmployeeMaintenanceRacesPreserveAnOutstandingReservationAndRejectItsPredecessor"),
            (web, "EmployeeMaintenanceRacesRechecksSelectionAfterWaitingForAnIndependentRotation"),
            (web, "EmployeeMaintenanceRacesRevalidateApprovalAndConsentWithAnIntactDueDate"),
            (web, "EmployeeMaintenanceRacesClockReversalAfterTheWriteRollsBack"),
            (web, "EmployeeMaintenancePolicyRollsBackUnexpectedChangesToTheCurrentRecord"),
            (web, "EmployeeMaintenanceRacesRecorderWaitsForRetirementBeforeBeginningOrCompleting(completing: False)"),
            (web, "EmployeeMaintenanceRacesRecorderWaitsForRetirementBeforeBeginningOrCompleting(completing: True)"),
            (web, "EmployeeMaintenanceRacesRetirementSkipsAnActiveRecorder(completing: False, reserving: False)"),
            (web, "EmployeeMaintenanceRacesRetirementSkipsAnActiveRecorder(completing: False, reserving: True)"),
            (web, "EmployeeMaintenanceRacesRetirementSkipsAnActiveRecorder(completing: True, reserving: False)"),
            (web, "EmployeeReviewAgeDropsExpiredPredecessorAcrossSearchPages"),
            (web, "EmployeeReviewAgeDropsUndatedPredecessorBeforeProjection"),
            (web, 'EmployeeReviewAgeRefreshRequiredPreservesPermissionCard(loss: "expired")'),
            (web, 'EmployeeReviewAgeRefreshRequiredPreservesPermissionCard(loss: "unknown")'),
            (web, 'EmployeeReviewAgeRefreshRequiredPreservesPermissionCard(loss: "historical")'),
            (web, "EmployeeReviewAgeRechecksAfterSecondWitness(previousOnly: False)"),
            (web, "EmployeeReviewAgeRechecksAfterSecondWitness(previousOnly: True)"),
            (web, "EmployeeReviewAgeRechecksAfterAuditWait(previousOnly: False)"),
            (web, "EmployeeReviewAgeRechecksAfterAuditWait(previousOnly: True)"),
            (web, "ToolObservationReviewAgeRepeatDoesNotExtendTheInstanceAndExpiryStartsFresh"),
            (web, "ToolObservationReviewAgeCrossingBetweenBeginAndCompleteDropsInheritance(empty: False)"),
            (web, "ToolObservationReviewAgeCrossingBetweenBeginAndCompleteDropsInheritance(empty: True)"),
            (web, "ToolObservationReviewAgeFailedAndSupersededAttemptsKeepBothSlots"),
            (web, "ToolObservationReviewAgeDeniedCompletionPreservesRetainedEvidence(withdrawn: False)"),
            (web, "ToolObservationReviewAgeDeniedCompletionPreservesRetainedEvidence(withdrawn: True)"),
            (web, "ToolObservationReviewAgeCrossingDuringAcceptanceReplaysWithoutInheritance"),
            (web, "ToolObservationReviewAgeUnknownCaptureRequiresACompleteFreshInstance"),
            (web, "ToolObservationReviewAgeRepeatDropsExpiredPreviousWithoutRenewingCurrent"),
            (web, "MemberToolPublishedObservationReachesWorkerBeforeNotificationDelivery"),
            (web, "MemberToolChoiceSurvivesOnlyAnUnchangedQueue(change: False)"),
            (web, "MemberToolChoiceSurvivesOnlyAnUnchangedQueue(change: True)"),
            (web, "ServiceHttpFinalReplyKeepsTheOriginalIdWhenTheToolStampExpires(expire: False)"),
            (web, "ServiceHttpFinalReplyKeepsTheOriginalIdWhenTheToolStampExpires(expire: True)"),
            (web, "ServiceHttpRefusalOfChangedLiveToolStillNeedsAValidStream"),
            (worker, "WitnessRequiresExactBindingAndLiveWorker"),
            (worker, "WitnessedPostsIsolateChangesBetweenGrants"),
            (definitions_class, "MemberActionHandoffRequiresTheExactActionAndChecksLocalStateLast"),
            (catalog, "MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision(observed: False, retry: False, revisionChanged: False)"),
            (catalog, "MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision(observed: True, retry: False, revisionChanged: False)"),
            (catalog, "MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision(observed: False, retry: False, revisionChanged: True)"),
            (catalog, "MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision(observed: True, retry: False, revisionChanged: True)"),
            (catalog, "MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision(observed: False, retry: True, revisionChanged: False)"),
            (catalog, "MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision(observed: True, retry: True, revisionChanged: False)"),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: False, transition: "ready-during-check")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: True, transition: "ready-during-check")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: False, transition: "changed-during-check")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: True, transition: "changed-during-check")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: False, transition: "unchanged")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: True, transition: "unchanged")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: False, transition: "definition")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: True, transition: "definition")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: False, transition: "revision")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: True, transition: "revision")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: False, transition: "lost-stamp")'),
            (catalog, 'MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation(observed: True, transition: "lost-stamp")'),
            (catalog, "MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision(observed: False, retry: True, revisionChanged: True)"),
            (catalog, "MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision(observed: True, retry: True, revisionChanged: True)"),
            (catalog, "MemberCatalogActionOrdinaryCallRequiresExactTicketAndFinalRecheck(observed: False)"),
            (catalog, "MemberCatalogActionOrdinaryCallRequiresExactTicketAndFinalRecheck(observed: True)"),
            (catalog, "MemberCatalogActionOrdinaryRevisionChangeWhileWaitingForHandoffDeniesQueuedCall(observed: False)"),
            (catalog, "MemberCatalogActionOrdinaryRevisionChangeWhileWaitingForHandoffDeniesQueuedCall(observed: True)"),
            (catalog, "MemberCatalogActionWithoutActionPolicyCannotListOrCallEmployeeHttpSource(observed: False)"),
            (catalog, "MemberCatalogActionWithoutActionPolicyCannotListOrCallEmployeeHttpSource(observed: True)"),
            (catalog, "MemberCatalogActionPersonalCatalogAndIdleReopenNeedNoEmployeePolicy(observed: False)"),
            (catalog, "MemberCatalogActionPersonalCatalogAndIdleReopenNeedNoEmployeePolicy(observed: True)"),
            (catalog, "WitnessedDispatchForwardsOnlyTheSelectedActionAndKeepsEvidenceInternal(attributed: False)"),
            (catalog, "WitnessedDispatchForwardsOnlyTheSelectedActionAndKeepsEvidenceInternal(attributed: True)"),
            (catalog, "WitnessedDispatchRechecksAfterWaitingForAnEarlierHandoff(attributed: False)"),
            (catalog, "WitnessedDispatchRechecksAfterWaitingForAnEarlierHandoff(attributed: True)"),
            (catalog, "WitnessedDispatchDoesNotReopenOnNonDelivery(attributed: False)"),
            (catalog, "WitnessedDispatchDoesNotReopenOnNonDelivery(attributed: True)"),
            (catalog, "WitnessedDispatchKeepsTheFirstSelectionAcrossAuthorityWait(attributed: False, replace: False)"),
            (catalog, "WitnessedDispatchKeepsTheFirstSelectionAcrossAuthorityWait(attributed: False, replace: True)"),
            (catalog, 'WitnessedDispatchWithholdsAcceptedReplyAfterWorkerObserverOrAuthorityChanges(attributed: False, change: "worker")'),
            (catalog, 'WitnessedDispatchWithholdsAcceptedReplyAfterWorkerObserverOrAuthorityChanges(attributed: False, change: "observer")'),
            (catalog, 'WitnessedDispatchWithholdsAcceptedReplyAfterWorkerObserverOrAuthorityChanges(attributed: False, change: "receiver")'),
            (catalog, "WitnessedDispatchKeepsTheFirstSelectionAcrossAuthorityWait(attributed: True, replace: False)"),
            (catalog, "WitnessedDispatchKeepsTheFirstSelectionAcrossAuthorityWait(attributed: True, replace: True)"),
            (catalog, 'WitnessedDispatchWithholdsAcceptedReplyAfterWorkerObserverOrAuthorityChanges(attributed: True, change: "worker")'),
            (catalog, 'WitnessedDispatchWithholdsAcceptedReplyAfterWorkerObserverOrAuthorityChanges(attributed: True, change: "observer")'),
            (catalog, 'WitnessedDispatchWithholdsAcceptedReplyAfterWorkerObserverOrAuthorityChanges(attributed: True, change: "receiver")'),
            (http, "WitnessIsCheckedAfterAuthorityWaitBeforeHttpSend(permitted: True, current: True, expectedPosts: 1)"),
            (http, "WitnessIsCheckedAfterAuthorityWaitBeforeHttpSend(permitted: True, current: False, expectedPosts: 0)"),
            (http, "WitnessIsCheckedAfterAuthorityWaitBeforeHttpSend(permitted: False, current: True, expectedPosts: 0)"),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "old-receiver")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "cancelled")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "missing-route")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "missing-contract")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "missing-evidence")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "invalid-generation")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "invalid-admission")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "malformed-frame")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "frame-digest")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "request-id")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "name")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "expired")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "server")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "session")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "reconnected")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "sender")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "publisher")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "encrypted")'),
            (routing, 'MemberActionRouteRequiresItsOwnContractAndReceiver(scenario: "direction")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "current")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "incompatible")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "cancelled")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "missing")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "server")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "connection")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "session")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "sender")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "agent")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "publisher")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "encrypted")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "personal")'),
            (routing, 'MemberToolDispatchStaysOnTheSelectedHttpRoute(scenario: "unauthorized")'),
            (web, "ToolWitnessContractsPreserveEachIdentityThroughOrleansSerialization"),
            (web, "ToolWitnessColdActivationsOnSeparateSilosCannotRestoreProofOrOpenAConnection"),
            (web, "ToolWitnessRequiresAFreshPairAfterStreamStartupAndBeforeSiblingDelivery"),
            (worker, "Get_invalidates_siblings_before_delivery"),
            (worker, "Post_invalidates_siblings_before_delivery"),
            (worker, "Cancelled_post_still_reports_a_recognized_change_before_delivery"),
            (worker, "Close_is_immediate_and_a_late_record_cannot_certify_a_retry"),
            (worker, "Post_only_and_unrecorded_get_invalidate_exact_grant_without_proving_their_own_stream"),
            (comparison, "MissingBaselineAndCompleteEmptySnapshotsHaveDifferentMeaning"),
            (comparison, "OrdinalNamesDetermineIdentityIndependentlyOfSharedTitles"),
            (comparison, "IdenticalJsonAfterLostContinuityDoesNotImplyAChangedOrRestoredDefinition"),
            (comparison, "FullDefinitionComparisonSeparatesAndCombinesChangeCategories"),
            (comparison, "SourceHintsRemainUnknownForMissingAndMalformedValues"),
            (comparison, "UnreadableOrIncompleteEvidenceCannotBecomeAnEmptySnapshot"),
            (comparison, "UnsupportedComparisonNeverExposesAnEarlierPage"),
            (comparison, "PagesEnumerateEntireOrdinalUnionAtBothSnapshotLimits"),
            (comparison, "ContinuationIsBoundToOneComparisonAndPagesRemainReproducible"),
            (comparison, "LongNamesWithIdenticalPrefixesRemainDistinctWhileDisplayIsBounded"),
            (comparison, "ComparisonResultsAndDiagnosticsExposeNoStoredDefinitionMaterial"),
            (witness, "CompleteReadConfirmsOnlyTheExactLiveObservation"),
            (witness, "RetryCannotReuseStampsFromTheRetiredRead"),
            (witness, "InvalidatedOrOverlappingReadsCannotRestoreTheirEvidence"),
            (witness, "OptionalReadHasItsOwnDeadline"),
            (web, "ToolObservationOnlyLatestAttemptCanPublishAcrossHosts"),
            (web, "ToolObservationCompletionTracksOnlyAcceptedCompleteLists"),
            (web, "ToolObservationCompletionWaitsForStreamRetryAcceptance"),
            (web, "ToolObservationCompletionPreservesHistoryAcrossCompetingSessions"),
            (web, "ToolObservationRejectsOldSessionWhenNewerDiscoveryCannotWriteHistory"),
            (web, "ToolObservationRejectsLateCompletionWhenNewerDiscoveryCannotWriteHistory"),
            (web, "ToolObservationRetiresOldSessionWhenReadHeadIsBusy"),
            (web, "ToolObservationRetiresPendingSessionWhenReadHeadIsBusy"),
            (web, "ToolObservationsKeepIndependentSpacesAndApplicationsAcrossGrantReplacement"),
            (web, "ToolObservationsKeepTwoApplicationsOnTheSameServiceIndependent"),
            (web, "ToolObservationReadsTheActualPaginatedListingAndInvalidatesIt"),
            (web, "ToolObservationBreaksContinuityAfterSuccessfulNotificationReconnect"),
            (web, "ToolObservationDropsEvidenceOnUndeliveredListChanged"),
            (web, "ToolObservationLocalWriteCancelledOnListChanged"),
            (web, "ToolObservationOtherSessionChangeRetiresPendingRead"),
            (web, "ToolObservationOtherSessionLostChangeRetiresPendingRead"),
            (web, "ToolObservationLostPostChangeRetiresCurrentRead"),
            (web, "ToolObservationLostPostChangeRetiresPendingRead"),
            (web, "ToolObservationLostPostChangeDuringReconnectRetiresCurrentRead"),
            (web, "ToolObservationLostPostChangeDuringReconnectRetiresPendingRead"),
            (web, "ToolObservationChangeOnUnrecordedStreamRetiresOtherSession"),
            (web, "ToolObservationLostChangeOnUnrecordedStreamRetiresOtherSession"),
            (web, "ToolObservationGetReconnectWhileFirstListingInFlight"),
            (web, "ToolObservationFirstStreamRacingDiscoveryRequiresANewListing"),
            (web, "ToolObservationFailedFirstStreamRetryPreservesServiceListing"),
            (web, "ToolObservationFirstStreamRetryCannotReplaceAnotherSession"),
            (web, "ToolObservationImmediateDiscoveryWithNotificationStream"),
            (web, "ToolObservationDelayedFirstGetThenReconnect"),
            (web, "ToolObservationCannotRevalidateWhenFirstGetMarkerWasNotRecorded"),
            (web, "ToolObservationCannotRevalidateDuringAnUnrecordedDisconnect"),
            (web, "ToolObservationWithoutAStreamRequiresFreshGenerationsAndExpiresAtFirstGet"),
            (web, "ToolObservationLosesCurrentStatusWhenEvidenceStorageIsTemporarilyUnavailable"),
            (web, "ToolObservationReservationInterruptedBegin"),
            (web, "ToolObservationReservationInterruptedChange"),
            (web, "ToolObservationReportsApprovedLocalProfileAsUnsupportedWithoutAccessChanges"),
            (storage, "MemberToolObservationMigrationDropsOnlyReviewEvidenceAndCanBeReapplied"),
            (storage, "MemberToolObservationMigrationEnforcesEvidenceShapeScopeAndRevision"),
            (storage, "MemberToolObservationMigrationEnforcesStreamMarkerAndKeepsItsReceipt"),
            (storage, "MemberToolObservationMigrationRecordsGapsIndependentlyOfStreamMarker"),
            (storage, "MemberToolObservationMigrationRecordsReadHeadIndependentlyOfObservation"),
            (storage, "MemberToolCompletionMigrationPreservesLegacyEvidenceAndAcceptsOldWriter"),
            (storage, "MemberToolCompletionRecordsAcceptedAttemptsAndRollback"),
            (storage, "MemberToolCompletionPreservesOnlyCompatibleHistory"),
            (storage, "MemberToolCaptureMigrationPreservesLegacyEvidenceAndRollback"),
            (storage, "MemberToolCaptureMigrationDatesInstancesIndependentlyOfRepeatsAndFailures"),
            (storage, "MemberToolCaptureMigrationRejectsUnprovenTransfersAndAttempts"),
            (storage, "MemberToolCaptureMigrationDoesNotDateDirectInsertOrWriterSuppliedTimes"),
            (storage, "MemberActionInventoryCountsStartsAndOutputStagesWithoutMultiplyingRows"),
            (storage, "MemberActionInventoryTracksHoldsThroughTerminalAndUnknownStates"),
            (storage, "MemberActionInventoryScopesOriginalGrantAndDistinguishesEmptyFromUnknown"),
            (storage, "MemberActionInventoryBindsConfirmationToOriginalOpening"),
            (storage, "MemberActionInventoryKeepsUnconfirmedSkipSeparateFromUncertainOutput"),
            (storage, "MemberActionReceiverInventoryCorrelatesPublicationWithTheSameInvocation"),
            (storage, "MemberActionReceiverInventoryFollowsOnlyTheOriginalApproval"),
            (storage, "MemberActionTransferInventoryTracksOldestOpenClaim"),
            (storage, "MemberActionTransferInventoryMatchesOnlyReturnedPublication"),
            (storage, "MemberActionTransferInventoryKeepsOriginalApproval"),
            (storage, "MemberActionHistorySizeTracksOneOrganizationAcrossRevocation"),
            (storage, "MemberActionHistorySizeCountsOnlyLinkedTransfersAndHttpWrites"),
            (storage, "MemberActionHistorySizeMeasuresIndependentRequestGrowth"),
            (storage, "MemberActionHistorySizePreservesOrdinaryWriteReceiptsOnRetry"),
            (storage, "MemberToolInventoryCountsSlotsAndEndedActivations"),
            (storage, "MemberToolInventoryScopesMismatchesAndDistinguishesEmptyFromUnknown"),
            (storage, "MemberToolInventoryTracksIndependentSlotAgesAcrossReadsAndScopes"),
            (storage, "MemberToolInventoryCountsIndependentDurableKeys"),
            (storage, "MemberRequestTransfersSeparateSenderFromReceiver"),
            (storage, "MemberRequestTransfersKeepOriginalRequestAfterRevocation"),
            (storage, "MemberRequestTransfersDistinguishMissingFromEmpty"),
        ]
        ordinary = [(name, "OtherPassingTest", "Passed") for name in sorted(required - {overview})]
        # test_employee_reports and test_auth_plan exercise individual rows separately.
        for case in (*MEMBER_IMPACT_CASES, *MEMBER_PILOT_CASES, *QUEUED_REMOVAL_CASES, *REMOVAL_CONFIRMATION_CASES,
                     *WITHDRAWAL_CASES, *OWNER_RECOVERY_CASES, *OWNER_REVOCATION_CASES):
            label = f"{case[0]}({case[1]})" if isinstance(case, tuple) else case
            ordinary.append((web, label, "Passed"))
        cases = [(name, method, "Passed") for name, method in critical]

        def verify(rows):
            definitions = "".join(
                f'<UnitTest id="{i}" name={quoteattr(name + "." + label)}>'
                f'<TestMethod className="{name}" name="{label.partition("(")[0]}" /></UnitTest>'
                for i, (name, label, _) in enumerate(rows)
            )
            results = "".join(
                f'<UnitTestResult testId="{i}" testName={quoteattr(name + "." + method)} outcome="{outcome}" />'
                for i, (name, method, outcome) in enumerate(rows)
            )
            report.write_text(f'<TestRun><TestDefinitions>{definitions}</TestDefinitions>'
                              f'<Results>{results}</Results><ResultSummary outcome="Completed">'
                              f'<Counters total="{len(rows)}" executed="{len(rows)}" passed="{len(rows)}" />'
                              f'</ResultSummary></TestRun>')
            check_trx(report, required, required_cases=PRODUCT_CASES)

        verify(ordinary + cases)
        with self.assertRaisesRegex(ValueError, "lacks passing results"):
            verify([row for row in ordinary + cases if row[0] != snapshot])
        for index, (name, method, _) in enumerate(cases):
            remaining = ordinary + cases[:index] + cases[index + 1:]
            wrong_class = storage if name == web else web
            for rows in [
                remaining,
                remaining + [(wrong_class, method, "Passed")],
                ordinary + cases + [cases[index]],
            ]:
                with self.subTest(method=method, rows=rows), self.assertRaisesRegex(ValueError, method.partition("(")[0]):
                    verify(rows)
            with self.subTest(method=method, outcome="NotExecuted"), self.assertRaisesRegex(ValueError, "NotExecuted"):
                verify(remaining + [(name, method, "NotExecuted")])

    def test_space_overview_checks_result_identity_and_run_summary(self):
        report = self.root / "overview.trx"
        name = f"{INTEGRATION_PROJECT}.SpaceOverviewTests"
        methods = (
            "Get_ReturnsOnlyTheCallersOwnSpaceContents",
            "Get_CarriesThePresenceContract_TheConsoleComputesFrom",
            "Get_Unauthenticated_Returns401",
        )

        def fixture():
            root = ET.Element("TestRun", xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
            definitions = ET.SubElement(root, "TestDefinitions")
            results = ET.SubElement(root, "Results")
            for index, method in enumerate(methods):
                test = ET.SubElement(definitions, "UnitTest", id=str(index), name=f"{name}.{method}")
                ET.SubElement(test, "TestMethod", className=f"{name}, Example", name=method)
                ET.SubElement(results, "UnitTestResult", testId=str(index), testName=f"{name}.{method}", outcome="Passed")
            summary = ET.SubElement(root, "ResultSummary", outcome="Completed")
            ET.SubElement(summary, "Counters", total="3", executed="3", passed="3", failed="0", notExecuted="0")
            return root, definitions, results, summary

        def verify(root):
            ET.ElementTree(root).write(report, encoding="utf-8")
            check_trx(report, {name})

        verify(fixture()[0])
        for index, method in enumerate(methods):
            other = methods[(index + 1) % len(methods)]
            for display in (None, f"{name}.{other}", f"{name}.{method}(unexpected: True)"):
                with self.subTest(method=method, display=display):
                    root, _, results, _ = fixture()
                    if display is None:
                        del results[index].attrib["testName"]
                    else:
                        results[index].set("testName", display)
                    with self.assertRaisesRegex(ValueError, "inconsistent test identity"):
                        verify(root)
            with self.subTest(method=method, definition="without result"):
                root, definitions, _, _ = fixture()
                orphan = ET.SubElement(definitions, "UnitTest", id="orphan")
                ET.SubElement(orphan, "TestMethod", className=name, name=method)
                with self.assertRaisesRegex(ValueError, "has no result"):
                    verify(root)
            with self.subTest(method=method, definition="duplicate"):
                root, definitions, _, _ = fixture()
                definitions.append(definitions[index])
                with self.assertRaisesRegex(ValueError, "duplicate test definition"):
                    verify(root)
            with self.subTest(method=method, definition="unknown method"):
                root, definitions, results, _ = fixture()
                definitions[index][0].set("name", "Unreviewed")
                results[index].set("testName", f"{name}.Unreviewed")
                with self.assertRaisesRegex(ValueError, "inconsistent test identity"):
                    verify(root)
        for attribute, value in (("outcome", "Failed"), ("outcome", "Aborted"),
                                 ("total", "4"), ("executed", "2"), ("passed", "2"),
                                 ("failed", "1"), ("notExecuted", "1")):
            with self.subTest(attribute=attribute, value=value):
                root, _, _, summary = fixture()
                if attribute == "outcome":
                    summary.set(attribute, value)
                else:
                    summary[0].set(attribute, value)
                with self.assertRaisesRegex(ValueError, "incomplete or inconsistent run summary"):
                    verify(root)
        root, _, _, summary = fixture()
        root.remove(summary)
        with self.assertRaisesRegex(ValueError, "incomplete or inconsistent run summary"):
            verify(root)

    def test_transfer(self):
        self.assert_passes(self.step("publish", "Validate transfer"))
        for key, value in [("ARCHIVE_SHA256", "malformed"), ("DIGEST", "sha256:" + "0" * 64)]:
            with self.subTest(key=key):
                self.assertNotEqual(self.step("publish", "Validate transfer", **{key: value}).returncode, 0)
        self.archive.write_bytes(b"modified after build")
        self.assertNotEqual(self.step("publish", "Validate transfer").returncode, 0)

    def test_signer_finds_the_publishers_isolated_login_and_cleanup_removes_it(self):
        self.assert_passes(self.step("publish", "Validate transfer"))
        config = next(line.split("=", 1)[1] for line in (self.root / "env").read_text().splitlines()
                      if line.startswith("DOCKER_CONFIG="))
        self.fake("docker", """test "$*" = "login ghcr.io -u test --password-stdin"
cat >/dev/null
printf '%s' '{"auths":{"ghcr.io":{"auth":"fixture"}}}' > "$DOCKER_CONFIG/config.json" """)
        self.assert_passes(self.step("publish", "Publish verified bytes", DOCKER_CONFIG=config))
        steps = JOBS["publish"]["steps"]
        signer = next(s for s in steps if s.get("id") == "attest")
        self.assertTrue(signer["with"]["push-to-registry"])
        # actions/attest reads this fixed location, even when DOCKER_CONFIG is set.
        home = Path(signer["env"]["HOME"].replace("${{ runner.temp }}", str(self.root)))
        self.assertTrue(home.is_relative_to(self.root))
        lookup = home / ".docker" / "config.json"
        self.assertEqual(json.loads(lookup.read_text())["auths"]["ghcr.io"], {"auth": "fixture"})
        cleanup = next(s for s in steps if s["name"] == "Remove runner registry credentials")
        self.assertEqual(cleanup["if"], "always()")
        self.assert_passes(self.step("publish", cleanup["name"]))
        self.assertFalse(lookup.exists())

    def test_moving_main_stops_copy(self):
        result = self.step("publish", "Publish verified bytes", CURRENT_MAIN="a" * 40)
        self.assertNotEqual(result.returncode, 0)
        self.assertFalse((self.root / "pushed-digest").exists())

    def test_publish_preserves_digest(self):
        self.assert_passes(self.step("publish", "Publish verified bytes"))
        self.assertNotEqual(self.step("publish", "Publish verified bytes", REGISTRY_DIGEST="sha256:" + "0" * 64).returncode, 0)
        (self.root / "manifest").write_bytes(b"different returned manifest")
        self.assertNotEqual(self.step("publish", "Publish verified bytes").returncode, 0)

    def verify_provenance(self, registry_results, *, local_status=0, registry_status=0):
        local_bundle = self.root / "local.jsonl"
        local_bundle.write_text("local bundle\n")
        (self.root / "registry-results.json").write_text(json.dumps(registry_results))
        self.fake("gh", '''
test "$1 $2 $3" = "attestation verify oci://$IMAGE@$DIGEST"
shift 3
policy="--repo korat-ai/mcp-hub --source-ref refs/heads/main --source-digest $GITHUB_SHA --signer-workflow korat-ai/mcp-hub/.github/workflows/publish-image.yml --deny-self-hosted-runners"
case "$1" in
  --bundle)
    test "$2" = "$ATTESTATION_BUNDLE"
    test -s "$2"
    shift 2
    test "$*" = "$policy"
    echo local > "$RUNNER_TEMP/verified-sources"
    exit "$LOCAL_STATUS" ;;
  --bundle-from-oci)
    test "$2 $3" = '--format json'
    shift 3
    test "$*" = "$policy"
    test "$(cat "$RUNNER_TEMP/verified-sources")" = local
    echo registry >> "$RUNNER_TEMP/verified-sources"
    cat "$RUNNER_TEMP/registry-results.json"
    exit "$REGISTRY_STATUS" ;;
  *) exit 4 ;;
esac''')
        return self.step(
            "publish", "Verify provenance and record release", ATTESTATION_BUNDLE=str(local_bundle),
            ATTESTATION_URL="https://github.com/korat-ai/mcp-hub/attestations/123",
            LOCAL_STATUS=str(local_status), REGISTRY_STATUS=str(registry_status),
        )

    @staticmethod
    def provenance(invocation=RUN_URL, image=IMAGE, digest=DIGEST.removeprefix("sha256:")):
        return {"verificationResult": {"statement": {
            "predicate": {"runDetails": {"metadata": {"invocationId": invocation}}},
            "subject": [{"name": image, "digest": {"sha256": digest}}],
        }}}

    def test_registry_records_a_release_when_one_verified_statement_matches(self):
        result = self.verify_provenance([
            self.provenance(invocation=RUN_URL.replace("/attempts/1", "/attempts/2")),
            self.provenance(),
            self.provenance(image="ghcr.io/korat-ai/other"),
        ])
        self.assert_passes(result)
        self.assertEqual(result.stdout, "")
        self.assertEqual((self.root / "verified-sources").read_text(), "local\nregistry\n")
        record = self.root / "release-record"
        self.assertEqual((record / "provenance.jsonl").read_text(), "local bundle\n")
        self.assertEqual(json.loads((record / "release.json").read_text()), {
            "image": f"{IMAGE}@{DIGEST}",
            "source_sha": SHA,
            "oci_archive_sha256": self.env["ARCHIVE_SHA256"],
            "workflow_run": RUN_URL,
            "attestation": "https://github.com/korat-ai/mcp-hub/attestations/123",
        })

    def test_failed_local_verification_stops_before_registry_readback(self):
        result = self.verify_provenance([self.provenance()], local_status=1)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual((self.root / "verified-sources").read_text(), "local\n")
        self.assertFalse((self.root / "release-record").exists())

    def test_failed_registry_verification_blocks_release_even_with_matching_output(self):
        for registry_results in [[], [self.provenance()]]:
            with self.subTest(registry_results=registry_results):
                result = self.verify_provenance(registry_results, registry_status=1)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual((self.root / "verified-sources").read_text(), "local\nregistry\n")
                self.assertFalse((self.root / "release-record").exists())

    def test_registry_requires_run_and_subject_in_the_same_verified_statement(self):
        other_run = self.provenance(invocation=RUN_URL.replace("/runs/42/", "/runs/43/"))
        other_attempt = self.provenance(invocation=RUN_URL.replace("/attempts/1", "/attempts/10"))
        other_image = self.provenance(image="ghcr.io/korat-ai/other")
        other_digest = self.provenance(digest="0" * 64)
        split_subject = self.provenance(digest="0" * 64)
        split_subject["verificationResult"]["statement"]["subject"] += (
            other_image["verificationResult"]["statement"]["subject"]
        )
        for label, registry_results in [
            ("no verified statements", []),
            ("other run", [other_run]),
            ("other attempt", [other_attempt]),
            ("other image", [other_image]),
            ("other digest", [other_digest]),
            ("split statements", [other_run, other_image]),
            ("split subject", [split_subject]),
        ]:
            with self.subTest(label=label):
                result = self.verify_provenance(registry_results)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("Registry provenance verification failed", result.stdout)
                self.assertEqual((self.root / "verified-sources").read_text(), "local\nregistry\n")
                self.assertFalse((self.root / "release-record").exists())


if __name__ == "__main__":
    unittest.main()
