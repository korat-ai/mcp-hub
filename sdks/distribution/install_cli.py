"""Verify an offline CLI transfer and install its single binary in a fresh directory."""

import argparse
from datetime import UTC, datetime
import gzip
import hashlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tarfile
import tempfile
import zipfile
import zlib

# Python -I omits the script directory. Load the trusted sibling explicitly.
_spec = importlib.util.spec_from_file_location("distribution_verify", Path(__file__).with_name("verify.py"))
verify = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(verify)

EXTENSIONS = {
    "darwin-arm64": "tar.gz",
    "darwin-x64": "tar.gz",
    "linux-arm64": "tar.gz",
    "linux-x64": "tar.gz",
    "win-x64": "zip",
}
VERSION = re.compile(r"v(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[a-z0-9]+(?:[.-][a-z0-9]+)*)?")
MAX_EXECUTABLE = 256 * 1024 * 1024
MAX_TAR = MAX_EXECUTABLE + 1024 * 1024
CHUNK = 1024 * 1024


def valid_selection(platform, version):
    return (isinstance(platform, str) and platform in EXTENSIONS
            and isinstance(version, str) and len(version) <= 64
            and VERSION.fullmatch(version) is not None)


def archive_name(platform, version):
    return f"korat-cli-{version}-{platform}.{EXTENSIONS[platform]}"


def selected_artifact(manifest, platform, version, now):
    catalog = json.loads(manifest.decode("utf-8"), object_pairs_hook=verify.unique_properties)
    if (not isinstance(catalog, dict)
            or set(catalog) != {"schemaVersion", "expiresAt", "artifacts"}
            or type(catalog["schemaVersion"]) is not int or catalog["schemaVersion"] != 1
            or not isinstance(catalog["expiresAt"], str)
            or not isinstance(catalog["artifacts"], list)
            or not 1 <= len(catalog["artifacts"]) <= 32):
        raise ValueError("Invalid manifest schema or artifact count.")
    expiry = datetime.strptime(catalog["expiresAt"], "%Y-%m-%dT%H:%M:%SZ").replace(tzinfo=UTC)
    if expiry.isoformat().replace("+00:00", "Z") != catalog["expiresAt"] or expiry <= now:
        raise ValueError("Invalid or expired manifest.")

    entries = {}
    total = 0
    for entry in catalog["artifacts"]:
        if (not isinstance(entry, dict) or set(entry) != {"platform", "version", "size", "sha256"}
                or not valid_selection(entry["platform"], entry["version"])
                or type(entry["size"]) is not int or not 1 <= entry["size"] <= verify.stage.MAX_PACKAGE
                or not isinstance(entry["sha256"], str)
                or re.fullmatch(r"[0-9a-f]{64}", entry["sha256"]) is None):
            raise ValueError("Invalid artifact metadata.")
        pair = entry["platform"], entry["version"]
        total += entry["size"]
        if pair in entries or total > verify.stage.MAX_TOTAL:
            raise ValueError("Duplicate artifacts or catalog size limit exceeded.")
        entries[pair] = entry
    if (platform, version) not in entries:
        raise ValueError("Selected platform and version are absent from the manifest.")
    return entries[platform, version]


def verified_archive(bundle, platform, version, public_key):
    if not valid_selection(platform, version):
        raise ValueError("Choose a supported platform and exact vMAJOR.MINOR.PATCH release tag.")
    name = archive_name(platform, version)
    files = verify.read_bundle(bundle, name)
    verify.verify_signature(files["manifest.json"], files["manifest.sig"], public_key)
    entry = selected_artifact(files["manifest.json"], platform, version, datetime.now(UTC))
    package = files[name]
    if len(package) != entry["size"] or hashlib.sha256(package).hexdigest() != entry["sha256"]:
        raise ValueError("CLI archive does not match the signed size and SHA-256.")
    return package


def copy_bounded(source, target, limit):
    size = 0
    while data := source.read(min(CHUNK, limit - size + 1)):
        size += len(data)
        if size > limit:
            raise ValueError("Uncompressed CLI archive exceeds the allowed size.")
        target.write(data)
    return size


def copy_executable(source, target, size):
    if copy_bounded(source, target, size) != size:
        raise ValueError("Unexpected CLI binary size.")


