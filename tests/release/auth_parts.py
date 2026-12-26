"""Run the release Auth selection in parallel on one runner, with a database per part."""
from __future__ import annotations

from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import subprocess
import time
from uuid import UUID
import xml.etree.ElementTree as ET

from auth_plan import Plan, make_plan
from check_product_tests import AUTH_PROJECT, SUITES, auth_postgres

PROJECT = f"tests/{AUTH_PROJECT}/{AUTH_PROJECT}.csproj"
MAX_FAILED_METHODS = 20
MAX_METHOD_LENGTH = 256


def discover(directory: Path) -> Plan:
    # Discover and run the very same assembly. The SDK provides the translation
    # layer used by Discovery, including the actual IDs of repeated test titles.
    subprocess.run(["dotnet", "build", PROJECT, "--nologo"], check=True)
    properties = json.loads(subprocess.check_output([
        "dotnet", "msbuild", PROJECT, "-getProperty:TargetPath,MSBuildToolsPath",
    ]))["Properties"]
    assembly = Path(properties["TargetPath"])
    console = Path(properties["MSBuildToolsPath"]) / "vstest.console.dll"
    manifest = directory / "discovery.json"
    subprocess.run([
        "dotnet", "run", "--project", "tests/release/Discovery", "--",
        console, assembly, manifest,
    ], check=True)
    rows = json.loads(manifest.read_bytes())
    plan = make_plan(rows)
    print(f"Discovered {len(rows)} Auth cases, selected {len(plan.cases)} "
          f"across {len(SUITES[AUTH_PROJECT])} classes", flush=True)
    return plan


def _failure_summary(report: Path, plan: Plan, part: int) -> str:
    # The TRX is private. Verify its identity links and outcomes, then select
    # method names from discovery. Never format a parse error or report value.
    try:
        root = ET.parse(report).getroot()
    except FileNotFoundError:
        return "TRX missing"
    except (OSError, ET.ParseError, LookupError, ValueError):
        return "TRX unreadable or malformed"

    selected = plan.parts[part]
    containers = root.findall("./{*}Results")
    if root.tag.split("}")[-1] != "TestRun" or len(containers) != 1:
        return "TRX incomplete or malformed"
    results = containers[0].findall("./{*}UnitTestResult")
    ids = Counter(row.get("testId") for row in results)
    if ids.keys() - selected:
        return "TRX contains unknown or out-of-part IDs"
    if (ids != Counter(selected) or len(results) != len(containers[0])
            or len(root.findall(".//{*}UnitTestResult")) != len(results)):
        return "TRX incomplete or ambiguous"

    outcomes = Counter(row.get("outcome") for row in results)
    if outcomes.keys() - {"Passed", "Failed"}:
        return "TRX contains inconclusive outcomes"
    summaries = root.findall("./{*}ResultSummary")
    counters = root.findall("./{*}ResultSummary/{*}Counters")
    counts = {"total": len(selected), "executed": len(selected),
              "passed": outcomes["Passed"], "failed": outcomes["Failed"]}
    summary_outcomes = {"Failed"} if outcomes["Failed"] else {"Completed", "Passed"}
    if (len(summaries) != 1 or len(counters) != 1
            or summaries[0].get("outcome") not in summary_outcomes
            or any(counters[0].get(key) != str(value) for key, value in counts.items())
            or any(value != "0" for key, value in counters[0].attrib.items() if key not in counts)):
        return "TRX incomplete or inconsistent"

    # A partially written report can retain results without the corresponding
    # entries or definitions. Bind each selected ID to a distinct execution and
    # the same method in all sections, as check_trx does for successful runs.
    definitions = root.findall("./{*}TestDefinitions")
    entries = root.findall("./{*}TestEntries")
    if len(definitions) != 1 or len(entries) != 1:
        return "TRX incomplete or inconsistent"
    definition_rows = definitions[0].findall("./{*}UnitTest")
    entry_rows = entries[0].findall("./{*}TestEntry")
    for rows, container, tag, attribute in (
        (definition_rows, definitions[0], "UnitTest", "id"),
        (entry_rows, entries[0], "TestEntry", "testId"),
    ):
        if (len(rows) != len(container) or len(root.findall(f".//{{*}}{tag}")) != len(rows)
                or Counter(row.get(attribute) for row in rows) != ids):
            return "TRX incomplete or inconsistent"

    if any(len(root.findall(f".//{{*}}{tag}")) != len(selected) for tag in ("Execution", "TestMethod")):
        return "TRX incomplete or inconsistent"
    executions = {}
    for definition in definition_rows:
        test_id = definition.get("id")
        records = definition.findall("{*}Execution")
        methods = definition.findall("{*}TestMethod")
        if len(records) != 1 or len(methods) != 1:
            return "TRX incomplete or inconsistent"
        execution = records[0].get("id", "")
        try:
            identifier = UUID(execution)
        except ValueError:
            return "TRX incomplete or inconsistent"
        method = methods[0]
        fqn = f"{method.get('className', '').split(',')[0]}.{method.get('name', '')}"
        if (not identifier.int or str(identifier) != execution
                or fqn != plan.cases[test_id][0]
                or definition.get("name", "").partition("(")[0] != fqn):
            return "TRX incomplete or inconsistent"
        executions[test_id] = execution
    if len(set(executions.values())) != len(selected):
        return "TRX incomplete or inconsistent"
    for rows in (entry_rows, results):
        if {row.get("testId"): row.get("executionId") for row in rows} != executions:
            return "TRX incomplete or inconsistent"
    if any(row.get("testName", "").partition("(")[0] != plan.cases[row.get("testId")][0]
           for row in results):
        return "TRX incomplete or inconsistent"

    methods = {plan.cases[row.get("testId")][0] for row in results if row.get("outcome") == "Failed"}
    if not methods:
        return "TRX has no failed test results"
    names = sorted(name for name in methods if len(name) <= MAX_METHOD_LENGTH)[:MAX_FAILED_METHODS]
    summary = "Failed test methods: " + ", ".join(names) if names else "Failed test methods omitted"
    if names and len(names) < len(methods):
        summary += " (additional methods omitted)"
    return summary


