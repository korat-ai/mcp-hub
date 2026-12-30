"""Run release-critical product suites and reject incomplete VSTest reports."""
from __future__ import annotations

import argparse
from collections import Counter
from contextlib import contextmanager, nullcontext
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET


AUTH_PROJECT = "Korat.Auth.Tests"
INTEGRATION_PROJECT = "Korat.Cloud.IntegrationTests"
HTTP_EVICTION_TEST = f"{INTEGRATION_PROJECT}.HttpMcpProxyGrainTests.EvictAsync_KeepsTheRunningRequestsResultOrTerminalError"
SUITES = {
    AUTH_PROJECT: (
        "OrganizationPublicationWebTests", "OrganizationSharingWebTests", "OrganizationSsoProofTests",
        "MemberConsentPageTests", "SentryScrubTests", "AuditChainTests", "AuditDetailsTests",
        "WebLanguageTests", "ResendEmailSenderTests", "ResendEmailChangeEmailSenderTests",
        "PublicationSourceRevisionTests", "SpaceMcp.SharedServiceAccessTests", "SpaceMcp.PublicationReviewTests",
        "SpaceMcp.SpaceMcpTelemetryTests", "SpaceMcp.ConsumerDeliveryLegTests",
        "SpaceMcp.SessionAdmissionCharacterizationTests", "SpaceMcp.MemberCatalogTests",
        "SpaceMcp.ConsumerSessionPageTests", "NatsUrlTests", "HttpDispatchTests", "SessionRoutingTableTests",
        "NatsRecipientIntegrationTests", "HttpMcpClientNotificationTests",
    ),
    "Korat.Cli.Tests": (
        "MemberPublisherDispatchTests", "SessionBridgeRoutingTests", "ResolvedSpaceIdTests",
        "PublisherProcessExitTests", "ConnectorOutputTests",
        *(("UnixConnectorOutputTests",) if sys.platform in ("linux", "darwin") else ()),
    ),
    "Korat.Protocol.Tests": ("RelayFrameLegacyCompatTests",),
    "Korat.Cloud.ContractTests": (
        "AccessRequestDefinitionChangeContractTests", "MemberPublisherContractTests", "PublisherRegistrationTests",
    ),
    "Korat.Persistence.Tests": (
        "DbEnforcedInvariantsTests", "OrganizationDirectoryTests", "McpServerHttpCloudPostgresTests",
        "SpaceMcpSentinelReaperPostgresTests", "GrantRepositoryTests", "MemberActivationStorageTests",
    ),
    INTEGRATION_PROJECT: ("HttpMcpProxyGrainTests",),
}

