"""Run one part of a long test project, and prove that the parts together run every test.

Each part asks the project for all its tests, picks its own by the table below, and fails unless
its report holds exactly those, once each. A test belongs to the part whose prefix it starts with,
and to the last part when there is none, so a new test cannot fall between the parts.

Cases are compared by the id that the test platform gives them. Cases of one method differ only in
their arguments, and the list and the report do not print those alike.
"""
from __future__ import annotations

import argparse
from collections import Counter, defaultdict
from datetime import timedelta
from pathlib import Path
import re
import subprocess
import tempfile
import xml.etree.ElementTree as ET


REST = "rest"
PUBLICATION = "Korat.Auth.Tests.OrganizationPublicationWebTests."
ACTION_HTTP = PUBLICATION + "RegisteredActionHttp"
SHARDS = {
    "Korat.Auth.Tests": {
        "service-sessions": (PUBLICATION + "ServiceS", PUBLICATION + "ServiceP", PUBLICATION + "ServiceO"),
        "services": tuple(PUBLICATION + "Service" + c for c in "ABCDEFGHIJKLMNQRTUVWXYZ_"),
        # Keep the long, database-backed cases in comparable groups. The original
        # access group alone grew to over 600 cases when the two suites were joined.
        "members": (PUBLICATION + "M",),
        "openings": tuple(PUBLICATION + c for c in "LO"),
        "access": (PUBLICATION + "A",),
        "employees": (PUBLICATION + "E",),
        # The HTTP cases took most of the original request job's time.
        # Split them across both jobs. New prefixes still run in the last part.
        "requests": tuple(PUBLICATION + "Re" + c for c in "cijmnqsv") + (ACTION_HTTP + "R",),
        "registered": (
            tuple(PUBLICATION + "Registered" + c for c in "CER")
            + tuple(ACTION_HTTP + c for c in "CDKLNOPSW")
        ),
        "catalog": tuple(PUBLICATION + c for c in "CDFIQP"),
        "transfers": tuple(PUBLICATION + c for c in "TW"),
    },
}
STALLED_AFTER = "5m"
FOUND = re.compile(r'"Id":"([0-9a-f-]{36})","FullyQualifiedName":"([^"]+)"')


def shard_of(project: str, test: str) -> str:
    # VSTest matches FullyQualifiedName without regard to case (Rec also matches ReConnect).
    folded = test.casefold()
    for name, prefixes in SHARDS[project].items():
        if any(folded.startswith(prefix.casefold()) for prefix in prefixes):
            return name
    return REST


def filter_for(project: str, shard: str) -> str:
    if shard == REST:
        return "&".join(f"FullyQualifiedName!~{p}" for prefixes in SHARDS[project].values() for p in prefixes)
    return "|".join(f"FullyQualifiedName~{p}" for p in SHARDS[project][shard])


def discover(project: str) -> dict[str, str]:
    """The id and the name without arguments of every case."""
    with tempfile.TemporaryDirectory() as directory:
        log = Path(directory) / "discovery.log"
        listing = subprocess.run(
            ["dotnet", "test", f"tests/{project}", "--no-build", "--list-tests", f"--diag:{log}"],
            check=True, stdout=subprocess.PIPE, text=True, encoding="utf-8").stdout
        # The list has no ids. The messages between the test host and the runner do.
        cases = dict(FOUND.findall(log.read_text(encoding="utf-8")))
    listed = sum(line.startswith("    ") for line in listing.split("\n"))
    if not cases or len(cases) != listed:
        raise SystemExit(f"{listed} tests are listed, but {len(cases)} ids were found.")
    return cases


def read_report(path: Path) -> list[tuple[str, str, float]]:
    results = []
    for result in ET.parse(path).getroot().findall("./{*}Results/{*}UnitTestResult"):
        hours, minutes, seconds = result.get("duration", "0:0:0").split(":")
        duration = timedelta(hours=int(hours), minutes=int(minutes), seconds=float(seconds))
        results.append((result.attrib["testId"], result.get("outcome", ""), duration.total_seconds()))
    return results


def check(expected: dict[str, str], results: list[tuple[str, str, float]]) -> None:
    found = Counter(case for case, _, _ in results)
    problems = [f"not run: {name} ({case})" for case, name in expected.items() if case not in found]
    problems += [f"not expected: {case}" for case in found if case not in expected]
    problems += [f"{count} results for one case: {expected.get(case, '')} ({case})" for case, count in found.items() if count > 1]
    problems += [f"{outcome}: {expected.get(case, '')} ({case})" for case, outcome, _ in results if outcome != "Passed"]
    if problems:
        raise SystemExit("\n".join(problems))


def main(project: str, shard: str, directory: Path) -> None:
    tests = discover(project)
    parts = Counter(shard_of(project, name) for name in tests.values())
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
    for case, _, duration in results:
        suite = tests.get(case, "?").rsplit(".", 1)[0]
        seconds[suite] += duration
        count[suite] += 1
    for suite, total in sorted(seconds.items(), key=lambda item: -item[1])[:15]:
        print(f"{total:7.1f} s  {count[suite]:4} tests  {suite}")
    check({case: name for case, name in tests.items() if shard_of(project, name) == shard}, results)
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
