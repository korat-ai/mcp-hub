"""Exercise Auth selection and its TRX contract without running the .NET suite."""
from __future__ import annotations

from contextlib import redirect_stdout
import io
from pathlib import Path
import tempfile
import unittest
from uuid import uuid4
import xml.etree.ElementTree as ET

from auth_plan import make_plan
from check_product_tests import AUTH_PROJECT, PILOT_WEB_CLASS, SUITES
from test_employee_reports import (
    ASSIGNMENT_ROWS, LASTING_ACCESS_ROWS, MEMBER_ENTRY, MEMBER_ENTRY_ROWS, MEMBER_PILOT_ROWS, PROFILE, product_rows,
)


OTHER = f"{AUTH_PROJECT}.NatsUrlTests"
THEORY = f"{PILOT_WEB_CLASS}.AdditionalTheory"
DUPLICATE_LABEL = f"{THEORY}(value: \"same\u2028title\u2029\")"


def discovery():
    rows = []

    def add(fqn, display):
        rows.append(dict(Id=str(len(rows)), FullyQualifiedName=fqn, DisplayName=display))

    for suffix in SUITES[AUTH_PROJECT]:
        name = f"{AUTH_PROJECT}.{suffix}"
        for label in product_rows(name):
            add(f"{name}.{label.partition('(')[0]}", f"{name}.{label}")
    for _ in range(3):
        add(THEORY, DUPLICATE_LABEL)
    add(f"{OTHER}.Extra", f"{OTHER}.Extra")
    add(f"{OTHER}Unselected.Extra", f"{OTHER}Unselected.Extra")
    return rows


