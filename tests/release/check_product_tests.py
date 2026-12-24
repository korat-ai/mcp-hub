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
SPACE_OVERVIEW_CLASS = f"{INTEGRATION_PROJECT}.SpaceOverviewTests"
TOOL_LOG_CLASS = f"{AUTH_PROJECT}.SpaceMcp.SpaceMcpToolLogTelemetryTests"
# Other tests in this large class can still pass when a pilot scenario isn't discovered.
PILOT_WEB_CASES = (
    "PilotWebAnOpenConfirmationSurvivesHostReplacementWithoutReissuingPeerAccess",
    "PilotWebOwnerSeesOneCompletionAfterMissedStopAndInterruptedConfirmation",
)
# The full product gate must require these individual scenarios even when the
# other tests in their partial classes still pass. Theory entries pair the
# method name with the exact VSTest argument display. The publication review
# workflow selects only a subset of the web class and retains its narrower
# pilot gate.
PRODUCT_CASES = {
    PILOT_WEB_CLASS: (
        *PILOT_WEB_CASES,
        "RequestAfterOwnerDenialNeedsANewRequestAndEmployeeConfirmation",
        "EmployeeGrantReviewKeepsIndependentAppsWithoutAnOpenSessionAndClosesExactOldCards",
        "EmployeeGrantReviewRequiresTheExactRegisteredPilotScope",
        "EmployeeGrantRequestKeepsSameNameDecisionsSeparateAcrossWithdrawalAndReissue",
        "EmployeeGrantRequestClosesAtTheDecisionDeadlineWithAnActiveStoredGrant",
        "EmployeeGrantRequestRequiresOnlyTheOriginalRequestAndOneExpectedAccount",
        "EmployeeGrantRequestDiscardsTheCardWhenWithdrawalCommitsDuringTheRead",
        "EmployeeGrantReviewPagesRecheckAccessAndAuditOnlyDisclosedPermissions",
        "EmployeeGrantReviewWithholdsDetailsUntilAuditCanCommit",
        "EmployeeGrantReviewDiscardsTheCardWhenWithdrawalCommitsDuringTheRead",
        "EmployeeGrantReviewRejectsPartialPagesWhenTheRegistrationReadFails",
        "EmployeeGrantReviewShowsOnlyTheVerifiedLocalExecutionRevision",
        "EmployeeActionsExposeOnlyTheComparedFieldsAndAuditTheDisclosure",
        "EmployeeActionsBoundTheEntireEscapedResponse",
        "EmployeeActionsRejectOversizedResponsesEvenWhenUtf16TextFits",
        "EmployeeActionsRecheckEachPageAndRejectStaleVersionsAndWithdrawal",
        "EmployeeActionsRejectPageWhenPreviousContentChangesUnderTheSameId",
        "EmployeeActionsDistinguishCompleteRemovalFromUnreadableHistory",
        "EmployeeActionsNeverListDuringAnInterruptedRead",
        "EmployeeActionsWithholdAllRowsWhenOwnerLosesAccessDuringTheCheck",
        "EmployeeActionsRequireTheOriginalAccountAndServerSelectedEvidence",
        "EmployeeActionsSignOutBeforeAuditDiscardsTheSerializedPage",
        "EmployeeActionSearchFindsTheFullAuthorizedUnionBeforePaging",
        "EmployeeActionSearchRejectsMalformedRequestsAndStaleContinuations",
        "EmployeeActionSearchDistinguishesAnEmptyListFromUnavailableEvidence",
        "EmployeeActionSearchWithholdsRowsWhenAccessChangesDuringRead",
        "EmployeeActionSearchDoesNotLogSearchText",
        "EmployeeActionSearchKeepsSameNamedGrantsIndependent",
        "EmployeeListStatusVerifiesOnlyTheExactAlternatingWitnesses",
        "EmployeeListStatusKeepsAnObservationWithoutAStreamHistorical",
        "EmployeeListStatusBoundsAnUnresponsiveWorker",
        "EmployeeListStatusWithdrawalFinishesWhileWorkerIsSuspended",
        "EmployeeListStatusDropsTheCardIfOwnerSignsOutDuringTheCheck",
        "EmployeeListStatusSignOutBeforeAuditWithholdsVerifiedDetails",
        "EmployeeListStatusSignOutBeforeAuditWithholdsHistoricalDetails",
        "EmployeeListStatusConcurrentSessionRefreshDoesNotRepeatRemoteWork",
        "EmployeeListStatusCannotCommitWithAnUnresolvedSignOut",
        "EmployeeListStatusRetryCannotExtendTheOriginalDeadline",
        "EmployeeListStatusRetryCannotReuseProofAcrossAStreamGap",
        "ToolWitnessContractsPreserveEachIdentityThroughOrleansSerialization",
        "ToolWitnessColdActivationsOnSeparateSilosCannotRestoreProofOrOpenAConnection",
        "ToolWitnessRequiresAFreshPairAfterStreamStartupAndBeforeSiblingDelivery",
        "ToolObservationOnlyLatestAttemptCanPublishAcrossHosts",
        "ToolObservationCompletionTracksOnlyAcceptedCompleteLists",
        "ToolObservationCompletionWaitsForStreamRetryAcceptance",
        "ToolObservationCompletionPreservesHistoryAcrossCompetingSessions",
        "ToolObservationRejectsOldSessionWhenNewerDiscoveryCannotWriteHistory",
        "ToolObservationRejectsLateCompletionWhenNewerDiscoveryCannotWriteHistory",
        "ToolObservationRetiresOldSessionWhenReadHeadIsBusy",
        "ToolObservationRetiresPendingSessionWhenReadHeadIsBusy",
        "ToolObservationsKeepIndependentSpacesAndApplicationsAcrossGrantReplacement",
        "ToolObservationsKeepTwoApplicationsOnTheSameServiceIndependent",
        "ToolObservationReadsTheActualPaginatedListingAndInvalidatesIt",
        "ToolObservationBreaksContinuityAfterSuccessfulNotificationReconnect",
        "ToolObservationDropsEvidenceOnUndeliveredListChanged",
        "ToolObservationLocalWriteCancelledOnListChanged",
        "ToolObservationOtherSessionChangeRetiresPendingRead",
        "ToolObservationOtherSessionLostChangeRetiresPendingRead",
        "ToolObservationLostPostChangeRetiresCurrentRead",
        "ToolObservationLostPostChangeRetiresPendingRead",
        "ToolObservationLostPostChangeDuringReconnectRetiresCurrentRead",
        "ToolObservationLostPostChangeDuringReconnectRetiresPendingRead",
        "ToolObservationChangeOnUnrecordedStreamRetiresOtherSession",
        "ToolObservationLostChangeOnUnrecordedStreamRetiresOtherSession",
        "ToolObservationGetReconnectWhileFirstListingInFlight",
        "ToolObservationFirstStreamRacingDiscoveryRequiresANewListing",
        "ToolObservationFailedFirstStreamRetryPreservesServiceListing",
        "ToolObservationFirstStreamRetryCannotReplaceAnotherSession",
        "ToolObservationImmediateDiscoveryWithNotificationStream",
        "ToolObservationDelayedFirstGetThenReconnect",
        "ToolObservationCannotRevalidateWhenFirstGetMarkerWasNotRecorded",
        "ToolObservationCannotRevalidateDuringAnUnrecordedDisconnect",
        "ToolObservationWithoutAStreamRequiresFreshGenerationsAndExpiresAtFirstGet",
        "ToolObservationLosesCurrentStatusWhenEvidenceStorageIsTemporarilyUnavailable",
        "ToolObservationReportsApprovedLocalProfileAsUnsupportedWithoutAccessChanges",
    ),
    f"{AUTH_PROJECT}.MemberToolWorkerTests": (
        "Get_invalidates_siblings_before_delivery",
        "Post_invalidates_siblings_before_delivery",
        "Cancelled_post_still_reports_a_recognized_change_before_delivery",
        "Close_is_immediate_and_a_late_record_cannot_certify_a_retry",
        "Post_only_and_unrecorded_get_invalidate_exact_grant_without_proving_their_own_stream",
    ),
    f"{AUTH_PROJECT}.SpaceMcp.EmployeeActionComparisonTests": (
        "ProjectsStatusesChangesAndOnlyPresentSources",
        "DistinguishesEmptyBaselineFromNoBaseline",
        "PagePositionsIncludeSuppressedNamesAndRejectInvalidOffsets",
        "LastPageOfMaximumUnionHasNoContinuation",
        "AllowsOnlyExplicitDisplayFieldsWithoutDecodingOrCoercion",
        "KeepsExactTextAtLimitsAndSuppressesOverLimitWithoutTruncation",
        "DiagnosticsOmitAllSourceTextAndContinuation",
        "ComparisonFailureAfterFirstPageDoesNotProducePartialResultOrCursor",
    ),
    TOOL_LOG_CLASS: (
        "DefaultTelemetryAndMemberResponseCounterDoNotEmitToolLogs",
        "CompletedAndDeniedAndFailedRecordsUseExactlyTheSafeAttributesWhenSpansAreSampledOut",
        "LoggerCreationFailureDisposesThePrivateFactory",
        ("DedicatedProviderRequiresBothOptInsAndCollector",
         'collector: null, outcomes: "true", logs: "true", expected: False'),
        ("DedicatedProviderRequiresBothOptInsAndCollector",
         'collector: " ", outcomes: "true", logs: "true", expected: False'),
        ("DedicatedProviderRequiresBothOptInsAndCollector",
         'collector: "http://127.0.0.1:1", outcomes: null, logs: "true", expected: False'),
        ("DedicatedProviderRequiresBothOptInsAndCollector",
         'collector: "http://127.0.0.1:1", outcomes: "false", logs: "true", expected: False'),
        ("DedicatedProviderRequiresBothOptInsAndCollector",
         'collector: "http://127.0.0.1:1", outcomes: "invalid", logs: "true", expected: False'),
        ("DedicatedProviderRequiresBothOptInsAndCollector",
         'collector: "http://127.0.0.1:1", outcomes: "true", logs: null, expected: False'),
        ("DedicatedProviderRequiresBothOptInsAndCollector",
         'collector: "http://127.0.0.1:1", outcomes: "true", logs: "false", expected: False'),
        ("DedicatedProviderRequiresBothOptInsAndCollector",
         'collector: "http://127.0.0.1:1", outcomes: "true", logs: "invalid", expected: False'),
        ("DedicatedProviderRequiresBothOptInsAndCollector",
         'collector: "http://127.0.0.1:1", outcomes: "true", logs: "true", expected: True'),
        ("InvalidLogBatchSettingsLeaveToolOutcomesEnabled", "withLogger: False, throwOnWarning: False"),
        ("InvalidLogBatchSettingsLeaveToolOutcomesEnabled", "withLogger: True, throwOnWarning: False"),
        ("InvalidLogBatchSettingsLeaveToolOutcomesEnabled", "withLogger: True, throwOnWarning: True"),
        ("FailureInOneObservationPathDoesNotPreventTheOther", "failLog: True, failMeter: False"),
        ("FailureInOneObservationPathDoesNotPreventTheOther", "failLog: False, failMeter: True"),
    ),
    f"{AUTH_PROJECT}.SpaceMcp.MemberToolComparisonTests": (
        "MissingBaselineAndCompleteEmptySnapshotsHaveDifferentMeaning",
        "OrdinalNamesDetermineIdentityIndependentlyOfSharedTitles",
        "IdenticalJsonAfterLostContinuityDoesNotImplyAChangedOrRestoredDefinition",
        "FullDefinitionComparisonSeparatesAndCombinesChangeCategories",
        "SourceHintsRemainUnknownForMissingAndMalformedValues",
        "UnreadableOrIncompleteEvidenceCannotBecomeAnEmptySnapshot",
        "UnsupportedComparisonNeverExposesAnEarlierPage",
        "PagesEnumerateEntireOrdinalUnionAtBothSnapshotLimits",
        "ContinuationIsBoundToOneComparisonAndPagesRemainReproducible",
        "LongNamesWithIdenticalPrefixesRemainDistinctWhileDisplayIsBounded",
        "ComparisonResultsAndDiagnosticsExposeNoStoredDefinitionMaterial",
    ),
    f"{AUTH_PROJECT}.SpaceMcp.MemberToolWitnessTests": (
        "CompleteReadConfirmsOnlyTheExactLiveObservation",
        "RetryCannotReuseStampsFromTheRetiredRead",
        "InvalidatedOrOverlappingReadsCannotRestoreTheirEvidence",
        "OptionalReadHasItsOwnDeadline",
    ),
    SPACE_OVERVIEW_CLASS: (
        "Get_ReturnsOnlyTheCallersOwnSpaceContents",
        "Get_CarriesThePresenceContract_TheConsoleComputesFrom",
        "Get_Unauthenticated_Returns401",
    ),
    f"{PERSISTENCE_PROJECT}.MemberActivationStorageTests": (
        "MemberToolObservationMigrationDropsOnlyReviewEvidenceAndCanBeReapplied",
        "MemberToolObservationMigrationEnforcesEvidenceShapeScopeAndRevision",
        "MemberToolObservationMigrationEnforcesStreamMarkerAndKeepsItsReceipt",
        "MemberToolObservationMigrationRecordsGapsIndependentlyOfStreamMarker",
        "MemberToolObservationMigrationRecordsReadHeadIndependentlyOfObservation",
        "MemberToolCompletionMigrationPreservesLegacyEvidenceAndAcceptsOldWriter",
        "MemberToolCompletionRecordsAcceptedAttemptsAndRollback",
        "MemberToolCompletionPreservesOnlyCompatibleHistory",
    ),
}
SUITES = {
    AUTH_PROJECT: (
        "OrganizationPublicationWebTests", "OrganizationSharingWebTests", "OrganizationSsoProofTests",
        "WorkAppReturnGrainTests",
        "MemberConsentPageTests", "SentryScrubTests", "AuditChainTests", "AuditDetailsTests",
        "WebLanguageTests", "ResendEmailSenderTests", "ResendEmailChangeEmailSenderTests",
        "PublicationSourceRevisionTests", "SpaceMcp.SharedServiceAccessTests", "SpaceMcp.PublicationReviewTests",
        "SpaceMcp.SpaceMcpTelemetryTests", "SpaceMcp.SpaceMcpToolLogTelemetryTests", "SpaceMcp.ConsumerDeliveryLegTests",
        "SpaceMcp.SessionAdmissionCharacterizationTests", "SpaceMcp.MemberCatalogTests",
        "SpaceMcp.ToolMetadataTests", "SpaceMcp.MemberToolDefinitionTests",
        "SpaceMcp.MemberToolSnapshotTests", "SpaceMcp.MemberToolComparisonTests",
        "SpaceMcp.EmployeeActionComparisonTests", "SpaceMcp.MemberToolWitnessTests", "MemberToolWorkerTests",
        "SpaceMcp.ConsumerSessionPageTests", "NatsUrlTests", "HttpDispatchTests", "SessionRoutingTableTests",
        "HttpMcpClientNotificationTests", "NatsRecipientIntegrationTests",
    ),
    "Korat.Cli.Tests": (
        "MemberPublisherDispatchTests", "SessionBridgeRoutingTests", "ResolvedSpaceIdTests",
        "PublisherProcessExitTests", "ToolMetadataTests",
    ),
    "Korat.Protocol.Tests": ("RelayFrameLegacyCompatTests",),
    "Korat.Cloud.ContractTests": (
        "AccessRequestDefinitionChangeContractTests", "MemberPublisherContractTests", "PublisherRegistrationTests",
    ),
    INTEGRATION_PROJECT: ("SpaceOverviewTests",),
    PERSISTENCE_PROJECT: (
        "DbEnforcedInvariantsTests", "OrganizationDirectoryTests", "McpServerHttpCloudPostgresTests",
        "SpaceMcpSentinelReaperPostgresTests", "GrantRepositoryTests", "MemberActivationStorageTests",
    ),
}


