"""Exercise the per-scenario release checks without a broker or a database."""
from contextlib import redirect_stdout
import io
from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET

from check_product_tests import (
    AUTH_PROJECT, INTEGRATION_PROJECT, LOGIN_CASES, PILOT_WEB_CASES, PRODUCT_CASES, SUITES, check_trx,
)


ROLE = "Korat.Auth.Tests.SigninRoleTests"
PROFILE = "Korat.Auth.Tests.OrganizationWorkProfileTests"
PROVISION = "Korat.Auth.Tests.UserProvisioningTests"
MEMBER_ENTRY = "Korat.Auth.Tests.MemberEntryConfigurationTests"
CONSENT = "Korat.Cloud.IntegrationTests.SpaceMcpOAuth.KoratAuthorizeConsentPageTests"
GITHUB_SIGNIN = "Korat.Cloud.IntegrationTests.Auth.GitHubSigninFlowTests"
PENDING_LINK = "Korat.Cloud.IntegrationTests.Auth.PendingLinkConfirmTests"
OVERVIEW = "Korat.Cloud.IntegrationTests.SpaceOverviewTests"
# Reviewed methods and row counts are independent of the checker's manifest.
AUTH_LOGIN_EXPECTED = {
    ROLE: (
        ("VerifiedRegistration_CreatesNonAdminWithDefaultSpace", 3),
        ("UnverifiedNewIdentity_CannotRegister", 1),
        ("ReturningIdentity_PreservesStoredRole", 4),
        ("ReturningIdentity_UsesRoleRevokedInDatabase", 2),
        ("VerifiedNewIdentity_PreservesRoleThroughPromptAndConfirmation", 3),
        ("UnverifiedNewIdentity_CannotLinkToExistingAccount", 2),
        ("SuspendedAccount_RejectsExistingAndNewIdentity", 4),
    ),
    PROFILE: (
        ("StandardIdTokenNameSeedsProfileAndPersonalSpace", 2),
        ("SafeMappedNameTakesPrecedenceOverStandardName", 2),
        ("UnsafeMappedNameFallsBackToUsableStandardName", 4),
        ("ConflictingClaimsDoNotSeedAnAmbiguousName", 2),
        ("ConflictingMappedNamesFallBackToUnambiguousStandardName", 1),
        ("ReturningOidcSigninPreservesChosenDisplayName", 1),
        ("UnsafeOrMissingIdTokenNameDoesNotBecomePersonalSpaceTitle", 35),
        ("LongDirectoryNameDoesNotBecomePersonalSpaceTitle", 6),
        ("FullLengthDirectoryNameIsPreserved", 1),
        ("MissingNameUsesTitleIndependentOfProviderSubject", 2),
    ),
    PROVISION: (
        ("CreateUserWithDefaultSpaceAsync_CreatesUserSpaceAndOwnerMember", 1),
        ("CreateUserWithDefaultSpaceAsync_SetsExpectedFields", 1),
        ("NewSpaceUsesTheOriginalNameWithoutAddingWords", 6),
        ("UnusableNameGetsAnIndependentTitleWithoutChangingTheProfile", 12),
        ("CreateUserWithDefaultSpaceAsync_TwoUsers_GetDistinctSpaces", 1),
    ),
}
INTEGRATION_LOGIN_EXPECTED = {
    CONSENT: (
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
    GITHUB_SIGNIN: (
        "GitHubSignin_MatchingConfiguredEmail_IsProvisionedAsRegularUserAndLandsInApp",
        "GitHubSignin_DifferentConfiguredEmail_IsProvisionedAsRegularUserAndLandsInApp",
    ),
    PENDING_LINK: (
        "Confirm_WithValidPendingCookie_AddsTheExternalLogin",
        "Confirm_Twice_DoesNotCreateASecondIdentityRow",
        "Confirm_WithoutPendingCookie_LinksNothing",
        "Confirm_WithForgedPendingCookie_LinksNothing",
        "Confirm_AfterUserIsSuspended_DoesNotLinkOrCreateAnotherSession",
        "Cancel_RemovesThePendingLink_WithoutLinking",
    ),
    OVERVIEW: (
        "Get_ReturnsOnlyTheCallersOwnSpaceContents",
        "Get_CarriesThePresenceContract_TheConsoleComputesFrom",
        "Get_Unauthenticated_Returns401",
    ),
}
PUBLICATION = "Korat.Auth.Tests.OrganizationPublicationWebTests"
QUEUED_WORKER = "QueuedRemovalWorkerStopsTheOriginalReceiverAndKeepsFreshApproval"
QUEUED_SCHEDULED = "QueuedRemovalScheduledRecoveryKeepsPeerAndFreshApproval"
WITHDRAWAL = "WithdrawalCheckUsesOnlyTheOriginalRequestAndStoredDecisionOnBothHosts"
# VSTest uses these exact parameter names, order, capitalization and spacing.
QUEUED_SUFFIXES = (
    "(self: False, interrupted: False)",
    "(self: False, interrupted: True)",
    "(self: True, interrupted: False)",
    "(self: True, interrupted: True)",
)
# Spell out the reviewed xUnit rows independently of the validator's row set.
MEMBER_PILOT_EXPECTED = {
    "MemberPilotResumesAfterApprovalAndReadsTheReviewedSource": (
        "(fixedOwnerUrl: False, implicitCallback: False)",
        "(fixedOwnerUrl: True, implicitCallback: False)",
        "(fixedOwnerUrl: False, implicitCallback: True)",
        "(fixedOwnerUrl: True, implicitCallback: True)",
    ),
    "MemberPilotTurnedOffKeepsOwnerAndStopsPendingEmployeeExchange": (
        "(previouslyConnected: False)",
        "(previouslyConnected: True)",
    ),
    "MemberPilotOwnerRevocationWhileOffPreservesPeerOnEnable": (
        "(alreadyConfirmed: False)", "(alreadyConfirmed: True)",
    ),
    "MemberPilotKeepsOneConnectionWhenTwoScopeSetsAreApproved": ("",),
    "MemberPilotIsOffByDefaultEvenWithAllSupportingServices": ("",),
    "MemberPilotWaitsForTheWholeMigrationHistoryBeforeSeeding": ("",),
    "MemberPilotSetupMatchesOnlyTheSelectedApprovedPublicationAndRegisteredClient": ("",),
    "MemberPilotScopeFollowsTheSelectedSourceAndApplication": (
        '(changed: "OrganizationId")', '(changed: "SpaceId")', '(changed: "ServerId")',
        '(changed: "SourceRevision")', '(changed: "RedirectUri")', '(changed: "ClientId")',
    ),
    "ClientRestartComparesExactCallbackStringsAndRestoresTheSeededRequirements": ("",),
    "ClientRestartPreservesApprovalOnlyForUnchangedRegistration": (
        "(changeCallback: False)", "(changeCallback: True)",
    ),
    "WorkSignInIsHiddenWithoutOrganizationSetup": (
        '(key: "Organizations:Enabled", value: "false")',
        '(key: "Organizations:LinkedAccountsIssuer", value: "https://other.example.test")',
        '(key: "Sso:ClientId", value: null)',
    ),
    "WorkSignInReturnsToTheSameAppRequestWithoutIssuingAccess": ("",),
    "WorkSignInAfterOwnerRevocationKeepsOnlyTheColleagueApproval": ("",),
}
MEMBER_PILOT_ROWS = tuple(method + suffix for method, suffixes in MEMBER_PILOT_EXPECTED.items() for suffix in suffixes)
MEMBER_ENTRY_ROWS = (
    "ServiceEntryIsDisabledByDefault(enabled: null)",
    'ServiceEntryIsDisabledByDefault(enabled: "false")',
    "DisabledServiceEntryPreservesTheLegacyFixedScope(enabled: null)",
    'DisabledServiceEntryPreservesTheLegacyFixedScope(enabled: "false")',
    "ServiceEntryAcceptsMultipleServiceTargetsForOnlyTheSelectedClientAndCallback",
    'ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(key: "Organizations:MemberEntry:ClientId", value: null)',
    'ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(key: "Organizations:MemberEntry:ClientId", value: "another-client")',
    'ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(key: "Organizations:MemberEntry:RedirectUri", value: " ")',
    'ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(key: "Organizations:MemberEntry:RedirectUri", value: "https://CLIENT.example.test/oauth/callback")',
    'ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(key: "Organizations:MemberEntry:RedirectUri", value: "https://client.example.test/oauth/unregistered")',
    'ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(key: "Organizations:MemberHttpCoverageEnabled", value: "false")',
    'ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(key: "Organizations:MemberExpiryEnabled", value: "false")',
    'ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(key: "Organizations:MemberRecoveryEnabled", value: null)',
    'ServiceEntryRequiresAnExactRegistrationAndSupportingSettings(key: "Organizations:MemberCompletionEnabled", value: "false")',
    'ServiceEntryRequiresTheSameEnvironmentAsLegacyPilot(environment: "Development")',
    'ServiceEntryRequiresTheSameEnvironmentAsLegacyPilot(environment: "Testing")',
    "ServiceEntryCannotBeCombinedWithAnEnabledLegacyPilot",
    'ServiceEntryRejectsLeftoverCustomerScopeSettings(key: "Organizations:MemberEntry:OrganizationId")',
    'ServiceEntryRejectsLeftoverCustomerScopeSettings(key: "Organizations:MemberEntry:SpaceId")',
    'ServiceEntryRejectsLeftoverCustomerScopeSettings(key: "Organizations:MemberEntry:ServerId")',
    'ServiceEntryRejectsLeftoverCustomerScopeSettings(key: "Organizations:MemberEntry:SourceRevision")',
    'ServiceEntryRejectsLeftoverCustomerScopeSettings(key: "Organizations:MemberPilot:OrganizationId")',
    'ServiceEntryRejectsLeftoverCustomerScopeSettings(key: "Organizations:MemberPilot:SpaceId")',
    'ServiceEntryRejectsLeftoverCustomerScopeSettings(key: "Organizations:MemberPilot:ServerId")',
    'ServiceEntryRejectsLeftoverCustomerScopeSettings(key: "Organizations:MemberPilot:SourceRevision")',
    "DisabledLegacyScopeDoesNotEnableServiceEntry",
    "DisabledServiceEntryDoesNotBroadenAnInvalidLegacyPilot",
)
OWNER_RECOVERY_EXPECTED = {
    "RecoverExactlyOnePublicationAfterMemberPause": (
        '(role: "publisher", local: False)', '(role: "publisher", local: True)',
        '(role: "reviewer", local: False)', '(role: "reviewer", local: True)',
    ),
    "OwnerRecoveryUsesOnlyCurrentOriginalAssignments": (
        '(role: "publisher")', '(role: "reviewer")', '(role: "recipient")',
    ),
    "OwnerRecoveryRequiresUnchangedValidSource": (
        '(change: "definition")', '(change: "replacement")', '(change: "profile")', '(change: "invalidated")',
    ),
}
LASTING_ACCESS_EXPECTED = {
    "ConfirmedAccessOutlivesItsRequestButALateConfirmationIsRefused": ("(inTime: True)", "(inTime: False)"),
    "AccessUsedForAMonthEndsOnlyForThePersonWhoseApprovalIsRevoked": ('(by: "owner")', '(by: "employee")'),
    "AccessSurvivesAMonthWithoutUseButTheAppNeedsANewApproval": ("",),
    "AccessUntilRevokedStillEndsWithWhatItWasApprovedFor": (
        '(change: "publication withdrawn")', '(change: "service changed")', '(change: "assignment closed")',
        '(change: "member paused")', '(change: "registration changed")',
    ),
    "ARepeatedRequestOrAnOldCommandCannotReplaceOrRestoreLastingAccess": ("",),
    "TheExpirySweepEndsDatedAccessAndLeavesLastingAccessToItsOwner": (
        "(revokedFirst: False)", "(revokedFirst: True)",
    ),
}
LASTING_ACCESS_ROWS = tuple(method + suffix for method, suffixes in LASTING_ACCESS_EXPECTED.items()
                            for suffix in suffixes)
ASSIGNMENT_EXPECTED = {
    "PublicationActorSerializesAssignmentsAndRestoresReview": ("",),
    "PublicationActorRollsBackFailedAudit": ("",),
    "PublicationActorKeepsOriginalAuditAfterLostReply": ("",),
    "PublicationActorChecksCurrentSource": ("",),
    "ConsentActor_HttpSubmitAndDeclinePersistOnceWithoutGrant": ("",),
    "ConsentActor_ReactivationAndWriteFailurePreserveAttemptOutcome": ("",),
    "ConsentActor_LostReplyDoesNotDuplicateOrIssueAccess": ("",),
    "ConsentActor_LostCommitConfirmationReloadsDecision": ("",),
    "ConsentActor_LostCancelReplyDoesNotMentionASentRequestOrChangeEarlierOnes": ("",),
    "ConsentActor_WithdrawalAfterDisplayPreventsSubmission": ("",),
    "RegisteredEntryOwnerClosureDropsADelayedReadAndPreservesIndependentSessions": (
        "(fixedUrl: False)", "(fixedUrl: True)",
    ),
    "RegisteredEntryOwnerClosureDropsOnlyTheDelayedEmployeeSourceRead": (
        "(fixedUrl: False)", "(fixedUrl: True)",
    ),
    "AssignmentRetirementPreservesColleaguePersonalSpaceAndOtherOrganization": ("",),
    "ConfirmationActor_OnlyTheApprovedEmployeeAndApplicationCanPrepare": ("",),
    "ConfirmationActor_PersistsPlanOnceAcrossReplayAndReactivation": ("",),
    "ConfirmationActor_TwoFreshAttemptsIssueOnlyOneCode": ("",),
    "ConfirmationActor_RevocationBetweenPlanAndWriteBlocksIssuance": ("",),
    "ConfirmationActor_TimeoutAndMismatchedPlanCannotReachIssuerButFreshAttemptCan": ("",),
    "ConfirmationActor_ConsumedApprovalCannotProduceAnotherPlanAfterLostCommitAcknowledgement": ("",),
    "InvalidationCompletionHostedRequiresExplicitOptInAfterOwnerClosesAssignment": (
        "(enabled: False)", "(enabled: True)",
    ),
    "LiveDirectoryExpiryRemovalOrSuspensionAndRejoinNeverRestoreAnOldGeneration": (
        "(suspended: False)", "(suspended: True)",
    ),
    "OwnerRegistersHttpsServiceAndSubmitsItForIndependentReviewOnRunningHub": ("",),
    "RestoringOldSourceAndReinvitingTheSameRecipientCannotRestorePriorApproval": ("",),
    "RequestActor_HttpOwnerDecisionsAndRevoke": ("",),
    "RequestActor_HttpEmployeeWithdrawalSurvivesApprovalRace": ("",),
    "RequestActor_HttpAuditFailureAndReactivation": ("",),
    "RequestActor_HttpLostCommitConfirmation": ("",),
    "RequestActor_ExpiryDuringApprovalAndReplacementKeepTheOriginalClosed": ("",),
    "RequestActor_HttpUnavailableBeforeWrite": ("",),
    "RequestActorChecksVersionAndOwnerOnEveryDecision": ("",),
    "RequestActorChecksCurrentSourceAfterActivation": ("",),
    "RequestActorChecksCurrentRecipientMembershipAfterActivation": ("",),
    "RequestActorChecksBrowserSessionAfterHttpAuthentication": ("",),
    "RequestActor_RevocationStopsOnlyTheTargetEmployeeRead": (
        "(ownerRevokes: False)", "(ownerRevokes: True)",
    ),
}
ASSIGNMENT_ROWS = tuple(method + suffix for method, suffixes in ASSIGNMENT_EXPECTED.items() for suffix in suffixes)
OWNER_REVOCATION_EXPECTED = {
    "OwnerRevocationKeepsOtherRunbookSessionsForTheSameEmployee": ("",),
    "OwnerRevocationRetiresTheConfirmationCommittedWhileItWaited": ("",),
    "OwnerRevocationRequiresCurrentOwnerAndApprovedVersion": ("",),
    "OwnerRevocationBeforeConfirmationRejectsOldFormAndAllowsFreshApproval": ("",),
    "OwnerRevocationCompletionAfterRestartPreservesFreshApproval": (
        "(reapproveBeforeCheckpoint: False)", "(reapproveBeforeCheckpoint: True)",
    ),
    "OwnerRevocationRejectsStaleAuthority": (
        '(changed: "publication")', '(changed: "recipient")', '(changed: "registration")',
    ),
    "OwnerRevocationKeepsSecondAppReadingTheSamePublication": ("",),
    "OwnerRevocationRetiresOnlySelectedApprovalAndPreservesIndependentAccess": (
        "(exchanged: False)", "(exchanged: True)",
    ),
    "OwnerRevocationStopsQueuedDeliveryForOneApproval": (
        "(scheduled: False, interrupted: False)", "(scheduled: False, interrupted: True)",
        "(scheduled: True, interrupted: False)", "(scheduled: True, interrupted: True)",
    ),
    "OwnerRevocationWithholdsQueuedReplyWhenCloseNoticeFails": (
        "(interrupted: False)", "(interrupted: True)",
    ),
    "OwnerRevocationAfterRestartWaitsForSelectedAppResponse": (
        "(revokeSecond: False)", "(revokeSecond: True)",
    ),
}
COMPLETION_RESPONSE_EXPECTED = {
    "InvalidationCompletionResponseRequiresEveryConfirmationForAnOpeningWithoutABackend": (
        '(last: "response")', '(last: "receiver")', '(last: "registration")',
    ),
}
REQUEST_CASES = (
    "MemberEntryOnboardsTwoOrganizationsOnOneRunningHostAndPreservesExistingSessions",
    "SharedMemberEntryOffersCodexConfigurationForEachReviewedPublication",
    "MemberImpactCountsDistinctApprovedRecipientsAndPendingReviewsAcrossRoles",
    "MemberImpactExcludesReplacedWithdrawnInvalidatedAndUnsubmittedPublications",
    "MemberImpactDuringApprovalUsesOneSnapshotAndRefreshesBeforePause",
    "MemberImpactUnavailableStillAllowsImmediatePause",
    "MemberImpactExpiresWithDirectoryEvenForLocalReviewer",
    "MemberImpactFollowsCatalogAcrossClockCorrections",
    "MemberImpactDiscardsResultsWhenAdministratorProofExpiresAtCommit",
    "ConnectionAttemptRecordsOnlyTheExactConfirmedRequestForBothInboxReaders",
    "WithdrawalCheckKeepsTheInboxReadableAcrossHistoryUpgradeAndRollback",
    "RequestAfterOwnerDenialNeedsANewRequestAndEmployeeConfirmation",
    "RequestReferenceRemainsTheSameWhenApprovalBecomesReadyAndIsConsumed",
    "RequestReturnStopsShowingApprovalAtItsOriginalDeadlineWithoutExpiringTheRowOnGet",
)
IMPACT = "MemberPauseBreaksOnlyDependentPublicationApprovalsEvenAfterResume"
PILOT_WEB_EXPECTED = (
    "PilotWebAnOpenConfirmationSurvivesHostReplacementWithoutReissuingPeerAccess",
    "PilotWebOwnerSeesOneCompletionAfterMissedStopAndInterruptedConfirmation",
    "PilotWebWithdrawalKeepsOnlyTheOtherOpenConfirmation",
    "PilotWebBothEmployeesConfirmTheirOriginalPages",
)
EMPLOYEE_ROWS = (
    *PILOT_WEB_EXPECTED,
    IMPACT + '(role: "publisher")',
    IMPACT + '(role: "reviewer")',
    IMPACT + '(role: "recipient")',
    IMPACT + '(role: "reviewerAndRecipient")',
    *REQUEST_CASES,
    WITHDRAWAL + "(legacyExecution: False)",
    WITHDRAWAL + "(legacyExecution: True)",
    *MEMBER_PILOT_ROWS,
    *(method + suffix for method, suffixes in OWNER_RECOVERY_EXPECTED.items() for suffix in suffixes),
    *ASSIGNMENT_ROWS,
    *LASTING_ACCESS_ROWS,
    *(method + suffix for method, suffixes in OWNER_REVOCATION_EXPECTED.items() for suffix in suffixes),
    *(method + suffix for method, suffixes in COMPLETION_RESPONSE_EXPECTED.items() for suffix in suffixes),
    *(method + suffix for method in (QUEUED_WORKER, QUEUED_SCHEDULED) for suffix in QUEUED_SUFFIXES),
)


def product_rows(name):
    if name in INTEGRATION_LOGIN_EXPECTED:
        yield from INTEGRATION_LOGIN_EXPECTED[name]
    elif name == MEMBER_ENTRY:
        yield from MEMBER_ENTRY_ROWS
    elif name in AUTH_LOGIN_EXPECTED:
        for method, count in AUTH_LOGIN_EXPECTED[name]:
            if count == 1:
                yield method
                continue
            arguments = [case[1] for case in LOGIN_CASES[name] if isinstance(case, tuple) and case[0] == method]
            if len(set(arguments)) != count:
                raise AssertionError(f"Expected {count} distinct inputs for {method}")
            for args in arguments:
                yield f"{method}({args})"
    else:
        yield "OrdinaryPassingTest"
        if name == PUBLICATION:
            yield from EMPLOYEE_ROWS
        for case in PRODUCT_CASES.get(name, ()):
            method = case[0] if isinstance(case, tuple) else case
            if name == PUBLICATION and (method in PILOT_WEB_EXPECTED
                                        or method in REQUEST_CASES or method in MEMBER_PILOT_EXPECTED
                                        or method in OWNER_RECOVERY_EXPECTED
                                        or method in ASSIGNMENT_EXPECTED
                                        or method in LASTING_ACCESS_EXPECTED
                                        or method in OWNER_REVOCATION_EXPECTED
                                        or method in COMPLETION_RESPONSE_EXPECTED
                                        or method in (QUEUED_WORKER, QUEUED_SCHEDULED, WITHDRAWAL, IMPACT)):
                continue
            yield f"{case[0]}({case[1]})" if isinstance(case, tuple) else case


class EmployeeReportTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / "employee.trx"

    def report(self, *classes, selected=None):
        self.required = set(classes)
        self.run = ET.Element("TestRun", xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
        self.definitions = ET.SubElement(self.run, "TestDefinitions")
        self.results = ET.SubElement(self.run, "Results")
        for name in classes:
            for label in selected if selected is not None else product_rows(name):
                key = str(len(self.results))
                display = f"{name}.{label}"
                test = ET.SubElement(self.definitions, "UnitTest", id=key, name=display)
                ET.SubElement(test, "TestMethod", className=f"{name}, Example", name=label.partition("(")[0])
                ET.SubElement(self.results, "UnitTestResult", testId=key, testName=display, outcome="Passed")
        self.summary = ET.SubElement(self.run, "ResultSummary", outcome="Completed")
        self.counts = ET.SubElement(self.summary, "Counters")
        self.recount()

    def recount(self):
        for key in ("total", "passed", "executed"):
            self.counts.set(key, str(len(self.results)))

    def verify(self, cases=PRODUCT_CASES):
        ET.ElementTree(self.run).write(self.path, encoding="utf-8")
        with redirect_stdout(io.StringIO()) as output:
            check_trx(self.path, self.required, required_cases=cases)
        return output.getvalue()

    def test_full_product_reports_include_all_employee_rows(self):
        for project in (AUTH_PROJECT, INTEGRATION_PROJECT):
            self.report(*(f"{project}.{suite}" for suite in SUITES[project]))
            report = self.verify()
            if project == AUTH_PROJECT:
                self.assertIn(f"{ROLE} passed 19 cases", report)
                self.assertIn(f"{PROFILE} passed 56 cases", report)
                self.assertIn(f"{PROVISION} passed 21 cases", report)
                self.assertIn(f"{MEMBER_ENTRY} verified 27 required cases", report)
                self.assertIn(f"{MEMBER_ENTRY} passed 27 cases", report)
                expected = {row if isinstance(row, str) else f"{row[0]}({row[1]})"
                            for row in PRODUCT_CASES[PUBLICATION]}
                self.assertTrue(set(EMPLOYEE_ROWS) <= expected)
                self.assertIn(f"{PUBLICATION} verified {len(expected)} required cases", report)
                self.assertNotIn("legacyExecution:", report)
                self.assertNotIn("interrupted:", report)
            else:
                for name, methods in INTEGRATION_LOGIN_EXPECTED.items():
                    self.assertIn(f"{name} passed {len(methods)} cases", report)

    def test_missing_sharing_scenario_cannot_pass_on_other_sharing_tests(self):
        name = f"{AUTH_PROJECT}.OrganizationSharingWebTests"
        rows = [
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
            'SharingInvitationActorKeepsOtherExhaustedAnswersInConflict(answer: "decline", state: "40001")',
            'SharingInvitationActorKeepsOtherExhaustedAnswersInConflict(answer: "accept", state: "23505")',
            "MemberPauseIsScopedAndResumeRequiresFreshAssignments",
            "MemberPauseRollsBackWithItsReceiptWhenAuditFails",
            "MemberAccessRequiresCurrentAdminAndBrowserProof",
            "MemberAccessRequiresUnambiguousIdentityAndFreshProfile",
            "MemberAccessDecisionsAreVersionedAndIdempotent",
            'MemberAccessRespectsDirectoryState(unavailable: "stale")',
            'MemberAccessRespectsDirectoryState(unavailable: "suspended")',
            "MemberDirectoryPagesShowOnlyScopedDirectMembershipInStableOrder",
            "MemberDirectoryNewExportFencesDecisionWithoutChangingEmployeeGeneration",
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "department")',
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "parent")',
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "group")',
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "cycle")',
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "foreign-group")',
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "missing-revision")',
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "missing-digest")',
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "suspension")',
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "department-generation")',
            'MemberDirectoryRejectsBrokenPersistedMembershipOnEveryPage(broken: "group-generation")',
        ]
        self.report(name)
        self.assertIn(f"{name} verified {len(rows)} required cases", self.verify())
        for missing in rows:
            with self.subTest(missing=missing):
                self.report(name, selected=[label for label in product_rows(name) if label != missing])
                with self.assertRaises(ValueError):
                    self.verify()

    def test_only_an_extra_theory_can_have_an_abbreviated_definition_in_a_combined_run(self):
        page = "Korat.Auth.Tests.MemberConsentPageTests"
        method = "AllExistingRequestsShowOriginalDeadlinesAndOnlyAllowCancelingTheAttempt"
        self.report(PROFILE, page)
        definition, result = self.definitions[-1], self.results[-1]
        definition[0].set("name", method)
        for value in ("x" * 450, r"\ud83c\udfaf" * 12 + "x" * 450):
            full = f'{page}.{method}(language: "es", message: "{value}")'
            result.set("testName", full)
            size = 444 + 10 * value.count(r"\ud83c")
            short = full[:size] + "···"
            definition.set("name", short)
            self.verify()
            for invalid in (short[:-4] + "!···", short[:-3] + "...", full[:200] + "···", full + "···"):
                definition.set("name", invalid)
                with self.assertRaisesRegex(ValueError, "inconsistent test identity"):
                    self.verify()

        arguments = 'message: "' + 'y' * 480 + '"'
        self.report(page, selected=(f"{method}({arguments})",))
        self.definitions[0].set("name", self.results[0].get("testName")[:444] + "···")
        with self.assertRaisesRegex(ValueError, "inconsistent test identity"):
            self.verify({page: ((method, arguments),)})

    def test_scoped_publication_review_keeps_its_own_facts_and_theory_rows(self):
        method = "CompletedReviewOmitsSpaceOwnerAndRetainsItsReceiptWhenTheReplyIsInterrupted"
        approve = 'action: "approve", status: "approved"'
        reject = 'action: "reject", status: "rejected"'
        selected = (*PILOT_WEB_CASES, f"{method}({approve})", f"{method}({reject})")
        required = {PUBLICATION: (*PILOT_WEB_CASES, (method, approve), (method, reject))}
        self.report(PUBLICATION, selected=selected)
        self.verify(required)
        with self.assertRaises(ValueError):
            self.verify()
        self.report(PUBLICATION, selected=selected[:-1] + (selected[-2],))
        with self.assertRaises(ValueError):
            self.verify(required)

    def test_every_login_and_employee_case_is_required_even_with_matching_totals(self):
        for name in (ROLE, PROFILE, PROVISION, MEMBER_ENTRY, *INTEGRATION_LOGIN_EXPECTED, PUBLICATION):
            self.report(name)
            self.verify()
            for index, row in enumerate(list(self.results)):
                label = row.get("testName").removeprefix(name + ".")
                if name == PUBLICATION and label not in EMPLOYEE_ROWS:
                    continue
                with self.subTest(suite=name, row=label):
                    test = self.definitions[index]
                    self.results.remove(row)
                    self.definitions.remove(test)
                    self.recount()
                    with self.assertRaisesRegex(ValueError, "expected .* result"):
                        self.verify()
                    self.results.insert(index, row)
                    self.definitions.insert(index, test)

    def test_same_total_cannot_hide_a_substituted_employee_or_login_result(self):
        for name in (ROLE, PROFILE, PROVISION, MEMBER_ENTRY, *INTEGRATION_LOGIN_EXPECTED, PUBLICATION):
            labels = list(product_rows(name))
            for index, label in enumerate(labels):
                if name == PUBLICATION and label not in EMPLOYEE_ROWS:
                    continue
                for change in ("different method", "duplicate row", "duplicate ID", "wrong class", "wrong method",
                               "wrong display", "missing display", "unknown arguments", "skipped", "failed"):
                    with self.subTest(suite=name, case=label, change=change):
                        self.report(name)
                        test, row = self.definitions[index], self.results[index]
                        sibling = self.results[(index + 1) % len(self.results)]
                        if change == "different method":
                            test[0].set("name", "ReplacementPassingTest")
                            test.set("name", f"{name}.ReplacementPassingTest")
                            row.set("testName", test.get("name"))
                        elif change == "duplicate row":
                            test[0].set("name", sibling.get("testName").partition("(")[0].split(".")[-1])
                            test.set("name", sibling.get("testName"))
                            row.set("testName", test.get("name"))
                        elif change == "duplicate ID":
                            row.set("testId", sibling.get("testId"))
                            row.set("testName", sibling.get("testName"))
                        elif change == "wrong class":
                            test[0].set("className", "Unrelated.Tests")
                        elif change == "wrong method":
                            test[0].set("name", "Unrelated")
                        elif change == "wrong display":
                            test.set("name", sibling.get("testName"))
                        elif change == "missing display":
                            del row.attrib["testName"]
                        elif change == "unknown arguments":
                            row.set("testName", row.get("testName").partition("(")[0] + "(unknown: True)")
                            test.set("name", row.get("testName"))
                        elif change == "skipped":
                            row.set("outcome", "NotExecuted")
                        elif change == "failed":
                            row.set("outcome", "Failed")
                        self.assertEqual(len(self.results), len(labels))
                        self.assertEqual(self.counts.get("total"), str(len(labels)))
                        with self.assertRaises(ValueError):
                            self.verify()

    def test_each_directory_name_boundary_is_explicit_even_when_the_first_50_characters_match(self):
        method = "LongDirectoryNameDoesNotBecomePersonalSpaceTitle"
        prefix = f"{PROFILE}.{method}"
        self.report(PROFILE)
        rows = [r for r in self.results if r.get("testName").startswith(prefix + "(")]
        self.assertCountEqual([r.get("testName") for r in rows], [
            f'{prefix}(length: {length}, claimType: "{claim}")'
            for length in (81, 101, 257) for claim in ("name", "unique_name")
        ])
        for row in rows:
            test = next(test for test in self.definitions if test.get("id") == row.get("testId"))
            original = row.get("testName")
            with self.subTest(boundary=original):
                other = original.replace("length: ", "length: 9")
                test.set("name", other)
                row.set("testName", other)
                with self.assertRaisesRegex(ValueError, "inconsistent test identity"):
                    self.verify()
                test.set("name", original)
                row.set("testName", original)

    def test_exchanging_ids_between_two_rows_of_one_theory_is_rejected(self):
        for method in (*MEMBER_PILOT_EXPECTED, *OWNER_REVOCATION_EXPECTED, *COMPLETION_RESPONSE_EXPECTED,
                       QUEUED_WORKER, QUEUED_SCHEDULED, WITHDRAWAL):
            self.report(PUBLICATION)
            rows = [r for r in self.results if r.get("testName").startswith(f"{PUBLICATION}.{method}(")]
            if rows:
                with self.subTest(method=method):
                    one, two = rows[:2]
                    first = one.get("testId")
                    one.set("testId", two.get("testId"))
                    two.set("testId", first)
                    with self.assertRaisesRegex(ValueError, "inconsistent test identity"):
                        self.verify()

    def test_invalid_or_unused_definitions_and_extra_rows_are_rejected(self):
        for change in ("orphan", "duplicate", "unknown", "empty", "missing method", "unknown arguments"):
            with self.subTest(change=change):
                self.report(PUBLICATION)
                if change == "orphan":
                    test = ET.SubElement(self.definitions, "UnitTest", id="orphan",
                                         name=f"{PUBLICATION}.{QUEUED_WORKER}")
                    ET.SubElement(test, "TestMethod", className=PUBLICATION, name=QUEUED_WORKER)
                elif change == "duplicate":
                    self.definitions.append(self.definitions[1])
                elif change == "unknown":
                    self.results[1].set("testId", "not-discovered")
                elif change == "empty":
                    self.definitions[1].set("id", "")
                    self.results[1].set("testId", "")
                elif change == "missing method":
                    self.definitions[1].remove(self.definitions[1][0])
                elif change == "unknown arguments":
                    self.definitions[0][0].set("name", QUEUED_WORKER)
                    self.definitions[0].set("name", f"{PUBLICATION}.{QUEUED_WORKER}(unknown: True)")
                    self.results[0].set("testName", self.definitions[0].get("name"))
                with self.assertRaises(ValueError):
                    self.verify()

    def test_invalid_or_missing_run_summary_blocks_publication(self):
        for name in (PROFILE, CONSENT, PUBLICATION):
            for change in ("missing", "duplicate", "aborted", "total", "passed", "executed",
                           "failed", "notExecuted", "pending"):
                with self.subTest(suite=name, change=change):
                    self.report(name)
                    if change == "missing":
                        self.run.remove(self.summary)
                    elif change == "duplicate":
                        self.run.append(self.summary)
                    elif change == "aborted":
                        self.summary.set("outcome", "Aborted")
                    else:
                        self.counts.set(change, "1")
                    with self.assertRaisesRegex(ValueError, "summary"):
                        self.verify()


if __name__ == "__main__":
    unittest.main()
