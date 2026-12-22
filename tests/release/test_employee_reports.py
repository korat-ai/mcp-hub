"""Exercise the per-scenario release checks without a broker or a database."""
from contextlib import redirect_stdout
import io
from pathlib import Path
import tempfile
import unittest
import xml.etree.ElementTree as ET

from check_product_tests import LOGIN_CASES, SUITES, check_trx


PROFILE = "Korat.Auth.Tests.OrganizationWorkProfileTests"
PROVISION = "Korat.Auth.Tests.UserProvisioningTests"
CONSENT = "Korat.Cloud.IntegrationTests.SpaceMcpOAuth.KoratAuthorizeConsentPageTests"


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
            for method, count in LOGIN_CASES[name].items():
                for index in range(count):
                    key = str(len(self.results))
                    test = ET.SubElement(self.definitions, "UnitTest", id=key)
                    ET.SubElement(test, "TestMethod", className=f"{name}, Example", name=method)
                    row = f"{name}.{method}" + (f"(row: {index})" if count > 1 else "")
                    ET.SubElement(self.results, "UnitTestResult", testId=key, testName=row, outcome="Passed")
        self.summary = ET.SubElement(self.run, "ResultSummary", outcome="Completed")
        self.counts = ET.SubElement(self.summary, "Counters")
        self.recount()

    def recount(self):
        for key in ("total", "passed", "executed"):
            self.counts.set(key, str(len(self.results)))

    def verify(self):
        ET.ElementTree(self.run).write(self.path, encoding="utf-8")
        with redirect_stdout(io.StringIO()):
            check_trx(self.path, self.required)

    def test_registered_classes_have_the_reviewed_coverage(self):
        selected = {f"{project}.{suite}" for project, suites in SUITES.items() for suite in suites}
        self.assertLessEqual({PROFILE, PROVISION, CONSENT}, selected)
        for name, methods, cases in [(PROFILE, 9, 56), (PROVISION, 5, 21), (CONSENT, 10, 10)]:
            self.assertEqual(len(LOGIN_CASES[name]), methods)
            self.report(name)
            self.assertEqual(len(self.results), cases)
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
        with self.assertRaisesRegex(ValueError, "expected .* results"):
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
