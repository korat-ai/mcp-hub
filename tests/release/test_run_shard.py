"""The comparison that keeps the parts of a split test project complete."""
from pathlib import Path
import unittest

from run_shard import PUBLICATION, REST, SHARDS, check, filter_for, shard_of


AUTH = "Korat.Auth.Tests"
OFF, ON, OTHER = "Suite.Approval", "Suite.Approval", "Suite.Other"
EXPECTED = {"off": OFF, "on": ON, "other": OTHER}


def passed(*cases):
    return [(case, "Passed", 0.1) for case in cases]


class CheckTests(unittest.TestCase):
    def test_accepts_every_case_once_in_any_order(self):
        check(EXPECTED, passed("off", "on", "other"))
        check(EXPECTED, passed("other", "on", "off"))

    def test_rejects_a_repeated_case_in_place_of_another_of_the_same_method(self):
        with self.assertRaises(SystemExit) as error:
            check(EXPECTED, passed("off", "off", "other"))
        self.assertIn("not run: Suite.Approval (on)", str(error.exception))
        self.assertIn("2 results for one case: Suite.Approval (off)", str(error.exception))

    def test_rejects_a_missing_an_extra_and_a_repeated_case(self):
        for results in (passed("off", "on"), passed("off", "on", "other", "new"), passed("off", "on", "other", "on"), []):
            with self.subTest(results), self.assertRaises(SystemExit):
                check(EXPECTED, results)

    def test_rejects_every_outcome_but_passed(self):
        for outcome in ("Failed", "NotExecuted", ""):
            with self.subTest(outcome), self.assertRaises(SystemExit):
                check(EXPECTED, passed("off", "on") + [("other", outcome, 0)])


class ShardTests(unittest.TestCase):
    def test_a_test_without_a_part_goes_to_the_last_one(self):
        for name in ("Korat.Auth.Tests.NewSuite.Test", PUBLICATION + "Zebra"):
            self.assertEqual(shard_of(AUTH, name), REST)

    def test_server_matrix_runs_each_part_exactly_once(self):
        workflow = Path(__file__).resolve().parents[2] / ".github" / "workflows" / "test-server.yml"
        rows = [line.strip() for line in workflow.read_text(encoding="utf-8").splitlines()
                if line.strip().startswith("shard:")]
        self.assertEqual(len(rows), 1)
        parts = rows[0].removeprefix("shard: [").removesuffix("]").split(",")
        self.assertCountEqual([s.strip() for s in parts], [*SHARDS[AUTH], REST])

    def test_no_prefix_belongs_to_two_parts(self):
        prefixes = [prefix.casefold() for part in SHARDS[AUTH].values() for prefix in part]
        for prefix in prefixes:
            self.assertEqual([p for p in prefixes if prefix.startswith(p)], [prefix])

    def test_the_last_part_excludes_what_the_others_include(self):
        included = [term for part in SHARDS[AUTH] for term in filter_for(AUTH, part).split("|")]
        self.assertEqual([term.replace("~", "!~") for term in included], filter_for(AUTH, REST).split("&"))

    def test_request_and_registered_cases_match_exactly_one_filter(self):
        cases = {
            "access": ("ActionHttpRpcApprovedReplyUsesItsOwnWindowAfterAQueuedWrite",),
            "requests": (
                "ReceiverMigrationRollbackPreservesAnOpeningCommittedAfterTheSnapshot",
                "ReConnectWithNewTransport",
                "ReinvitedRecipientAndNewReviewKeepTheirOwnPublicationDetails",
                "RejectedListingStaysHiddenAndMemberPublisherCanRetireTheExpiredSource",
                "RemovalHistoryEndsWithOwnerAuthorityOnTheSameBinding",
                "RenewalRequiresLiveMembershipAndAssignmentEvenWhenOAuthRowsAreValid",
                "RequestCannotSurviveRemovingAndRestoringAParticipant",
                "ResponseConfirmationRetryLeavesTheAttemptPendingOnPermanentFailureOrCancellation",
                "ReviewChangesDistinguishChangedAndRestoredDefinitions",
                "RegisteredActionHttpRejectsStaleWitnessBeforeWrite",
                "RegisteredActionHttpReplacementGrantCannotInheritAReadyResponse",
            ),
            "registered": (
                "RegisteredCrossHostResponseConfirmsOnlyTheInFlightWriteAfterWithdrawal",
                "RegisteredEntryCannotPartiallyEnableIssuanceOrRuntime",
                "RegisteredResponseAcknowledgementLossNeverResendsTheResponse",
                "RegisteredActionHttpConcurrentReturnsEachAuthorizedResultExactlyOnce",
                "RegisteredActionHttpDelayedReturnConfirmationKeepsExactOutstandingWrite",
                "RegisteredActionHttpKeepsHiddenAndOrdinaryCallsAndNotificationsSeparate",
                "RegisteredActionHttpLostConfirmationNeverRepeatsSourceOrBody",
                "RegisteredActionHttpNextCallWaitsForFirstWriteDecision",
                "RegisteredActionHttpOrdersTheEditWithWriterInvocation",
                "RegisteredActionHttpPreservesErrorDataAndDistinguishesRefusal",
                "RegisteredActionHttpStopsBeforeSendingTheAnswer",
                "RegisteredActionHttpWithholdsAfterInvalidationDuringFinalBinding",
            ),
            REST: ("RegisteredActionHttpFutureTest", "ReopenedFutureTest", "RegisteredFutureTest"),
        }
        # VSTest uses containment, while shard_of uses prefixes. Check both
        # independently so a case cannot be selected again by the last part.
        filters = {part: filter_for(AUTH, part) for part in (*SHARDS[AUTH], REST)}

        def selected(part, name):
            expression = filters[part].casefold()
            if part == REST:
                return all(term.split("!~")[1] not in name.casefold() for term in expression.split("&"))
            return any(term.split("~")[1] in name.casefold() for term in expression.split("|"))

        for part, methods in cases.items():
            for method in methods:
                with self.subTest(part=part, method=method):
                    name = PUBLICATION + method
                    self.assertEqual(shard_of(AUTH, name), part)
                    self.assertEqual([p for p in filters if selected(p, name)], [part])


if __name__ == "__main__":
    unittest.main()
