"""Rehearse employee maintenance in independent processes on disposable PostgreSQL 16."""
from __future__ import annotations

import argparse
from contextlib import contextmanager, redirect_stdout
import io
import json
import os
from pathlib import Path
import re
import signal
import stat
import subprocess
import sys
from tempfile import TemporaryDirectory
import time
import xml.etree.ElementTree as ET

from check_product_tests import AUTH_PROJECT, PILOT_WEB_CLASS, auth_postgres, check_trx
from employee_discovery import verify_discovery


ROOT = Path(__file__).resolve().parents[2]
METHODS = ("EmployeeProcessRecorder", "EmployeeProcessOperator")
MEASUREMENT_METHOD = "EmployeeDiscoveryMeasurement"
PROJECT = f"tests/{AUTH_PROJECT}/{AUTH_PROJECT}.csproj"
# The two roles run in parallel. They include sequential process starts and
# two real lease expirations. Allow headroom beyond the observed 5m22 CI step.
REHEARSAL_SECONDS = 480
MEASUREMENT_SECONDS = 300


def validate_postgres(bin_directory: Path) -> None:
    for binary in ("postgres", "initdb", "pg_isready"):
        result = subprocess.run(
            [bin_directory / binary, "--version"], capture_output=True, text=True, timeout=10,
        )
        if result.returncode or not result.stdout.startswith(f"{binary} (PostgreSQL) 16."):
            raise ValueError("This rehearsal requires PostgreSQL 16 binaries")


@contextmanager
def without_postgres_environment():
    # libpq's PGHOSTADDR and service settings can override an explicit socket
    # for the readiness probe in auth_postgres.
    inherited = {key: value for key, value in os.environ.items() if key.startswith("PG")}
    try:
        for key in inherited:
            del os.environ[key]
        yield
    finally:
        os.environ.update(inherited)


def child_environment() -> dict[str, str]:
    # Keep normal SDK and package-cache discovery, without application settings,
    # database connections, process coordination state or PostgreSQL defaults.
    allowed = {"PATH", "HOME", "USER", "LOGNAME", "TMPDIR", "LANG", "LC_ALL", "LC_CTYPE",
               "DOTNET_ROOT", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64", "NUGET_PACKAGES",
               "RestoreSources", "NuGetAudit", "CI", "DOTNET_CLI_HOME",
               "DOTNET_CLI_TELEMETRY_OPTOUT", "DOTNET_GENERATE_ASPNET_CERTIFICATE",
               "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE", "DOTNET_NOLOGO",
               "DOTNET_PROCESSOR_COUNT"}
    return {key: value for key, value in os.environ.items() if key in allowed}


def private_pair(database: str) -> Path:
    match = re.fullmatch(
        r"Host=(/tmp/auth-pg-[a-z0-9_]+);Port=5432;Username=postgres;Database=postgres",
        database,
    )
    if match is None:
        raise ValueError("Expected the disposable Auth PostgreSQL socket")
    root = Path(match.group(1))
    if (not root.is_dir() or root.is_symlink() or root.stat().st_uid != os.geteuid()
            or root.stat().st_mode & 0o077 or not (root / ".s.PGSQL.5432").is_socket()):
        raise ValueError("Expected an owned private Auth PostgreSQL socket")
    pair = root / "pair"
    pair.mkdir(mode=0o700)
    return pair


def start(command: list[str], env: dict[str, str], *, output: int = subprocess.DEVNULL) -> subprocess.Popen:
    return subprocess.Popen(
        command, cwd=ROOT, env=env, stdin=subprocess.DEVNULL,
        stdout=output, stderr=output, start_new_session=True,
    )


def stop(processes: list[subprocess.Popen]) -> None:
    # Kill the complete process group for incomplete or failed work, even if
    # a failed dotnet driver has already exited and left a testhost behind.
    for process in processes:
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass
    for process in processes:
        process.wait()


def verify_report(report: Path, method: str) -> None:
    try:
        root = ET.parse(report).getroot()
        definition = root.find("./{*}TestDefinitions/{*}UnitTest")
        if definition is None:
            raise ValueError("Expected one result")
        # This is one fixed Fact. Its ID is assigned by the runner. Require
        # that all three TRX sections refer to this same test and execution.
        name = f"{PILOT_WEB_CLASS}.{method}"
        with redirect_stdout(io.StringIO()):
            check_trx(report, {PILOT_WEB_CLASS}, required_cases={PILOT_WEB_CLASS: (method,)},
                      discovered={definition.get("id", ""): (name, name)})
    except (OSError, ET.ParseError, ValueError):
        raise RuntimeError("Employee process result was missing or unsuccessful") from None


