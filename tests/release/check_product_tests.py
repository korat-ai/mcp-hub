"""Run release-critical product suites and reject incomplete VSTest reports."""
from __future__ import annotations

import argparse
from collections import Counter
from contextlib import contextmanager, nullcontext
import os
from pathlib import Path
import signal
import subprocess
import tempfile
import time
import xml.etree.ElementTree as ET


AUTH_PROJECT = "Korat.Auth.Tests"
INTEGRATION_PROJECT = "Korat.Cloud.IntegrationTests"
PERSISTENCE_PROJECT = "Korat.Persistence.Tests"
PILOT_WEB_CLASS = f"{AUTH_PROJECT}.OrganizationPublicationWebTests"
# Other tests in this large class can still pass when a pilot scenario isn't discovered.
PILOT_WEB_CASES = (
    "PilotWebAnOpenConfirmationSurvivesHostReplacementWithoutReissuingPeerAccess",
    "PilotWebOwnerSeesOneCompletionAfterMissedStopAndInterruptedConfirmation",
    "RequestAfterOwnerDenialNeedsANewRequestAndEmployeeConfirmation",
    "WithdrawalCheckKeepsTheInboxReadableAcrossHistoryUpgradeAndRollback",
)
PILOT_WEB_ROWS = {f"{PILOT_WEB_CLASS}.{method}" for method in PILOT_WEB_CASES}
QUEUED_REMOVAL_METHODS = (
    "QueuedRemovalWorkerStopsTheOriginalReceiverAndKeepsFreshApproval",
    "QueuedRemovalScheduledRecoveryKeepsPeerAndFreshApproval",
)
# Require each exact VSTest theory row, since a second result for the same
# parameter pair can leave the total count unchanged while dropping a case.
QUEUED_REMOVAL_ROWS = {
    f"{PILOT_WEB_CLASS}.{method}(self: {self_removal}, interrupted: {interrupted})": method
    for method in QUEUED_REMOVAL_METHODS
    for self_removal in (False, True)
    for interrupted in (False, True)
}
MEMBER_PILOT_CASES = {
    "MemberPilotResumesAfterApprovalAndReadsTheReviewedSource": tuple(
        f"(fixedOwnerUrl: {fixed_owner_url}, implicitCallback: {implicit_callback})"
        for fixed_owner_url in (False, True)
        for implicit_callback in (False, True)
    ),
    "MemberPilotTurnedOffKeepsOwnerAndStopsPendingEmployeeExchange": tuple(
        f"(previouslyConnected: {previously_connected})" for previously_connected in (False, True)
    ),
    "MemberPilotIsOffByDefaultEvenWithAllSupportingServices": ("",),
    "MemberPilotWaitsForTheWholeMigrationHistoryBeforeSeeding": ("",),
    "WithdrawalCheckUsesOnlyTheOriginalRequestAndStoredDecisionOnBothHosts": tuple(
        f"(legacyExecution: {legacy_execution})" for legacy_execution in (False, True)
    ),
}
MEMBER_PILOT_ROWS = {
    f"{PILOT_WEB_CLASS}.{method}{suffix}": method
    for method, suffixes in MEMBER_PILOT_CASES.items()
    for suffix in suffixes
}
MEMBER_PILOT_NAMES = {f"{PILOT_WEB_CLASS}.{method}" for method in MEMBER_PILOT_CASES}
# Reviewed xUnit rows by method. A different passing method in the same class
# cannot replace a missing scenario, even when the class total is unchanged.
LOGIN_CASES = {
    f"{AUTH_PROJECT}.OrganizationWorkProfileTests": {
        "StandardIdTokenNameSeedsProfileAndPersonalSpace": 2,
        "SafeMappedNameTakesPrecedenceOverStandardName": 2,
        "UnsafeMappedNameFallsBackToUsableStandardName": 4,
        "ConflictingClaimsDoNotSeedAnAmbiguousName": 2,
        "ConflictingMappedNamesFallBackToUnambiguousStandardName": 1,
        "ReturningOidcSigninPreservesChosenDisplayName": 1,
        "UnsafeOrMissingIdTokenNameDoesNotBecomePersonalSpaceTitle": 41,
        "FullLengthDirectoryNameIsPreserved": 1,
        "MissingNameUsesTitleIndependentOfProviderSubject": 2,
    },
    f"{AUTH_PROJECT}.UserProvisioningTests": {
        "CreateUserWithDefaultSpaceAsync_CreatesUserSpaceAndOwnerMember": 1,
        "CreateUserWithDefaultSpaceAsync_SetsExpectedFields": 1,
        "NewSpaceUsesTheOriginalNameWithoutAddingWords": 6,
        "UnusableNameGetsAnIndependentTitleWithoutChangingTheProfile": 12,
        "CreateUserWithDefaultSpaceAsync_TwoUsers_GetDistinctSpaces": 1,
    },
    f"{INTEGRATION_PROJECT}.SpaceMcpOAuth.KoratAuthorizeConsentPageTests": {
        "Unauthenticated_RedirectsToSignin_WithReturnUrl": 1,
        "Unauthenticated_SigninReturnUrl_RoundTrips_BackToAuthorize": 1,
        "IdentityScopeRequested_IsRejected_NeverRendersConsent": 1,
        "NonOwner_IsRejected_AccessDenied": 1,
        "ForeignOriginResource_IsRejected_InvalidTarget": 1,
        "OwnerWithValidRequest_GetsConsentPage": 1,
        "SharedResource_ShowsOnlyOwnedSpaces_AndRequiresChoiceForMultiple": 1,
        "SharedResource_DenyAndInvalidSelectionsDoNotIssueCode": 1,
        "OwnerWithOfflineAccessScope_GetsConsentPage": 1,
        "ConsentPost_AntiforgeryFailure_SelfHealsOnce_ThenOneShot400": 1,
    },
    f"{INTEGRATION_PROJECT}.Auth.GitHubSigninFlowTests": {
        "GitHubSignin_AdminEmail_ProvisionesAdminUserAndDefaultSpace": 1,
        "GitHubSignin_NonAdminEmail_IsProvisioned_AndLandsInApp": 1,
    },
    f"{INTEGRATION_PROJECT}.Auth.PendingLinkConfirmTests": {
        "Confirm_WithValidPendingCookie_AddsTheExternalLogin": 1,
        "Confirm_Twice_DoesNotCreateASecondIdentityRow": 1,
        "Confirm_WithoutPendingCookie_LinksNothing": 1,
        "Confirm_WithForgedPendingCookie_LinksNothing": 1,
        "Confirm_AfterUserIsSuspended_DoesNotLinkOrCreateAnotherSession": 1,
        "Cancel_RemovesThePendingLink_WithoutLinking": 1,
    },
    f"{INTEGRATION_PROJECT}.SpaceOverviewTests": {
        "Get_ReturnsOnlyTheCallersOwnSpaceContents": 1,
        "Get_CarriesThePresenceContract_TheConsoleComputesFrom": 1,
        "Get_Unauthenticated_Returns401": 1,
    },
}
SUITES = {
    AUTH_PROJECT: (
        "OrganizationPublicationWebTests", "OrganizationSharingWebTests", "OrganizationSsoProofTests",
        "OrganizationWorkProfileTests", "UserProvisioningTests",
        "WorkAppReturnGrainTests",
        "MemberConsentPageTests", "SentryScrubTests", "AuditChainTests", "AuditDetailsTests",
        "WebLanguageTests", "ResendEmailSenderTests", "ResendEmailChangeEmailSenderTests",
        "PublicationSourceRevisionTests", "SpaceMcp.SharedServiceAccessTests", "SpaceMcp.PublicationReviewTests",
        "SpaceMcp.SpaceMcpTelemetryTests", "SpaceMcp.ConsumerDeliveryLegTests",
        "SpaceMcp.SessionAdmissionCharacterizationTests", "SpaceMcp.MemberCatalogTests",
        "SpaceMcp.ConsumerSessionPageTests", "NatsUrlTests", "HttpDispatchTests", "SessionRoutingTableTests",
        "NatsRecipientIntegrationTests",
    ),
    "Korat.Cli.Tests": (
        "MemberPublisherDispatchTests", "SessionBridgeRoutingTests", "ResolvedSpaceIdTests",
        "PublisherProcessExitTests",
    ),
    "Korat.Protocol.Tests": ("RelayFrameLegacyCompatTests",),
    "Korat.Cloud.ContractTests": (
        "AccessRequestDefinitionChangeContractTests", "MemberPublisherContractTests", "PublisherRegistrationTests",
    ),
    INTEGRATION_PROJECT: (
        "SpaceMcpOAuth.KoratAuthorizeConsentPageTests", "Auth.GitHubSigninFlowTests", "Auth.PendingLinkConfirmTests",
        "SpaceOverviewTests",
    ),
    PERSISTENCE_PROJECT: (
        "DbEnforcedInvariantsTests", "OrganizationDirectoryTests", "McpServerHttpCloudPostgresTests",
        "SpaceMcpSentinelReaperPostgresTests", "GrantRepositoryTests", "MemberActivationStorageTests",
    ),
}