# Each of these cases has to pass exactly once. None denotes a test without arguments.
# For the other classes any passing result counts.
CASES = {
    f"Korat.Cli.Tests.{name}.{method}": ("closeReader: False", "closeReader: True")
    for name, method in (
        ("ConnectorOutputTests", "Output_reports_a_closed_reader_while_input_is_still_open"),
        ("UnixConnectorOutputTests", "Nonblocking_output_handles_backpressure_and_reader_disconnect"),
    )
}
CASES.update({
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpReplyKeepsItsTurnBehindAnotherSession": tuple(
        f"owner: {owner}, ended: {ended}" for owner in (False, True) for ended in (False, True)
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpNotificationWaitIsBoundedWhileRepliesKeepTheirTurn": (
        "post: False", "post: True",
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpReplyDistinguishesExpiredLiveStreamFromEndedStream": (
        "ended: False", "ended: True",
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestDiscardsAnInFlightRenewal": (None,),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedPingLetsAStartedReplyFinish": (
        "local: False", "local: True",
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestConfirmsItsStopAfterALatePing": (
        'outcome: "answer"', 'outcome: "error"', 'outcome: "broken"', 'outcome: "ended"',
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestTakesBackAChangeInsideAPing": (None,),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestDoesNotWaitForThePermissionOfAChange": (
        None,
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestTakesBackAChangeThatWaitsForItsTurn": (
        "owner: False", "owner: True",
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestLetsAStartedChangeFinish": tuple(
        f'owner: {owner}, endedOn: "{ended_on}"'
        for owner in (False, True) for ended_on in ("tools/list", "notifications/roots/list_changed")
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpNotificationsClosesOnlyTheSessionDeniedAtDispatch": (
        'stage: "notifications/initialized"', 'stage: "GET"', 'stage: "reconnect"',
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpWithoutAStreamKeepsWorkingUntilAccessIsWithdrawn": (
        'withdrawn: "during the pause"', 'withdrawn: "before the ping"',
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpSessionEndedByTheServerSendsNothingMore": (
        'endedOn: "notifications/initialized"', 'endedOn: "tools/list"', 'endedOn: "ping"',
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestStopsNotificationsBeforeTheLastReplyReturns": (
        None,
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestKeepsItsFinalReplyWhileOpeningNotifications": (
        None,
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestSendsNoGetWhileItsCancellationStillSpreads": (
        None,
    ),
    **{
        f"{AUTH_PROJECT}.OrganizationPublicationWebTests.{method}": ("draining: False", "draining: True")
        for method in (
            "ServiceHttpEndedRequestChecksItsReplyIndependentlyOfTheFinishedStream",
            "ServiceHttpEndedRequestStillNeedsAPermissionInTimeForItsReply",
            "ServiceHttpEndedRequestKeepsItsReplyFromAnEmployeeWhoLostAccess",
            "ServiceHttpEndedNotificationClosesTheSessionWithoutAReply",
        )
    },
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestDropsALateNotificationAndKeepsItsReply": (
        'late: "in time"', 'late: "renewal due"', 'late: "stream deadline"', 'late: "own deadline"', 'late: "withdrawn"',
    ),
    f"{AUTH_PROJECT}.OrganizationPublicationWebTests.ServiceHttpEndedRequestOfAnOwnerIsAnsweredWhileItsStreamStillDrains": (
        None,
    ),
    f"{AUTH_PROJECT}.HttpMcpClientNotificationTests.Sse_SeparatesTheLoopPingFromAnAppPing": (
        'operation: "get", expectedOfLoop: True', 'operation: "loop-ping", expectedOfLoop: True',
        'operation: "app-ping", expectedOfLoop: False', 'operation: "app-read", expectedOfLoop: False',
    ),
    HTTP_EVICTION_TEST: ("ended: False", "ended: True"),
    f"{AUTH_PROJECT}.SessionRoutingTableTests.HttpReplyWaitingForASiblingStaysWithItsOriginalReceiver": (
        'outcome: "withdraw"', 'outcome: "replace"', 'outcome: "stop"', 'outcome: "allow"',
    ),
})


def check_trx(path: Path, required: set[str]) -> None:
    root = ET.parse(path).getroot()
    definitions = {}
    cases = {}
    for test in root.findall("./{*}TestDefinitions/{*}UnitTest"):
        method = test.find("{*}TestMethod")
        if method is not None:
            name = method.attrib["className"].split(",")[0]
            definitions[test.attrib["id"]] = name
            cases[test.attrib["id"]] = (f"{name}.{method.get('name')}", test.get("name"))

    passed = Counter()
    rows = Counter()
    for result in root.findall("./{*}Results/{*}UnitTestResult"):
        name = definitions.get(result.attrib["testId"])
        if name not in required or result.get("outcome") != "Passed":
            raise ValueError(f"{path.name} has an unexpected result for {name}: {result.get('outcome')}")
        passed[name] += 1
        # What ran, its title and the title of the result. All have to name the same case.
        rows[(*cases[result.attrib["testId"]], result.get("testName"))] += 1
    missing = required.difference(passed)
    if missing:
        raise ValueError(f"{path.name} lacks passing results for {', '.join(sorted(missing))}")
    for method, arguments in CASES.items():
        if method.rpartition(".")[0] not in required:
            continue
        titles = tuple(method if values is None else f"{method}({values})" for values in arguments)
        expected = Counter((method, title, title) for title in titles)
        actual = Counter({
            row: count for row, count in rows.items()
            if row[0] == method or row[1] in titles or row[2] in titles
        })
        if actual != expected:
            raise ValueError(
                f"{path.name} needs exactly one passing result for each case of {method}: "
                f"missing {dict(expected - actual)}, unexpected {dict(actual - expected)}"
            )
    for name, count in sorted(passed.items()):
        print(f"{name} passed {count} cases")


