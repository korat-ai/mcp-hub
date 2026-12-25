"""Run one assigned share of the Auth release tests in a private PostgreSQL instance."""
from __future__ import annotations

import argparse
from collections import defaultdict
import hashlib
import json
import os
from pathlib import Path
import subprocess
import time
import xml.etree.ElementTree as ET

from auth_plan import Plan, WEB_PARTS, make_plan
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


def fingerprint(plan: Plan, sha: str, run_id: str, attempt: str) -> str:
    # Bind every worker to the full selection AND assignment, including theory
    # rows with identical labels. Only this digest is passed between jobs.
    parts = [[(key, *plan.cases[key]) for key in sorted(ids)] for ids in plan.parts]
    payload = json.dumps([sha, run_id, attempt, parts], separators=(",", ":"))
    return hashlib.sha256(payload.encode()).hexdigest()


def print_durations(plan: Plan, report: Path) -> None:
    # Durations can overlap. They help locate slow classes, not measure wall time.
    totals: dict[str, float] = defaultdict(float)
    for row in ET.parse(report).findall("./{*}Results/{*}UnitTestResult"):
        method, _ = plan.cases[row.attrib["testId"]]
        hours, minutes, seconds = row.attrib["duration"].split(":")
        totals[method.rpartition(".")[0]] += int(hours) * 3600 + int(minutes) * 60 + float(seconds)
    for name in sorted(totals, key=totals.get, reverse=True)[:5]:
        print(f"{name} total case time {totals[name]:.1f}s")


def run_part(directory: Path, part: int, postgres_bin: Path) -> None:
    started = time.monotonic()
    directory.mkdir(mode=0o700, parents=True, exist_ok=False)
    plan = discover(directory)
    test_filter = plan.test_filter(part)
    report = directory / "auth.trx"
    print(f"Running Auth part {part} with {len(plan.parts[part])} cases", flush=True)
    with auth_postgres(postgres_bin) as database:
        env = os.environ.copy()
        env.pop("KORAT_TEST_POSTGRES_SOCKET", None)
        env["KORAT_TEST_POSTGRES"] = database
        # VSTest may include argument values in failure messages. Keep them
        # private to this runner, including on errors.
        with (directory / "vstest.log").open("xb") as log:
            test = subprocess.run([
                "dotnet", "test", PROJECT, "--no-build", "--filter", test_filter,
                "--logger", f"trx;LogFileName={report.name}", "--results-directory", directory,
            ], env=env, stdout=log, stderr=subprocess.STDOUT)
        if test.returncode:
            raise RuntimeError(f"Auth part {part} failed (VSTest exit {test.returncode})")

    plan.verify(part, report)
    print_durations(plan, report)
    print(f"Verified Auth part {part}, {len(plan.parts[part])} cases in {time.monotonic() - started:.1f}s", flush=True)
    if os.environ.get("GITHUB_ACTIONS") == "true":
        result = fingerprint(plan, os.environ["GITHUB_SHA"], os.environ["GITHUB_RUN_ID"],
                             os.environ["GITHUB_RUN_ATTEMPT"])
        with Path(os.environ["GITHUB_OUTPUT"]).open("a", encoding="utf-8") as output:
            output.write(f"part_{part}={result}\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--part", required=True, type=int, choices=range(WEB_PARTS + 1))
    parser.add_argument("--auth-postgres-bin", required=True, type=Path)
    args = parser.parse_args()
    run_part(args.directory.resolve(), args.part, args.auth_postgres_bin)