def read_checkpoint(path: Path) -> bytes | None:
    # Distinguish a missing file from an existing but invalid diagnostic.
    # Never open a symlink or block on a substituted special file.
    try:
        metadata = path.lstat()
    except FileNotFoundError:
        return None
    except OSError:
        return b""
    if not stat.S_ISREG(metadata.st_mode) or metadata.st_nlink != 1 or metadata.st_size > 120:
        return b""
    try:
        descriptor = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
        with os.fdopen(descriptor, "rb") as stream:
            metadata = os.fstat(stream.fileno())
            if not stat.S_ISREG(metadata.st_mode) or metadata.st_nlink != 1 or metadata.st_size > 120:
                return b""
            line = stream.read(121)
            return line if len(line) <= 120 else b""
    except OSError:
        return b""


def recovery_exit_stage(line: bytes, method: str, stage_cases: tuple[str, ...] | None) -> tuple[bytes, bytes] | None:
    if method != "EmployeeProcessOperator":
        return None
    match = re.fullmatch(
        rb"(recovery-exit\.((?:held-|owner-)?(?:pending|skipped))) incomplete unknown "
        rb"(stage=(fixture|queue|reserve|drain|finish|save|claim|ready))", line,
    )
    if match is None:
        return None
    checkpoint, case, suffix, stage = match.groups()
    if ((stage_cases is not None and case.decode("ascii") not in stage_cases)
            or (stage == b"finish" and not case.endswith(b"skipped"))
            or (stage == b"claim" and not case.startswith(b"held-"))):
        return None
    return checkpoint, suffix


def valid_checkpoint(line: bytes) -> bool:
    checkpoint, separator, detail = line.partition(b" ")
    if not re.fullmatch(
        rb"(?:writer-exit\.(?:pending|invoked|returned|confirmed)\.(?:on|off)|start-exit\.(?:reserved|invoked|committed|running)"
        rb"|recovery-(?:exit|resume)\.(?:held-|owner-)?(?:pending|skipped)) "
        rb"|recovery-resume\.held-(?:pending|skipped)\.restored "
        rb"|receiver-(?:exit|resume)\.(?:before|after|neighbors|neighbors-withdraw|neighbors-rejoin|open-index) "
        rb"|receiver-(?:exit|resume)\.claimed(?:-withdraw)? "
        rb"|receiver-retry\.open-index ", checkpoint + separator,
    ) or not re.fullmatch(
        rb"(?:assertion|timeout|cancelled|exception|incomplete) "
        rb"(?:unknown|(?:Writer|Start|Recovery|Receiver|Transfer)ExitChild\.cs:[0-9]{1,6})", detail,
    ):
        return False
    return True


def child_failure(env: dict[str, str], method: str, *, stage_cases: tuple[str, ...] | None = None) -> str:
    # Only surface a bounded, structured checkpoint. Raw test output, TRX
    # messages and assertion values can all contain application data.
    if method not in METHODS or not env.get("LOCAL_PAIR_DIR"):
        return ""
    root = Path(env["LOCAL_PAIR_DIR"])
    failure = read_checkpoint(root / f"failure.{method}")
    if failure is not None and not valid_checkpoint(failure):
        return ""
    checking = read_checkpoint(root / f"checking.{method}") or b""
    stage = recovery_exit_stage(checking, method, stage_cases)
    if failure is None:
        if stage is None and not valid_checkpoint(checking):
            return ""
        line = checking
    else:
        line = failure
        if stage is not None and failure.partition(b" ")[0] == stage[0]:
            line += b" " + stage[1]
    return f" ({line.decode('ascii')})"