def _run_part(directory: Path, plan: Plan, part: int, postgres_bin: Path) -> Path:
    started = time.monotonic()
    directory.mkdir(mode=0o700, exist_ok=False)
    report = directory / "auth.trx"
    print(f"Starting Auth part {part} with {len(plan.parts[part])} cases", flush=True)
    with auth_postgres(postgres_bin) as database:
        env = os.environ.copy()
        env.pop("KORAT_TEST_POSTGRES_SOCKET", None)
        env["KORAT_TEST_POSTGRES"] = database
        # VSTest failures can contain argument values. Keep them in the job's
        # private workspace. Only plan-validated method names may be reported.
        with (directory / "vstest.log").open("xb") as log:
            test = subprocess.run([
                "dotnet", "test", PROJECT, "--no-build", "--filter", plan.test_filter(part),
                "--logger", f"trx;LogFileName={report.name}", "--results-directory", directory,
            ], env=env, stdout=log, stderr=subprocess.STDOUT)
        if test.returncode:
            try:
                summary = _failure_summary(report, plan, part)
            except Exception:
                # Diagnostics must never replace the original process failure.
                summary = "TRX diagnostics unavailable"
            raise RuntimeError(f"Auth part {part} failed (VSTest exit {test.returncode}): {summary}")

    print(f"Finished Auth part {part} in {time.monotonic() - started:.1f}s", flush=True)
    return report


def verify_reports(plan: Plan, reports: list[Path]) -> None:
    if len(reports) != len(plan.parts):
        raise ValueError("Expected one report per Auth part")
    executed: Counter[str] = Counter()
    executions: set[str] = set()
    totals: dict[str, float] = defaultdict(float)
    for part, report in enumerate(reports):
        plan.verify(part, report)
        for row in ET.parse(report).findall("./{*}Results/{*}UnitTestResult"):
            execution = row.attrib["executionId"]
            if execution in executions:
                raise ValueError("Auth parts share an execution ID")
            executions.add(execution)
            test_id = row.attrib["testId"]
            executed[test_id] += 1
            method, _ = plan.cases[test_id]
            hours, minutes, seconds = row.attrib["duration"].split(":")
            totals[method.rpartition(".")[0]] += int(hours) * 3600 + int(minutes) * 60 + float(seconds)
        print(f"Verified Auth part {part} with {len(plan.parts[part])} cases")
    if executed != Counter(plan.cases.keys()):
        raise ValueError("Auth results do not cover the discovery exactly once")
    # Durations can overlap. These identify slow classes, not elapsed wall time.
    for name in sorted(totals, key=totals.get, reverse=True)[:5]:
        print(f"{name} total case time {totals[name]:.1f}s")
    print(f"Verified all {len(executed)} selected Auth cases exactly once", flush=True)


def run_all(directory: Path, postgres_bin: Path) -> None:
    broker = Path(os.environ.get("KORAT_TEST_NATS_SERVER", ""))
    if not broker.is_absolute() or not broker.is_file():
        raise ValueError("Partitioned Auth tests require an absolute path to the isolated NATS test executable")
    directory.mkdir(mode=0o700, exist_ok=False)
    plan = discover(directory)
    # Build once, then share immutable inputs. Each process has an independent
    # temporary cluster, its own output directory and test-local broker ports.
    with ThreadPoolExecutor(max_workers=len(plan.parts)) as pool:
        workers = [
            pool.submit(_run_part, directory / f"part-{part}", plan, part, postgres_bin)
            for part in range(len(plan.parts))
        ]
        reports = [worker.result() for worker in workers]
    verify_reports(plan, reports)
