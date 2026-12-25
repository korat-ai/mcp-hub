"""Exercise Auth selection and its TRX contract without running the .NET suite."""
from __future__ import annotations

from contextlib import redirect_stdout
import io
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from uuid import uuid4
import xml.etree.ElementTree as ET

from auth_plan import make_plan
from check_product_tests import AUTH_PROJECT, LOGIN_CASES, PILOT_WEB_CLASS, SUITES
from test_employee_reports import (
    MEMBER_PILOT_EXPECTED, PILOT_WEB_EXPECTED, PROFILE, PROVISION,
    QUEUED_SCHEDULED, QUEUED_SUFFIXES, QUEUED_WORKER,
)


OTHER = f"{AUTH_PROJECT}.NatsUrlTests"
THEORY = f"{PILOT_WEB_CLASS}.AdditionalTheory"
DUPLICATE_LABEL = f"{THEORY}(value: \"same\u2028title\u2029\")"


def web_labels():
    yield from PILOT_WEB_EXPECTED
    for method in (QUEUED_WORKER, QUEUED_SCHEDULED):
        for suffix in QUEUED_SUFFIXES:
            yield method + suffix
    for method, suffixes in MEMBER_PILOT_EXPECTED.items():
        for suffix in suffixes:
            yield method + suffix


