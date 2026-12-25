"""Rehearse employee observation retirement in a disposable local PostgreSQL cluster."""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory

from check_product_tests import AUTH_PROJECT, PILOT_WEB_CLASS, PRODUCT_CASES, auth_postgres, check_trx


def rehearse(postgres_bin: Path) -> None:
    prefix = "EmployeeMaintenance"
    cases = tuple(
        case for case in PRODUCT_CASES[PILOT_WEB_CLASS]
        if (case[0] if isinstance(case, tuple) else case).startswith(prefix)
    )
    if not cases:
        raise ValueError("No required employee maintenance cases")
    version = subprocess.check_output([postgres_bin / "postgres", "--version"], text=True)
    if not version.startswith("postgres (PostgreSQL) 16."):
        raise ValueError("This rehearsal requires PostgreSQL 16")

    with TemporaryDirectory() as directory, auth_postgres(postgres_bin) as database:
        env = os.environ.copy()
        env.pop("KORAT_TEST_POSTGRES_SOCKET", None)
        env["KORAT_TEST_POSTGRES"] = database
        report = Path(directory) / "retirement.trx"
        # Keep any failure details from the synthetic hosts in the private directory.
        with (report.parent / "vstest.log").open("xb") as log:
            result = subprocess.run([
                "dotnet", "test", f"tests/{AUTH_PROJECT}/{AUTH_PROJECT}.csproj", "-m:1",
                "--filter", f"FullyQualifiedName~{PILOT_WEB_CLASS}.{prefix}",
                "--logger", f"trx;LogFileName={report.name}", "--results-directory", directory,
            ], env=env, stdout=log, stderr=subprocess.STDOUT)
        if result.returncode:
            raise RuntimeError(f"Rehearsal failed (dotnet test exit {result.returncode})")
        check_trx(report, {PILOT_WEB_CLASS}, required_cases={PILOT_WEB_CLASS: cases})


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--postgres-bin", required=True, type=Path, help="PostgreSQL 16 bin directory")
    rehearse(parser.parse_args().postgres_bin.resolve())
