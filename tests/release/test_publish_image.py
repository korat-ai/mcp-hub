"""Exercise the release workflow's actual bash gates. Requires Python 3 and PyYAML."""
from contextlib import ExitStack, redirect_stdout
import hashlib
import io
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from unittest.mock import Mock, patch

import yaml

from check_product_tests import AUTH_PROJECT, CASES, INTEGRATION_PROJECT, SUITES, check_trx, main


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
        self.events = []
        self.auth_env = None
        self.fail_command = None
        self.server = Mock()
        self.server.poll.return_value = None
        self.server.send_signal.side_effect = lambda _: self.events.append("stop postgres")
        self.spawn = stack.enter_context(patch("check_product_tests.subprocess.Popen", return_value=self.server))
        stack.enter_context(patch("check_product_tests.subprocess.run", side_effect=self.run_command))
        self.check_report = stack.enter_context(patch("check_product_tests.check_trx", side_effect=self.check))
        stack.enter_context(patch.dict(os.environ, {"KORAT_TEST_POSTGRES": "caller-fixture"}))
        self.output = stack.enter_context(redirect_stdout(io.StringIO()))

    def run_command(self, command, *, check, env=None, stdout=None):
        executable = Path(command[0]).name
        if executable == "initdb":
            data = command[2]
            self.pg_root = data.parent
            self.assertEqual(self.pg_root.stat().st_mode & 0o777, 0o700)
            self.assertEqual(self.pg_root.parent, Path("/tmp"))
            self.assertEqual(command[3:], [
                "--username=postgres", "--encoding=UTF8", "--locale=C", "--auth-local=trust", "--auth-host=reject",
            ])
            data.mkdir()
            (data / "PG_VERSION").write_text("16\n")
        if executable == "dotnet":
            project = Path(command[2]).stem
            self.events.append(project)
            self.assertTrue(check)
            self.assertEqual(os.environ["KORAT_TEST_POSTGRES"], "caller-fixture")
            if project == AUTH_PROJECT:
                self.auth_env = env
                for name in ("NatsUrlTests", "HttpDispatchTests", "OrganizationPublicationWebTests", "HttpMcpClientNotificationTests"):
                    self.assertIn(f"FullyQualifiedName~{AUTH_PROJECT}.{name}.", command[4].split("|"))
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

    def check(self, path, required):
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
            "Korat.Persistence.Tests", "check Korat.Persistence.Tests",
            INTEGRATION_PROJECT, f"check {INTEGRATION_PROJECT}",
        ])
        self.assertEqual(self.auth_env, {
            **os.environ,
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
        for project in SUITES:
            self.assertIn(f"Starting {project}", self.output.getvalue())
            self.assertIn(f"Finished {project} in ", self.output.getvalue())

    def test_no_option_keeps_the_caller_environment(self):
        main(self.results)
        self.assertIsNone(self.auth_env)
        self.spawn.assert_not_called()
        self.assertEqual(self.check_report.call_count, len(SUITES))

    def test_selecting_cli_runs_only_cli_and_requires_all_publisher_classes(self):
        project = "Korat.Cli.Tests"
        required = {
            f"{project}.MemberPublisherDispatchTests",
            f"{project}.SessionBridgeRoutingTests",
            f"{project}.ResolvedSpaceIdTests",
            f"{project}.PublisherProcessExitTests",
            f"{project}.ConnectorOutputTests",
        }
        if sys.platform in ("linux", "darwin"):
            required.add(f"{project}.UnixConnectorOutputTests")
        with patch("check_product_tests.subprocess.run") as run:
            main(self.results, project=project)
        self.spawn.assert_not_called()
        run.assert_called_once_with([
            "dotnet", "test", f"tests/{project}/{project}.csproj", "--filter",
            "|".join(f"FullyQualifiedName~{name}." for name in sorted(required)),
            "--logger", f"trx;LogFileName={project}.trx", "--results-directory", str(self.results),
        ], check=True, env=None)
        self.check_report.assert_called_once_with(self.results / f"{project}.trx", required)

    def test_selecting_integration_runs_only_the_http_eviction_method(self):
        project = INTEGRATION_PROJECT
        with patch("check_product_tests.subprocess.run") as run:
            main(self.results, project=project)
        self.spawn.assert_not_called()
        run.assert_called_once_with([
            "dotnet", "test", f"tests/{project}/{project}.csproj", "--filter",
            f"FullyQualifiedName={project}.HttpMcpProxyGrainTests.EvictAsync_KeepsTheRunningRequestsResultOrTerminalError",
            "--logger", f"trx;LogFileName={project}.trx", "--results-directory", str(self.results),
        ], check=True, env=None)
        self.check_report.assert_called_once_with(
            self.results / f"{project}.trx", {f"{project}.HttpMcpProxyGrainTests"},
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

    def test_image_validation(self):
        output = self.root / "output"
        (self.root / "Dockerfile").write_text("ARG ASPNET_RUNTIME_VERSION=10.0.16\n")
        (self.root / "image.tar").write_bytes(self.archive.read_bytes())
        config_path = self.root / "config.json"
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
case "$1" in
  run)
    test "$*" = "run --rm --read-only --network none --entrypoint dotnet reviewed-image:check --list-runtimes"
    printf 'Microsoft.AspNetCore.App %s [/dotnet]\n' "${RUNTIME:-10.0.16}" ;;
  create) test "$*" = "create reviewed-image:check" && echo stopped ;;
  cp) test "$2" != "${MISSING:-}" && echo content > "$3" ;;
  rm) test "$*" = "rm stopped" ;;
  *) exit 1 ;;