def check_trx(path: Path, required: set[str]) -> None:
    root = ET.parse(path).getroot()
    definitions = {}
    for test in root.findall("./{*}TestDefinitions/{*}UnitTest"):
        method = test.find("{*}TestMethod")
        if method is not None:
            test_id = test.attrib["id"]
            if test_id in definitions:
                raise ValueError(f"{path.name} has a duplicate test definition")
            definitions[test_id] = (method.attrib["className"].split(",")[0], method.get("name"), test.get("name"))

    passed = Counter()
    web_cases = Counter()
    web_ids = set()
    queued_removal_ids = set()
    queued_removal_rows = set()
    member_pilot_ids = set()
    member_pilot_rows = set()
    login_cases = {name: Counter() for name in required.intersection(LOGIN_CASES)}
    login_ids = set()
    login_rows = set()
    for result in root.findall("./{*}Results/{*}UnitTestResult"):
        test_id = result.attrib["testId"]
        name, method, definition_name = definitions.get(test_id, (None, None, None))
        if name not in required or result.get("outcome") != "Passed":
            raise ValueError(f"{path.name} has an unexpected result for {name}: {result.get('outcome')}")
        passed[name] += 1
        if name == PILOT_WEB_CLASS:
            web_cases[method] += 1
        row = result.get("testName")
        if PILOT_WEB_CLASS in required and (
            (name == PILOT_WEB_CLASS and method in PILOT_WEB_CASES)
            or row in PILOT_WEB_ROWS or definition_name in PILOT_WEB_ROWS
        ):
            if (not test_id or name != PILOT_WEB_CLASS or method not in PILOT_WEB_CASES
                    or row != f"{name}.{method}" or definition_name != row):
                raise ValueError(f"{path.name} has an inconsistent pilot test identity for {row}")
            web_ids.add(test_id)
        if PILOT_WEB_CLASS in required and (
            (name == PILOT_WEB_CLASS and method in QUEUED_REMOVAL_METHODS)
            or row in QUEUED_REMOVAL_ROWS
        ):
            if not test_id or name != PILOT_WEB_CLASS or QUEUED_REMOVAL_ROWS.get(row) != method:
                raise ValueError(f"{path.name} has an inconsistent queued removal test identity for {row}")
            if test_id in queued_removal_ids or row in queued_removal_rows:
                raise ValueError(f"{path.name} has a duplicate queued removal result for {row}")
            queued_removal_ids.add(test_id)
            queued_removal_rows.add(row)
        if PILOT_WEB_CLASS in required and (
            (name == PILOT_WEB_CLASS and method in MEMBER_PILOT_CASES)
            or (row and row.partition("(")[0] in MEMBER_PILOT_NAMES)
            or (definition_name and definition_name.partition("(")[0] in MEMBER_PILOT_NAMES)
        ):
            if (not test_id or name != PILOT_WEB_CLASS or row not in MEMBER_PILOT_ROWS
                    or MEMBER_PILOT_ROWS[row] != method or definition_name != row):
                raise ValueError(f"{path.name} has an inconsistent member pilot test identity for {row}")
            if test_id in member_pilot_ids or row in member_pilot_rows:
                raise ValueError(f"{path.name} has a duplicate member pilot result for {row}")
            member_pilot_ids.add(test_id)
            member_pilot_rows.add(row)
        if name in login_cases:
            # Distinguish repeated results from a second ID for the same theory row.
            method_name = f"{name}.{method}"
            if (not test_id or not row or row.partition("(")[0] != method_name
                    or (LOGIN_CASES[name].get(method) == 1 and row != method_name)):
                raise ValueError(f"{path.name} has an inconsistent test identity for {name}.{method}")
            if test_id in login_ids or row in login_rows:
                raise ValueError(f"{path.name} has a duplicate result for {name}.{method}")
            login_ids.add(test_id)
            login_rows.add(row)
            login_cases[name][method] += 1
    missing = required.difference(passed)
    if missing:
        raise ValueError(f"{path.name} lacks passing results for {', '.join(sorted(missing))}")
    if login_cases:
        summary = root.find("./{*}ResultSummary")
        counts = root.find("./{*}ResultSummary/{*}Counters")
        total = str(sum(passed.values()))
        expected_counts = {"total", "executed", "passed"}
        if (summary is None or summary.get("outcome") not in {"Completed", "Passed"} or counts is None
                or any(counts.get(key) != total for key in expected_counts)
                or any(value != "0" for key, value in counts.attrib.items() if key not in expected_counts)):
            raise ValueError(f"{path.name} has an incomplete or inconsistent run summary")
    for name, actual in login_cases.items():
        expected = LOGIN_CASES[name]
        for method in expected.keys() | actual.keys():
            count = expected.get(method, 0)
            if actual[method] != count:
                raise ValueError(f"{path.name} expected {count} results for {name}.{method}, found {actual[method]}")
    for test_id, (name, method, _) in definitions.items():
        if name in login_cases and test_id not in login_ids:
            raise ValueError(f"{path.name} has no result for {name}.{method}")
    if PILOT_WEB_CLASS in required:
        for case in PILOT_WEB_CASES:
            if web_cases[case] != 1:
                raise ValueError(f"{path.name} expected one passing result for {case}, found {web_cases[case]}")
        for test_id, (name, method, _) in definitions.items():
            if name == PILOT_WEB_CLASS and method in PILOT_WEB_CASES and test_id not in web_ids:
                raise ValueError(f"{path.name} has no result for {name}.{method}")
        print(f"Verified pilot scenarios: {', '.join(PILOT_WEB_CASES)}")
        for row in QUEUED_REMOVAL_ROWS:
            if row not in queued_removal_rows:
                raise ValueError(f"{path.name} expected one passing result for {row}, found 0")
        for test_id, (name, method, _) in definitions.items():
            if name == PILOT_WEB_CLASS and method in QUEUED_REMOVAL_METHODS and test_id not in queued_removal_ids:
                raise ValueError(f"{path.name} has no result for {name}.{method}")
        print(f"Verified queued removal scenarios: {len(queued_removal_rows)} passing rows across "
              f"{', '.join(QUEUED_REMOVAL_METHODS)}")
        for row in MEMBER_PILOT_ROWS:
            if row not in member_pilot_rows:
                raise ValueError(f"{path.name} expected one passing result for {row}, found 0")
        for test_id, (name, method, _) in definitions.items():
            if name == PILOT_WEB_CLASS and method in MEMBER_PILOT_CASES and test_id not in member_pilot_ids:
                raise ValueError(f"{path.name} has no result for {name}.{method}")
        print(f"Verified member pilot scenarios: {len(member_pilot_rows)} passing rows across "
              f"{', '.join(MEMBER_PILOT_CASES)}")
    for name, count in sorted(passed.items()):
        print(f"{name} passed {count} cases")


