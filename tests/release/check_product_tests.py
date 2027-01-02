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
PERSISTENCE_PROJECT = "Korat.Persistence.Tests"
PILOT_WEB_CLASS = f"{AUTH_PROJECT}.OrganizationPublicationWebTests"
SPACE_OVERVIEW_CLASS = f"{INTEGRATION_PROJECT}.SpaceOverviewTests"
TOOL_LOG_CLASS = f"{AUTH_PROJECT}.SpaceMcp.SpaceMcpToolLogTelemetryTests"
# Other tests in this large class can still pass when a pilot scenario isn't discovered.
PILOT_WEB_CASES = (
    "PilotWebAnOpenConfirmationSurvivesHostReplacementWithoutReissuingPeerAccess",
    "PilotWebOwnerSeesOneCompletionAfterMissedStopAndInterruptedConfirmation",
    "PilotWebWithdrawalKeepsOnlyTheOtherOpenConfirmation",
    "PilotWebBothEmployeesConfirmTheirOriginalPages",
)
PUBLICATION_ACTOR_CASES = (
    "PublicationActorSerializesAssignmentsAndRestoresReview",
    "PublicationActorRollsBackFailedAudit",
    "PublicationActorKeepsOriginalAuditAfterLostReply",
    "PublicationActorChecksCurrentSource",
    "ConsentActor_HttpSubmitAndDeclinePersistOnceWithoutGrant",
    "ConsentActor_ReactivationAndWriteFailurePreserveAttemptOutcome",
    "ConsentActor_LostReplyDoesNotDuplicateOrIssueAccess",
    "ConsentActor_LostCommitConfirmationReloadsDecision",
    "ConsentActor_LostCancelReplyDoesNotMentionASentRequestOrChangeEarlierOnes",
    "ConsentActor_WithdrawalAfterDisplayPreventsSubmission",
)
MEMBER_IMPACT_CASES = (
    *(("MemberPauseBreaksOnlyDependentPublicationApprovalsEvenAfterResume", f'role: "{role}"')
      for role in ("publisher", "reviewer", "recipient", "reviewerAndRecipient")),
    "MemberImpactCountsDistinctApprovedRecipientsAndPendingReviewsAcrossRoles",
    "MemberImpactExcludesReplacedWithdrawnInvalidatedAndUnsubmittedPublications",
    "MemberImpactDuringApprovalUsesOneSnapshotAndRefreshesBeforePause",
    "MemberImpactUnavailableStillAllowsImmediatePause",
    "MemberImpactExpiresWithDirectoryEvenForLocalReviewer",
    "MemberImpactFollowsCatalogAcrossClockCorrections",
    "MemberImpactDiscardsResultsWhenAdministratorProofExpiresAtCommit",
)
OWNER_RECOVERY_CASES = (
    *(("RecoverExactlyOnePublicationAfterMemberPause", f'role: "{role}", local: {local}')
      for role in ("publisher", "reviewer") for local in (False, True)),
    *(("OwnerRecoveryUsesOnlyCurrentOriginalAssignments", f'role: "{role}"')
      for role in ("publisher", "reviewer", "recipient")),
    *(("OwnerRecoveryRequiresUnchangedValidSource", f'change: "{change}"')
      for change in ("definition", "replacement", "profile", "invalidated")),
)
REQUEST_DECISION_CASES = (
    "RequestActor_HttpOwnerDecisionsAndRevoke",
    "RequestActor_HttpEmployeeWithdrawalSurvivesApprovalRace",
    "RequestActor_HttpAuditFailureAndReactivation",
    "RequestActor_HttpLostCommitConfirmation",
    "RequestActor_ExpiryDuringApprovalAndReplacementKeepTheOriginalClosed",
    "RequestActor_HttpUnavailableBeforeWrite",
    "RequestActorChecksVersionAndOwnerOnEveryDecision",
    "RequestActorChecksCurrentSourceAfterActivation",
    "RequestActorChecksCurrentRecipientMembershipAfterActivation",
    "RequestActorChecksBrowserSessionAfterHttpAuthentication",
    *(("RequestActor_RevocationStopsOnlyTheTargetEmployeeRead", f"ownerRevokes: {owner}")
      for owner in (False, True)),
)
LASTING_ACCESS_CASES = (
    *(("ConfirmedAccessOutlivesItsRequestButALateConfirmationIsRefused", f"inTime: {in_time}")
      for in_time in (True, False)),
    *(("AccessUsedForAMonthEndsOnlyForThePersonWhoseApprovalIsRevoked", f'by: "{by}"')
      for by in ("owner", "employee")),
    "AccessSurvivesAMonthWithoutUseButTheAppNeedsANewApproval",
    *(("AccessUntilRevokedStillEndsWithWhatItWasApprovedFor", f'change: "{change}"')
      for change in ("publication withdrawn", "service changed", "assignment closed", "member paused",
                     "registration changed")),
    "ARepeatedRequestOrAnOldCommandCannotReplaceOrRestoreLastingAccess",
    *(("TheExpirySweepEndsDatedAccessAndLeavesLastingAccessToItsOwner", f"revokedFirst: {first}")
      for first in (False, True)),
)
MEMBER_PILOT_CASES = (
    *(("MemberPilotResumesAfterApprovalAndReadsTheReviewedSource",
       f"fixedOwnerUrl: {fixed}, implicitCallback: {implicit}")
      for fixed in (False, True) for implicit in (False, True)),
    *(("MemberPilotTurnedOffKeepsOwnerAndStopsPendingEmployeeExchange", f"previouslyConnected: {connected}")
      for connected in (False, True)),
    *(("MemberPilotOwnerRevocationWhileOffPreservesPeerOnEnable", f"alreadyConfirmed: {confirmed}")
      for confirmed in (False, True)),
    "MemberPilotKeepsOneConnectionWhenTwoScopeSetsAreApproved",
    "MemberPilotIsOffByDefaultEvenWithAllSupportingServices",
    "MemberPilotWaitsForTheWholeMigrationHistoryBeforeSeeding",
    "MemberPilotSetupMatchesOnlyTheSelectedApprovedPublicationAndRegisteredClient",
    *(("MemberPilotScopeFollowsTheSelectedSourceAndApplication", f'changed: "{field}"')
      for field in ("OrganizationId", "SpaceId", "ServerId", "SourceRevision", "RedirectUri", "ClientId")),
    "ClientRestartComparesExactCallbackStringsAndRestoresTheSeededRequirements",
    *(("ClientRestartPreservesApprovalOnlyForUnchangedRegistration", f"changeCallback: {changed}")
      for changed in (False, True)),
    ("WorkSignInIsHiddenWithoutOrganizationSetup", 'key: "Organizations:Enabled", value: "false"'),
    ("WorkSignInIsHiddenWithoutOrganizationSetup", 'key: "Organizations:LinkedAccountsIssuer", value: "https://other.example.test"'),
    ("WorkSignInIsHiddenWithoutOrganizationSetup", 'key: "Sso:ClientId", value: null'),
    "WorkSignInReturnsToTheSameAppRequestWithoutIssuingAccess",
    "WorkSignInAfterOwnerRevocationKeepsOnlyTheColleagueApproval",
)
QUEUED_REMOVAL_CASES = tuple(
    (method, f"self: {self_removal}, interrupted: {interrupted}")
    for method in (
        "QueuedRemovalWorkerStopsTheOriginalReceiverAndKeepsFreshApproval",
        "QueuedRemovalScheduledRecoveryKeepsPeerAndFreshApproval",
    )
    for self_removal in (False, True) for interrupted in (False, True)
) + tuple(
    ("ReapprovedReceiverDeliversWhileOriginalQueuedRemovalIsStillDraining", f'removal: "{removal}"')
    for removal in ("owner", "employee", "assignment")
)
# The owner must keep seeing a pending removal until the last receipt is stored.
REMOVAL_CONFIRMATION_CASES = (
    *(("PilotWorkerOnlyCompletesRemovalAfterReceiverConfirmationIsStored", f"failures: {failures}")
      for failures in (1, 2)),
    *(("ResponseConfirmationRetryConfirmsOnlyTheOriginalAttemptAfterOneTransientFailure", f"afterUpdate: {after}")
      for after in (False, True)),
    *(("ResponseConfirmationRetryAfterWriteDoesNotRepeatTheBody", f"afterUpdate: {after}")
      for after in (False, True)),
    "ResponseConfirmationRetryLeavesTheAttemptPendingAfterTwoTransientFailures",
    *(("ResponseConfirmationRetryLeavesTheAttemptPendingOnPermanentFailureOrCancellation",
       f"cancel: {cancel}, transient: {transient}")
      for cancel, transient in ((False, False), (True, False), (True, True))),
    "ResponseConfirmationRetryDoesNotRepeatACompletedUpdateThatMatchedNoRows",
    "ResponseConfirmationReturnsFalseWithoutUpdatingWhenClockMovesBack",
    "ConcurrentResponseConfirmationsObserveOnlyOneSuccessfulUpdate",
    *(("InvalidationCompletionCombinedWaitsForTheLastConfirmationOnOneOpening",
       f'last: "{last}", interruptions: {interruptions}')
      for last, interruptions in (("response", 0), ("transfer", 0), ("http", 0), ("response", 1), ("response", 2))),
    *(("InvalidationCompletionResponseRequiresEveryConfirmationForAnOpeningWithoutABackend", f'last: "{last}"')
      for last in ("response", "receiver", "registration")),
)
WITHDRAWAL_CASES = tuple(
    ("WithdrawalCheckUsesOnlyTheOriginalRequestAndStoredDecisionOnBothHosts", f"legacyExecution: {legacy}")
    for legacy in (False, True)
)
CONFIRMATION_ACTOR_CASES = (
    "ConfirmationActor_OnlyTheApprovedEmployeeAndApplicationCanPrepare",
    "ConfirmationActor_PersistsPlanOnceAcrossReplayAndReactivation",
    "ConfirmationActor_TwoFreshAttemptsIssueOnlyOneCode",
    "ConfirmationActor_RevocationBetweenPlanAndWriteBlocksIssuance",
    "ConfirmationActor_TimeoutAndMismatchedPlanCannotReachIssuerButFreshAttemptCan",
    "ConfirmationActor_ConsumedApprovalCannotProduceAnotherPlanAfterLostCommitAcknowledgement",
)
# Removing a Space assignment affects more than withdrawing a single approval.
ASSIGNMENT_REMOVAL_CASES = (
    *(("RegisteredEntryOwnerClosureDropsADelayedReadAndPreservesIndependentSessions", f"fixedUrl: {fixed}")
      for fixed in (False, True)),
    *(("RegisteredEntryOwnerClosureDropsOnlyTheDelayedEmployeeSourceRead", f"fixedUrl: {fixed}")
      for fixed in (False, True)),
    "AssignmentRetirementPreservesColleaguePersonalSpaceAndOtherOrganization",
    *(("InvalidationCompletionHostedRequiresExplicitOptInAfterOwnerClosesAssignment", f"enabled: {enabled}")
      for enabled in (False, True)),
    *(("LiveDirectoryExpiryRemovalOrSuspensionAndRejoinNeverRestoreAnOldGeneration", f"suspended: {suspended}")
      for suspended in (False, True)),
    "OwnerRegistersHttpsServiceAndSubmitsItForIndependentReviewOnRunningHub",
    "RestoringOldSourceAndReinvitingTheSameRecipientCannotRestorePriorApproval",
)
OWNER_REVOCATION_CASES = (
    "OwnerRevocationKeepsOtherRunbookSessionsForTheSameEmployee",
    "OwnerRevocationRetiresTheConfirmationCommittedWhileItWaited",
    "OwnerRevocationRequiresCurrentOwnerAndApprovedVersion",
    "OwnerRevocationBeforeConfirmationRejectsOldFormAndAllowsFreshApproval",
    *(("OwnerRevocationCompletionAfterRestartPreservesFreshApproval", f"reapproveBeforeCheckpoint: {before}")
      for before in (False, True)),
    *(("OwnerRevocationRejectsStaleAuthority", f'changed: "{change}"')
      for change in ("publication", "recipient", "registration")),
    "OwnerRevocationKeepsSecondAppReadingTheSamePublication",
    *(("OwnerRevocationRetiresOnlySelectedApprovalAndPreservesIndependentAccess", f"exchanged: {exchanged}")
      for exchanged in (False, True)),
    *(("OwnerRevocationStopsQueuedDeliveryForOneApproval", f"scheduled: {scheduled}, interrupted: {interrupted}")
      for scheduled in (False, True) for interrupted in (False, True)),
    *(("OwnerRevocationWithholdsQueuedReplyWhenCloseNoticeFails", f"interrupted: {interrupted}")
      for interrupted in (False, True)),
    *(("OwnerRevocationAfterRestartWaitsForSelectedAppResponse", f"revokeSecond: {second}")
      for second in (False, True)),
)
# The full product gate must require these individual scenarios even when the
# other tests in their partial classes still pass. Theory entries pair the
# method name with the exact VSTest argument display. The publication review
# workflow selects only a subset of the web class and retains its narrower
# pilot gate.
PRODUCT_CASES = {
    f"{INTEGRATION_PROJECT}.HttpMcpProxyGrainTests": (
        "EvictAsync_KeepsAChangeAndTheReplyOfTheRunningRequest",
    ),
    "Korat.Cli.Tests.UnixConnectorOutputTests": (
        ("Nonblocking_output_handles_backpressure_and_reader_disconnect", "closeReader: False"),
        ("Nonblocking_output_handles_backpressure_and_reader_disconnect", "closeReader: True"),
    ),
    "Korat.Cli.Tests.ConnectorOutputTests": (
        ("Output_reports_a_closed_reader_while_input_is_still_open", "closeReader: False"),
        ("Output_reports_a_closed_reader_while_input_is_still_open", "closeReader: True"),
    ),
    f"{AUTH_PROJECT}.OrganizationSharingWebTests": (
        "OwnerAndRecipientKeepPrivateAccountsAndRevokePrecisely",
        "MemberAccessActorSerializesAndRestores",
        "MemberAccessActorRollsBackFailedWrites",
        "MemberAccessActorKeepsOriginalAuditAfterLostReply",
        "MemberAccessActorChecksCurrentAuthority",
        "SpaceSharingActorSerializesOwnerCommandsAndRestoresBinding",
        "SpaceSharingActorReadsCurrentOwnerAndInvitations",
        "SpaceSharingActorRollsBackFailedBindingWrites",
        "SpaceSharingActorReconcilesCommittedBindingAfterLostReply",
        "SpaceSharingActorRetriesAnUnavailableFirstLoadWithoutDirectWrite",
        "SharingInvitationActorRejectsBlankSpaceKeysBeforeDispatch",
        "SharingInvitationActorRoutesCommandsAndRestoresAcceptedInvitation",
        "SharingInvitationActorRevokesOnlyTheSelectedAssignment",
        "SharingInvitationActorRetriesAnIncompleteInvitationReceipt",
        "SharingInvitationActorKeepsAssignmentClosedWhenAcceptanceRacesWithdrawal",
        "SharingInvitationActorRollsBackFailedAnswer",
        "SharingInvitationActorReconcilesCommittedAnswerAfterLostReply",
        "SharingInvitationActorRetriesAfterColleaguesExhaustItsAttempts",
        "SharingInvitationActorAdmitsColleaguesWhoAcceptTogether",
        ("SharingInvitationActorKeepsOtherExhaustedAnswersInConflict", 'answer: "decline", state: "40001"'),
        ("SharingInvitationActorKeepsOtherExhaustedAnswersInConflict", 'answer: "accept", state: "23505"'),
        "MemberPauseIsScopedAndResumeRequiresFreshAssignments",
        "MemberPauseRollsBackWithItsReceiptWhenAuditFails",
        "MemberAccessRequiresCurrentAdminAndBrowserProof",
        "MemberAccessRequiresUnambiguousIdentityAndFreshProfile",
        "MemberAccessDecisionsAreVersionedAndIdempotent",
        ("MemberAccessRespectsDirectoryState", 'unavailable: "stale"'),
        ("MemberAccessRespectsDirectoryState", 'unavailable: "suspended"'),
        "MemberDirectoryPagesShowOnlyScopedDirectMembershipInStableOrder",
        "MemberDirectoryNewExportFencesDecisionWithoutChangingEmployeeGeneration",
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "department"'),
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "parent"'),
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "group"'),
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "cycle"'),
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "foreign-group"'),
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "missing-revision"'),
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "missing-digest"'),
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "suspension"'),
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "department-generation"'),
        ("MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage", 'broken: "group-generation"'),
    ),
    f"{AUTH_PROJECT}.MemberEntryConfigurationTests": (
        *((method, f"enabled: {enabled}")
          for method in ("ServiceEntryIsDisabledByDefault", "DisabledServiceEntryPreservesTheLegacyFixedScope")
          for enabled in ("null", '"false"')),
        "ServiceEntryAcceptsMultipleServiceTargetsForOnlyTheSelectedClientAndCallback",
        *(("ServiceEntryRequiresAnExactRegistrationAndSupportingSettings", f'key: "{key}", value: {value}')
          for key, value in (
              ("Organizations:MemberEntry:ClientId", "null"),
              ("Organizations:MemberEntry:ClientId", '"another-client"'),
              ("Organizations:MemberEntry:RedirectUri", '" "'),
              ("Organizations:MemberEntry:RedirectUri", '"https://CLIENT.example.test/oauth/callback"'),
              ("Organizations:MemberEntry:RedirectUri", '"https://client.example.test/oauth/unregistered"'),
              ("Organizations:MemberHttpCoverageEnabled", '"false"'),
              ("Organizations:MemberExpiryEnabled", '"false"'),
              ("Organizations:MemberRecoveryEnabled", "null"),
              ("Organizations:MemberCompletionEnabled", '"false"'),
          )),
        *(("ServiceEntryRequiresTheSameEnvironmentAsLegacyPilot", f'environment: "{environment}"')
          for environment in ("Development", "Testing")),
        "ServiceEntryCannotBeCombinedWithAnEnabledLegacyPilot",
        *(("ServiceEntryRejectsLeftoverCustomerScopeSettings", f'key: "Organizations:{mode}:{field}"')
          for mode in ("MemberEntry", "MemberPilot")
          for field in ("OrganizationId", "SpaceId", "ServerId", "SourceRevision")),
        "DisabledLegacyScopeDoesNotEnableServiceEntry",
        "DisabledServiceEntryDoesNotBroadenAnInvalidLegacyPilot",
    ),
    PILOT_WEB_CLASS: (
        *PILOT_WEB_CASES,
        *PUBLICATION_ACTOR_CASES,
        *ASSIGNMENT_REMOVAL_CASES,
        *MEMBER_IMPACT_CASES,
        *OWNER_RECOVERY_CASES,
        *REQUEST_DECISION_CASES,
        *LASTING_ACCESS_CASES,
        *MEMBER_PILOT_CASES,
        "MemberEntryOnboardsTwoOrganizationsOnOneRunningHostAndPreservesExistingSessions",
        "SharedMemberEntryOffersCodexConfigurationForEachReviewedPublication",
        *QUEUED_REMOVAL_CASES,
        *REMOVAL_CONFIRMATION_CASES,
        *WITHDRAWAL_CASES,
        *OWNER_REVOCATION_CASES,
        *(("ServiceHttpNotificationsClosesOnlyTheSessionDeniedAtDispatch", f'stage: "{value}"')
          for value in ("notifications/initialized", "GET", "reconnect")),
        *(("ServiceHttpWithoutAStreamKeepsWorkingUntilAccessIsWithdrawn", f'withdrawn: "{value}"')
          for value in ("during the pause", "before the ping")),
        *(("ServiceHttpSessionEndedByTheServerSendsNothingMore", f'endedOn: "{value}"')
          for value in ("notifications/initialized", "tools/list", "ping")),
        *(("ServiceHttpFinalReplyUsesItsOwnPermissionDuringNotificationDrain", f'scenario: "{value}"')
          for value in ("reading", "released late", "expired reply", "withdrawn", "live")),
        "ServiceHttpFinalReplyCancelsPendingNotificationOutput",
        "ServiceHttpFinalReplyRefusesAnEndedActionOnceAfterTheGetWindowExpires",
        *(("ServiceHttpFinalReplyLeavesTheAdmittedLocalWriteAlone", f'owner: {value}') for value in (True, False)),
        *(("ServiceHttpReplyKeepsItsTurnBehindAnotherSession", f"owner: {owner}, ended: {ended}")
          for owner in (False, True) for ended in (False, True)),
        "ServiceHttpOwnerReceivesFinalReplyDuringNotificationDrain",
        *(("ServiceHttpEndedRequestTakesBackAChangeThatWaitsForItsTurn", f"owner: {owner}") for owner in (False, True)),
        *(("ServiceHttpNotificationWaitIsBoundedWhileRepliesKeepTheirTurn", f"post: {post}") for post in (False, True)),
        *(("ServiceHttpEndedNotificationLetsAStartedChangeFinish", f"owner: {owner}") for owner in (False, True)),
        "ServiceHttpEndedRequestTakesBackAChangeInsideAPing",
        *(("ServiceHttpEndedPingLetsAStartedReplyFinish", f"local: {local}") for local in (True, False)),
        *(("ServiceHttpEndedRequestConfirmsItsStopAfterALatePing", f'outcome: "{value}"')
          for value in ("answer", "error", "broken", "ended")),
        "ServiceHttpEndedRequestSendsNoGetWhileItsCancellationStillSpreads",
        "ServiceHttpEndedRequestDiscardsAnInFlightRenewal",
        *(("ServiceHttpEndedNotificationClosesTheSessionWithoutAReply", f"draining: {value}") for value in (False, True)),
        *(("ServiceHttpEndedRequestDropsALateNotificationAndKeepsItsReply", f'late: "{value}"')
          for value in ("in time", "renewal due", "stream deadline", "own deadline", "withdrawn")),
        "ServiceHttpEndedRequestChecksItsReplyIndependentlyOfTheFinishedStream",
        "ServiceHttpEndedRequestKeepsItsFinalReplyWhileOpeningNotifications",
        "ServiceHttpEndedRequestStopsNotificationsBeforeTheLastReplyReturns",
        "ServiceHttpReconnectInvalidatesThePreviousToolList",
        "ServiceHttpEndedActionRefusesOnceAndClosesItsOriginalSession",
        "ServiceHttpEndedRequestKeepsTheLastReplyWhileLinkedCancellationPropagates",
        "ServiceHttpWithdrawnActionStillClosesItsEndedOriginalSession",
        "WithdrawalCheckKeepsTheInboxReadableAcrossHistoryUpgradeAndRollback",
        "ConnectionAttemptRecordsOnlyTheExactConfirmedRequestForBothInboxReaders",
        "RequestAfterOwnerDenialNeedsANewRequestAndEmployeeConfirmation",
        "RequestReferenceRemainsTheSameWhenApprovalBecomesReadyAndIsConsumed",
        *CONFIRMATION_ACTOR_CASES,
        "ReceiverBrokerRestartWaitsForTheOriginalWriteAcrossRoutingTables",
        "ReceiverFrameChecksTheOriginalReceiverAndItsOwnBackendAcrossReapproval",
        *(("ReceiverFrameOrdersAdmissionBeforeConcurrentCloseAndRechecksExpiry", f'change: "{change}"')
          for change in ("withdraw", "index", "cleanup", "expiry")),
        "ReceiverFrameOwnerRemovalWithholdsQueuedDataWhilePeerContinuesOverNats",
        *(("ReceiverRegistrationKeepsRemovalPendingUntilTheOriginalInboxReturns", f'self: {self_removal}, setup: "{setup}"')
          for self_removal in (False, True)
          for setup in ("before stop", "after stop", "failed unsubscribe", "cancelled registration")),
        "RequestReturnStopsShowingApprovalAtItsOriginalDeadlineWithoutExpiringTheRowOnGet",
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
        "EmployeeActionChangesOnlyFindsAllDifferencesAndCombinesDisplayedTextBeforePaging",
        "EmployeeActionChangesOnlyRevalidatesAndRejectsIncompatibleContinuations",
        "EmployeeActionChangesOnlyReportsMissingBaselineWithoutReclassifyingRows",
        "EmployeeActionChangesOnlyDistinguishesCompleteRemovalsFromDamagedEvidence",
        "EmployeeActionChangesOnlyWithholdsRowsWhenAccessChangesDuringRead",
        "EmployeeActionTitlesPreserveLegacyAndExposeIndependentNullableFields",
        "EmployeeActionTitlesDistinguishEmptyHeaderFromAbsence",
        "EmployeeActionTitlesRejectInvalidNegotiationOnGetAndSearch",
        "EmployeeActionTitlesBoundActualEscapedPagesAndKeepContinuationsSeparate",
        "EmployeeActionTitlesSearchBothVersionsBeforePagingAndExcludeHiddenText",
        "EmployeeActionFieldsCompareBothSidesWithoutChangingSearchOrAudit",
        "EmployeeActionFieldsRequireUnambiguousHeadersAndTwoEligibleVersions",
        "EmployeeActionFieldsBoundEscapedPagesAndRejectReusedOrStalePositions",
        *(("ServiceDeliveryChecksDirectoryDeadlineAcrossTheFinalBindingRead", f"expired: {expired}")
          for expired in (False, True)),
        "ActionHttpRpcApprovedReplyUsesItsOwnWindowAfterAQueuedWrite",
        "ActionHttpRpcStoppingTheAggregatorCancelsTheSourceWhileTheCallerRemainsLive",
        "ActionHttpRpcPreservesOneSelectedCallAndValidatesBothWireForms",
        "ActionHttpRpcHiddenAndUnknownAreIdenticalAndNotificationHasNoWrite",
        *((method, f"telemetry: {telemetry}")
          for method in (
              "RegisteredActionHttpNextCallWaitsForFirstWriteDecision",
              "RegisteredActionHttpReturnsExactSelectedBytesInBothTelemetryModes",
              "RegisteredActionHttpPreservesErrorDataAndDistinguishesRefusal",
              "RegisteredActionHttpKeepsHiddenAndOrdinaryCallsAndNotificationsSeparate",
              "RegisteredActionHttpRemainsClosedWithoutDeliveryOptIn",
              "RegisteredActionHttpWithholdsAfterInvalidationDuringFinalBinding",
              "RegisteredActionHttpCancellationAtDispatchNeverBecomesAServerError",
              "RegisteredActionHttpPeerAppKeepsItsOwnResponseAfterTargetedRevocation",
              "RegisteredActionHttpReceiverRejectsRestoredDecisionBeforeHttp",
          ) for telemetry in (False, True)),
        *((method, f"telemetry: {telemetry}, originalFirst: {first}")
          for method in (
              "RegisteredActionHttpReplacementGrantCannotInheritAReadyResponse",
              "RegisteredActionHttpReopenKeepsOldReplyOutOfNewSession",
          ) for telemetry in (False, True) for first in (False, True)),
        *(("RegisteredActionHttpConcurrentReturnsEachAuthorizedResultExactlyOnce",
           f"telemetry: {telemetry}, width: {width}") for telemetry in (False, True) for width in (2, 4)),
        *(("RegisteredActionHttpRechecksOwnerAfterNeighborSettles", f'telemetry: {telemetry}, stage: "{stage}"')
          for telemetry in (False, True) for stage in ("local", "http", "remove", "cancel", "expire")),
        *(("RegisteredActionHttpRejectsStaleWitnessBeforeWrite",
           f'telemetry: {telemetry}, change: "{change}"')
          for telemetry in (False, True)
          for change in ("worker", "withdraw", "close", "invalidate", "late-withdraw", "late-close", "late-invalidate")),
        *(("RegisteredActionHttpRejectsAChangedDecisionBeforeReservation",
           f'telemetry: {telemetry}, change: "{change}"')
          for telemetry in (False, True)
          for change in ("remove", "restore", "close", "withdraw", "generation")),
        *(("RegisteredActionHttpRetainsOneAttemptAcrossTheCommitGap",
           f'telemetry: {telemetry}, outcome: "{outcome}"')
          for telemetry in (False, True)
          for outcome in ("return", "lost-commit", "cancel", "expire", "withdraw")),
        *(("RegisteredActionHttpStopsBeforeSendingTheAnswer",
           f'telemetry: {telemetry}, stage: "{stage}"')
          for telemetry in (False, True) for stage in ("binding", "admission")),
        *(("RegisteredActionHttpOrdersTheEditWithWriterInvocation",
           f'telemetry: {telemetry}, outcome: "{outcome}"')
          for telemetry in (False, True)
          for outcome in ("return", "withdraw", "partial", "cancel", "stop", "stop-partial")),
        *(("RegisteredActionHttpFullHistoryKeepsTheAdmittedReplyAndRefusesTheNextStart",
           f"telemetry: {telemetry}")
          for telemetry in (False, True)),
        *(("RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody",
           f"telemetry: {telemetry}, afterUpdate: {after}, transient: {transient}")
          for telemetry in (False, True) for after in (False, True) for transient in (False, True)),
        *(("RegisteredActionHttpDelayedReturnConfirmationKeepsExactOutstandingWrite",
           f"telemetry: {telemetry}, timeOut: {timeout}")
          for telemetry in (False, True) for timeout in (False, True)),
        *(("RegisteredActionHttpLosesBothInvocationAcknowledgements",
           f"telemetry: {telemetry}, afterUpdate: {after}")
          for telemetry in (False, True) for after in (False, True)),
        *(("RegisteredActionHttpLosesBothReturnProgressAcknowledgementsWithoutInventingConfirmation",
           f"telemetry: {telemetry}, afterUpdate: {after}")
          for telemetry in (False, True) for after in (False, True)),
        *(("ActionWaiterStopsDuringDelayedAcknowledgementWithoutStallingTheNextRead", f"expire: {value}")
          for value in (False, True)),
        "ActionWaiterCloseAfterReplyInterruptsTheDelayedAcknowledgement",
        "ActionWaiterAcceptsOnlyTypedSourceAndBindsTheClientId",
        "ActionWaiterAcceptsTheClaimedRemoteReplyOnce",
        "ActionWaiterBindsTheRewrittenResourceAndPreservesTheReceipt",
        "ActionWaiterCancellationDuringSelectionDoesNotInvalidateItsOpening",
        *(("ActionWaiterCancelsOnlyTheQueuedOrAlreadyRunningRead", f"cancelRunning: {value}")
          for value in (False, True)),
        "ActionWaiterCloseRetiresTheOldCallBeforeAReplacementCanRead",
        "ActionWaiterDeadlineAlsoCoversTheLastPermissionRead",
        "ActionWaiterExactLocalLimitStillRequiresRoomForTheTransferHeader",
        "ActionWaiterIgnoresFragmentsOrdinaryResponsesAndWrongReceipts",
        "ActionWaiterLeavesThePublicDispatchersClosedAndRejectsInvalidRequests",
        "ActionWaiterLosingTheOriginalWorkerStampCannotAdmitAnOldReply",
        *(("ActionWaiterOversizedReplyCompletesWithOnlyTheMatchingRefusal", f"lineBytes: {size}")
          for size in (1048577, 2097152)),
        *(("ActionWaiterPreservesTheExactErrorData", f'kind: "{kind}"')
          for kind in ("absent", "null", "nested")),
        *(("ActionWaiterRechecksAfterTheCallbackAndTheForwardingDecision", f"callbackAccepted: {value}")
          for value in (False, True)),
        "ActionWaiterRemoteOversizeDoesNotPublishARefusalOrReserveOutput",
        "ActionWaiterSameClientIdOnTwoApplicationsCannotCrossComplete",
        "ActionWaiterSkippedLocalOutputOnlyReleasesTheGenericRefusal",
        *(("ActionWaiterWaitsForInvocationAndRetainsUnconfirmedHistory", f"recovered: {value}")
          for value in (False, True)),
        "ActionCancellationAfterInvocationCannotSettleAnOutstandingCallback",
        *(("ActionCancellationAfterStartPreservesTheSecondWaiterAndTracksSourceReturn", f"ignoresCancellation: {value}")
          for value in (False, True)),
        "ActionCancellationAtCapacityNeverReopensAnUntrackedAttempt",
        "ActionCancellationBeforeRegistrationConsumesOnlyTheExactAttempt",
        "ActionCancellationDuringCommittedStartReservationRecordsASkip",
        "ActionCancellationDuringReceiverAdmissionWithholdsWithoutClosingTheSession",
        "ActionCancellationLeavesThePushQueueWithoutWaitingForAnotherWriter",
        *(("ActionOutputWithholdsAfterReceiverWaitWhenPolicyChanges",
           f"sourceError: {error}, restoreWhileWaiting: {restore}")
          for error in (False, True) for restore in (False, True)),
        *(("ActionOutputInvokedBeforeEditMayReturnAfterEdit", f"sourceError: {error}")
          for error in (False, True)),
        *(("ActionOutputIncompatibleReceiverCannotReceiveResultOrRefusal",
           f'target: "{target}", sourceRefused: {refused}')
          for target in ("ordinary", "unbound", "missing") for refused in (False, True)),
        "ActionOutputWaitingForAnnaReceiverDoesNotDelayBorisOnTheSameProxy",
        *(("ActionOutputReservationHoldsEditOnlyUntilInvocation", f'change: "{change}"')
          for change in ("unchanged", "unbound", "observation", "lost-commit")),
        *(("ActionOutputNoRetryAfterUncertainOrDeclinedCallback", f'outcome: "{outcome}"')
          for outcome in ("throw", "fault", "decline")),
        *(("ActionOutputGrainLimitAppliesOnlyToTheAdmittedReply", f"remove: {remove}")
          for remove in (False, True)),
        *(("ActionOutputExactRetryCannotRepeatAResultOrFailedRefusal", f"refusal: {refusal}")
          for refusal in (False, True)),
        "ActionOutputLimitSendsBothControlMessagesAfterReleasingTheWriter",
        "ActionOutputWithheldContentDoesNotUseTheRefusalsByteBudget",
        "ActionOutputNoCompletionBeforeReturnEvenAfterTheReceiverDrains",
        "ActionOutputBindsOnlyOneCompleteResponseAndFreezesErrorData",
        *(("ActionTransferEditBeforePublicationDoesNotSendOrFallback", f"sourceError: {error}")
          for error in (False, True)),
        *(("ActionTransferPublicationMayReturnButReceiverWithholdsAfterPolicyEdit",
           f"sourceError: {error}, restore: {restore}")
          for error, restore in ((False, False), (False, True), (True, True))),
        *(("ActionTransferTypedReceiverInvokedBeforeEditMayReturnAfterEdit", f"sourceError: {error}")
          for error in (False, True)),
        *(("ActionTransferIncompatibleRemotePeerCannotReceiveRestrictedReply", f'target: "{target}"')
          for target in ("ordinary", "unbound")),
        "ActionTransferExactAndAlteredPacketsCannotRepeatCallback",
        *(("ActionTransferRetriesOnlyTheOriginalFinishAfterAStorageFailure", f'loss: "{loss}"')
          for loss in ("before", "after", "both")),
        "ActionTransferFaultedReceiverCannotRepeatOrSettleFromPublisherReturn",
        *(("ActionTransferReservationOrdersTheEditUntilItsInvocation", f'stage: "{stage}"')
          for stage in ("publication", "receiver")),
        *(("ActionTransferWaitsForNeighborWithoutRepeatingDelivery", f'stage: "{stage}"')
          for stage in ("publication", "receiver")),
        "ActionTransferEarlyReceiptWaitsForPublicationInvocation",
        "ActionTransferWithdrawInsideCallbackDrainsOnlyOriginalRegistration",
        "ActionTransferASecondCompanyCanReturnWhileFirstReceiverWaits",
        "ActionTransferOverflowKeepsMissingReplyPendingAfterDrain",
        *((method, f'stage: "{stage}"')
          for method in (
              "ActionTransferLostReturnLeavesOnlyTheOriginalObligation",
              "ActionTransferMissingReservationReplyProvesSkipBeforeInvocation",
          )
          for stage in ("publication", "receiver")),
        "ActionTransferPublicationExcludesLocalAndOrdinaryCompletion",
        "ActionTransferRetainsUnchargedAttemptsAtCapacityWithoutEviction",
        "ActionTransferNewLocalRoutePreventsPublicationWithoutFallback",
        *(("ActionTransferClosingDuringAdmissionWithholdsTheClaimedReply", f"withdraw: {withdraw}")
          for withdraw in (False, True)),
        "ActionTransferLocalCallbackUnregisterDoesNotCloseReplacement",
        "ActionTransferMismatchedReceiptCannotTakeTheFirstClaim",
        *(("ActionStartFailedAcknowledgementsKeepWorkerUntilHttpReturns", f"committed: {committed}")
          for committed in (False, True)),
        *(("ActionStartReservationAndPolicyEditSerializeAtCommit", f"editFirst: {edit}")
          for edit in (False, True)),
        "ActionStartPendingAnnaDoesNotDelayBorisOnTheSameProxy",
        "ActionStartWithholdsAReplyToAnotherRequestWithoutClosingTheService",
        "ActionStartLostCommitAcknowledgementNeverGrantsPermissionToSend",
        "ActionStartPendingWorkerCannotInstallAReplacementOrUseRetiredEvidence",
        "ActionStartExpiredReviewCannotBeRenewedByAQueuedRequest",
        "ActionStartRetirementWaitsForOriginalWorkerDespiteOtherwiseCompleteHistory",
        "ActionStartUnresolvedAttemptBlocksOnlyAConflictingEditWithoutWritingAReceipt",
        "ActionStartCannotSubstituteDecisionOrObservationWhileKeepingAValidWorker",
        *(("ActionStartDatabaseInterruptionNeverConfirmsOrReplaysTheCall", f'phase: "{phase}"')
          for phase in ("before", "after")),
        *(("ActionStartFinalGateDistinguishesSkipFromUncertainInvocation", f'reason: "{reason}"')
          for reason in ("cancel", "stale", "throw")),
        "QueuedActionRestoringTheSameNameCannotReviveAnOldReadOrItsReply",
        *(("QueuedActionRechecksAfterWaitingAndAllowsAFreshRead", f'changed: "{changed}"')
          for changed in ("cancel", "observation", "notification", "generation")),
        "QueuedActionLostHttpReplyCannotReplayTheAttemptOrReuseItsBackendId",
        "QueuedActionWorkerStopDrainsTheQueueWithoutStartingItOnReconnect",
        "QueuedActionAnotherEmployeeAppAndOrganizationProgressWhileAnnaWaits",
        "QueuedActionOrganizationBurstPreservesEachAttemptAndIndependentReplies",
        "QueuedActionAReplacementGrantCannotInheritTheWithdrawnQueue",
        "MemberActionPolicyDecisionCommitsOnceAndRejectsStaleChoices",
        "MemberActionPolicyConcurrentEditorsHaveOneWinner",
        "MemberActionPolicyIsBoundToOneOrganizationAppAndGrantAcrossRestart",
        "MemberActionPolicyWithdrawalPreservesAnotherEmployeeOnTheSameAppAndService",
        "MemberActionPolicyDetectsAReadStartingDuringSave",
        *(("MemberActionPolicyRejectsSaveWhenReviewChanges", f'change: "{change}"')
          for change in ("withdrawal", "publication", "owner", "expiry", "observation")),
        "MemberActionPolicyRejectsExpiryWhileWaitingForAudit",
        "MemberActionPolicyWaitsForSessionClosureWithoutBlockingIt",
        "MemberActionPolicyResolvesTenThousandActionsInBoundedReads",
        "MemberActionPolicyRequiresFreshEvidenceButKeepsAnAuthorizedReceipt",
        "EmployeeActionReaderDirectSelectionAndCatalogExposeOnlySelectedOriginalDefinitions",
        "EmployeeActionReaderPendingSelectionCannotResumeAfterDecisionIsRestored",
        "EmployeeActionReaderRequiresExplicitCompatibilityAndCurrentAuthority",
        "EmployeeActionReaderBindsTheOriginalAdmissionWithoutAnOwnerSession",
        "EmployeeActionReaderEmptyRestrictedChoiceDoesNotFallBackToServiceWide",
        "EmployeeActionReaderWithholdsDamagedMissingAndUnreadablePolicy",
        "EmployeeActionReaderRequiresFiniteObservationLifetime",
        *(("EmployeeActionReaderRechecksAfterTheLastWorkerRead", f'change: "{change}"')
          for change in ("head", "gap", "pending", "disconnected", "finished", "expiry", "employee", "owner", "source")),
        "EmployeeActionReaderKeepsTwoEmployeesOnTheSameServiceIndependent",
        "EmployeeActionReaderKeepsOtherOrganizationAppAndReplacementAdmissionIndependent",
        "EmployeeActionReaderCatalogAndDirectSelectionHaveBoundedReads",
        "EmployeeActionReaderUsesTwoSnapshotsAndReleasesConnectionsBeforeWorkerReads",
        "EmployeeActionReaderRequiresMatchingExecutionAndChangeVersionAcrossWaits",
        "EmployeeActionReaderStopsWaitingForAnUnresponsiveWorkerAndPropagatesCallerCancellation",
        "EmployeeActionReaderReevaluatesTheGenerationAfterACompleteObservation",
        "EmployeeCatalogColdConfirmationDistinguishesEmptyChoicesFromLostEvidence",
        "EmployeeCatalogDirectCallsAndPublicListShareTheDurableChoice",
        "EmployeeCatalogIdleReopenRequiresItsOwnOrdinaryRegistration",
        "EmployeeCatalogTwoApplicationsForOneEmployeeKeepIndependentChoices",
        *(("EmployeeCatalogIdleReopenRejectsExplicitEnrollmentAndRestrictedChoiceOnCompatibleApproval",
           f"enrolled: {enrolled}") for enrolled in (False, True)),
        *(("EmployeeCatalogSelectionCannotSurviveAChangedDecisionDuringWorkerWait",
           f"attributed: {attributed}") for attributed in (False, True)),
        *(("EmployeeCatalogSelectionCannotSurviveLostConfirmationDuringWait",
           f"attributed: {attributed}, list: {listing}")
          for attributed, listing in ((False, False), (True, False), (False, True))),
        "EmployeeCatalogWorkerChangePrecedesAggregatorNotification",
        *(("EmployeeCatalogChangedDefinitionOrRenameMustBeApprovedAgain", f"rename: {rename}")
          for rename in (False, True)),
        "EmployeeCatalogReconnectUsesFreshConfirmationForTheSameGrant",
        "EmployeeCatalogWithdrawalAndReapprovalPreserveIndependentColleagueAndOrganization",
        "EnrolledActionsFirstChoiceAndWithdrawalRemainRestrictedAcrossHosts",
        "EnrolledActionsRequireTheStoredApprovalForBothReadersAndOwnerReplay",
        "EnrolledActionsReissueStartsEmptyAndPreservesColleagueAndOtherOrganization",
        "MemberEnrollmentApprovalRequiresOwnerAndAtomicAudit",
        "MemberEnrollmentOlderSchemaAllowsOnlyOrdinaryIssuanceUntilUpgrade",
        "MemberEnrollmentEmptyPolicySharesTheActivationCommit",
        "MemberEnrollmentConcurrentIssuanceCommitsOnlyOneEmptyPolicy",
        *(("MemberEnrollmentFailedOrUncertainCommitNeverReissuesThePolicy", f'fault: "{fault}"')
          for fault in ("Deferred", "Unacknowledged", "ReadFailed")),
        "InstalledActionsFirstPublicationServesOnlyPermittedChoicesUntilNotification",
        "InstalledActionsReorderKeepsAcceptedBytesAndChangedDefinitionLosesPermission",
        "InstalledActionsPartialRefreshCannotAuthorizeTheFirstPage",
        "InstalledActionsOrdinaryAccessNeedsTheOriginalAdmissionButNoObservation",
        "InstalledActionsWorkerChangeIsVisibleBeforeLocalNotification",
        *(("InstalledActionsLateWorkerResultCannotMoveToAReplacement", f'changed: "{changed}"')
          for changed in ("receiver", "delivery", "closed", "missing", "forgotten", "refresh")),
        "InstalledActionsCallerCancellationReachesThePendingWorker",
        "InstalledActionsNotificationDuringFinalWorkerWaitStopsRecheck",
        "InstalledActionsCaptureExpiryOverridesMatchingLiveEvidence",
        "InstalledActionsAnotherConnectionCannotResumeAnEarlierSelection",
        "InstalledActionsRevokingOneEmployeeLeavesTheColleaguesCatalogCurrent",
        "InstalledActionsSnapshotWitnessUsesTheAcceptedBytesAcrossReordering",
        ("InstalledActionsSnapshotCommitFaultCannotSupplyEvidence", "committed: False"),
        ("InstalledActionsSnapshotCommitFaultCannotSupplyEvidence", "committed: True"),
        "InstalledActionsSnapshotOnlyConfirmedCompleteAttemptSuppliesEvidence",
        "InstalledActionsSnapshotUsesReplayedBytesAndWithholdsRejectedBudget",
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
        "EmployeeReviewLimitsAreExplicitScopedAndFrozenAtStartup",
        "EmployeeReviewLimitsRejectMalformedSettingsWithoutEnablingCapture",
        "EmployeeReviewLimitsExcludeUnknownFutureInfiniteAndExpiredDates",
        ("EmployeeReviewLimitsApplyTheAuthorizedOrganizationsOverride", "shorter: False"),
        ("EmployeeReviewLimitsApplyTheAuthorizedOrganizationsOverride", "shorter: True"),
        "EmployeeReviewLimitsSlowApplicationClockCannotExtendDatabaseLifetime",
        "EmployeeReviewLimitsSeparateTwoOrganizationsOnOneHost",
        ("ServiceHttpQueueRechecksAfterWithdrawalAndPreservesSeparateConnections", 'hold: "initialize"'),
        ("ServiceHttpQueueRechecksAfterWithdrawalAndPreservesSeparateConnections", 'hold: "tools/call"'),
        ("TransferDeliveryLosingConfirmationNeverReplaysTheCallback", "before: False"),
        ("TransferDeliveryLosingConfirmationNeverReplaysTheCallback", "before: True"),
        ("TransferDeliveryLosingTheReservationOrClaimReplyLeavesUnknownWork", "reservation: False"),
        ("TransferDeliveryLosingTheReservationOrClaimReplyLeavesUnknownWork", "reservation: True"),
        ("TransferDeliveryRefusalBeforePublishNeverClaimsToBeAReceiver", "cancel: False"),
        ("TransferDeliveryRefusalBeforePublishNeverClaimsToBeAReceiver", "cancel: True"),
        "TransferDeliveryUsesNoRemoteAttemptForDirectWritesAndRequiresOriginalIdentityAcrossNodes",
        "TransferDeliveryWorkerKeepsTheOriginalRunbookWithItsReceiver",
        "TransferDeliveryTracksAnErrorWhenTheHttpWorkerCannotAcceptARequest",
        ("TransferDeliveryWithholdsTheQueuedHttpErrorAcrossReapproval", "self: False"),
        ("TransferDeliveryWithholdsTheQueuedHttpErrorAcrossReapproval", "self: True"),
        "TransferDeliveryWithholdsTheQueuedHttpErrorAfterOwnerRevokesOneApproval",
        "EmployeeMaintenanceGateAllowsConcurrentObserversAndSkipsTheirActivation",
        "EmployeeMaintenanceGateCancellationLeavesNoObservationOrMaintenanceLease",
        "EmployeeMaintenanceGateCancellationRacingMaintenanceReleaseHasNoLeakedLease",
        "EmployeeMaintenanceGateDoesNotRetainCompletedActivations",
        "EmployeeMaintenanceGateNeverOverlapsMaintenanceWithObservation",
        "EmployeeMaintenanceGateObservationsWaitOnlyForTheirOwnMaintenance",
        "EmployeeMaintenanceGateReleasesAfterAnException",
        "EmployeeMaintenanceGateRepeatedConcurrentDisposeReleasesExactlyOnce",
        "EmployeeMaintenanceOrganizationsScopeTheWindowAndLetTheirNeighborFinish",
        "EmployeeMaintenanceOwnerReviewSurvivesRetirement",
        "EmployeeMaintenanceBudgetCancellationRollsBackPairChargeAndDecision",
        "EmployeeMaintenanceBudgetChargesFinalPairAfterRotationAndExpiryDuringSave",
        "EmployeeMaintenanceBudgetOwnerLostRefusalReplyCannotChargeOnReplay",
        "EmployeeMaintenanceBudgetOwnerRefusalWithholdsAllComparisonViews",
        "EmployeeMaintenanceBudgetRejectsCopiedOrganizationAndSlotChanges",
        "EmployeeMaintenanceBudgetRejectsFirstCaptureAndFencesItsRetry",
        "EmployeeMaintenanceBudgetReturnsExpiredBytesOnlyOnCommittedRetirement",
        "EmployeeMaintenanceCapacityBusySessionPreservesDiscoveryAndWithholdsOwnerComparison",
        "EmployeeMaintenanceCapacityFailedStreamRetryReleasesPermitAndReturnsOriginalDefinitions",
        "EmployeeMaintenanceCapacityFinishWaitsForAnUnresolvedSlotCommit",
        "EmployeeMaintenanceCapacityFirstStreamRetryKeepsOnePermitAndLateFinishCannotReleaseNextRead",
        ("EmployeeMaintenanceCapacityInterruptedReadHoldsPermitUntilItsCallbackReturns", 'interruption: "change"'),
        ("EmployeeMaintenanceCapacityInterruptedReadHoldsPermitUntilItsCallbackReturns", 'interruption: "close"'),
        ("EmployeeMaintenanceCapacityInterruptedReadHoldsPermitUntilItsCallbackReturns", 'interruption: "cancel"'),
        ("EmployeeMaintenanceCapacityInterruptedReadHoldsPermitUntilItsCallbackReturns", 'interruption: "exception"'),
        "EmployeeMaintenanceCapacityLostBeginReplyRecoversWhenFinishStoreReturns",
        "EmployeeMaintenanceCapacityLostFinishReplyCannotReleaseReplacement",
        "EmployeeMaintenanceCapacityShutdownJoinsPendingRecoveryAndRetainsUnconfirmedSlot",
        "EmployeeMaintenanceCapacityUnavailableStoreKeepsTheListingAndClosesEarlierEvidence",
        ("EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing", "delayed: 1, retry: False"),
        ("EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing", "delayed: 2, retry: False"),
        ("EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing", "delayed: 1, retry: True"),
        ("EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing", "delayed: 3, retry: True"),
        ("EmployeeMaintenanceCapacityWaitsForTheRealStampTaskWithoutDelayingListing", "delayed: 4, retry: True"),
        "EmployeeMaintenanceCapacityWithdrawalDuringDiscoveryKeepsTheGrantRevoked",
        "EmployeeMaintenanceCoordinationCancellationReleasesWaitingRecorder",
        "EmployeeMaintenanceCoordinationPinsBothWritesAndRejectsLossAfterReservation",
        "EmployeeMaintenanceCoordinationRejectsMissingSlotsForRecorderAndRetirement",
        "EmployeeMaintenanceSiblingLostChangeSurvivesRetirementRetry",
        "EmployeeMaintenancePolicyDoesNotChangeAWithdrawnGrantOrReopenAccess",
        "EmployeeMaintenancePolicyDoesNotInferAgeOrTrustCopiedOwnership",
        "EmployeeMaintenancePolicyIsAbsentOnOrdinaryCaptureHosts",
        "EmployeeMaintenancePolicyRejectsUnknownInstallationPolicyAndSchemaDrift",
        "EmployeeMaintenancePolicyRequiresAnExplicitLifetime",
        "EmployeeMaintenancePolicyRequiresBoundedInputsAndBothClocks",
        "EmployeeMaintenanceRacesCancellationRollsBackAndRetryPreservesTheWinningAttempt",
        "EmployeeMaintenanceRacesPreserveAConcurrentStreamInvalidation",
        "EmployeeMaintenanceRacesPreserveAnOutstandingReservationAndRejectItsPredecessor",
        "EmployeeMaintenanceRacesRechecksSelectionAfterWaitingForAnIndependentRotation",
        "EmployeeMaintenanceRacesRevalidateApprovalAndConsentWithAnIntactDueDate",
        "EmployeeMaintenanceRacesClockReversalAfterTheWriteRollsBack",
        "EmployeeMaintenancePolicyRollsBackUnexpectedChangesToTheCurrentRecord",
        ("EmployeeMaintenanceRacesRecorderWaitsForRetirementBeforeBeginningOrCompleting", "completing: False"),
        ("EmployeeMaintenanceRacesRecorderWaitsForRetirementBeforeBeginningOrCompleting", "completing: True"),
        ("EmployeeMaintenanceRacesRetirementSkipsAnActiveRecorder", "completing: False, reserving: False"),
        ("EmployeeMaintenanceRacesRetirementSkipsAnActiveRecorder", "completing: False, reserving: True"),
        ("EmployeeMaintenanceRacesRetirementSkipsAnActiveRecorder", "completing: True, reserving: False"),
        "EmployeeReviewAgeDropsExpiredPredecessorAcrossSearchPages",
        "EmployeeReviewAgeDropsUndatedPredecessorBeforeProjection",
        ("EmployeeReviewAgeRefreshRequiredPreservesPermissionCard", 'loss: "expired"'),
        ("EmployeeReviewAgeRefreshRequiredPreservesPermissionCard", 'loss: "unknown"'),
        ("EmployeeReviewAgeRefreshRequiredPreservesPermissionCard", 'loss: "historical"'),
        ("EmployeeReviewAgeRechecksAfterSecondWitness", "previousOnly: False"),
        ("EmployeeReviewAgeRechecksAfterSecondWitness", "previousOnly: True"),
        ("EmployeeReviewAgeRechecksAfterAuditWait", "previousOnly: False"),
        ("EmployeeReviewAgeRechecksAfterAuditWait", "previousOnly: True"),
        "ToolObservationReviewAgeRepeatDoesNotExtendTheInstanceAndExpiryStartsFresh",
        ("ToolObservationReviewAgeCrossingBetweenBeginAndCompleteDropsInheritance", "empty: False"),
        ("ToolObservationReviewAgeCrossingBetweenBeginAndCompleteDropsInheritance", "empty: True"),
        "ToolObservationReviewAgeFailedAndSupersededAttemptsKeepBothSlots",
        ("ToolObservationReviewAgeDeniedCompletionPreservesRetainedEvidence", "withdrawn: False"),
        ("ToolObservationReviewAgeDeniedCompletionPreservesRetainedEvidence", "withdrawn: True"),
        "ToolObservationReviewAgeCrossingDuringAcceptanceReplaysWithoutInheritance",
        "ToolObservationReviewAgeUnknownCaptureRequiresACompleteFreshInstance",
        "ToolObservationReviewAgeRepeatDropsExpiredPreviousWithoutRenewingCurrent",
        "MemberToolPublishedObservationReachesWorkerBeforeNotificationDelivery",
        *(("MemberToolChoiceSurvivesOnlyAnUnchangedQueue", f"change: {change}") for change in (False, True)),
        *(("ServiceHttpFinalReplyKeepsTheOriginalIdWhenTheToolStampExpires", f"expire: {expire}")
          for expire in (False, True)),
        "ServiceHttpRefusalOfChangedLiveToolStillNeedsAValidStream",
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
        "ToolObservationReservationInterruptedBegin",
        "ToolObservationReservationInterruptedChange",
        "ToolObservationReportsApprovedLocalProfileAsUnsupportedWithoutAccessChanges",
    ),
    f"{AUTH_PROJECT}.MagicLinkReturnPathMigrationTests": (
        "ALinkSentBeforeAnUpdateOrARollbackStillWorks",
    ),
    f"{AUTH_PROJECT}.PendingLinkBrowserTests": (
        ("OpeningAnotherPageBeforeOrAfterADecisionKeepsItsOwnPrompt", "provider: GitHub"),
        ("OpeningAnotherPageBeforeOrAfterADecisionKeepsItsOwnPrompt", "provider: KoratSso"),
        "AnExistingOrdinaryPromptStillOpensAndCanBeDismissed",
        "UpgradedConsoleIdentifiesThePreUpgradeQuestionAcrossRequests",
        "ADelayedResponseFromBeforeTheUpgradeCannotClearANewQuestion",
        "AQuestionWithTheOriginalPointerNameSurvivesAnUpgrade",
        "AnOrdinaryAnswerDoesNotCarryOverToAnApplicationQuestion",
        "ConsecutiveQuestionsForTheSamePageHaveIndependentAnswers",
    ),
    f"{AUTH_PROJECT}.MagicLinkConcurrentIssueTests": (
        "ConcurrentRequestsForOneMailboxKeepFirstPageAndReleaseLockBeforeDelivery",
    ),
    f"{INTEGRATION_PROJECT}.Auth.EmailSignInPageTests": (
        "TheLinkOpensThePageInAnotherBrowser",
        ("AnyOtherAddressLeadsToTheOverview", 'page: null'),
        ("AnyOtherAddressLeadsToTheOverview", 'page: "https://evil.example/app/"'),
        ("AnyOtherAddressLeadsToTheOverview", 'page: "/connect/authorize?client_id=somebody-elses-app"'),
        *(("AProviderSignInKeepsThePageThroughThatStepToo", f'provider: {provider}, page: "{page}", expected: "{page}"')
          for provider in ("GitHub", "Google") for page in ("/app/approve/r1", "/connect/authorize?client_id=app")),
        ("AProviderSignInKeepsThePageThroughThatStepToo", 'provider: GitHub, page: "https://evil.example/app/", expected: "/app/"'),
        ("OlderConsoleCanStillAnswerWithoutSendingAnIdentifier", 'decision: "cancel"'),
        ("OlderConsoleCanStillAnswerWithoutSendingAnIdentifier", 'decision: "confirm"'),
        "ThePageSurvivesTheStepThatLinksTwoAccounts",
        "RefusingThatStepLinksNothing_AndTheNextLetterOpensItsOwnPage",
        "APageTooLongForTheCookieIsDroppedAndTheStepStillWorks",
        *((method, f'decision: "{decision}", beforeUpgrade: {before}')
          for method in ("ADecisionInAnOlderTabLeavesTheNewerPageAlone", "ALateDecisionResponseKeepsTheNewerPage")
          for decision in ("cancel", "confirm") for before in (False, True)),
    ),
    f"{AUTH_PROJECT}.HttpMcpClientNotificationTests": (
        *(("Sse_ReportsTransportAndLoopOwnershipIndependently", f'operation: "{operation}", expectedOfLoop: {loop}')
          for operation, loop in (("get", True), ("loop-ping", True), ("app-ping", False), ("app-read", False))),
    ),
    f"{AUTH_PROJECT}.MemberToolWorkerTests": (
        "Get_invalidates_siblings_before_delivery",
        "Post_invalidates_siblings_before_delivery",
        "Cancelled_post_still_reports_a_recognized_change_before_delivery",
        "Close_is_immediate_and_a_late_record_cannot_certify_a_retry",
        "Post_only_and_unrecorded_get_invalidate_exact_grant_without_proving_their_own_stream",
        "WitnessRequiresExactBindingAndLiveWorker",
        "WitnessedPostsIsolateChangesBetweenGrants",
    ),
    f"{AUTH_PROJECT}.SpaceMcp.MemberCatalogTests": (
        "ActionHttpRpcOrdinaryCallSelectsOnceAndRechecksTheOriginalTicket",
        "ActionHttpRpcCancelledAuthorityReadDoesNotWaitForProviderOrStartTheTool",
        *(("MemberCatalogActionOrdinaryIdleAndReopenRequiresCurrentRevision",
           f"observed: {observed}, retry: {retry}, revisionChanged: {revision_changed}")
          for observed in (False, True) for retry in (False, True) for revision_changed in (False, True)),
        *(("MemberCatalogActionFirstOrdinaryCallAfterIdleUsesFreshObservation",
           f'observed: {observed}, transition: "{transition}"')
          for observed in (False, True)
          for transition in ("unchanged", "definition", "revision", "lost-stamp", "ready-during-check", "changed-during-check")),
        *((method, f"observed: {observed}")
          for method in (
              "MemberCatalogActionOrdinaryCallRequiresExactTicketAndFinalRecheck",
              "MemberCatalogActionOrdinaryRevisionChangeWhileWaitingForHandoffDeniesQueuedCall",
              "MemberCatalogActionWithoutActionPolicyCannotListOrCallEmployeeHttpSource",
              "MemberCatalogActionPersonalCatalogAndIdleReopenNeedNoEmployeePolicy",
          ) for observed in (False, True)),
        *((method, f"attributed: {attributed}")
          for method in ("WitnessedDispatchForwardsOnlyTheSelectedActionAndKeepsEvidenceInternal",
                         "WitnessedDispatchRechecksAfterWaitingForAnEarlierHandoff",
                         "WitnessedDispatchDoesNotReopenOnNonDelivery")
          for attributed in (False, True)),
        *(("WitnessedDispatchKeepsTheFirstSelectionAcrossAuthorityWait",
           f"attributed: {attributed}, replace: {replace}")
          for attributed in (False, True) for replace in (False, True)),
        *(("WitnessedDispatchWithholdsAcceptedReplyAfterWorkerObserverOrAuthorityChanges",
           f'attributed: {attributed}, change: "{change}"')
          for attributed in (False, True) for change in ("worker", "observer", "receiver")),
    ),
    f"{AUTH_PROJECT}.SpaceMcp.MemberToolDefinitionTests": (
        "MemberActionHandoffRequiresTheExactActionAndChecksLocalStateLast",
    ),
    f"{AUTH_PROJECT}.HttpDispatchTests": (
        *(("WitnessIsCheckedAfterAuthorityWaitBeforeHttpSend",
           f"permitted: {permitted}, current: {current}, expectedPosts: {posts}")
          for permitted, current, posts in ((True, True, 1), (True, False, 0), (False, True, 0))),
    ),
    f"{AUTH_PROJECT}.NatsRecipientIntegrationTests": (
        "TransferInboxReceivesImmediatelyAfterSubscription",
        "ObservedConnectionInboxReceivesImmediatelyAfterSubscription",
        "TransferFramesShareTheOrderedConnectionInbox",
        "TransferInboxSkipsIneligibleEnvelopesAndKeepsReading",
    ),
    f"{AUTH_PROJECT}.SessionRoutingTableTests": (
        *(("HttpReplyWaitingForASiblingStaysWithItsOriginalReceiver", f'outcome: "{outcome}"')
          for outcome in ("withdraw", "replace", "stop")),
        *(("NatsEmployeeRegistrationWaitsForConfirmationAndCancelsOnlyItsOwnInboxes", f'stage: "{stage}"')
          for stage in ("connection", "transfer", "reply", "readiness")),
        *(("NatsEmployeeRegistrationRejectsAnInboxClosedDuringFinalConfirmation", f'closed: "{closed}"')
          for closed in ("transfer", "reply", "readiness")),
        "NatsObservedInboxClosedDuringConfirmationIsRejected",
        "NatsObservedConfirmationTimeoutAwaitsUnsubscribe",
        "NatsObservedConfirmationFailureSurfacesFailedCleanup",
        "TransferCloseCanceledSetupDoesNotReportUnreadTransfers",
        "ActionReceiptRpcUsesOneGrainIdentityAndPreservesCompleteReply",
        "ActionReceiptRejectsWrongDigestIncompleteIdentityOversizeAndFalseRefusal",
        "ActionReceiptCallbackPreservesTrackedOrdinaryDeliveryAndTypedRpcOutcome",
        *(("ActionReceiptPreservesDispatchBytesDigestAndRefusalAcrossOrleansSerialization", f'scenario: "{scenario}"')
          for scenario in ("ok", "null-result", "error-absent", "error-null", "error-nested", "refusal")),
        *(("ActionReceiptRejectsMalformedOrNoncanonicalResponseEvenWithMatchingDigest", f'scenario: "{scenario}"')
          for scenario in ("version", "duplicate-id", "batch", "text-id", "other-id", "method", "both",
                           "text-code", "null-message", "duplicate-data", "duplicate-result", "whitespace", "trailing")),
        "ActionSubscriptionRequiresCanonicalCompletePacket",
        "ActionSubscriptionPublishesOnceAndPropagatesUncertainty",
        "ActionSubscriptionReadinessRequiresOriginalBoundReceiver",
        "ActionSubscriptionLateSetupWaitsForBothInboxes",
        "ActionSubscriptionDrainsOnlyExactBufferedPacketsWithLiveDeadline",
        *(("ActionSubscriptionRecoversAfterReadinessReplyFailure", f"replyCanceled: {cancelled}")
          for cancelled in (False, True)),
        *(("MemberActionRouteRequiresItsOwnContractAndReceiver", f'scenario: "{scenario}"')
          for scenario in ("old-receiver", "cancelled", "missing-route", "missing-contract", "missing-evidence",
                           "invalid-generation", "invalid-admission", "malformed-frame", "frame-digest",
                           "request-id", "name", "expired", "server", "session", "reconnected", "sender",
                           "publisher", "encrypted", "direction")),
        *(("MemberToolDispatchStaysOnTheSelectedHttpRoute", f'scenario: "{scenario}"')
          for scenario in ("current", "incompatible", "cancelled", "missing", "server", "connection", "session",
                           "sender", "agent", "publisher", "encrypted", "personal", "unauthorized")),
    ),
    f"{AUTH_PROJECT}.SpaceMcp.EmployeeActionFieldsTests": (
        "ReportsAddedRemovedAndDefinitionChangesWithExactWireShape",
        "CountsOmittedChangesAndKeepsOnlyOrdinalDisplayableIdentifiers",
        "ReportsRequiredMembershipAndIndependentOtherChanges",
        "ComparesImmediateDefinitionsAndExternalConstraintsWithoutExposingTheirContents",
        "MalformedOrMissingEvidenceReturnsOnlyUnavailable",
        "AcceptsExactly256PropertiesAndRequiredEntries",
        "NumericComparisonFailureAfterParentShortCircuitIsLocallyUnavailable",
        "SupportsSupplementaryIdentifiersAndExactUtf16Limit",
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
        "SeparateTitlesWireShapeIncludesBothNullableTitlesAndMetadata",
        "SeparateTitlesValidateIndependentlyAndLegacyKeepsOriginalPrecedence",
        "SeparateTitlesKeepExactUnicodeLimitsAndSuppressEachOverLimitField",
        ("SearchesOnlyTitlesVisibleInThatProjectionAndPreservesChangesFilter", "separateTitles: False"),
        ("SearchesOnlyTitlesVisibleInThatProjectionAndPreservesChangesFilter", "separateTitles: True"),
        ("PositionAndSearchPageBoundariesDependOnTheProjection", "separateTitles: False, pageSize: 20"),
        ("PositionAndSearchPageBoundariesDependOnTheProjection", "separateTitles: True, pageSize: 10"),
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
    f"{AUTH_PROJECT}.SpaceMcp.MemberActionPolicyTests": (
        "ExplicitServiceWideEmptyRestrictedAndUnavailablePoliciesAreDistinct",
        "DiscoveryAndDirectEvaluationUseOriginalOrdinalNameAndHideAbsentAndDeniedActions",
        "SeparateGrantsCanSelectDifferentActionsOnOneService",
        "IncoherentServiceScopeCannotAuthorizeEvenServiceWideMode",
        "MissingDuplicateMalformedAndInconsistentRulesFailWholePolicyClosed",
        "InvalidUnicodeInOneRuleInvalidatesItsSiblingsWithoutChangingValidNames",
        "RulesMustFitOneSharedUtf8NameBudget",
        "RestrictedDecisionRequiresCompleteCurrentObservationAndValidName",
        "ChangedRemovedRestoredAndDiscontinuousDefinitionsNeedFreshDecisions",
        "UnrelatedEditDoesNotInvalidateUnchangedSelectedActionOrPendingSelection",
        "PendingSelectionIsBoundToPolicyRevisionScopeGenerationAndActualName",
        "CompiledPolicyAndSnapshotIgnoreMutationsOfTheirInputCollections",
        "TenThousandRulesAreCompiledFromOneEnumerationAndAllActionsEvaluated",
        "DecisionsAndPendingSelectionsHaveBoundedDiagnosticsWithoutSourceOrCallerDetails",
        *(("EveryScopeFieldMustMatchPolicyAndObservation", f'field: "{field}"')
          for field in ("activation", "authorization", "account", "application", "client", "consumer", "space",
                        "server", "grant", "owner", "stamp", "organization", "activation version", "publication",
                        "source revision", "execution binding")),
    ),
    f"{AUTH_PROJECT}.SpaceMcp.MemberActionRulesTests": (
        "ServiceWideIsExplicitAndDistinctFromRestrictedWithNoSelections",
        "CanonicalBytesPreserveOrdinalNamesAndDotNetGuidLayoutWithoutSharingBuffers",
        "OnlyTheOriginalScopeAndEveryExactSelectedGenerationMatch",
        "InvalidEditsAndIncoherentScopesNeverBecomePolicies",
        "RejectNoncanonicalDuplicateTruncatedAndCorruptStorageAsAWhole",
        "BothLimitsAreInclusiveAndAnUnboundedSourceStopsAtTheFirstExcessRule",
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
    f"{PERSISTENCE_PROJECT}.GrantRepositoryTests": (
        "ApproveAccessRequest_ReplacesAGrantOfAnotherDefinition_InPostgres",
    ),
    f"{PERSISTENCE_PROJECT}.MemberActivationStorageTests": (
        "MemberCombinedLatestMigrationTargetMatchesSnapshot",
        "MagicLinkReturnPathPreservesEmployeeActionAndTransferHistory",
        "MemberCombinedUpgradePreservesActionHistoryAndSupportsBothFlags",
        "MemberCombinedUpgradeAcceptsOldAndNewPublisherRows",
        "MemberCombinedUpgradePreservesExistingOwnerFlagsWhenAddingEarlierEmployeeMigrations",
        "MemberCombinedUpgradePreservesExistingPublisherWhenAddingEarlierEmployeeMigrations",
        "MemberCombinedRefusedRollbackKeepsOwnerDecisionsAndOriginalActionIdentities",
        *(("MemberCombinedRollbackOrdersEachOwnerFlagBeforeDroppingColumns", f"server: {server}, session: {session}")
          for server, session in ((True, False), (False, True), (False, False))),
        "MemberCombinedRollbackRefusesAnOutdatedViewOfOwnerSettings",
        "MemberActionHttpOutputUpgradePreservesOrdinaryWritesAndLocalHistory",
        "MemberActionHttpOutputBindsOneWriteAndRollsBackMismatchesAndCoverage",
        "MemberActionHttpOutputRequiresReceiverInvocationAndNeverConfirmsSkipOrUncertainty",
        "MemberActionTransferUpgradePreservesOldWritersAndLocalHistory",
        "MemberActionTransferBindsOnePublicationAndRejectsOldClaimsAndMixedReceipts",
        "MemberActionTransferSerializesReceiverAdmissionAndWithholdingInBothOrders",
        "MemberActionTransferHasOneInitialRouteEvenAfterThePendingHoldClears",
        "MemberActionOutputUpgradeAndEmptyRollbackPreserveStartHistory",
        "MemberActionOutputBindsStartedAttemptAndPreservesInvocationHistory",
        "MemberActionStartUpgradeAndEmptyRollbackPreserveExistingApprovals",
        "MemberActionStartRequiresOriginalExecutionAndSingleUseReservation",
        "MemberActionStartRefusedRollbackPreservesCrossOrganizationIdentities",
        "MemberActionCapacitySeedsRetainedStartsAndPreservesPriorGrant",
        "MemberActionCapacityKeepsAnotherOrganizationMovingUnderRepeatedContention",
        "MemberActionCapacityKeepsPriorRepliesAndRejectsUnsafeRollback",
        "MemberActionCapacityIncludesWritersAroundUpgradeAndRejectsStaleSnapshots",
        *((method, f"commit: {commit}") for method in (
            "MemberActionCapacityOrdersTwoGrantsWithoutDelayingAnotherOrganization",
            "MemberActionCapacityOrdersFirstLimitBeforeRollback",
        ) for commit in (True, False)),
        "MemberToolObservationMigrationDropsOnlyReviewEvidenceAndCanBeReapplied",
        "MemberToolObservationMigrationEnforcesEvidenceShapeScopeAndRevision",
        "MemberToolObservationMigrationEnforcesStreamMarkerAndKeepsItsReceipt",
        "MemberToolObservationMigrationRecordsGapsIndependentlyOfStreamMarker",
        "MemberToolObservationMigrationRecordsReadHeadIndependentlyOfObservation",
        "MemberToolCompletionMigrationPreservesLegacyEvidenceAndAcceptsOldWriter",
        "MemberToolCompletionRecordsAcceptedAttemptsAndRollback",
        "MemberToolCompletionPreservesOnlyCompatibleHistory",
        "MemberToolCaptureMigrationPreservesLegacyEvidenceAndRollback",
        "MemberToolCaptureMigrationDatesInstancesIndependentlyOfRepeatsAndFailures",
        "MemberToolCaptureMigrationRejectsUnprovenTransfersAndAttempts",
        "MemberToolCaptureMigrationDoesNotDateDirectInsertOrWriterSuppliedTimes",
        "MemberActionPolicyMigrationInitializesOnlyMemberPairsAndAllowsPristineRollback",
        "MemberActionPolicyNeverRepairsAnUninitializedGrantByDowngrade",
        "MemberActionPolicyRejectsMalformedStateOrUnpairedChanges",
        "MemberActionPolicyTransitionsKeepImmutableReceiptsAndBlockDestructiveRollback",
        "MemberActionEnrollmentUpgradeAndRollbackPreserveCompatibleDecisions",
        "MemberActionEnrollmentApprovalIsImmutableAndDowngradePreservesWithdrawnApproval",
        "MemberActionEnrollmentRestrictedPolicyAppearsAtomicallyAndCannotWiden",
        "MemberActionEnrollmentRejectsIncompleteRestrictedIssuanceIncludingLegacyGrantLink",
        "MemberActionInventoryCountsStartsAndOutputStagesWithoutMultiplyingRows",
        "MemberActionInventoryTracksHoldsThroughTerminalAndUnknownStates",
        "MemberActionInventoryScopesOriginalGrantAndDistinguishesEmptyFromUnknown",
        "MemberActionInventoryBindsConfirmationToOriginalOpening",
        "MemberActionInventoryKeepsUnconfirmedSkipSeparateFromUncertainOutput",
        "MemberActionReceiverInventoryCorrelatesPublicationWithTheSameInvocation",
        "MemberActionReceiverInventoryFollowsOnlyTheOriginalApproval",
        "MemberActionTransferInventoryTracksOldestOpenClaim",
        "MemberActionTransferInventoryMatchesOnlyReturnedPublication",
        "MemberActionTransferInventoryKeepsOriginalApproval",
        "MemberActionHistorySizeTracksOneOrganizationAcrossRevocation",
        "MemberActionHistorySizeCountsOnlyLinkedTransfersAndHttpWrites",
        "MemberActionHistorySizeMeasuresIndependentRequestGrowth",
        "MemberActionHistorySizePreservesOrdinaryWriteReceiptsOnRetry",
        "MemberToolInventoryCountsSlotsAndEndedActivations",
        "MemberToolInventoryScopesMismatchesAndDistinguishesEmptyFromUnknown",
        "MemberToolInventoryTracksIndependentSlotAgesAcrossReadsAndScopes",
        "MemberToolInventoryCountsIndependentDurableKeys",
        "MemberRequestTransfersSeparateSenderFromReceiver",
        "MemberRequestTransfersKeepOriginalRequestAfterRevocation",
        "MemberRequestTransfersDistinguishMissingFromEmpty",
    ),
}
# A method count alone would accept a different theory input in place of a
# reviewed one. Boundary inputs use the length itself, never a truncated name.
PROFILE_EMAIL = "directory-record-z82@example.test"
PROFILE_CANDIDATES = (
    'null', '""', '"   "', f'"{PROFILE_EMAIL}"', '"another@example.test"', '"DIRECTORY-RECORD-Z82"',
    '"https://example.test/profile"', '"www.example.test"', '"urn:example:record"',
    r'"line\nbreak"', r'"null\0character"', '"hidden\u202enote"', '"line\u2028break"', '"para\u2029graph"',
    '"aad65481-20df-4b78-a845-b7c05d18eade"', '"aad6548120df4b78a845b7c05d18eade"',
    r'"hidden\udb40\udc01note"',
)
LOGIN_CASES = {
    f"{AUTH_PROJECT}.SigninRoleTests": (
        *(("VerifiedRegistration_CreatesNonAdminWithDefaultSpace", f'provider: {provider}, email: "{email}"')
          for provider, email in (("Google", "  Member@Example.Test  "), ("KoratSso", "member@example.test"),
                                  ("MagicLink", "member@example.test"))),
        "UnverifiedNewIdentity_CannotRegister",
        *(("ReturningIdentity_PreservesStoredRole", f"isAdmin: {admin}, emailVerified: {verified}")
          for admin in (False, True) for verified in (False, True)),
        *(("ReturningIdentity_UsesRoleRevokedInDatabase", f"emailVerified: {verified}") for verified in (False, True)),
        *(("VerifiedNewIdentity_PreservesRoleThroughPromptAndConfirmation",
           f"initialRole: {initial}, roleAtConfirmation: {at_confirmation}")
          for initial, at_confirmation in ((False, False), (True, True), (True, False))),
        *(("UnverifiedNewIdentity_CannotLinkToExistingAccount", f"isAdmin: {admin}") for admin in (False, True)),
        *(("SuspendedAccount_RejectsExistingAndNewIdentity", f"isAdmin: {admin}, newIdentity: {new}")
          for admin in (False, True) for new in (False, True)),
    ),
    f"{AUTH_PROJECT}.OrganizationWorkProfileTests": (
        *(("StandardIdTokenNameSeedsProfileAndPersonalSpace", f"matchesConfiguredEmail: {matches}") for matches in (False, True)),
        *(("SafeMappedNameTakesPrecedenceOverStandardName", f'standardName: "{name}"')
          for name in ("Standard Name", PROFILE_EMAIL)),
        *(("UnsafeMappedNameFallsBackToUsableStandardName", f'mappedName: "{name}"')
          for name in ("   ", PROFILE_EMAIL, "https://example.test/profile", "  DIRECTORY-RECORD-Z82  ")),
        *(("ConflictingClaimsDoNotSeedAnAmbiguousName", f'claimType: "{claim}"') for claim in ("name", "unique_name")),
        "ConflictingMappedNamesFallBackToUnambiguousStandardName",
        "ReturningOidcSigninPreservesChosenDisplayName",
        *(("UnsafeOrMissingIdTokenNameDoesNotBecomePersonalSpaceTitle",
           f'candidate: {candidate}, claimType: "{claim}", matchesConfiguredEmail: {matches}')
          for candidate in PROFILE_CANDIDATES
          for claim in (("name",) if candidate == "null" else ("name", "unique_name"))
          for matches in ((False, True) if claim == "name" and candidate in ("null", f'"{PROFILE_EMAIL}"') else (False,))),
        *(("LongDirectoryNameDoesNotBecomePersonalSpaceTitle", f'length: {length}, claimType: "{claim}"')
          for length in (81, 101, 257) for claim in ("name", "unique_name")),
        "FullLengthDirectoryNameIsPreserved",
        *(("MissingNameUsesTitleIndependentOfProviderSubject", f'subject: "{subject}"')
          for subject in ("Member", "directory-record-z82")),
    ),
    f"{AUTH_PROJECT}.UserProvisioningTests": (
        "CreateUserWithDefaultSpaceAsync_CreatesUserSpaceAndOwnerMember",
        "CreateUserWithDefaultSpaceAsync_SetsExpectedFields",
        *(("NewSpaceUsesTheOriginalNameWithoutAddingWords", f'supplied: "{name}", expected: "{name.strip()}"')
          for name in ("  Боб O’Райли  ", "Ana O'Connor", "李 明", "Мария · فريق", "default", "Leo's space")),
        *(("UnusableNameGetsAnIndependentTitleWithoutChangingTheProfile", f"supplied: {name}")
          for name in ('null', '""', '" "', '"person@example.test"', '" ANOTHER@example.test "',
                       '"https://example.test"', '"www.example.test"', '"urn:test:123"', r'"abc\n"',
                       '"abc\u202edef"', r'"abc\udb40\udc01def"', '"58a5f50b-4172-4842-919e-328672d32df8"')),
        "CreateUserWithDefaultSpaceAsync_TwoUsers_GetDistinctSpaces",
    ),
    f"{INTEGRATION_PROJECT}.SpaceMcpOAuth.KoratAuthorizeConsentPageTests": (
        "Unauthenticated_RedirectsToSignin_WithReturnUrl",
        "Unauthenticated_SigninReturnUrl_RoundTrips_BackToAuthorize",
        "IdentityScopeRequested_IsRejected_NeverRendersConsent",
        "NonOwner_IsRejected_AccessDenied",
        "ForeignOriginResource_IsRejected_InvalidTarget",
        "OwnerWithValidRequest_GetsConsentPage",
        "SharedResource_ShowsOnlyOwnedSpaces_AndRequiresChoiceForMultiple",
        "SharedResource_DenyAndInvalidSelectionsDoNotIssueCode",
        "OwnerWithOfflineAccessScope_GetsConsentPage",
        "ConsentPost_AntiforgeryFailure_SelfHealsOnce_ThenOneShot400",
    ),
    f"{INTEGRATION_PROJECT}.Auth.GitHubSigninFlowTests": (
        "GitHubSignin_MatchingConfiguredEmail_IsProvisionedAsRegularUserAndLandsInApp",
        "GitHubSignin_DifferentConfiguredEmail_IsProvisionedAsRegularUserAndLandsInApp",
    ),
    f"{INTEGRATION_PROJECT}.Auth.PendingLinkConfirmTests": (
        "Confirm_WithValidPendingCookie_AddsTheExternalLogin",
        "Confirm_Twice_DoesNotCreateASecondIdentityRow",
        "Confirm_WithoutPendingCookie_LinksNothing",
        "Confirm_WithForgedPendingCookie_LinksNothing",
        "Confirm_AfterUserIsSuspended_DoesNotLinkOrCreateAnotherSession",
        "Cancel_RemovesThePendingLink_WithoutLinking",
    ),
    SPACE_OVERVIEW_CLASS: PRODUCT_CASES[SPACE_OVERVIEW_CLASS],
}
SUITES = {
    AUTH_PROJECT: (
        "OrganizationPublicationWebTests", "OrganizationSharingWebTests", "OrganizationSsoProofTests",
        "SigninRoleTests", "OrganizationWorkProfileTests", "UserProvisioningTests", "MemberEntryConfigurationTests",
        "WorkAppReturnGrainTests", "PendingLinkBrowserTests", "MagicLinkReturnPathMigrationTests", "MagicLinkConcurrentIssueTests",
        "MemberConsentPageTests", "SentryScrubTests", "AuditChainTests", "AuditDetailsTests",
        "WebLanguageTests", "ResendEmailSenderTests", "ResendEmailChangeEmailSenderTests",
        "PublicationSourceRevisionTests", "SpaceMcp.SharedServiceAccessTests", "SpaceMcp.PublicationReviewTests",
        "SpaceMcp.SpaceMcpTelemetryTests", "SpaceMcp.SpaceMcpToolLogTelemetryTests", "SpaceMcp.ConsumerDeliveryLegTests",
        "SpaceMcp.SessionAdmissionCharacterizationTests", "SpaceMcp.MemberCatalogTests",
        "SpaceMcp.ToolMetadataTests", "SpaceMcp.MemberToolDefinitionTests",
        "SpaceMcp.MemberToolSnapshotTests", "SpaceMcp.MemberToolComparisonTests", "SpaceMcp.MemberActionPolicyTests",
        "SpaceMcp.MemberActionRulesTests",
        "SpaceMcp.EmployeeActionComparisonTests", "SpaceMcp.EmployeeActionFieldsTests",
        "SpaceMcp.MemberToolWitnessTests", "MemberToolWorkerTests",
        "SpaceMcp.ConsumerSessionPageTests", "NatsUrlTests", "HttpDispatchTests", "SessionRoutingTableTests",
        "HttpMcpClientNotificationTests", "NatsRecipientIntegrationTests",
    ),
    "Korat.Cli.Tests": (
        "MemberPublisherDispatchTests", "SessionBridgeRoutingTests", "ResolvedSpaceIdTests",
        "PublisherProcessExitTests", "ConnectorOutputTests", "ToolMetadataTests",
        *(("UnixConnectorOutputTests",) if sys.platform in ("linux", "darwin") else ()),
    ),
    "Korat.Protocol.Tests": ("RelayFrameLegacyCompatTests",),
    "Korat.Cloud.ContractTests": (
        "AccessRequestDefinitionChangeContractTests", "MemberPublisherContractTests", "PublisherRegistrationTests",
    ),
    INTEGRATION_PROJECT: (
        "SpaceMcpOAuth.KoratAuthorizeConsentPageTests", "Auth.GitHubSigninFlowTests", "Auth.PendingLinkConfirmTests",
        "SpaceOverviewTests", "Auth.EmailSignInPageTests", "HttpMcpProxyGrainTests",
    ),
    PERSISTENCE_PROJECT: (
        "DbEnforcedInvariantsTests", "OrganizationDirectoryTests", "McpServerHttpCloudPostgresTests",
        "SpaceMcpSentinelReaperPostgresTests", "GrantRepositoryTests", "MemberActivationStorageTests",
    ),
}


def check_trx(
    path: Path, required: set[str], *, required_cases: dict[str, tuple[str | tuple[str, str], ...]] | None = None,
    discovered: dict[str, tuple[str, str]] | None = None,
) -> None:
    if required_cases is None:
        required_cases = {PILOT_WEB_CLASS: PILOT_WEB_CASES}
    required_cases = {**required_cases, **LOGIN_CASES}

    # A workflow can select just a few methods from a large partial class.
    # Require the exact argument rows for those methods, allowing other methods to run.
    expected = {}
    verified = {}
    for name in sorted(required.intersection(required_cases)):
        verified[name] = []
        for case in required_cases[name]:
            method, arguments = case if isinstance(case, tuple) else (case, None)
            label = method if arguments is None else f"{method}({arguments})"
            expected.setdefault(f"{name}.{method}", set()).add(f"{name}.{label}")
            verified[name].append(label)
    check_details = bool(expected) or discovered is not None
    root = ET.parse(path).getroot()
    if discovered is not None:
        if not discovered or root.tag.split("}")[-1] != "TestRun":
            raise ValueError(f"{path.name} requires a nonempty discovery and one test run")
        for container, child in (("TestDefinitions", "UnitTest"), ("Results", "UnitTestResult"),
                                 ("TestEntries", "TestEntry")):
            nodes = root.findall(f"./{{*}}{container}")
            if (len(nodes) != 1 or len(nodes[0]) != len(discovered)
                    or len(root.findall(f".//{{*}}{child}")) != len(discovered)
                    or any(row.tag.split("}")[-1] != child for row in nodes[0])):
                raise ValueError(f"{path.name} has an incomplete or unexpected {container} section")
    definitions = {}
    for test in root.findall("./{*}TestDefinitions/{*}UnitTest"):
        test_id = test.get("id", "")
        methods = test.findall("{*}TestMethod")
        if not test_id.strip() or len(methods) != 1:
            raise ValueError(f"{path.name} has an incomplete test definition")
        if test_id in definitions:
            raise ValueError(f"{path.name} has a duplicate test definition")
        method = methods[0]
        definitions[test_id] = (method.get("className", "").split(",")[0], method.get("name"), test.get("name"))

    if discovered is not None:
        from uuid import UUID

        actual = {key: (f"{name}.{method}", display) for key, (name, method, display) in definitions.items()}
        if actual != discovered:
            raise ValueError(f"{path.name} test definitions differ from discovery")
        # Same-title theory rows can have distinct test IDs but share a
        # copied result. Bind each test to a single, unique execution in
        # all three sections, independently of their order in the report.
        executions = {}
        if len(root.findall(".//{*}Execution")) != len(discovered):
            raise ValueError(f"{path.name} has unexpected execution records")
        for test in root.findall("./{*}TestDefinitions/{*}UnitTest"):
            records = test.findall("{*}Execution")
            if len(records) != 1:
                raise ValueError(f"{path.name} requires one execution per test")
            execution = records[0].get("id", "")
            try:
                identifier = UUID(execution)
            except ValueError:
                raise ValueError(f"{path.name} has an invalid execution ID") from None
            if not identifier.int or str(identifier) != execution:
                raise ValueError(f"{path.name} has an invalid execution ID")
            executions[test.get("id")] = execution
        if len(set(executions.values())) != len(discovered):
            raise ValueError(f"{path.name} reuses an execution for different tests")
        for section in ("TestEntries", "Results"):
            links = {row.get("testId"): row.get("executionId") for row in root.find(f"{{*}}{section}")}
            if links != executions:
                raise ValueError(f"{path.name} has inconsistent {section} execution IDs")

    passed = Counter()
    seen_ids = set()
    seen_rows = set()
    for result in root.findall("./{*}Results/{*}UnitTestResult"):
        test_id = result.get("testId")
        name, method, display = definitions.get(test_id, (None, None, None))
        if name not in required or result.get("outcome") != "Passed":
            raise ValueError(f"{path.name} has an unexpected result for {name}: {result.get('outcome')}")
        passed[name] += 1
        if not check_details:
            continue
        key = f"{name}.{method}"
        row = result.get("testName", "")
        if test_id in seen_ids:
            raise ValueError(f"{path.name} has a duplicate result for {key}")
        seen_ids.add(test_id)
        # VSTest can shorten a long xUnit definition to 444 characters and an
        # ellipsis while keeping the full result name. Escaped Unicode can make
        # that prefix longer in XML. Never accept a shortened required label.
        shortened = (
            key not in expected and name not in LOGIN_CASES and name != TOOL_LOG_CLASS
            and display and display.endswith("···") and 447 <= len(display) < len(row)
            and display.startswith(key + "(") and row.startswith(display[:-3])
        )
        if not method or (row != display and not shortened) or row.partition("(")[0] != key:
            raise ValueError(f"{path.name} has an inconsistent test identity for {key}")
        if (name in LOGIN_CASES and key not in expected) or (key in expected and row not in expected[key]):
            raise ValueError(f"{path.name} has an inconsistent test identity for {key}")
        if key in expected:
            if row in seen_rows:
                raise ValueError(f"{path.name} has a duplicate result for {key}")
            seen_rows.add(row)
    missing = required.difference(passed)
    if missing:
        raise ValueError(f"{path.name} lacks passing results for {', '.join(sorted(missing))}")
    if check_details:
        summaries = root.findall("./{*}ResultSummary")
        counters = root.findall("./{*}ResultSummary/{*}Counters")
        total = str(sum(passed.values()))
        expected_counts = {"total", "executed", "passed"}
        if (len(summaries) != 1 or summaries[0].get("outcome") not in {"Completed", "Passed"}
                or len(counters) != 1 or any(counters[0].get(key) != total for key in expected_counts)
                or any(value != "0" for key, value in counters[0].attrib.items() if key not in expected_counts)):
            raise ValueError(f"{path.name} has an incomplete or inconsistent run summary")
        for test_id, (name, method, _) in definitions.items():
            if test_id not in seen_ids:
                raise ValueError(f"{path.name} has no result for {name}.{method}")
    for method, rows in expected.items():
        if rows - seen_rows:
            raise ValueError(f"{path.name} expected one passing result for each case of {method}")
    for name, labels in verified.items():
        if name.startswith(AUTH_PROJECT + "."):
            print(f"{name} verified {len(labels)} required cases")
        elif name not in LOGIN_CASES or name == SPACE_OVERVIEW_CLASS:
            methods = sorted({label.partition("(")[0] for label in labels})
            print(f"Verified scenarios in {name}: {', '.join(methods)}")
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
    partition_auth: bool = False,
) -> None:
    if partition_auth and (auth_postgres_bin is None or project not in (None, AUTH_PROJECT)):
        raise ValueError("Partitioning requires Auth in the selection and a PostgreSQL 16 bin directory")
    directory.mkdir(parents=True, exist_ok=False)
    for suite in (project,) if project is not None else SUITES:
        if partition_auth and suite == AUTH_PROJECT:
            # Some workflows load only check_trx via runpy in isolated Python.
            # Import the release-specific runner only for this invocation.
            from auth_parts import run_all

            print(f"Starting {suite}", flush=True)
            started = time.monotonic()
            try:
                run_all(directory / "auth", auth_postgres_bin)
            finally:
                print(f"Finished {suite} in {time.monotonic() - started:.1f}s", flush=True)
            continue
        run_suite(
            directory, suite, auth_postgres_bin=auth_postgres_bin,
            persistence_postgres_bin=persistence_postgres_bin,
        )


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--project", choices=SUITES, help="Run a single product test project")
    parser.add_argument("--partition-auth", action="store_true", help="Run Auth parts in separate test processes")
    parser.add_argument("--auth-postgres-bin", type=Path, help="PostgreSQL 16 bin directory for the Auth suite")
    parser.add_argument(
        "--persistence-postgres-bin", type=Path, help="PostgreSQL 16 bin directory for the Persistence suite",
    )
    args = parser.parse_args()
    main(
        args.directory.resolve(), project=args.project, auth_postgres_bin=args.auth_postgres_bin,
        persistence_postgres_bin=args.persistence_postgres_bin, partition_auth=args.partition_auth,
    )