def check_trx(
    path: Path, required: set[str], *, required_cases: dict[str, tuple[str | tuple[str, str], ...]] | None = None,
) -> None:
    if required_cases is None:
        required_cases = {PILOT_WEB_CLASS: PILOT_WEB_CASES}
    overview_required = SPACE_OVERVIEW_CLASS in required
    if overview_required:
        required_cases = {**required_cases, SPACE_OVERVIEW_CLASS: PRODUCT_CASES[SPACE_OVERVIEW_CLASS]}
    root = ET.parse(path).getroot()
    definitions = {}
    for test in root.findall("./{*}TestDefinitions/{*}UnitTest"):
        method = test.find("{*}TestMethod")
        if method is not None:
            test_id = test.attrib["id"]
            if overview_required and test_id in definitions:
                raise ValueError(f"{path.name} has a duplicate test definition")
            definitions[test_id] = (method.attrib["className"].split(",")[0], method.get("name"), test.get("name"))

    passed = Counter()
    passed_cases = Counter()
    passed_theory_cases = Counter()
    overview_ids = set()
    for result in root.findall("./{*}Results/{*}UnitTestResult"):
        test_id = result.attrib["testId"]
        name, method, display = definitions.get(test_id, (None, None, None))
        if name not in required or result.get("outcome") != "Passed":
            raise ValueError(f"{path.name} has an unexpected result for {name}: {result.get('outcome')}")
        if overview_required and name == SPACE_OVERVIEW_CLASS:
            if (not test_id or method not in required_cases[name]
                    or result.get("testName") != f"{name}.{method}"):
                raise ValueError(f"{path.name} has an inconsistent test identity for {name}.{method}")
            overview_ids.add(test_id)
        passed[name] += 1
        if name in required_cases:
            # Different theory rows share one method. The result must point to its own definition.
            if name == TOOL_LOG_CLASS and (not display or display != result.get("testName")):
                raise ValueError(f"{path.name} has a mismatched test definition for {name}.{method}")
            passed_cases[name, method] += 1
            passed_theory_cases[name, method, result.get("testName")] += 1
    missing = required.difference(passed)
    if missing:
        raise ValueError(f"{path.name} lacks passing results for {', '.join(sorted(missing))}")
    if overview_required:
        summary = root.find("./{*}ResultSummary")
        counts = root.find("./{*}ResultSummary/{*}Counters")
        total = str(sum(passed.values()))
        expected_counts = {"total", "executed", "passed"}
        if (summary is None or summary.get("outcome") not in {"Completed", "Passed"} or counts is None
                or any(counts.get(key) != total for key in expected_counts)
                or any(value != "0" for key, value in counts.attrib.items() if key not in expected_counts)):
            raise ValueError(f"{path.name} has an incomplete or inconsistent run summary")
        for test_id, (name, method, _) in definitions.items():
            if name == SPACE_OVERVIEW_CLASS and test_id not in overview_ids:
                raise ValueError(f"{path.name} has no result for {name}.{method}")
    for name in sorted(required.intersection(required_cases)):
        verified = []
        for case in required_cases[name]:
            if isinstance(case, tuple):
                method, arguments = case
                label = f"{method}({arguments})"
                count = passed_theory_cases[name, method, f"{name}.{label}"]
            else:
                label = case
                count = passed_cases[name, case]
            if count != 1:
                raise ValueError(f"{path.name} expected one passing result for {name}.{label}, found {count}")
            verified.append(label)
        print(f"Verified scenarios in {name}: {', '.join(verified)}")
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
        check_trx(directory / report, required, required_cases=PRODUCT_CASES)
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
