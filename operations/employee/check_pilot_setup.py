"""Check two pilot approvals in one read-only PostgreSQL session."""

import pathlib
import re
import subprocess
import sys
import unicodedata
import uuid


MAX_INPUT_BYTES = 65536
UUID_PATTERN = r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}"


def nonzero_uuid(value: str) -> uuid.UUID:
    if not re.fullmatch(UUID_PATTERN, value):
        raise ValueError
    parsed = uuid.UUID(value)
    if parsed.int == 0:
        raise ValueError
    return parsed


def validate_input(data: bytes) -> None:
    if len(data) > MAX_INPUT_BYTES:
        raise ValueError
    lines = data.decode("utf-8").split("\n")
    if len(lines) != 12 or lines[-1] != "":
        raise ValueError
    fields = lines[:-1]
    for field in fields:
        if not field or field != field.strip() or any(
            unicodedata.category(char) in {"Cc", "Cf", "Zl", "Zp"} for char in field
        ):
            raise ValueError
    oid = fields[0]
    if not re.fullmatch(r"[1-9][0-9]{0,9}", oid) or int(oid) > 4294967295:
        raise ValueError
    # .NET setting lengths count UTF-16 code units.
    for field, limit in ((fields[2], 64), (fields[3], 64), (fields[9], 100), (fields[10], 2048)):
        if len(field.encode("utf-16-le")) // 2 > limit:
            raise ValueError
    nonzero_uuid(fields[1])
    nonzero_uuid(fields[4])
    if nonzero_uuid(fields[5]) == nonzero_uuid(fields[7]):
        raise ValueError
    if nonzero_uuid(fields[6]) == nonzero_uuid(fields[8]):
        raise ValueError


def main(argv: list[str]) -> int:
    try:
        if argv or sys.stdin is None or sys.stdin.isatty():
            raise ValueError
        data = sys.stdin.buffer.read(MAX_INPUT_BYTES + 1)
        validate_input(data)
        script = pathlib.Path(__file__).resolve().with_name("check-pilot-setup.psql")
        result = subprocess.run(
            ["psql", "-X", "-w", "-qAt", "--set", "ON_ERROR_STOP=1", "-f", str(script)],
            input=data,
            capture_output=True,
            timeout=45,
            check=False,
        )
        if result.returncode or result.stdout != b"t\n" or result.stderr:
            raise ValueError
    except (ValueError, OSError, subprocess.SubprocessError, KeyboardInterrupt):
        print("Pilot setup check did not confirm a match.", file=sys.stderr)
        return 1

    print("setup_matches=t")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
