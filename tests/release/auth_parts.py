"""Run the release Auth selection in parallel on one runner, with a database per part."""
from __future__ import annotations

from collections import Counter, defaultdict
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import subprocess
import time
import xml.etree.ElementTree as ET

from auth_plan import Plan, make_plan
from check_product_tests import AUTH_PROJECT, SUITES, auth_postgres

PROJECT = f"tests/{AUTH_PROJECT}/{AUTH_PROJECT}.csproj"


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
        # private workspace. The caller sees the failing part and exit status.
        with (directory / "vstest.log").open("xb") as log:
            test = subprocess.run([
                "dotnet", "test", PROJECT, "--no-build", "--filter", plan.test_filter(part),
                "--logger", f"trx;LogFileName={report.name}", "--results-directory", directory,
            ], env=env, stdout=log, stderr=subprocess.STDOUT)
        if test.returncode:
            raise RuntimeError(f"Auth part {part} failed (VSTest exit {test.returncode})")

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
