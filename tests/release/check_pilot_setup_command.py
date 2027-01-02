"""Exercise the paired pilot setup command against disposable PostgreSQL 16."""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import subprocess
import sys

from check_employee_processes import without_postgres_environment
from check_product_tests import private_postgres


OPERATOR = Path(__file__).resolve().parents[2] / "operations/employee/check_pilot_setup.py"
DATABASE = "pilot_fixture"
READER = "pilot_fixture_reader"
MISSING_DATABASE = "pilot_fixture_missing"
REQUIRED_PERMISSIONS = (
    "ept:authorization",
    "ept:token",
    "gt:authorization_code",
    "rst:code",
    "scp:korat:mcp",
)
REFRESH_PERMISSION = "gt:refresh_token"


def fixture_id(number: int) -> str:
    return f"12345678-1234-4234-8234-{number:012d}"


def seed(bin_directory: Path, cwd: Path, env: dict[str, str]) -> dict[str, str]:
    def sql(command: str) -> str:
        result = subprocess.run(
            [bin_directory / "psql", "-X", "-w", "-v", "ON_ERROR_STOP=1", "-Atq"],
            input=command, cwd=cwd, env=env, capture_output=True, text=True, timeout=30,
        )
        if result.returncode:
            raise RuntimeError("Could not initialize the synthetic pilot fixture")
        return result.stdout.strip()

    sql(f"CREATE DATABASE {DATABASE};")
    env["PGDATABASE"] = DATABASE
    oid = sql("SELECT oid FROM pg_database WHERE datname = current_database();")
    values = {
        "oid": oid,
        "organization": fixture_id(1),
        "space": "synthetic-pilot-space",
        "server": "synthetic-pilot-server",
        "revision": fixture_id(2),
        "publication1": fixture_id(3),
        "recipient1": fixture_id(4),
        "publication2": fixture_id(5),
        "recipient2": fixture_id(6),
        "client": "synthetic-pilot-client",
        "callback": "http://127.0.0.1:45127/callback/synthetic-pilot",
    }
    binding = fixture_id(7)
    sql(f"""
CREATE ROLE {READER} LOGIN;
ALTER ROLE {READER} SET default_transaction_read_only = on;
CREATE TABLE public."OrganizationPublications" (
    "Id" uuid PRIMARY KEY, "RecipientId" uuid, "BindingId" uuid, "ServerId" text,
    "SourceRevision" uuid, "Approved" boolean, "WithdrawnAt" timestamptz, "InvalidatedAt" timestamptz
);
CREATE TABLE public."OrganizationSpaceBindings" (
    "Id" uuid PRIMARY KEY, "SpaceId" text, "OrganizationId" uuid, "DetachedAt" timestamptz
);
CREATE TABLE public."McpServers" ("Id" text, "SpaceId" text, "PublicationRevision" uuid);
CREATE TABLE public."OpenIddictApplications" (
    "ClientId" text, "ClientType" text, "ConsentType" text, "ConcurrencyToken" text,
    "Properties" text, "RedirectUris" text, "Permissions" text
);
INSERT INTO public."OrganizationSpaceBindings"
VALUES ('{binding}', '{values['space']}', '{values['organization']}', NULL);
INSERT INTO public."McpServers" VALUES ('{values['server']}', '{values['space']}', '{values['revision']}');
INSERT INTO public."OrganizationPublications" VALUES
    ('{values['publication1']}', '{values['recipient1']}', '{binding}', '{values['server']}',
     '{values['revision']}', TRUE, NULL, NULL),
    ('{values['publication2']}', '{values['recipient2']}', '{binding}', '{values['server']}',
     '{values['revision']}', TRUE, NULL, NULL);
INSERT INTO public."OpenIddictApplications"
VALUES ('{values['client']}', 'public', 'explicit', 'fixture-token', NULL,
        '["{values['callback']}"]', '{json.dumps(REQUIRED_PERMISSIONS)}');
GRANT SELECT ON ALL TABLES IN SCHEMA public TO {READER};
""")
    return values


def encode(values: dict[str, str]) -> bytes:
    return ("\n".join(values.values()) + "\n").encode("utf-8")