def extract_zip(package, target):
    with zipfile.ZipFile(io.BytesIO(package)) as archive:
        entries = archive.infolist()
        if len(entries) != 1:
            raise ValueError("Expected exactly one file in the CLI archive.")
        entry = entries[0]
        file_type = stat.S_IFMT(entry.external_attr >> 16)
        if (entry.orig_filename != "Korat.Cli.exe" or entry.filename != entry.orig_filename
                or entry.is_dir() or entry.external_attr & 0x10
                or file_type not in (0, stat.S_IFREG)
                or entry.compress_type not in (zipfile.ZIP_STORED, zipfile.ZIP_DEFLATED)
                or entry.flag_bits & ~(0x02 | 0x04 | 0x08 | 0x800)
                or not 1 <= entry.file_size <= MAX_EXECUTABLE):
            raise ValueError("Expected one regular Korat.Cli.exe file of the allowed size.")
        with archive.open(entry) as source:
            copy_executable(source, target, entry.file_size)


def extract_tar(package, target):
    # Bound gzip expansion (including tar metadata) before parsing the tar.
    # The anonymous temporary file keeps large decompressed archives out of memory.
    with tempfile.TemporaryFile() as storage:
        with gzip.GzipFile(fileobj=io.BytesIO(package)) as compressed:
            copy_bounded(compressed, storage, MAX_TAR)
        storage.seek(0)
        with tarfile.open(fileobj=storage, mode="r:") as archive:
            member = archive.next()
            if (member is None or member.name != "Korat.Cli"
                    or member.type not in (tarfile.REGTYPE, tarfile.AREGTYPE)
                    or member.sparse is not None or not 1 <= member.size <= MAX_EXECUTABLE):
                raise ValueError("Expected one regular Korat.Cli file of the allowed size.")
            if archive.next() is not None:
                raise ValueError("Expected exactly one file in the CLI archive.")

            # The tar terminator and padding must only contain zero bytes.
            # Reject a second archive or unexpected data after the terminator.
            end = member.offset_data + ((member.size + tarfile.BLOCKSIZE - 1)
                                        // tarfile.BLOCKSIZE * tarfile.BLOCKSIZE)
            storage.seek(end)
            padding = 0
            while data := storage.read(CHUNK):
                if any(data):
                    raise ValueError("Unexpected data after the CLI tar member.")
                padding += len(data)
            if padding < 2 * tarfile.BLOCKSIZE or padding % tarfile.BLOCKSIZE:
                raise ValueError("Incomplete CLI tar terminator.")

            with archive.extractfile(member) as source:
                copy_executable(source, target, member.size)


def install(bundle, platform, version, public_key, output):
    package = verified_archive(bundle, platform, version, public_key)
    windows = platform == "win-x64"
    output.mkdir(mode=0o700)
    binary = output / ("korat.exe" if windows else "korat")
    created = False
    try:
        # Create only the agreed binary name, ignoring archive permissions and paths.
        descriptor = os.open(binary, os.O_CREAT | os.O_EXCL | os.O_WRONLY | getattr(os, "O_BINARY", 0), 0o600)
        created = True
        with os.fdopen(descriptor, "wb") as target:
            if windows:
                extract_zip(package, target)
            else:
                extract_tar(package, target)
        if not windows:
            binary.chmod(0o700)
    except BaseException:
        if created:
            binary.unlink(missing_ok=True)
        output.rmdir()
        raise
    return binary


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--bundle", type=Path, required=True)
    parser.add_argument("--public-key", type=Path, required=True, help="Independently trusted public PEM")
    parser.add_argument("--platform", required=True, choices=EXTENSIONS)
    parser.add_argument("--version", required=True)
    parser.add_argument("--output", type=Path, required=True, help="New version-specific directory under a trusted parent")
    args = parser.parse_args()
    try:
        binary = install(args.bundle, args.platform, args.version, args.public_key, args.output)
    except subprocess.CalledProcessError:
        sys.exit("Installation failed: OpenSSL rejected the public key or manifest signature.")
    except (ValueError, OSError, EOFError, zipfile.BadZipFile, tarfile.TarError, RuntimeError, zlib.error) as error:
        sys.exit(f"Installation failed: {error}")
    print(f"Verified and installed {args.version} ({args.platform}) in {binary}")


if __name__ == "__main__":
    main()
