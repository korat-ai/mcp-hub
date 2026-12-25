"""Exercise the per-scenario release checks without a broker or a database."""
from contextlib import redirect_stdout
import io
from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET

from check_product_tests import AUTH_PROJECT, LOGIN_CASES, SUITES, check_trx


PROFILE = "Korat.Auth.Tests.OrganizationWorkProfileTests"
PROVISION = "Korat.Auth.Tests.UserProvisioningTests"
CONSENT = "Korat.Cloud.IntegrationTests.SpaceMcpOAuth.KoratAuthorizeConsentPageTests"
GITHUB_SIGNIN = "Korat.Cloud.IntegrationTests.Auth.GitHubSigninFlowTests"
PENDING_LINK = "Korat.Cloud.IntegrationTests.Auth.PendingLinkConfirmTests"
OVERVIEW = "Korat.Cloud.IntegrationTests.SpaceOverviewTests"
# These facts are enumerated from the reviewed integration suites, independently of LOGIN_CASES.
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
        "GitHubSignin_AdminEmail_ProvisionesAdminUserAndDefaultSpace",
        "GitHubSignin_NonAdminEmail_IsProvisioned_AndLandsInApp",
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
PILOT_WEB_EXPECTED = (
    "PilotWebAnOpenConfirmationSurvivesHostReplacementWithoutReissuingPeerAccess",
    "PilotWebOwnerSeesOneCompletionAfterMissedStopAndInterruptedConfirmation",
    "RequestAfterOwnerDenialNeedsANewRequestAndEmployeeConfirmation",
    "WithdrawalCheckKeepsTheInboxReadableAcrossHistoryUpgradeAndRollback",
)
QUEUED_WORKER = "QueuedRemovalWorkerStopsTheOriginalReceiverAndKeepsFreshApproval"
QUEUED_SCHEDULED = "QueuedRemovalScheduledRecoveryKeepsPeerAndFreshApproval"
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
    "MemberPilotIsOffByDefaultEvenWithAllSupportingServices": ("",),
    "MemberPilotWaitsForTheWholeMigrationHistoryBeforeSeeding": ("",),
    "WithdrawalCheckUsesOnlyTheOriginalRequestAndStoredDecisionOnBothHosts": (
        "(legacyExecution: False)",
        "(legacyExecution: True)",
    ),
}


class EmployeeReportTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / "employee.trx"

    def report(self, *classes):
        self.required = set(classes)
        self.run = ET.Element("TestRun", xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
        self.definitions = ET.SubElement(self.run, "TestDefinitions")
        self.results = ET.SubElement(self.run, "Results")
        for name in classes:
            if name in INTEGRATION_LOGIN_EXPECTED:
                for method in INTEGRATION_LOGIN_EXPECTED[name]:
                    self.add_result(name, method)
            elif name in LOGIN_CASES:
                for method, count in LOGIN_CASES[name].items():
                    for index in range(count):
                        self.add_result(name, method, f"(row: {index})" if count > 1 else "")
            elif name == PUBLICATION:
                for method in (*PILOT_WEB_EXPECTED, "OrdinaryPassingTest"):
                    self.add_result(name, method)
                for method in (QUEUED_WORKER, QUEUED_SCHEDULED):
                    for suffix in QUEUED_SUFFIXES:
                        self.add_result(name, method, suffix)
                for method, suffixes in MEMBER_PILOT_EXPECTED.items():
                    for suffix in suffixes:
                        self.add_result(name, method, suffix)
            else:
                self.add_result(name, "OrdinaryPassingTest")
        self.summary = ET.SubElement(self.run, "ResultSummary", outcome="Completed")
        self.counts = ET.SubElement(self.summary, "Counters")
        self.recount()

    def add_result(self, name, method, suffix=""):
        key = str(len(self.results))
        test = ET.SubElement(self.definitions, "UnitTest", id=key, name=f"{name}.{method}{suffix}")
        ET.SubElement(test, "TestMethod", className=f"{name}, Example", name=method)
        ET.SubElement(self.results, "UnitTestResult", testId=key,
                      testName=f"{name}.{method}{suffix}", outcome="Passed")

    def full_auth_report(self):
        self.report(*(f"{AUTH_PROJECT}.{name}" for name in SUITES[AUTH_PROJECT]))

    def recount(self):
        for key in ("total", "passed", "executed"):
            self.counts.set(key, str(len(self.results)))

    def verify(self):
        ET.ElementTree(self.run).write(self.path, encoding="utf-8")
        with redirect_stdout(io.StringIO()) as output:
            check_trx(self.path, self.required)
        return output.getvalue()

    def test_registered_classes_have_the_reviewed_coverage(self):
        selected = {f"{project}.{suite}" for project, suites in SUITES.items() for suite in suites}
        self.assertLessEqual({PROFILE, PROVISION, PUBLICATION, *INTEGRATION_LOGIN_EXPECTED}, selected)
        for name, methods, cases in [(PROFILE, 9, 56), (PROVISION, 5, 21)]:
            self.assertEqual(len(LOGIN_CASES[name]), methods)
            self.report(name)
            self.assertEqual(len(self.results), cases)
            self.verify()
        for name, methods in INTEGRATION_LOGIN_EXPECTED.items():
            self.assertEqual(LOGIN_CASES[name], dict.fromkeys(methods, 1))
        self.report(*INTEGRATION_LOGIN_EXPECTED)
        report = self.verify()
        for name, methods in INTEGRATION_LOGIN_EXPECTED.items():
            self.assertIn(f"{name} passed {len(methods)} cases", report)

    def test_each_integration_login_case_is_required(self):
        for name, methods in INTEGRATION_LOGIN_EXPECTED.items():
            for index, method in enumerate(methods):
                sibling = methods[(index + 1) % len(methods)]
                for replacement, diagnostic in (
                    ("missing", "expected .* results"),
                    ("different method", "expected .* results"),
                    ("duplicate row", "duplicate result"),
                    ("repeated ID", "duplicate result"),
                    ("wrong method", "inconsistent test identity"),
                    ("wrong class", "inconsistent test identity"),
                    ("unknown arguments", "inconsistent test identity"),
                    ("skipped", "unexpected result"),
                    ("failed", "unexpected result"),
                    ("definition without result", "has no result"),
                ):
                    with self.subTest(suite=name, method=method, replacement=replacement):
                        self.report(*INTEGRATION_LOGIN_EXPECTED)
                        row = next(result for result in self.results if result.get("testName") == f"{name}.{method}")
                        test = next(test for test in self.definitions if test.get("id") == row.get("testId"))
                        other = next(result for result in self.results if result.get("testName") == f"{name}.{sibling}")
                        if replacement == "missing":
                            self.results.remove(row)
                            self.definitions.remove(test)
                            self.recount()
                        elif replacement == "different method":
                            test[0].set("name", "OrdinaryPassingTest")
                            row.set("testName", f"{name}.OrdinaryPassingTest")
                        elif replacement == "duplicate row":
                            test[0].set("name", sibling)
                            row.set("testName", other.get("testName"))
                        elif replacement == "repeated ID":
                            row.set("testId", other.get("testId"))
                            row.set("testName", other.get("testName"))
                        elif replacement == "wrong method":
                            test[0].set("name", sibling)
                        elif replacement == "wrong class":
                            test[0].set("className", next(suite for suite in INTEGRATION_LOGIN_EXPECTED if suite != name))
                        elif replacement == "unknown arguments":
                            row.set("testName", f"{name}.{method}(unknown: True)")
                        elif replacement == "skipped":
                            row.set("outcome", "NotExecuted")
                        elif replacement == "failed":
                            row.set("outcome", "Failed")
                        elif replacement == "definition without result":
                            orphan = ET.SubElement(self.definitions, "UnitTest", id="orphan")
                            ET.SubElement(orphan, "TestMethod", className=name, name=method)
                        self.assertEqual(self.counts.get("total"), str(len(self.results)))
                        with self.assertRaisesRegex(ValueError, diagnostic):
                            self.verify()

    def test_complete_auth_report_includes_all_queued_removal_scenarios(self):
        self.full_auth_report()
        report = self.verify()
        self.assertEqual(report.count("Verified queued removal scenarios: 8 passing rows"), 1)
        self.assertIn(QUEUED_WORKER, report)
        self.assertIn(QUEUED_SCHEDULED, report)

    def test_each_queued_removal_row_is_required_even_when_the_total_is_unchanged(self):
        for method in (QUEUED_WORKER, QUEUED_SCHEDULED):
            for index, suffix in enumerate(QUEUED_SUFFIXES):
                name = f"{PUBLICATION}.{method}{suffix}"
                other_suffix = QUEUED_SUFFIXES[(index + 1) % len(QUEUED_SUFFIXES)]
                for replacement, diagnostic in (
                    ("ordinary", "expected one passing result"),
                    ("duplicate row", "duplicate queued removal result"),
                    ("repeated ID", "duplicate queued removal result"),
                    ("other method", "inconsistent queued removal test identity"),
                    ("unrelated method", "inconsistent queued removal test identity"),
                    ("other class", "inconsistent queued removal test identity"),
                    ("unknown arguments", "inconsistent queued removal test identity"),
                ):
                    with self.subTest(row=name, replacement=replacement):
                        self.full_auth_report()
                        total = len(self.results)
                        row = next(result for result in self.results if result.get("testName") == name)
                        definition = next(test for test in self.definitions if test.get("id") == row.get("testId"))[0]
                        other = next(result for result in self.results
                                     if result.get("testName") == f"{PUBLICATION}.{method}{other_suffix}")
                        if replacement == "ordinary":
                            definition.set("name", "ReplacementPassingTest")
                            row.set("testName", f"{PUBLICATION}.ReplacementPassingTest")
                        elif replacement == "duplicate row":
                            self.assertNotEqual(row.get("testId"), other.get("testId"))
                            row.set("testName", other.get("testName"))
                        elif replacement == "repeated ID":
                            row.set("testId", other.get("testId"))
                        elif replacement == "other method":
                            definition.set("name", QUEUED_SCHEDULED if method == QUEUED_WORKER else QUEUED_WORKER)
                        elif replacement == "unrelated method":
                            definition.set("name", "OrdinaryPassingTest")
                        elif replacement == "other class":
                            definition.set("className", f"{AUTH_PROJECT}.OrganizationSharingWebTests, Example")
                        elif replacement == "unknown arguments":
                            row.set("testName", name.replace("interrupted:", "unknown:"))
                        self.assertEqual(len(self.results), total)
                        self.assertEqual(len(self.definitions), total)
                        self.assertEqual(self.counts.get("total"), str(total))
                        with self.assertRaisesRegex(ValueError, diagnostic):
                            self.verify()

    def test_queued_removal_definition_without_a_result_blocks_publication(self):
        self.full_auth_report()
        test = ET.SubElement(self.definitions, "UnitTest", id="orphan")
        ET.SubElement(test, "TestMethod", className=PUBLICATION, name=QUEUED_WORKER)
        with self.assertRaisesRegex(ValueError, "has no result"):
            self.verify()

    def test_complete_auth_report_includes_all_member_pilot_scenarios(self):
        self.full_auth_report()
        report = self.verify()
        self.assertEqual(report.count("Verified member pilot scenarios: 10 passing rows"), 1)
        for method in MEMBER_PILOT_EXPECTED:
            self.assertIn(method, report)

    def test_duplicate_pilot_fact_definition_without_a_result_blocks_publication(self):
        for method in PILOT_WEB_EXPECTED:
            with self.subTest(method=method):
                self.full_auth_report()
                test = ET.SubElement(self.definitions, "UnitTest", id="orphan", name=f"{PUBLICATION}.{method}")
                ET.SubElement(test, "TestMethod", className=PUBLICATION, name=method)
                with self.assertRaisesRegex(ValueError, "has no result"):
                    self.verify()

    def test_pilot_fact_requires_matching_definition_and_result_names(self):
        for method in PILOT_WEB_EXPECTED:
            for identity in ("definition", "result"):
                for replacement in ("missing", "wrong"):
                    with self.subTest(method=method, identity=identity, replacement=replacement):
                        self.full_auth_report()
                        row = next(r for r in self.results if r.get("testName") == f"{PUBLICATION}.{method}")
                        test = next(t for t in self.definitions if t.get("id") == row.get("testId"))
                        element, attribute = (test, "name") if identity == "definition" else (row, "testName")
                        if replacement == "missing":
                            del element.attrib[attribute]
                        else:
                            element.set(attribute, f"{PUBLICATION}.OrdinaryPassingTest")
                        with self.assertRaisesRegex(ValueError, "inconsistent pilot test identity"):
                            self.verify()

    def test_each_member_pilot_row_is_required_even_when_the_total_is_unchanged(self):
        for method, suffixes in MEMBER_PILOT_EXPECTED.items():
            for suffix in suffixes:
                name = f"{PUBLICATION}.{method}{suffix}"
                for replacement, diagnostic in (
                    ("ordinary", "expected one passing result"),
                    ("duplicate row", "duplicate member pilot result"),
                    ("repeated ID", "duplicate member pilot result"),
                    ("wrong method", "inconsistent member pilot test identity"),
                    ("wrong class", "inconsistent member pilot test identity"),
                    ("unknown arguments", "inconsistent member pilot test identity"),
                    ("missing display name", "inconsistent member pilot test identity"),
                    ("failed outcome", "unexpected result"),
                ):
                    with self.subTest(row=name, replacement=replacement):
                        self.full_auth_report()
                        total = len(self.results)
                        row = next(result for result in self.results if result.get("testName") == name)
                        test = next(test for test in self.definitions if test.get("id") == row.get("testId"))
                        definition = test[0]
                        ordinary = next(result for result in self.results
                                        if result.get("testName") == f"{PUBLICATION}.OrdinaryPassingTest")
                        if replacement == "ordinary":
                            definition.set("name", "ReplacementPassingTest")
                            test.set("name", f"{PUBLICATION}.ReplacementPassingTest")
                            row.set("testName", f"{PUBLICATION}.ReplacementPassingTest")
                        elif replacement == "duplicate row":
                            ordinary_definition = next(test for test in self.definitions
                                                       if test.get("id") == ordinary.get("testId"))
                            ordinary_definition[0].set("name", method)
                            ordinary_definition.set("name", name)
                            ordinary.set("testName", name)
                        elif replacement == "repeated ID":
                            ordinary.set("testId", row.get("testId"))
                            ordinary.set("testName", name)
                        elif replacement == "wrong method":
                            definition.set("name", "OrdinaryPassingTest")
                        elif replacement == "wrong class":
                            definition.set("className", f"{AUTH_PROJECT}.OrganizationSharingWebTests, Example")
                        elif replacement == "unknown arguments":
                            row.set("testName", f"{PUBLICATION}.{method}(unknown: True)")
                        elif replacement == "missing display name":
                            del row.attrib["testName"]
                        elif replacement == "failed outcome":
                            row.set("outcome", "Failed")
                        self.assertEqual(len(self.results), total)
                        self.assertEqual(len(self.definitions), total)
                        self.assertEqual(self.counts.get("total"), str(total))
                        with self.assertRaisesRegex(ValueError, diagnostic):
                            self.verify()

    def test_member_pilot_definition_without_a_result_blocks_publication(self):
        for method in MEMBER_PILOT_EXPECTED:
            with self.subTest(method=method):
                self.full_auth_report()
                test = ET.SubElement(self.definitions, "UnitTest", id="orphan")
                ET.SubElement(test, "TestMethod", className=PUBLICATION, name=method)
                with self.assertRaisesRegex(ValueError, "has no result"):
                    self.verify()

    def test_member_pilot_theory_rows_cannot_replace_one_another(self):
        for method, suffixes in MEMBER_PILOT_EXPECTED.items():
            if len(suffixes) == 1:
                continue
            for index, suffix in enumerate(suffixes):
                sibling = suffixes[(index + 1) % len(suffixes)]
                for identity in ("testId", "testName"):
                    with self.subTest(method=method, suffix=suffix, identity=identity):
                        self.full_auth_report()
                        row = next(result for result in self.results
                                   if result.get("testName") == f"{PUBLICATION}.{method}{suffix}")
                        other = next(result for result in self.results
                                     if result.get("testName") == f"{PUBLICATION}.{method}{sibling}")
                        row.set(identity, other.get(identity))
                        with self.assertRaisesRegex(ValueError, "inconsistent member pilot test identity"):
                            self.verify()

    def test_member_pilot_definition_and_result_names_must_match(self):
        for method, suffixes in MEMBER_PILOT_EXPECTED.items():
            for suffix in suffixes:
                for replacement in ("missing", "wrong"):
                    with self.subTest(method=method, suffix=suffix, replacement=replacement):
                        self.full_auth_report()
                        row = next(r for r in self.results if r.get("testName") == f"{PUBLICATION}.{method}{suffix}")
                        test = next(t for t in self.definitions if t.get("id") == row.get("testId"))
                        if replacement == "missing":
                            del test.attrib["name"]
                        else:
                            test.set("name", f"{PUBLICATION}.OrdinaryPassingTest")
                        with self.assertRaisesRegex(ValueError, "inconsistent member pilot test identity"):
                            self.verify()

    def test_exchanging_two_member_pilot_theory_ids_is_rejected(self):
        for method, suffixes in MEMBER_PILOT_EXPECTED.items():
            if len(suffixes) < 2:
                continue
            with self.subTest(method=method):
                self.full_auth_report()
                first, second = [next(r for r in self.results if r.get("testName") == f"{PUBLICATION}.{method}{suffix}")
                                 for suffix in suffixes[:2]]
                first_id, second_id = first.get("testId"), second.get("testId")
                first.set("testId", second_id)
                second.set("testId", first_id)
                with self.assertRaisesRegex(ValueError, "inconsistent member pilot test identity"):
                    self.verify()

    def test_unknown_member_pilot_row_is_rejected_even_with_all_expected_rows(self):
        for method in MEMBER_PILOT_EXPECTED:
            with self.subTest(method=method):
                self.full_auth_report()
                row = next(result for result in self.results
                           if result.get("testName") == f"{PUBLICATION}.OrdinaryPassingTest")
                row.set("testName", f"{PUBLICATION}.{method}(unknown: True)")
                with self.assertRaisesRegex(ValueError, "inconsistent member pilot test identity"):
                    self.verify()

    def test_a_partial_report_fails_even_with_matching_totals(self):
        for name in (PROFILE, PROVISION, CONSENT):
            self.report(name)
            for index, row in enumerate(list(self.results)):
                with self.subTest(suite=name, case=index):
                    test = self.definitions[index]
                    self.results.remove(row)
                    self.definitions.remove(test)
                    self.recount()
                    with self.assertRaisesRegex(ValueError, "expected .* results"):
                        self.verify()
                    self.results.insert(index, row)
                    self.definitions.insert(index, test)

    def test_a_different_method_or_repeated_row_cannot_cover_a_gap(self):
        self.report(PROFILE, PROVISION)
        self.results[1].set("testId", self.results[0].get("testId"))
        with self.assertRaisesRegex(ValueError, "duplicate result"):
            self.verify()
        self.report(PROFILE)
        self.results[1].set("testName", self.results[0].get("testName"))
        with self.assertRaisesRegex(ValueError, "duplicate result"):
            self.verify()
        self.report(CONSENT)
        self.definitions[1][0].set("name", self.definitions[0][0].get("name"))
        with self.assertRaisesRegex(ValueError, "inconsistent test identity"):
            self.verify()
        self.results[1].set("testName", self.results[0].get("testName") + "(new row)")
        with self.assertRaisesRegex(ValueError, "inconsistent test identity"):
            self.verify()

    def test_a_missing_or_skipped_suite_blocks_publication(self):
        self.report(PROFILE)
        self.required.add(PROVISION)
        with self.assertRaisesRegex(ValueError, "lacks passing results"):
            self.verify()
        for outcome in ("NotExecuted", "Failed"):
            self.report(CONSENT)
            self.results[0].set("outcome", outcome)
            with self.assertRaisesRegex(ValueError, "unexpected result"):
                self.verify()

    def test_unknown_results_and_incomplete_runs_are_rejected(self):
        self.report(PROVISION)
        self.results[0].set("testId", "not-discovered")
        with self.assertRaisesRegex(ValueError, "unexpected result"):
            self.verify()
        self.report(PROFILE)
        self.counts.set("total", str(len(self.results) + 1))
        with self.assertRaisesRegex(ValueError, "summary"):
            self.verify()
        self.report(CONSENT)
        self.summary.set("outcome", "Aborted")
        with self.assertRaisesRegex(ValueError, "summary"):
            self.verify()
        for counter in ("failed", "notExecuted", "aborted", "pending"):
            self.report(CONSENT)
            self.counts.set(counter, "1")
            with self.subTest(counter=counter), self.assertRaisesRegex(ValueError, "summary"):
                self.verify()


if __name__ == "__main__":
    unittest.main()