def rehearse(postgres_bin: Path) -> None:
    with without_postgres_environment(), private_postgres(
        postgres_bin, username="postgres", suite="PilotSetup",
    ) as socket:
        cwd = socket / "work"
        cwd.mkdir()
        writer = {
            "PATH": str(postgres_bin) + os.pathsep + os.environ.get("PATH", os.defpath),
            "PGHOST": str(socket), "PGPORT": "5432", "PGUSER": "postgres", "PGDATABASE": "postgres",
        }
        values = seed(postgres_bin, cwd, writer)
        reader = writer | {"PGUSER": READER}
        baseline = encode(values)

        def check(label: str, payload: bytes, *, success: bool = False, env: dict[str, str] = reader) -> None:
            result = subprocess.run(
                [sys.executable, "-IB", OPERATOR], cwd=cwd, env=env, input=payload,
                capture_output=True, timeout=55,
            )
            if success:
                if result.returncode or result.stdout != b"setup_matches=t\n" or result.stderr:
                    raise RuntimeError(f"{label}: expected a confirmed match")
                return
            if result.returncode != 1 or result.stdout:
                raise RuntimeError(f"{label}: expected exit code 1 without stdout")
            private_values = (*baseline.splitlines(), *payload.splitlines(),
                              DATABASE.encode(), READER.encode(), MISSING_DATABASE.encode(),
                              str(socket).encode(), b"psql:", b"FATAL:", b"Traceback (most recent call last):")
            if any(value and value in result.stderr for value in private_values):
                raise RuntimeError(f"{label}: diagnostic disclosed fixture input or a child process error")
            if result.stderr != b"Pilot setup check did not confirm a match.\n":
                raise RuntimeError(f"{label}: unexpected failure diagnostic")

        def update_fixture(label: str, sql: str, *, row_count: int, **variables: str) -> None:
            command = [postgres_bin / "psql", "-X", "-w", "-v", "ON_ERROR_STOP=1", "-Atq"]
            for name, value in variables.items():
                command.extend(["-v", f"{name}={value}"])
            result = subprocess.run(
                command, cwd=cwd, env=writer, capture_output=True, text=True, timeout=30,
                input=sql,
            )
            if result.returncode or result.stderr or result.stdout != "1\n" * row_count:
                raise RuntimeError(f"{label}: could not update the expected synthetic rows")

        def set_permissions(raw_permissions: str | None) -> None:
            command = [postgres_bin / "psql", "-X", "-w", "-v", "ON_ERROR_STOP=1", "-Atq",
                       "-v", f"client_id={values['client']}"]
            if raw_permissions is None:
                expression = "NULL"
            else:
                expression = ":'permissions'"
                command.extend(["-v", f"permissions={raw_permissions}"])
            result = subprocess.run(
                command, cwd=cwd, env=writer, capture_output=True, text=True, timeout=30,
                input=f'UPDATE public."OpenIddictApplications" SET "Permissions" = {expression} '
                      'WHERE "ClientId" = :\'client_id\' RETURNING 1;',
            )
            if result.returncode or result.stdout != "1\n":
                raise RuntimeError("Could not update the synthetic registration permissions")

        check("matching pair", baseline, success=True)
        check("reordered complete pairs", encode(values | {
            "publication1": values["publication2"], "recipient1": values["recipient2"],
            "publication2": values["publication1"], "recipient2": values["recipient1"],
        }), success=True)
        for label, changes in (
            ("different database OID", {"oid": str(int(values["oid"]) + 1)}),
            ("reversed recipients", {"recipient1": values["recipient2"], "recipient2": values["recipient1"]}),
            ("other recipient", {"recipient2": fixture_id(8)}),
            ("duplicate recipient", {"recipient2": values["recipient1"]}),
            ("duplicate publication", {"publication2": values["publication1"]}),
            ("wrong source version", {"revision": fixture_id(9)}),
            ("wrong callback", {"callback": values["callback"] + "-other"}),
            ("invalid UUID", {"recipient1": "invalid-fixture-uuid"}),
            ("zero UUID", {"publication1": "00000000-0000-0000-0000-000000000000"}),
            ("empty input line", {"client": ""}),
        ):
            check(label, encode(values | changes))
        check("missing input line", b"\n".join(baseline.splitlines()[:-1]) + b"\n")
        check("extra input line", baseline + b"unexpected-fixture-line\n")
        check("missing final line break", baseline[:-1])
        check("wrong line endings", baseline.replace(b"\n", b"\r\n"))
        check("invalid UTF-8", baseline[:-1] + b"\xff\n")
        check("unavailable database", baseline, env=reader | {"PGDATABASE": MISSING_DATABASE})

        binding = fixture_id(7)
        for label, change, restore, variables in (
            (
                "detached space",
                '''UPDATE public."OrganizationSpaceBindings" SET "DetachedAt" = now() '''
                '''WHERE "Id" = :'binding' RETURNING 1;''',
                '''UPDATE public."OrganizationSpaceBindings" SET "DetachedAt" = NULL '''
                '''WHERE "Id" = :'binding' RETURNING 1;''',
                {"binding": binding},
            ),
            (
                "confidential client",
                '''UPDATE public."OpenIddictApplications" SET "ClientType" = 'confidential' '''
                '''WHERE "ClientId" = :'client' RETURNING 1;''',
                '''UPDATE public."OpenIddictApplications" SET "ClientType" = 'public' '''
                '''WHERE "ClientId" = :'client' RETURNING 1;''',
                {"client": values["client"]},
            ),
            (
                "implicit consent",
                '''UPDATE public."OpenIddictApplications" SET "ConsentType" = 'implicit' '''
                '''WHERE "ClientId" = :'client' RETURNING 1;''',
                '''UPDATE public."OpenIddictApplications" SET "ConsentType" = 'explicit' '''
                '''WHERE "ClientId" = :'client' RETURNING 1;''',
                {"client": values["client"]},
            ),
        ):
            update_fixture(label, change, row_count=1, **variables)
            check(label, baseline)
            update_fixture(label, restore, row_count=1, **variables)
            check(f"restored after {label}", baseline, success=True)

        # Match the database at both lengths, so a rejection above the limit
        # cannot pass merely because the database contains a different ID or URI.
        for field, limit, prefix, updates in (
            ("space", 64, "s", (
                ('''UPDATE public."OrganizationSpaceBindings" SET "SpaceId" = :'new' '''
                 '''WHERE "SpaceId" = :'old' RETURNING 1;''', 1),
                ('''UPDATE public."McpServers" SET "SpaceId" = :'new' '''
                 '''WHERE "SpaceId" = :'old' RETURNING 1;''', 1),
            )),
            ("server", 64, "s", (
                ('''UPDATE public."OrganizationPublications" SET "ServerId" = :'new' '''
                 '''WHERE "ServerId" = :'old' RETURNING 1;''', 2),
                ('''UPDATE public."McpServers" SET "Id" = :'new' '''
                 '''WHERE "Id" = :'old' RETURNING 1;''', 1),
            )),
            ("client", 100, "c", (
                ('''UPDATE public."OpenIddictApplications" SET "ClientId" = :'new' '''
                 '''WHERE "ClientId" = :'old' RETURNING 1;''', 1),
            )),
            ("callback", 2048, values["callback"] + "/", (
                ('''UPDATE public."OpenIddictApplications" SET "RedirectUris" = json_build_array(:'new'::text)::text '''
                 '''WHERE "RedirectUris"::jsonb = jsonb_build_array(:'old'::text) RETURNING 1;''', 1),
            )),
        ):
            at_limit = prefix + "x" * (limit - len(prefix) - 2) + "\U0001f680"
            over_limit = at_limit + "x"
            old = values[field]
            for label, new, success in (
                ("UTF-16 limit", at_limit, True),
                ("one UTF-16 unit over limit", over_limit, False),
                ("original value restored", values[field], True),
            ):
                for update, row_count in updates:
                    update_fixture(f"{field}: {label}", update, row_count=row_count, old=old, new=new)
                check(f"{field}: {label}", encode(values | {field: new}), success=success)
                old = new

        set_permissions(json.dumps((*REQUIRED_PERMISSIONS, REFRESH_PERMISSION)))
        check("matching pair with optional refresh permission", baseline, success=True)
        set_permissions(json.dumps(tuple(reversed(REQUIRED_PERMISSIONS))))
        check("matching pair with reordered permissions and no refresh", baseline, success=True)
        for required in REQUIRED_PERMISSIONS:
            remaining = tuple(permission for permission in REQUIRED_PERMISSIONS if permission != required)
            set_permissions(json.dumps((*remaining, REFRESH_PERMISSION)))
            check(f"missing permission {required}", baseline)
            set_permissions(json.dumps((*remaining, f"{required}-other")))
            check(f"partial permission {required}", baseline)

        for label, raw_permissions in (
            ("SQL NULL permissions", None),
            ("JSON null permissions", "null"),
            ("empty permissions", "[]"),
            ("object permissions", json.dumps(dict.fromkeys(REQUIRED_PERMISSIONS, True))),
            ("scalar permissions", json.dumps(" ".join(REQUIRED_PERMISSIONS))),
            ("mixed-type permissions", json.dumps((*REQUIRED_PERMISSIONS, 1))),
        ):
            set_permissions(raw_permissions)
            check(label, baseline)

        set_permissions(json.dumps(REQUIRED_PERMISSIONS))
        check("pair still matches before withdrawal", baseline, success=True)

        result = subprocess.run(
            [postgres_bin / "psql", "-X", "-w", "-v", "ON_ERROR_STOP=1", "-Atq"],
            cwd=cwd, env=writer, capture_output=True, text=True, timeout=30,
            input=f'UPDATE public."OrganizationPublications" SET "WithdrawnAt" = now() '
                  f'WHERE "Id" = \'{values["publication2"]}\';',
        )
        if result.returncode:
            raise RuntimeError("Could not withdraw the second synthetic publication")
        check("previous match withdrawn", baseline)

        # psql can print the SELECT result before COMMIT completes. A positive
        # first row alone must never qualify as a completed check.
        stub = cwd / "psql"
        for label, reply, accepted in (
            ("stub runs on this PATH", "echo t", True),
            ("late failure", "echo t; exit 3", False),
            ("extra result", "echo t; echo t", False),
            ("database diagnostic", "echo t; echo synthetic-pilot-client >&2", False),
        ):
            stub.write_text(f"#!/bin/sh\n{reply}\n", encoding="utf-8")
            stub.chmod(0o700)
            check(label, baseline, success=accepted, env=reader | {"PATH": str(cwd)})

    print("Pilot setup command passed paired matches and fail-closed cases")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--postgres-bin", required=True, type=Path, help="PostgreSQL 16 bin directory")
    rehearse(parser.parse_args().postgres_bin.resolve())