@contextmanager
def private_postgres(bin_directory: Path, *, username: str, suite: str):
    bin_directory = bin_directory.resolve()
    # A short, private directory keeps the socket within the Unix path length limit.
    with tempfile.TemporaryDirectory(prefix=f"{suite.lower()}-pg-", dir="/tmp") as temporary:
        root = Path(temporary)
        data = root / "data"
        subprocess.run([
            bin_directory / "initdb", "-D", data, f"--username={username}",
            "--encoding=UTF8", "--locale=C", "--auth-local=trust", "--auth-host=reject",
        ], check=True, stdout=subprocess.DEVNULL)
        if (data / "PG_VERSION").read_text().strip() != "16":
            raise RuntimeError(f"{suite} tests require PostgreSQL 16")

        server = subprocess.Popen([
            bin_directory / "postgres", "-D", data, "-c", "listen_addresses=",
            "-c", f"unix_socket_directories={root}", "-c", "unix_socket_permissions=0700",
            "-p", "5432",
        ], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        try:
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline:
                if (status := server.poll()) is not None:
                    raise RuntimeError(f"{suite} PostgreSQL exited during startup (status {status})")
                ready = subprocess.run([
                    bin_directory / "pg_isready", "-h", root, "-p", "5432",
                    "-U", username, "-d", "postgres", "-t", "1", "-q",
                ], check=False)
                if ready.returncode == 0:
                    break
                time.sleep(0.1)
            else:
                raise RuntimeError(f"{suite} PostgreSQL was not ready within 30 seconds")

            yield root
        finally:
            server.send_signal(signal.SIGINT)  # PostgreSQL fast shutdown.
            try:
                server.wait(timeout=10)
            except subprocess.TimeoutExpired:
                server.kill()
                server.wait()


@contextmanager
def auth_postgres(bin_directory: Path):
    with private_postgres(bin_directory, username="postgres", suite="Auth") as root:
        yield f"Host={root};Port=5432;Username=postgres;Database=postgres"


def run_suite(
    directory: Path,
    project: str,
    *,
    auth_postgres_bin: Path | None = None,
    persistence_postgres_bin: Path | None = None,
) -> None:
    required = {f"{project}.{name}" for name in SUITES[project]}
    test_filter = "|".join(f"FullyQualifiedName~{name}." for name in sorted(required))
    report = f"{project}.trx"
    postgres = nullcontext()
    if project == AUTH_PROJECT and auth_postgres_bin is not None:
        postgres = auth_postgres(auth_postgres_bin)
    elif project == PERSISTENCE_PROJECT and persistence_postgres_bin is not None:
        import pwd

        # Match the Persistence fixtures' Environment.UserName on Unix.
        username = pwd.getpwuid(os.geteuid()).pw_name
        postgres = private_postgres(persistence_postgres_bin, username=username, suite="Persistence")
    print(f"Starting {project}", flush=True)
    started = time.monotonic()
    try:
        with postgres as fixture:
            env = None
            if fixture is not None:
                env = os.environ.copy()
                if project == AUTH_PROJECT:
                    env.pop("KORAT_TEST_POSTGRES_SOCKET", None)
                    env["KORAT_TEST_POSTGRES"] = fixture
                else:
                    env.pop("KORAT_TEST_POSTGRES", None)
                    env["KORAT_TEST_POSTGRES_SOCKET"] = str(fixture)
            subprocess.run([
                "dotnet", "test", f"tests/{project}/{project}.csproj", "--filter", test_filter,
                "--logger", f"trx;LogFileName={report}", "--results-directory", str(directory),
            ], check=True, env=env)
        check_trx(directory / report, required)
    finally:
        print(f"Finished {project} in {time.monotonic() - started:.1f}s", flush=True)


def main(
    directory: Path,
    *,
    project: str | None = None,
    auth_postgres_bin: Path | None = None,
    persistence_postgres_bin: Path | None = None,
) -> None:
    directory.mkdir(parents=True, exist_ok=False)
    for suite in (project,) if project is not None else SUITES:
        run_suite(
            directory, suite, auth_postgres_bin=auth_postgres_bin,
            persistence_postgres_bin=persistence_postgres_bin,
        )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--project", choices=SUITES, help="Run a single product test project")
    parser.add_argument("--auth-postgres-bin", type=Path, help="PostgreSQL 16 bin directory for the Auth suite")
    parser.add_argument(
        "--persistence-postgres-bin", type=Path, help="PostgreSQL 16 bin directory for the Persistence suite",
    )
    args = parser.parse_args()
    main(
        args.directory.resolve(), project=args.project, auth_postgres_bin=args.auth_postgres_bin,
        persistence_postgres_bin=args.persistence_postgres_bin,
    )