def report(rows):
    run = ET.Element("TestRun", xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
    definitions = ET.SubElement(run, "TestDefinitions")
    results = ET.SubElement(run, "Results")
    entries = ET.SubElement(run, "TestEntries")
    for row in rows:
        execution = str(uuid4())
        name, _, method = row["FullyQualifiedName"].rpartition(".")
        test = ET.SubElement(definitions, "UnitTest", id=row["Id"], name=row["DisplayName"])
        ET.SubElement(test, "Execution", id=execution)
        ET.SubElement(test, "TestMethod", className=name, name=method)
        ET.SubElement(entries, "TestEntry", testId=row["Id"], executionId=execution)
        ET.SubElement(results, "UnitTestResult", testId=row["Id"], executionId=execution,
                      testName=row["DisplayName"], outcome="Passed")
    summary = ET.SubElement(run, "ResultSummary", outcome="Completed")
    size = str(len(rows))
    ET.SubElement(summary, "Counters", total=size, executed=size, passed=size, failed="0")
    return run


class AuthPlanTests(unittest.TestCase):
    def setUp(self):
        self.rows = discovery()
        self.plan = make_plan(self.rows)
        self.web_part = next(
            i for i, part in enumerate(self.plan.parts)
            if any(self.plan.cases[test_id][0] == THEORY for test_id in part)
        )
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name) / "auth.trx"

    def selected(self, part):
        return [r for r in self.rows if r["Id"] in self.plan.parts[part]]

    def verify(self, part, run):
        ET.ElementTree(run).write(self.path, encoding="utf-8")
        with redirect_stdout(io.StringIO()) as output:
            self.plan.verify(part, self.path)
        self.assertNotIn("same", output.getvalue())

    def test_filters_cover_the_original_selection_exactly_once_in_any_order(self):
        reordered = make_plan(self.rows[::-1])
        self.assertEqual(len(self.plan.parts), 5)
        self.assertEqual(self.plan.parts, reordered.parts)
        expected = {
            r["Id"] for r in self.rows
            if any(f"{AUTH_PROJECT}.{suffix}." in r["FullyQualifiedName"] for suffix in SUITES[AUTH_PROJECT])
        }
        seen = set()
        for i, part in enumerate(self.plan.parts):
            self.assertTrue(part)
            self.assertTrue(seen.isdisjoint(part))
            seen.update(part)
            expression = self.plan.test_filter(i)
            self.assertEqual(expression, reordered.test_filter(i))
            matches = set()
            for clause in expression.split("|"):
                if i == 4:
                    self.assertTrue(clause.startswith("FullyQualifiedName~"))
                    match = clause.split("~")[1]
                    matches.update(r["Id"] for r in self.rows if match in r["FullyQualifiedName"])
                else:
                    self.assertTrue(clause.startswith(f"FullyQualifiedName={PILOT_WEB_CLASS}."))
                    match = clause.split("=")[1]
                    matches.update(r["Id"] for r in self.rows if match == r["FullyQualifiedName"])
            self.assertEqual(matches, part)
            self.verify(i, report(self.selected(i)[::-1]))
        self.assertEqual(seen, expected)
        self.assertEqual(3, sum(r["DisplayName"] == DUPLICATE_LABEL for r in self.selected(self.web_part)))
        sizes = [len(p) for p in self.plan.parts[:4]]
        self.assertLessEqual(max(sizes) - min(sizes), 1)

    def test_missing_or_substituted_assignment_scenarios_fail_before_splitting(self):
        sharing = f"{AUTH_PROJECT}.OrganizationSharingWebTests"
        expected = [f"{PILOT_WEB_CLASS}.{label}" for label in (*ASSIGNMENT_ROWS, *LASTING_ACCESS_ROWS)]
        expected.append(f"{sharing}.OwnerAndRecipientKeepPrivateAccountsAndRevokePrecisely")
        expected.extend(f"{sharing}.{method}" for method in (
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
        ))
        rows = [r for r in self.rows if r["DisplayName"] in expected]
        self.assertCountEqual([r["DisplayName"] for r in rows], expected)
        for victim in rows:
            remaining = [r for r in self.rows if r != victim]
            method = victim["FullyQualifiedName"]
            # Duplicate the other input of a theory or a passing fact in the same class.
            sibling = method if method != victim["DisplayName"] else method.rpartition(".")[0] + ".OrdinaryPassingTest"
            replacement = next(r for r in remaining if r["FullyQualifiedName"] == sibling)
            for changed in (remaining, remaining + [dict(replacement, Id=victim["Id"])]):
                with self.subTest(missing=victim["DisplayName"], size=len(changed)):
                    with self.assertRaisesRegex(ValueError, "does not match the required scenarios"):
                        make_plan(changed)

    def test_missing_class_and_invalid_mandatory_rows_fail_before_splitting(self):
        required = next(r for r in self.rows if r["FullyQualifiedName"].startswith(PROFILE + "."))
        pilot = next(r for r in self.rows if r["FullyQualifiedName"].startswith(PILOT_WEB_CLASS + ".MemberPilot"))
        for rows in (
            [r for r in self.rows if not r["FullyQualifiedName"].startswith(OTHER + ".")],
            [r for r in self.rows if r != required],
            [r for r in self.rows if r != pilot],
            self.rows + [dict(required, Id="extra")],
            self.rows + [dict(Id="extra", FullyQualifiedName=PROFILE + ".New", DisplayName=PROFILE + ".New")],
            self.rows + [dict(pilot, Id="extra", DisplayName=pilot["FullyQualifiedName"] + "(different)")],
            self.rows + [self.rows[0]],
            self.rows + [dict(required, Id="")],
            self.rows + [dict(required, Id="extra", DisplayName="mismatch")],
        ):
            with self.assertRaises(ValueError):
                make_plan(rows)

    def assert_required_scenarios(self, labels, name=PILOT_WEB_CLASS):
        expected = [f"{name}.{label}" for label in labels]
        rows = [row for row in self.rows if row["DisplayName"] in expected]
        self.assertCountEqual([row["DisplayName"] for row in rows], expected)
        for victim in rows:
            # Substitute another input of the same theory when available.
            others = [row for row in rows if row != victim]
            same_method = [row for row in others if row["FullyQualifiedName"] == victim["FullyQualifiedName"]]
            replacement = dict((same_method or others)[0], Id=victim["Id"])
            remaining = [row for row in self.rows if row != victim]
            part, = [i for i, ids in enumerate(self.plan.parts) if victim["Id"] in ids]
            for changed in (remaining, remaining + [replacement]):
                with self.subTest(victim=victim["DisplayName"], size=len(changed)):
                    with self.assertRaisesRegex(ValueError, "does not match the required scenarios"):
                        make_plan(changed)
                    # Also check the report when discovery succeeded but execution lost a row.
                    results = report([row for row in changed if row["Id"] in self.plan.parts[part]])
                    with self.assertRaises(ValueError):
                        self.verify(part, results)

    def test_member_pilot_requires_the_selected_source_and_registration_across_restarts(self):
        self.assert_required_scenarios(MEMBER_PILOT_ROWS)

    def test_member_entry_configuration_requires_every_reviewed_input(self):
        self.assert_required_scenarios(MEMBER_ENTRY_ROWS, MEMBER_ENTRY)

    def test_reapproval_during_queued_removal_requires_all_three_paths(self):
        self.assert_required_scenarios((
            'ReapprovedReceiverDeliversWhileOriginalQueuedRemovalIsStillDraining(removal: "owner")',
            'ReapprovedReceiverDeliversWhileOriginalQueuedRemovalIsStillDraining(removal: "employee")',
            'ReapprovedReceiverDeliversWhileOriginalQueuedRemovalIsStillDraining(removal: "assignment")',
        ))

    def test_receiver_scenarios_cannot_be_omitted_or_replaced_by_a_duplicate(self):
        self.assert_required_scenarios((
            "ReceiverBrokerRestartWaitsForTheOriginalWriteAcrossRoutingTables",
            "ReceiverFrameChecksTheOriginalReceiverAndItsOwnBackendAcrossReapproval",
            *(f'ReceiverFrameOrdersAdmissionBeforeConcurrentCloseAndRechecksExpiry(change: "{change}")'
              for change in ("withdraw", "index", "cleanup", "expiry")),
        ))

    def test_hosted_completion_requires_both_reapproval_timings_and_the_opt_in_control(self):
        self.assert_required_scenarios((
            "OwnerRevocationCompletionAfterRestartPreservesFreshApproval(reapproveBeforeCheckpoint: False)",
            "OwnerRevocationCompletionAfterRestartPreservesFreshApproval(reapproveBeforeCheckpoint: True)",
            "InvalidationCompletionHostedRequiresExplicitOptInAfterOwnerClosesAssignment(enabled: False)",
            "InvalidationCompletionHostedRequiresExplicitOptInAfterOwnerClosesAssignment(enabled: True)",
        ))

    def test_removal_confirmation_scenarios_cannot_be_omitted_or_replaced(self):
        self.assert_required_scenarios((
            *(f"PilotWorkerOnlyCompletesRemovalAfterReceiverConfirmationIsStored(failures: {failures})"
              for failures in (1, 2)),
            *(f"{method}(afterUpdate: {after_update})"
              for method in (
                  "ResponseConfirmationRetryConfirmsOnlyTheOriginalAttemptAfterOneTransientFailure",
                  "ResponseConfirmationRetryAfterWriteDoesNotRepeatTheBody",
              ) for after_update in (False, True)),
            "ResponseConfirmationRetryLeavesTheAttemptPendingAfterTwoTransientFailures",
            *("ResponseConfirmationRetryLeavesTheAttemptPendingOnPermanentFailureOrCancellation"
              f"(cancel: {cancel}, transient: {transient})"
              for cancel, transient in ((False, False), (True, False), (True, True))),
            "ResponseConfirmationRetryDoesNotRepeatACompletedUpdateThatMatchedNoRows",
            "ResponseConfirmationReturnsFalseWithoutUpdatingWhenClockMovesBack",
            "ConcurrentResponseConfirmationsObserveOnlyOneSuccessfulUpdate",
            *("InvalidationCompletionCombinedWaitsForTheLastConfirmationOnOneOpening"
              f'(last: "{last}", interruptions: {interruptions})'
              for last, interruptions in (("response", 0), ("transfer", 0), ("http", 0),
                                          ("response", 1), ("response", 2))),
        ))

    def test_approved_reply_window_requires_the_exact_fact(self):
        self.assert_required_web_fact("ActionHttpRpcApprovedReplyUsesItsOwnWindowAfterAQueuedWrite")

    def test_pilot_withdrawal_requires_the_exact_fact(self):
        self.assert_required_web_fact("PilotWebWithdrawalKeepsOnlyTheOtherOpenConfirmation")

    def test_both_open_employee_confirmations_require_the_exact_fact(self):
        self.assert_required_web_fact("PilotWebBothEmployeesConfirmTheirOriginalPages")

    def test_member_entry_requires_two_organizations_on_one_running_host(self):
        self.assert_required_web_fact("MemberEntryOnboardsTwoOrganizationsOnOneRunningHostAndPreservesExistingSessions")

    def test_member_entry_requires_the_configuration_for_each_reviewed_publication(self):
        self.assert_required_web_fact("SharedMemberEntryOffersCodexConfigurationForEachReviewedPublication")

    def assert_required_web_fact(self, method):
        fqn = f"{PILOT_WEB_CLASS}.{method}"
        rows = [row for row in self.rows if row["FullyQualifiedName"] == fqn]
        self.assertEqual([row["DisplayName"] for row in rows], [fqn])
        victim = rows[0]
        remaining = [row for row in self.rows if row != victim]
        replacement = f"{PILOT_WEB_CLASS}.{method}Renamed"
        for changed in (
            remaining,
            remaining + [dict(victim, FullyQualifiedName=replacement, DisplayName=replacement)],
            remaining + [dict(victim, DisplayName=fqn + "(different)")],
            self.rows + [dict(victim, Id="extra")],
        ):
            with self.subTest(size=len(changed)):
                with self.assertRaisesRegex(ValueError, "does not match the required scenarios"):
                    make_plan(changed)
        parts = [i for i, part in enumerate(self.plan.parts) if victim["Id"] in part]
        self.assertEqual(len(parts), 1)
        part = parts[0]
        self.assertLess(part, 4)
        clause = f"FullyQualifiedName={fqn}"
        self.assertEqual([i for i in range(len(self.plan.parts))
                          if clause in self.plan.test_filter(i).split("|")], parts)
        selected = self.selected(part)
        self.verify(part, report(selected))
        for changed in (
            [row for row in selected if row != victim],
            [row for row in selected if row != victim]
            + [dict(victim, FullyQualifiedName=replacement, DisplayName=replacement)],
            selected + [dict(victim, Id="extra")],
        ):
            with self.subTest(report_size=len(changed)), self.assertRaises(ValueError):
                self.verify(part, report(changed))

    def test_app_response_completion_requires_both_apps_and_every_independent_confirmation(self):
        labels = (
            "OwnerRevocationAfterRestartWaitsForSelectedAppResponse(revokeSecond: False)",
            "OwnerRevocationAfterRestartWaitsForSelectedAppResponse(revokeSecond: True)",
            'InvalidationCompletionResponseRequiresEveryConfirmationForAnOpeningWithoutABackend(last: "response")',
            'InvalidationCompletionResponseRequiresEveryConfirmationForAnOpeningWithoutABackend(last: "receiver")',
            'InvalidationCompletionResponseRequiresEveryConfirmationForAnOpeningWithoutABackend(last: "registration")',
        )
        self.assert_required_scenarios(labels)
        for label in labels:
            victim, = [row for row in self.rows if row["DisplayName"] == f"{PILOT_WEB_CLASS}.{label}"]
            part, = [i for i, ids in enumerate(self.plan.parts) if victim["Id"] in ids]
            for display in (victim["DisplayName"], victim["FullyQualifiedName"] + "(unknown: True)"):
                extra = dict(victim, Id="extra", DisplayName=display)
                with self.subTest(extra=display):
                    with self.assertRaisesRegex(ValueError, "does not match the required scenarios"):
                        make_plan(self.rows + [extra])
                    with self.assertRaises(ValueError):
                        self.verify(part, report(self.selected(part) + [extra]))
            with self.subTest(skipped=label):
                run = report(self.selected(part))
                run.find(f"Results/UnitTestResult[@testId='{victim['Id']}']").set("outcome", "NotExecuted")
                with self.assertRaises(ValueError):
                    self.verify(part, run)

    def test_discovery_requires_the_worker_to_match_the_runbook_and_receiver(self):
        method = f"{PILOT_WEB_CLASS}.TransferDeliveryWorkerKeepsTheOriginalRunbookWithItsReceiver"
        remaining = [r for r in self.rows if r["FullyQualifiedName"] != method]
        worker = dict(Id="worker", FullyQualifiedName=method, DisplayName=method)
        make_plan(remaining + [worker])
        other = f"{PILOT_WEB_CLASS}.OtherPassingRead"
        for changed in (remaining, remaining + [dict(worker, FullyQualifiedName=other, DisplayName=other)]):
            with self.subTest(size=len(changed)):
                with self.assertRaisesRegex(ValueError, "does not match the required scenarios"):
                    make_plan(changed)

    def test_discovery_requires_both_outcomes_of_lost_delivery_confirmation(self):
        method = f"{PILOT_WEB_CLASS}.TransferDeliveryLosingConfirmationNeverReplaysTheCallback"
        other = [r for r in self.rows if r["FullyQualifiedName"] != method]
        pair = [
            dict(Id=f"confirmation-{side}", FullyQualifiedName=method, DisplayName=f"{method}(before: {side})")
            for side in (False, True)
        ]
        make_plan(other + pair)
        for victim, survivor in (pair, pair[::-1]):
            for duplicate in (False, True):
                changed = other + [survivor]
                if duplicate:
                    changed.append(dict(survivor, Id=victim["Id"]))
                with self.subTest(missing=victim["DisplayName"], duplicate=duplicate):
                    with self.assertRaisesRegex(ValueError, "does not match the required scenarios"):
                        make_plan(changed)

    def test_filter_ambiguities_are_not_silently_omitted_or_double_selected(self):
        for fqn in (f"Prefix.{PILOT_WEB_CLASS}.Nested", THEORY.lower(), THEORY[:-1] + "Y"):
            with self.assertRaises(ValueError):
                make_plan(self.rows + [dict(Id="extra", FullyQualifiedName=fqn, DisplayName=fqn)])

    def test_non_bmp_discovery_is_escaped_only_in_trx(self):
        # Use the actual xUnit and VSTest representations for the required
        # non-BMP input. The plan retains the raw discovery for fingerprinting.
        xml_rows = self.selected(4)
        rows = [dict(r, DisplayName=r["DisplayName"].replace(r"\udb40\udc01", "\U000e0001")) for r in self.rows]
        self.plan = make_plan(rows)
        self.assertTrue(any("\U000e0001" in display for _, display in self.plan.cases.values()))
        self.verify(4, report(xml_rows))
        changed = next(r for r in xml_rows if "\u2028" in r["DisplayName"])
        changed["DisplayName"] = changed["DisplayName"].replace("\u2028", "\u2029")
        with self.assertRaises(ValueError):
            self.verify(4, report(xml_rows))

    def test_unlisted_only_part_still_requires_complete_summary(self):
        for i in range(len(self.rows)):
            self.rows.append(dict(Id=f"extra-{i}", FullyQualifiedName=THEORY, DisplayName=DUPLICATE_LABEL))
        self.plan = make_plan(self.rows)
        rows = self.selected(0)
        self.assertEqual({r["FullyQualifiedName"] for r in rows}, {THEORY})
        run = report(rows)
        self.verify(0, run)
        run.remove(run.find("ResultSummary"))
        with self.assertRaises(ValueError):
            self.verify(0, run)

    def test_omitting_or_replacing_an_unlisted_case_with_consistent_totals_fails(self):
        rows = self.selected(self.web_part)
        victim = next(r for r in rows if r["DisplayName"] == DUPLICATE_LABEL)
        remaining = [r for r in rows if r != victim]
        for changed in (
            remaining,
            remaining + [dict(victim, Id="new")],
            remaining + [dict(victim, DisplayName=THEORY + "(different)")],
            remaining + [dict(victim, FullyQualifiedName=THEORY + "Changed")],
            remaining + [next(r for r in remaining if r["DisplayName"] == DUPLICATE_LABEL)],
            remaining + [self.selected(4)[0]],
            self.selected(4),
        ):
            with self.assertRaises(ValueError):
                self.verify(self.web_part, report(changed))

    def test_same_title_does_not_allow_reuse_of_an_execution_under_a_different_test_id(self):
        for consistent in (False, True):
            with self.subTest(consistent=consistent):
                run = report(self.selected(self.web_part))
                first, second, _ = [r for r in run.find("Results") if r.get("testName") == DUPLICATE_LABEL]
                victim = second.get("testId")
                second.attrib.update(first.attrib)
                second.set("testId", victim)
                if consistent:
                    # Even a matching entry and definition cannot authorize
                    # one execution to stand in for two different theory rows.
                    execution = first.get("executionId")
                    run.find(f"TestEntries/TestEntry[@testId='{victim}']").set("executionId", execution)
                    run.find(f"TestDefinitions/UnitTest[@id='{victim}']/Execution").set("id", execution)
                with self.assertRaises(ValueError):
                    self.verify(self.web_part, run)

    def test_each_execution_must_match_its_definition_result_and_entry_regardless_of_order(self):
        rows = self.selected(self.web_part)
        run = report(rows)
        run.find("TestEntries")[:] = run.find("TestEntries")[::-1]
        self.verify(self.web_part, run)
        for section, attribute in (
            ("TestDefinitions/UnitTest/Execution", "id"),
            ("Results/UnitTestResult", "executionId"),
            ("TestEntries/TestEntry", "executionId"),
            ("TestEntries/TestEntry", "testId"),
        ):
            for mutation in ("missing", "empty", "swap"):
                with self.subTest(section=section, attribute=attribute, mutation=mutation):
                    run = report(rows)
                    first, second = run.findall(section)[:2]
                    if mutation == "missing":
                        del first.attrib[attribute]
                    elif mutation == "empty":
                        first.set(attribute, "")
                    else:
                        first.attrib[attribute], second.attrib[attribute] = second.get(attribute), first.get(attribute)
                    with self.assertRaises(ValueError):
                        self.verify(self.web_part, run)

    def test_matching_empty_or_invalid_execution_ids_fail_in_all_three_sections(self):
        for execution in ("", "invalid", "00000000-0000-0000-0000-000000000000"):
            with self.subTest(execution=execution):
                run = report(self.selected(self.web_part))
                run.find("TestDefinitions/UnitTest/Execution").set("id", execution)
                run.find("TestEntries/TestEntry").set("executionId", execution)
                run.find("Results/UnitTestResult").set("executionId", execution)
                with self.assertRaises(ValueError):
                    self.verify(self.web_part, run)

    def test_missing_duplicate_and_unexpected_execution_records_fail(self):
        for change in (
            lambda run: run.remove(run.find("TestEntries")),
            lambda run: run.find("TestEntries").remove(run.find("TestEntries/TestEntry")),
            lambda run: run.find("TestEntries").append(run.find("TestEntries/TestEntry")),
            lambda run: run.find("TestDefinitions/UnitTest").remove(run.find("TestDefinitions/UnitTest/Execution")),
            lambda run: ET.SubElement(run.find("TestDefinitions/UnitTest"), "Execution", id="extra"),
        ):
            run = report(self.selected(self.web_part))
            change(run)
            with self.assertRaises(ValueError):
                self.verify(self.web_part, run)

    def test_result_ids_outcomes_and_summary_are_checked_independently(self):
        rows = self.selected(self.web_part)
        for mutate in (
            lambda run: run.find("Results")[0].set("testId", run.find("Results")[1].get("testId")),
            lambda run: run.find("Results")[0].set("testName", "different"),
            lambda run: run.find("Results")[0].set("outcome", "NotExecuted"),
            lambda run: run.find("Results")[0].set("outcome", "Failed"),
            lambda run: run.remove(run.find("ResultSummary")),
            lambda run: run.find("ResultSummary").set("outcome", "Aborted"),
            lambda run: run.find("ResultSummary/Counters").set("total", "0"),
            lambda run: run.find("ResultSummary/Counters").set("failed", "1"),
            lambda run: ET.SubElement(run, "ResultSummary", outcome="Completed"),
        ):
            run = report(rows)
            mutate(run)
            with self.assertRaises(ValueError):
                self.verify(self.web_part, run)

    def test_nested_extra_results_or_definitions_cannot_hide_behind_passing_totals(self):
        for entry in ("result", "definition"):
            with self.subTest(entry=entry):
                run = report(self.selected(4))
                if entry == "result":
                    inner = ET.SubElement(run.find("Results")[0], "InnerResults")
                    ET.SubElement(inner, "UnitTestResult", testId="extra", outcome="NotExecuted")
                else:
                    ET.SubElement(run.find("TestDefinitions")[0], "UnitTest", id="extra")
                with self.assertRaises(ValueError):
                    self.verify(4, run)

    def test_rejects_unknown_or_incomplete_outcomes_and_counters(self):
        rows = self.selected(4)
        for target, attribute, value in (
            ("Results/UnitTestResult", "outcome", "PassedButRunAborted"),
            ("Results/UnitTestResult", "outcome", None),
            ("ResultSummary", "outcome", "Unknown"),
            ("ResultSummary", "outcome", None),
            ("ResultSummary/Counters", "passed", None),
            ("ResultSummary/Counters", "executed", "0"),
            ("ResultSummary/Counters", "notExecuted", "1"),
            ("ResultSummary/Counters", "unexpected", "1"),
        ):
            with self.subTest(target=target, attribute=attribute, value=value):
                run = report(rows)
                if value is None:
                    del run.find(target).attrib[attribute]
                else:
                    run.find(target).set(attribute, value)
                with self.assertRaises(ValueError):
                    self.verify(4, run)

    def test_only_a_matching_longer_result_may_extend_a_truncated_definition(self):
        row = next(r for r in self.rows if r["FullyQualifiedName"] == f"{OTHER}.Extra")
        prefix = f"{OTHER}.Extra(".ljust(444, "x")
        row["DisplayName"] = prefix + "···"
        self.plan = make_plan(self.rows)
        run = report(self.selected(4))
        result = run.find(f"Results/UnitTestResult[@testId='{row['Id']}']")
        result.set("testName", prefix + "tail)")
        self.verify(4, run)
        result.set("testName", prefix[:-1] + "other)")
        with self.assertRaises(ValueError):
            self.verify(4, run)


if __name__ == "__main__":
    unittest.main()