@contextmanager
def auth_postgres(bin_directory: Path):
    bin_directory = bin_directory.resolve()
    # A short, private directory keeps the socket within the Unix path length limit.
    with tempfile.TemporaryDirectory(prefix="auth-pg-", dir="/tmp") as temporary:
        root = Path(temporary)
        data = root / "data"
        subprocess.run([
            bin_directory / "initdb", "-D", data, "--username=postgres",
            "--encoding=UTF8", "--locale=C", "--auth-local=trust", "--auth-host=reject",
        ], check=True, stdout=subprocess.DEVNULL)
        if (data / "PG_VERSION").read_text().strip() != "16":
            raise RuntimeError("Auth tests require PostgreSQL 16")

        server = subprocess.Popen([
            bin_directory / "postgres", "-D", data, "-c", "listen_addresses=",
            "-c", f"unix_socket_directories={root}", "-c", "unix_socket_permissions=0700",
            "-p", "5432",
        ], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline:
                if (status := server.poll()) is not None:
                    raise RuntimeError(f"Auth PostgreSQL exited during startup (status {status})")
                ready = subprocess.run([
                    bin_directory / "pg_isready", "-h", root, "-p", "5432",
                    "-U", "postgres", "-d", "postgres", "-t", "1", "-q",
                ], check=False)
                if ready.returncode == 0:
                    break
                time.sleep(0.1)
            else:
                raise RuntimeError("Auth PostgreSQL was not ready within 30 seconds")

            yield f"Host={root};Port=5432;Username=postgres;Database=postgres"
        finally:
            server.send_signal(signal.SIGINT)  # PostgreSQL fast shutdown.
            try:
                server.wait(timeout=10)
            except subprocess.TimeoutExpired:
                server.kill()
                server.wait()


def run_suite(directory: Path, project: str, *, auth_postgres_bin: Path | None = None) -> None:
    required = {f"{project}.{name}" for name in SUITES[project]}
    test_filter = (
        f"FullyQualifiedName={HTTP_EVICTION_TEST}"
        if project == INTEGRATION_PROJECT
        else "|".join(f"FullyQualifiedName~{name}." for name in sorted(required))
    )
    report = f"{project}.trx"
    postgres = (
        auth_postgres(auth_postgres_bin)
        if project == AUTH_PROJECT and auth_postgres_bin is not None
        else nullcontext()
    )
    print(f"Starting {project}", flush=True)
    started = time.monotonic()
    try:
        with postgres as connection_string:
            env = (
                {**os.environ, "KORAT_TEST_POSTGRES": connection_string}
                if connection_string is not None
                else None
            )
            subprocess.run([
                "dotnet", "test", f"tests/{project}/{project}.csproj", "--filter", test_filter,
                "--logger", f"trx;LogFileName={report}", "--results-directory", str(directory),
            ], check=True, env=env)
        check_trx(directory / report, required)
    finally:
        print(f"Finished {project} in {time.monotonic() - started:.1f}s", flush=True)


def main(directory: Path, *, project: str | None = None, auth_postgres_bin: Path | None = None) -> None:
    directory.mkdir(parents=True, exist_ok=False)
    for suite in (project,) if project is not None else SUITES:
        run_suite(directory, suite, auth_postgres_bin=auth_postgres_bin)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--project", choices=SUITES, help="Run a single product test project")
    parser.add_argument("--auth-postgres-bin", type=Path, help="PostgreSQL 16 bin directory for the Auth suite")
    args = parser.parse_args()
    main(args.directory.resolve(), project=args.project, auth_postgres_bin=args.auth_postgres_bin)