def run_tests(folder: Path, env: dict[str, str], properties: list[str], *,
              measure_discovery: bool = False) -> None:
    processes = []
    pending = {}
    seconds = MEASUREMENT_SECONDS if measure_discovery else REHEARSAL_SECONDS
    deadline = time.monotonic() + seconds
    try:
        for method in (MEASUREMENT_METHOD,) if measure_discovery else METHODS:
            target = folder / method
            target.mkdir(mode=0o700)
            process = start([
                "dotnet", "test", PROJECT, "--no-build", *properties,
                "--filter", f"FullyQualifiedName={PILOT_WEB_CLASS}.{method}",
                "--results-directory", str(target), "--logger", "trx;LogFileName=pair.trx",
            ], env)
            processes.append(process)
            pending[method] = process
        while pending:
            for method, process in list(pending.items()):
                status = process.poll()
                if status is None:
                    continue
                if status != 0:
                    raise RuntimeError(f"{method}: employee process test failed{child_failure(env, method)}")
                try:
                    verify_report(folder / method / "pair.trx", method)
                except RuntimeError:
                    raise RuntimeError(f"{method}: employee process result was missing or unsuccessful") from None
                processes.remove(process)
                del pending[method]
            if pending:
                if time.monotonic() >= deadline:
                    waiting = ", ".join(method + child_failure(env, method) for method in pending)
                    raise TimeoutError(f"Employee process rehearsal exceeded {seconds}s waiting for {waiting}")
                time.sleep(0.1)
    finally:
        stop(processes)


def verify_budget(pair: Path) -> None:
    # Global role receipts cannot prove that a particular order was exercised.
    receipts = (
        ("admission-recorder-first", "budget admission recorder-first", b"saved-full"),
        ("admission-operator-first", "budget admission operator-first", b"saved-full"),
        ("control", "shared table control recorder-first", b"committed"),
        ("control-reverse", "shared table control operator-first", b"committed"),
    )
    try:
        for role in ("recorder", "operator"):
            if (pair / f"budget.{role}").read_bytes() != b"verified":
                raise RuntimeError("Unexpected employee budget confirmation")
        for name, description, expected in receipts:
            outcome = (pair / f"budget.{name}").read_bytes()
            if outcome in (b"first-40001", b"second-40001", b"neighbor-40001"):
                raise RuntimeError(f"Interrupted {description} {outcome.decode('ascii')}")
            if outcome != expected:
                raise RuntimeError("Unexpected employee budget confirmation")
    except OSError:
        raise RuntimeError("Missing employee budget confirmation") from None


def verify_capacity(pair: Path) -> None:
    receipts = {
        "recorder": b"verified",
        "operator": b"verified",
        "same-recorder": b"isolated-fresh",
        "same-operator": b"isolated-fresh",
        "distinct-recorder": b"isolated-fresh",
        "distinct-operator": b"isolated-fresh",
        "exit-child": b"stopped",
        "exit-recorder": b"fenced-fresh",
    }
    try:
        for name, expected in receipts.items():
            if (pair / f"capacity.{name}").read_bytes() != expected:
                raise RuntimeError(f"Unexpected observation confirmation for {name}")
    except OSError:
        raise RuntimeError(f"Missing observation confirmation for {name}") from None


def verify_exit_receipts(pair: Path, prefix: str, receipts: dict[str, bytes]) -> None:
    description = prefix.replace("-", " ")
    for name, expected in receipts.items():
        try:
            path = pair / f"{prefix}.{name}"
            metadata = path.lstat()
            if not stat.S_ISREG(metadata.st_mode) or metadata.st_nlink != 1:
                raise OSError("Expected a separate receipt")
            with path.open("rb") as receipt:
                outcome = receipt.read(len(expected) + 1)
        except OSError:
            raise RuntimeError(f"Missing {description} confirmation for {name}") from None
        if outcome != expected:
            raise RuntimeError(f"Unexpected {description} confirmation for {name}")


def verify_writer_exit(pair: Path) -> None:
    stages = {
        "pending": b"invocation-not-recorded",
        "invoked": b"progress-not-recorded",
        "returned": b"returned-pending",
        "confirmed": b"returned-confirmed",
    }
    verify_exit_receipts(pair, "writer-exit", {
        f"{stage}.{mode}": expected
        for stage, expected in stages.items() for mode in ("off", "on")
    })


def verify_start_exit(pair: Path) -> None:
    verify_exit_receipts(pair, "start-exit", {
        "reserved": b"pending-before-invocation",
        "invoked": b"pending-after-invocation",
        "committed": b"started-without-ack",
        "running": b"started-queued-peer-returned",
        "reconfirmed": b"started-one-call",
    })


def verify_recovery_exit(pair: Path) -> None:
    verify_exit_receipts(pair, "recovery-exit", {
        "pending": b"confirmation-required",
        "skipped": b"completed-once",
        "held-pending": b"expired-confirmation-required",
        "held-skipped": b"expired-completed-once",
    })


