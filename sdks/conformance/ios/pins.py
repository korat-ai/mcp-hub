"""Stage only the required Git cache entries and audit Xcode's resolved graph."""

import json
from pathlib import Path
import subprocess
import sys


def pins(lock):
    entries = json.loads(lock.read_text())["pins"]
    result = {entry["identity"]: entry for entry in entries}
    if not result or len(result) != len(entries):
        raise SystemExit(f"Expected distinct dependency pins in {lock}")
    return result


def git(directory, *args):
    return subprocess.check_output(["git", "-C", directory, *args], text=True).strip()


def seed(expected, cache, source_packages):
    repositories = source_packages / "repositories"
    repositories.mkdir(parents=True)
    for identity, pin in expected.items():
        matches = list(cache.glob(f"{identity}-????????"))
        if len(matches) != 1 or not matches[0].is_dir() or matches[0].is_symlink():
            raise SystemExit(f"Expected one cached Git repository for {identity} in {cache}")
        repository = matches[0]
        revision = pin["state"]["revision"]
        if git(repository, "cat-file", "-t", revision) != "commit":
            raise SystemExit(f"Cached repository has no commit {revision} for {identity}")
        subprocess.run(["cp", "-cR", repository, repositories / repository.name], check=True)


def audit(expected, app_lock, source_packages):
    if pins(app_lock) != expected:
        raise SystemExit("Consumer pins differ from the transferred SDK pins")
    checkouts = {path.name.lower(): path for path in (source_packages / "checkouts").iterdir()}
    if checkouts.keys() != expected.keys():
        raise SystemExit("Consumer checkout set differs from the transferred SDK pins")
    for identity, pin in expected.items():
        revision = git(checkouts[identity], "rev-parse", "HEAD")
        if revision != pin["state"]["revision"]:
            raise SystemExit(f"Checkout revision differs from the pin for {identity}: {revision}")
        print(f"{identity} {pin['state']['version']} {revision}")


def main():
    mode, archive_lock, input_path, source_packages = sys.argv[1:]
    expected = pins(Path(archive_lock))
    if mode == "seed":
        seed(expected, Path(input_path), Path(source_packages))
    elif mode == "audit":
        audit(expected, Path(input_path), Path(source_packages))
    else:
        raise SystemExit(f"Unknown mode: {mode}")


if __name__ == "__main__":
    main()