def discovery():
    rows = []

    def add(fqn, display):
        rows.append(dict(Id=str(len(rows)), FullyQualifiedName=fqn, DisplayName=display))

    for suffix in SUITES[AUTH_PROJECT]:
        name = f"{AUTH_PROJECT}.{suffix}"
        if name == PILOT_WEB_CLASS:
            labels = [*web_labels(), "OrdinaryPassingTest"]
        elif name in LOGIN_CASES:
            labels = [
                method + (f"(row: {index})" if count > 1 else "")
                for method, count in LOGIN_CASES[name].items()
                for index in range(count)
            ]
        else:
            labels = ["OrdinaryPassingTest"]
        for label in labels:
            add(f"{name}.{label.partition('(')[0]}", f"{name}.{label}")
    for _ in range(3):
        add(THEORY, DUPLICATE_LABEL)
    add(f"{OTHER}.Extra", f"{OTHER}.Extra")
    add(f"{OTHER}.UnicodeTheory", f'{OTHER}.UnicodeTheory(value: "a\U000e0001b\u2028c\u2029d")')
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
        label = row["DisplayName"].replace("\U000e0001", r"\udb40\udc01")
        test = ET.SubElement(definitions, "UnitTest", id=row["Id"], name=label)
        ET.SubElement(test, "Execution", id=execution)
        ET.SubElement(test, "TestMethod", className=name, name=method)
        ET.SubElement(entries, "TestEntry", testId=row["Id"], executionId=execution)
        ET.SubElement(results, "UnitTestResult", testId=row["Id"], executionId=execution,
                      testName=label, outcome="Passed")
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

    def test_each_required_web_row_is_checked_with_an_unchanged_discovery_size(self):
        required = {f"{PILOT_WEB_CLASS}.{label}" for label in web_labels()}
        self.assertEqual(len(required), 4 + 8 + 10)
        for row in self.rows:
            if row["DisplayName"] not in required:
                continue
            siblings = [r for r in self.rows if r["FullyQualifiedName"] == row["FullyQualifiedName"] and r != row]
            replacements = [dict(row, FullyQualifiedName=f"{PILOT_WEB_CLASS}.New",
                                 DisplayName=f"{PILOT_WEB_CLASS}.New")]
            if siblings:
                replacements.append(dict(siblings[0], Id=row["Id"]))
            for replacement in replacements:
                with self.subTest(display=row["DisplayName"], replacement=replacement["DisplayName"]):
                    changed = [replacement if r == row else r for r in self.rows]
                    self.assertEqual(len(changed), len(self.rows))
                    with self.assertRaises(ValueError):
                        make_plan(changed)

    def test_each_required_login_row_is_checked_with_an_unchanged_discovery_size(self):
        for name, count in ((PROFILE, 56), (PROVISION, 21)):
            required = [r for r in self.rows if r["FullyQualifiedName"].startswith(name + ".")]
            self.assertEqual(len(required), count)
            for row in required:
                method = row["FullyQualifiedName"]
                siblings = [r for r in required if r["FullyQualifiedName"] == method and r != row]
                replacements = [dict(row, FullyQualifiedName=f"{name}.New", DisplayName=f"{name}.New")]
                if siblings:
                    replacements.append(dict(siblings[0], Id=row["Id"]))
                else:
                    replacements.append(dict(row, DisplayName=method + "(unknown: True)"))
                for replacement in replacements:
                    with self.subTest(display=row["DisplayName"], replacement=replacement["DisplayName"]):
                        changed = [replacement if r == row else r for r in self.rows]
                        self.assertEqual(len(changed), len(self.rows))
                        with self.assertRaises(ValueError):
                            make_plan(changed)

    def test_removing_a_required_class_from_the_selection_does_not_drop_its_manifest(self):
        for name in (PILOT_WEB_CLASS, PROFILE, PROVISION):
            with self.subTest(name=name):
                suffix = name.removeprefix(AUTH_PROJECT + ".")
                suites = tuple(value for value in SUITES[AUTH_PROJECT] if value != suffix)
                with patch.dict(SUITES, {AUTH_PROJECT: suites}), self.assertRaises(ValueError):
                    make_plan(self.rows)

    def test_login_theory_rows_must_remain_distinct_in_the_trx_representation(self):
        row = next(r for r in self.rows if r["FullyQualifiedName"].startswith(PROFILE + ".")
                   and "(" in r["DisplayName"])
        sibling = next(r for r in self.rows if r["FullyQualifiedName"] == row["FullyQualifiedName"] and r != row)
        replaced = [dict(r) for r in self.rows]
        label = row["FullyQualifiedName"] + '(row: "\U000e0001")'
        for r in replaced:
            if r["Id"] == row["Id"]:
                r["DisplayName"] = label
            elif r["Id"] == sibling["Id"]:
                r["DisplayName"] = label.replace("\U000e0001", r"\udb40\udc01")
        self.assertEqual(len(replaced), len(self.rows))
        with self.assertRaises(ValueError):
            make_plan(replaced)

    def test_filter_ambiguities_are_not_silently_omitted_or_double_selected(self):
        for fqn in (f"Prefix.{PILOT_WEB_CLASS}.Nested", THEORY.lower(), THEORY[:-1] + "Y"):
            with self.assertRaises(ValueError):
                make_plan(self.rows + [dict(Id="extra", FullyQualifiedName=fqn, DisplayName=fqn)])

    def test_non_bmp_discovery_is_escaped_only_in_trx(self):
        # An unlisted theory row exercises the raw discovery and VSTest
        # representations independently of the required scenario manifest.
        xml_rows = [
            dict(r, DisplayName=r["DisplayName"].replace("\U000e0001", r"\udb40\udc01"))
            for r in self.selected(4)
        ]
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

    def test_required_profile_theory_cannot_change_its_title_after_discovery(self):
        method = f"{PROFILE}.UnsafeOrMissingIdTokenNameDoesNotBecomePersonalSpaceTitle"
        rows = [row for row in self.selected(4) if row["FullyQualifiedName"] == method]
        self.assertEqual(len(rows), 41)
        run = report(self.selected(4))
        self.verify(4, run)
        test_id = rows[0]["Id"]
        result = run.find(f"Results/UnitTestResult[@testId='{test_id}']")
        definition = run.find(f"TestDefinitions/UnitTest[@id='{test_id}']")
        replacement = method + "(row: 1000)"
        self.assertFalse(any(row.get("testName") == replacement for row in run.find("Results")))
        # Keep the method, test ID, execution links and summary intact.
        result.set("testName", replacement)
        definition.set("name", replacement)
        with self.assertRaises(ValueError):
            self.verify(4, run)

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
