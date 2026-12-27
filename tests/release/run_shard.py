"""Run one part of a long test project, and prove that the parts together run every test.

Each part asks the project for all its tests, picks its own by the table below, and fails unless
its report holds exactly those, each method with as many cases. A test belongs to the part whose prefix it starts with, and to the
last part when there is none, so a new test cannot fall between the parts.
"""
from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from datetime import timedelta
from pathlib import Path
import subprocess
import xml.etree.ElementTree as ET


REST = "rest"
PUBLICATION = "Korat.Auth.Tests.OrganizationPublicationWebTests."
SHARDS = {
    "Korat.Auth.Tests": {
        "service-sessions": (PUBLICATION + "ServiceS", PUBLICATION + "ServiceP", PUBLICATION + "ServiceO"),
        "services": tuple(PUBLICATION + "Service" + c for c in "ABCDEFGHIJKLMNQRTUVWXYZ_"),
        "members": tuple(PUBLICATION + c for c in "LMO"),
        "access": tuple(PUBLICATION + c for c in "ACDEFR"),
    },
}
STALLED_AFTER = "5m"


def shard_of(project: str, test: str) -> str:
    return next((name for name, prefixes in SHARDS[project].items() if test.startswith(prefixes)), REST)


def filter_for(project: str, shard: str) -> str:
    if shard == REST:
        return "&".join(f"FullyQualifiedName!~{p}" for prefixes in SHARDS[project].values() for p in prefixes)
    return "|".join(f"FullyQualifiedName~{p}" for p in SHARDS[project][shard])


def discover(project: str) -> list[str]:
    listing = subprocess.run(
        ["dotnet", "test", f"tests/{project}", "--no-build", "--list-tests"],
        check=True, stdout=subprocess.PIPE, text=True, encoding="utf-8").stdout
    return [line.strip() for line in listing.split("\n") if line.startswith("    ")]


def method(test: str) -> str:
    """The name without its arguments, which the list and the report do not write alike."""
    return test.split("(")[0]


def read_report(path: Path) -> list[tuple[str, str, float]]:
    results = []
    for result in ET.parse(path).getroot().findall("./{*}Results/{*}UnitTestResult"):
        hours, minutes, seconds = result.get("duration", "0:0:0").split(":")
        duration = timedelta(hours=int(hours), minutes=int(minutes), seconds=float(seconds))
        results.append((result.attrib["testName"], result.get("outcome", ""), duration.total_seconds()))
    return results


def check(expected: list[str], results: list[tuple[str, str, float]]) -> None:
    wanted, found = Counter(map(method, expected)), Counter(method(name) for name, _, _ in results)
    problems = [f"{found[name]} of {wanted[name]} cases ran: {name}" for name in wanted if found[name] < wanted[name]]
    problems += [f"{found[name]} cases ran, {wanted[name]} expected: {name}" for name in found if found[name] > wanted[name]]
    problems += [f"{outcome}: {name}" for name, outcome, _ in results if outcome != "Passed"]
    if problems:
        raise SystemExit("\n".join(problems))


def main(project: str, shard: str, directory: Path) -> None:
    tests = discover(project)
    parts = Counter(shard_of(project, test) for test in tests)
    empty = {*SHARDS[project], REST} - parts.keys()
    if empty:
        raise SystemExit(f"No tests in {', '.join(sorted(empty))}. Update the table.")
    print(f"{len(tests)} tests in all: " + ", ".join(f"{n} {name}" for name, n in sorted(parts.items())), flush=True)

    report = directory.resolve() / f"{project}.{shard}.trx"
    run = subprocess.run([
        "dotnet", "test", f"tests/{project}", "--no-build", "--filter", filter_for(project, shard),
        # Every finished test with its time, so a log that ends early shows where.
        "--logger", "console;verbosity=normal", "--logger", f"trx;LogFileName={report}",
        "--blame-hang", "--blame-hang-dump-type", "none", "--blame-hang-timeout", STALLED_AFTER,
    ])
    if not report.exists():
        raise SystemExit(run.returncode or 1)
    results = read_report(report)
    seconds, count = defaultdict(float), Counter()
    for name, _, duration in results:
        suite = method(name).rsplit(".", 1)[0]
        seconds[suite] += duration
        count[suite] += 1
    for suite, total in sorted(seconds.items(), key=lambda item: -item[1])[:15]:
        print(f"{total:7.1f} s  {count[suite]:4} tests  {suite}")
    check([test for test in tests if shard_of(project, test) == shard], results)
    if run.returncode:
        raise SystemExit(run.returncode)
    print(f"{len(results)} of {len(tests)} tests ran and passed in this part.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("project", choices=SHARDS)
    parser.add_argument("shard")
    parser.add_argument("directory", type=Path)
    arguments = parser.parse_args()
    if arguments.shard not in {*SHARDS[arguments.project], REST}:
        parser.error(f"unknown part {arguments.shard}")
    main(arguments.project, arguments.shard, arguments.directory)