def verify_receiver_exit(pair: Path) -> None:
    expected = {
        "sibling": b"same-app-session-original-pending",
        "before": b"confirmation-required",
        "after": b"completed-once",
        "neighbors": b"fresh-replies-original-pending",
        "neighbors-withdraw": b"withdrawn-fresh-replies-original-pending",
        "neighbors-rejoin": b"assignment-closed-fresh-replies-original-pending",
        "open-index": b"rechecked-closed-index-confirmation-required",
    }
    verify_exit_receipts(pair, "receiver-exit", expected)
    verify_exit_receipts(pair, "owner-replies", {
        stage: f"{stage}:61626364".encode("ascii") for stage in expected if stage.startswith("neighbors")
    })


def verify_reservation_order(pair: Path) -> None:
    try:
        if (pair / "reservation-order").read_bytes() != b"both-confirmed":
            raise RuntimeError("Unexpected employee reservation confirmation")
    except OSError:
        raise RuntimeError("Missing employee reservation confirmation") from None


def rehearse(postgres_bin: Path, *, measure_discovery: bool = False) -> None:
    validate_postgres(postgres_bin)
    if os.geteuid() == 0:
        raise RuntimeError("Run as a regular user")
    with TemporaryDirectory(prefix="employee-process-") as directory:
        folder = Path(directory)
        properties = [
            "-p:EmployeeProcessRehearsal=true", "--artifacts-path", str(folder / "artifacts"),
            "--disable-build-servers",
        ]
        env = child_environment()
        env.update(MSBUILDDISABLENODEREUSE="1", UseSharedCompilation="false")
        build = start(["dotnet", "build", PROJECT, "-m:1", *properties], env)
        try:
            if build.wait(timeout=360):
                raise RuntimeError("Employee process test build failed")
        except BaseException:
            stop([build])
            raise

        with without_postgres_environment(), auth_postgres(postgres_bin) as database:
            pair = private_pair(database)
            env.update(KORAT_TEST_POSTGRES=database, LOCAL_PAIR_DIR=str(pair))
            run_tests(folder, env, properties, measure_discovery=measure_discovery)
            if not measure_discovery:
                verify_budget(pair)
                verify_capacity(pair)
                verify_writer_exit(pair)
                verify_start_exit(pair)
                verify_recovery_exit(pair)
                verify_receiver_exit(pair)
                verify_exit_receipts(pair, "transfer-exit", {
                    "claimed": b"owner-revoked-first-unfinished-next-unclaimed-peer-and-fresh-replied",
                    "claimed-withdraw": b"withdrawn-first-unfinished-next-unclaimed-peer-and-fresh-replied",
                })
            verify_reservation_order(pair)
            discovery = verify_discovery(pair, rounds=64 if measure_discovery else 3)
    print("Verified both organizations during overlapping reservations", file=sys.stderr)
    if not measure_discovery:
        print("Verified both employee maintenance processes", file=sys.stderr)
        print("Verified both organization budget orders and both shared table controls", file=sys.stderr)
        print("Verified both observation workers, four capacity orders and stopped worker recovery", file=sys.stderr)
        print("Verified HTTP writer exit at four checkpoints with telemetry off and on", file=sys.stderr)
        print("Verified four action worker exits and one lost acknowledgement without a repeated call", file=sys.stderr)
        print("Verified recovery in a new process for pending and skipped actions with released and expired claims", file=sys.stderr)
        print("Verified four replies to the same owner session across receiver loss and recovery", file=sys.stderr)
        print("Verified receiver recovery before and after the original drain confirmation", file=sys.stderr)
        print("Verified the employee's second app kept its session across targeted revocation and recovery",
              file=sys.stderr)
        print("Verified recovery closed the lost receiver index and kept confirmation pending", file=sys.stderr)
        print("Verified a fresh worker retried the closed receiver at its due time without completing withdrawal",
              file=sys.stderr)
        print("Verified fresh replies to the colleague and new approval after owner revocation, employee withdrawal "
              "and assignment closure followed by rejoin, while the original receiver stayed pending",
              file=sys.stderr)
        print("Verified owner revocation and withdrawal during claimed transfer left the first unfinished and next unclaimed, "
              "with replies to the peer control and fresh request",
              file=sys.stderr)
    print(json.dumps(discovery, sort_keys=True, separators=(",", ":")))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--postgres-bin", required=True, type=Path, help="PostgreSQL 16 bin directory")
    parser.add_argument("--measure-discovery", action="store_true", help="Run the optional discovery measurement")
    args = parser.parse_args()
    rehearse(args.postgres_bin.resolve(), measure_discovery=args.measure_discovery)