esac""")

        def run(**extra):
            config_path.write_text(json.dumps(config))
            return self.step("build", "Validate image and publish payload", GITHUB_OUTPUT=str(output), **extra)

        self.assert_passes(run())
        self.assertIn("digest=" + DIGEST, output.read_text())
        self.assertNotEqual(run(RUNTIME="10.0.160").returncode, 0)
        for missing in ["stopped:/app/Korat.Cloud.dll", "stopped:/app/wwwroot/app/index.html"]:
            with self.subTest(missing=missing):
                self.assertNotEqual(run(MISSING=missing).returncode, 0)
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

    def test_product_tests_gate_the_publisher(self):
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
        self.assertEqual(product["timeout-minutes"], 50)
        backend = next(s["run"] for s in product["steps"] if s["name"] == "Test sharing, catalog and persistence")
        self.assertIn("--auth-postgres-bin /usr/lib/postgresql/16/bin", backend)
        self.assertIn("MemberPublisherDispatchTests", SUITES["Korat.Cli.Tests"])
        self.assertIn("SessionBridgeRoutingTests", SUITES["Korat.Cli.Tests"])
        self.assertIn("RelayFrameLegacyCompatTests", SUITES["Korat.Protocol.Tests"])
        self.assertIn("MemberPublisherContractTests", SUITES["Korat.Cloud.ContractTests"])
        self.assertIn("PublisherRegistrationTests", SUITES["Korat.Cloud.ContractTests"])
        self.assertIn("SessionRoutingTableTests", SUITES[AUTH_PROJECT])
        self.assertIn("NatsRecipientIntegrationTests", SUITES[AUTH_PROJECT])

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

    def test_each_connector_output_case_is_required_once(self):
        report = self.root / "suite.trx"
        required = {f"Korat.Cli.Tests.{name}" for name in ("ConnectorOutputTests", "UnixConnectorOutputTests")}
        methods = [method for method in CASES if method.startswith("Korat.Cli.Tests.")]
        self.assertEqual({method.rpartition(".")[0] for method in methods}, required)
        titles = [f"{method}({values})" for method in methods for values in ("closeReader: False", "closeReader: True")]

        def check(rows, required=required):
            definitions = "".join(
                f'<UnitTest id="{number}" name="{defined}">'
                f'<TestMethod className="{ran.rpartition(".")[0]}" name="{ran.rpartition(".")[2]}" /></UnitTest>'
                for number, (ran, defined, _) in enumerate(rows)
            )
            results = "".join(
                f'<UnitTestResult testId="{number}" testName="{reported}" outcome="Passed" />'
                for number, (_, _, reported) in enumerate(rows)
            )
            report.write_text(
                f'<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">'
                f'<TestDefinitions>{definitions}</TestDefinitions><Results>{results}</Results></TestRun>'
            )
            check_trx(report, required)

        complete = [(title.partition("(")[0], title, title) for title in titles]
        check(complete)
        # Windows runs only the first class.
        check(complete[:2], {"Korat.Cli.Tests.ConnectorOutputTests"})
        for number, title in enumerate(titles):
            others = complete[:number] + complete[number + 1:]
            twin = titles[number ^ 1]
            method = title.partition("(")[0]
            other_class, other_method = complete[number ^ 2][0].rpartition(".")[::2]
            for name, rows in {
                "missing": others,
                "replaced by its twin": others + [(method, twin, twin)],
                "reported as its twin": others + [(method, title, twin)],
                "defined as its twin": others + [(method, twin, title)],
                "reported twice": complete + [(method, title, title)],
                "another method ran": others + [(f"{method.rpartition('.')[0]}.{other_method}", title, title)],
                "another class ran": others + [(f"{other_class}.{method.rpartition('.')[2]}", title, title)],
            }.items():
                with self.subTest(title=title, rows=name), self.assertRaises(ValueError):
                    check(rows)

    def test_each_http_queue_and_ended_session_case_is_required_once(self):
        report = self.root / "auth.trx"
        publication = f"{AUTH_PROJECT}.OrganizationPublicationWebTests"
        routing = f"{AUTH_PROJECT}.SessionRoutingTableTests"
        notification = f"{AUTH_PROJECT}.HttpMcpClientNotificationTests"
        integration = f"{INTEGRATION_PROJECT}.HttpMcpProxyGrainTests"
        required = {publication, routing, notification, integration}
        # Derive the expected rows independently of the gate's CASES table.
        methods = {
            f"{publication}.ServiceHttpReplyKeepsItsTurnBehindAnotherSession": (
                "owner: False, ended: False", "owner: False, ended: True",
                "owner: True, ended: False", "owner: True, ended: True",
            ),
            f"{publication}.ServiceHttpNotificationWaitIsBoundedWhileRepliesKeepTheirTurn": (
                "post: False", "post: True",
            ),
            f"{publication}.ServiceHttpReplyDistinguishesExpiredLiveStreamFromEndedStream": (
                "ended: False", "ended: True",
            ),
            f"{publication}.ServiceHttpEndedRequestDiscardsAnInFlightRenewal": (None,),
            f"{publication}.ServiceHttpEndedPingLetsAStartedReplyFinish": ("local: False", "local: True"),
            f"{publication}.ServiceHttpEndedRequestConfirmsItsStopAfterALatePing": (
                'outcome: "answer"', 'outcome: "error"', 'outcome: "broken"', 'outcome: "ended"',
            ),
            f"{publication}.ServiceHttpEndedRequestTakesBackAChangeInsideAPing": (None,),
            f"{publication}.ServiceHttpEndedRequestDoesNotWaitForThePermissionOfAChange": (None,),
            f"{publication}.ServiceHttpEndedRequestTakesBackAChangeThatWaitsForItsTurn": (
                "owner: False", "owner: True",
            ),
            f"{publication}.ServiceHttpEndedRequestLetsAStartedChangeFinish": (
                'owner: False, endedOn: "tools/list"', 'owner: True, endedOn: "tools/list"',
                'owner: False, endedOn: "notifications/roots/list_changed"',
                'owner: True, endedOn: "notifications/roots/list_changed"',
            ),
            f"{publication}.ServiceHttpNotificationsClosesOnlyTheSessionDeniedAtDispatch": (
                'stage: "notifications/initialized"', 'stage: "GET"', 'stage: "reconnect"',
            ),
            f"{publication}.ServiceHttpWithoutAStreamKeepsWorkingUntilAccessIsWithdrawn": (
                'withdrawn: "during the pause"', 'withdrawn: "before the ping"',
            ),
            f"{publication}.ServiceHttpSessionEndedByTheServerSendsNothingMore": (
                'endedOn: "notifications/initialized"', 'endedOn: "tools/list"', 'endedOn: "ping"',
            ),
            f"{publication}.ServiceHttpEndedRequestStopsNotificationsBeforeTheLastReplyReturns": (None,),
            f"{publication}.ServiceHttpEndedRequestKeepsItsFinalReplyWhileOpeningNotifications": (None,),
            f"{publication}.ServiceHttpEndedRequestSendsNoGetWhileItsCancellationStillSpreads": (None,),
            f"{publication}.ServiceHttpEndedRequestChecksItsReplyIndependentlyOfTheFinishedStream": (
                "draining: False", "draining: True",
            ),
            f"{publication}.ServiceHttpEndedRequestStillNeedsAPermissionInTimeForItsReply": (
                "draining: False", "draining: True",
            ),
            f"{publication}.ServiceHttpEndedRequestKeepsItsReplyFromAnEmployeeWhoLostAccess": (
                "draining: False", "draining: True",
            ),
            f"{publication}.ServiceHttpEndedNotificationClosesTheSessionWithoutAReply": (
                "draining: False", "draining: True",
            ),
            f"{publication}.ServiceHttpEndedRequestDropsALateNotificationAndKeepsItsReply": (
                'late: "in time"', 'late: "renewal due"', 'late: "stream deadline"', 'late: "own deadline"',
                'late: "withdrawn"',
            ),
            f"{publication}.ServiceHttpEndedRequestOfAnOwnerIsAnsweredWhileItsStreamStillDrains": (None,),
            f"{notification}.Sse_SeparatesTheLoopPingFromAnAppPing": (
                'operation: "get", expectedOfLoop: True', 'operation: "loop-ping", expectedOfLoop: True',
                'operation: "app-ping", expectedOfLoop: False', 'operation: "app-read", expectedOfLoop: False',
            ),
            f"{integration}.EvictAsync_KeepsTheRunningRequestsResultOrTerminalError": ("ended: False", "ended: True"),
            f"{routing}.HttpReplyWaitingForASiblingStaysWithItsOriginalReceiver": (
                'outcome: "withdraw"', 'outcome: "replace"', 'outcome: "stop"', 'outcome: "allow"',
            ),
        }
        self.assertEqual({
            method for method in CASES if method.startswith((f"{AUTH_PROJECT}.", f"{INTEGRATION_PROJECT}."))
        }, set(methods))
        self.assertTrue(required.issubset({
            f"{project}.{name}" for project in (AUTH_PROJECT, INTEGRATION_PROJECT) for name in SUITES[project]
        }))
        complete = []
        for method, arguments in methods.items():
            self.assertEqual(set(CASES[method]), set(arguments))
            for values in arguments:
                title = method if values is None else f"{method}({values})"
                complete.append((method, title, title, "Passed"))

        def check(rows, required=required):
            root = ET.Element("TestRun", xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
            definitions = ET.SubElement(root, "TestDefinitions")
            results = ET.SubElement(root, "Results")
            for number, (method, defined, reported, outcome) in enumerate(rows):
                test = ET.SubElement(definitions, "UnitTest", id=str(number), name=defined)
                class_name, _, name = method.rpartition(".")
                ET.SubElement(test, "TestMethod", className=f"{class_name}, {AUTH_PROJECT}", name=name)
                ET.SubElement(results, "UnitTestResult", testId=str(number), testName=reported, outcome=outcome)
            ET.ElementTree(root).write(report, encoding="utf-8")
            check_trx(report, required)

        # Each class can be checked independently, and unrelated passing rows still count.
        for class_name in required:
            check([row for row in complete if row[0].rpartition(".")[0] == class_name], {class_name})
        unrelated = f"{publication}.SomeOtherPassingTest"
        complete.append((unrelated, unrelated, unrelated, "Passed"))
        check(complete)

        for number, (method, title, _, _) in enumerate(complete[:-1]):
            others = complete[:number] + complete[number + 1:]
            changed_title = title + "_changed"
            wrong_method = method + "_changed"
            wrong_class = f"{routing if method.startswith(publication) else publication}.{method.rpartition('.')[2]}"
            for name, rows in {
                "missing": others,
                "skipped": others + [(method, title, title, "NotExecuted")],
                "failed": others + [(method, title, title, "Failed")],
                "duplicate": complete + [(method, title, title, "Passed")],
                "definition changed": others + [(method, changed_title, title, "Passed")],
                "result changed": others + [(method, title, changed_title, "Passed")],
                "both titles changed": others + [(method, changed_title, changed_title, "Passed")],
                "method changed": others + [(wrong_method, title, title, "Passed")],
                "class changed": others + [(wrong_class, title, title, "Passed")],
                "extra case of method": complete + [(method, changed_title, changed_title, "Passed")],
                "extra conflicting definition": complete + [(wrong_method, title, title, "Passed")],
            }.items():
                with self.subTest(title=title, change=name), self.assertRaises(ValueError):
                    check(rows)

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
