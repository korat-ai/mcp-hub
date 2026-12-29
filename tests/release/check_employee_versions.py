"""Verify interrupted employee recovery across two independently built checkouts."""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory, TemporaryFile

import check_employee_processes as workers


PREVIOUS = "45ceec5e29b020c868af1285edc4b509d73baad7"
DIRECTIONS = ("OlderStartNewerRecovery", "NewerStartOlderRecovery")
OVERLAP = "OlderAndNewerRecoveryWritesOverlap"
BUILD_OUTPUT = Path("bin", "Korat.Auth.Tests", "debug")
BUILD_OPTIONS = ["-p:EmployeeProcessRehearsal=true", "--disable-build-servers"]


def verify_sources(previous: Path) -> str:
    def git(directory: Path, *args: str) -> str:
        return subprocess.check_output(
            ["git", *args], cwd=directory, env=workers.child_environment(),
            stdin=subprocess.DEVNULL, stderr=subprocess.DEVNULL, text=True, timeout=30,
        ).strip()

    # Never take the old worker from the candidate, a local install or a build cache.
    if (previous == workers.ROOT or Path(git(previous, "rev-parse", "--show-toplevel")).resolve() != previous
            or git(previous, "rev-parse", "HEAD") != PREVIOUS
            or git(previous, "status", "--porcelain", "--ignored", "--untracked-files=all")):
        raise ValueError("Expected a clean checkout of the pinned previous version")
    current = git(workers.ROOT, "rev-parse", "HEAD")
    if current == PREVIOUS:
        raise ValueError("The candidate must differ from the previous version")
    return current


def build_failure(output: int, code: int) -> str:
    # Only fixed labels leave the supervisor. Never echo paths, command lines or
    # even a matched error code from a compiler, package feed or custom target.
    try:
        size = os.fstat(output).st_size
        tail = os.pread(output, 65536, max(0, size - 65536))
    except OSError:
        tail = b""
    for marker, reason in (
        (rb"Permission denied|Access is denied|UnauthorizedAccessException|Access to the path [^\n]{0,1024} is denied", "access denied"),
        (rb"No \.NET SDKs were found|A compatible \.NET SDK [^\n]{0,128}was not found|error NETSDK[0-9]{4}:", ".NET SDK error"),
        (rb"error NU[0-9]{4}:", "NuGet error"),
        (rb"error CS[0-9]{4}:", "C# compiler error"),
        (rb"error MSB[0-9]{4}:", "MSBuild error"),
    ):
        if re.search(marker, tail, re.IGNORECASE):
            return f" (exit {code}, {reason})"
    return f" (exit {code})"


def run(command: list[str], env: dict[str, str], label: str, seconds: int, *,
        build_output: int = subprocess.DEVNULL) -> None:
    # A testhost can outlive a failed dotnet driver.
    process = workers.start(command, env, output=build_output)
    try:
        code = process.wait(timeout=seconds)
        if code != 0:
            if build_output == subprocess.DEVNULL:
                detail = workers.child_failure(env, "EmployeeProcessOperator")
            else:
                detail = build_failure(build_output, code)
            raise RuntimeError(f"{label} failed{detail}")
    except subprocess.TimeoutExpired:
        raise TimeoutError(f"{label} exceeded {seconds}s") from None
    finally:
        workers.stop([process])


def build(source: Path, artifacts: Path) -> None:
    env = workers.child_environment()
    env.update(MSBUILDDISABLENODEREUSE="1", UseSharedCompilation="false")
    # An anonymous file avoids pipe backpressure and is closed on every exit.
    # Test runs, unlike builds, still discard both streams unconditionally.
    with TemporaryFile() as output:
        run(["dotnet", "build", str(source / workers.PROJECT), "-m:2", "--tl:off", "-clp:ErrorsOnly",
             "--artifacts-path", str(artifacts), *BUILD_OPTIONS],
            env, f"Build {artifacts.name} employee test worker", 420, build_output=output.fileno())


def verify_scenario(method: str, artifacts: Path, postgres_bin: Path, current: str) -> None:
    # All scenarios use the pending recovery case name. No handshake, result
    # or database from an earlier scenario may satisfy a later one.
    target = artifacts.parent / method
    target.mkdir(mode=0o700)
    with workers.auth_postgres(postgres_bin) as database:
        pair = workers.private_pair(database)
        env = workers.child_environment()
        env.update(KORAT_TEST_POSTGRES=database, LOCAL_PAIR_DIR=str(pair))
        run(["dotnet", "test", workers.PROJECT, "--no-build", "--artifacts-path", str(artifacts),
             *BUILD_OPTIONS, "--filter", f"FullyQualifiedName={workers.PILOT_WEB_CLASS}.{method}",
             "--results-directory", str(target), "--logger", "trx;LogFileName=recovery.trx"],
            env, method, 300)
        workers.verify_report(target / "recovery.trx", method)
        if method == OVERLAP:
            workers.verify_exit_receipts(pair, "revision-recovery-exit", {"pending": current.encode("ascii")})
            workers.verify_exit_receipts(pair, "revision-recovery-resume", {"pending": PREVIOUS.encode("ascii")})
            workers.verify_exit_receipts(pair, "recovery-overlap", {"pending": b"late-write-rejected"})
            outcome = "overlapping pending recovery writes"
        else:
            workers.verify_recovery_exit(pair)
            # The supervisor records the revision of each actual process launch.
            # Merely having both binaries on disk would also pass a same-version run.
            writer, reader = (PREVIOUS, current) if method == "OlderStartNewerRecovery" else (current, PREVIOUS)
            for role, revision in (("exit", writer), ("resume", reader)):
                workers.verify_exit_receipts(pair, f"revision-recovery-{role}", {
                    case: revision.encode("ascii") for case in ("pending", "skipped", "held-pending", "held-skipped")
                })
            outcome = "all four recovery outcomes"
    print(f"Verified {method} with {outcome}", flush=True)


def rehearse(previous: Path, postgres_bin: Path) -> None:
    if os.geteuid() == 0:
        raise RuntimeError("Run as a regular user")
    current = verify_sources(previous)
    workers.validate_postgres(postgres_bin)
    with TemporaryDirectory(prefix="recovery-versions-") as directory, workers.without_postgres_environment():
        root = Path(directory)
        baseline, candidate = root / "baseline", root / "candidate"
        build(previous, baseline)
        build(workers.ROOT, candidate)
        # Keep dependency resolution private to each test worker. Only this
        # fixed sibling directory is visible to the version tests.
        (baseline / BUILD_OUTPUT).rename(candidate / BUILD_OUTPUT / "previous-worker")
        for method in (*DIRECTIONS, OVERLAP):
            verify_scenario(method, candidate, postgres_bin, current)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--previous", required=True, type=Path)
    parser.add_argument("--postgres-bin", required=True, type=Path)
    args = parser.parse_args()
    rehearse(args.previous.resolve(strict=True), args.postgres_bin.resolve(strict=True))
