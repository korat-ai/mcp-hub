"""Verify one offline publisher SDK bundle with an independently trusted RSA public key."""

import argparse
from datetime import UTC, datetime
import hashlib
import importlib.util
import json
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
import zipfile

# Python -I omits the script directory. Load the trusted sibling explicitly.
_spec = importlib.util.spec_from_file_location("sdk_stage", Path(__file__).with_name("stage.py"))
stage = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(stage)

MAX_MANIFEST = 64 * 1024
MAX_SIGNATURE = 512
MAX_PUBLIC_KEY = 8 * 1024
# Allow standard ZIP headers, extras and comments without buffering an unbounded
# central directory. The outer ZIP contains only three stored entries.
MAX_BUNDLE = stage.MAX_PACKAGE + MAX_MANIFEST + MAX_SIGNATURE + 1024 * 1024


def valid_selection(sdk, version):
    return (isinstance(sdk, str) and sdk in stage.FILENAMES
            and isinstance(version, str) and len(version) <= 64
            and stage.VERSION.fullmatch(version) is not None)


def read_bundle(bundle, name):
    limits = {name: stage.MAX_PACKAGE, "manifest.json": MAX_MANIFEST,
              "manifest.sig": MAX_SIGNATURE}
    with bundle.open("rb") as source:
        if not 1 <= source.seek(0, 2) <= MAX_BUNDLE:
            raise ValueError("Bundle size exceeds the allowed limit or is empty.")
        source.seek(0)
        with zipfile.ZipFile(source) as archive:
            entries = archive.infolist()
            if len(entries) != len(limits) or {e.orig_filename for e in entries} != set(limits):
                raise ValueError("Expected exactly the selected package, manifest.json and manifest.sig at the ZIP root.")
            for entry in entries:
                file_type = stat.S_IFMT(entry.external_attr >> 16)
                if (entry.filename != entry.orig_filename or entry.is_dir()
                        or entry.external_attr & 0x10
                        or file_type not in (0, stat.S_IFREG)
                        or entry.compress_type != zipfile.ZIP_STORED
                        or entry.flag_bits & ~(0x08 | 0x800)
                        or entry.compress_size != entry.file_size
                        or not 1 <= entry.file_size <= limits[entry.filename]):
                    raise ValueError("ZIP entries must be regular, stored, nonempty files of the allowed sizes.")

            files = {}
            for entry in entries:
                with archive.open(entry) as stream:
                    data = stream.read(entry.file_size + 1)
                if len(data) != entry.file_size:
                    raise ValueError("Unexpected ZIP entry size.")
                files[entry.filename] = data
            return files


def verify_signature(manifest, signature, public_key):
    # The detached signature is binary. OpenSSL requires a signature file;
    # use a private temporary directory, leaving the destination untouched.
    with public_key.open("rb") as stream:
        pem = stream.read(MAX_PUBLIC_KEY + 1)
    if not 1 <= len(pem) <= MAX_PUBLIC_KEY:
        raise ValueError("Expected a bounded RSA public PEM.")
    with tempfile.TemporaryDirectory() as temp:
        signature_file = Path(temp) / "manifest.sig"
        signature_file.write_bytes(signature)
        # Inspect and verify with the same snapshot of the trusted public key.
        key_file = Path(temp) / "public.pem"
        key_file.write_bytes(pem)
        key_info = subprocess.run(
            ["openssl", "rsa", "-pubin", "-inform", "PEM", "-in", key_file, "-modulus", "-noout"],
            stdin=subprocess.DEVNULL, capture_output=True, check=True)
        modulus = re.fullmatch(rb"Modulus=([0-9A-Fa-f]+)\s*", key_info.stdout)
        bits = int(modulus[1], 16).bit_length() if modulus else 0
        if not 2048 <= bits <= 4096:
            raise ValueError("Expected an RSA public key between 2048 and 4096 bits.")
        if len(signature) != (bits + 7) // 8:
            raise ValueError("Unexpected manifest signature size.")
        subprocess.run(
            ["openssl", "dgst", "-sha256", "-verify", key_file,
             "-sigopt", "rsa_padding_mode:pkcs1", "-signature", signature_file],
            input=manifest, capture_output=True, check=True)


def unique_properties(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("Duplicate JSON property.")
    return result


def selected_artifact(manifest, sdk, version, now):
    catalog = json.loads(manifest.decode("utf-8"), object_pairs_hook=unique_properties)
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
        if (not isinstance(entry, dict) or set(entry) != {"sdk", "version", "size", "sha256"}
                or not valid_selection(entry["sdk"], entry["version"])
                or type(entry["size"]) is not int or not 1 <= entry["size"] <= stage.MAX_PACKAGE
                or not isinstance(entry["sha256"], str)
                or re.fullmatch(r"[0-9a-f]{64}", entry["sha256"]) is None):
            raise ValueError("Invalid artifact metadata.")
        pair = entry["sdk"], entry["version"]
        total += entry["size"]
        if pair in entries or total > stage.MAX_TOTAL:
            raise ValueError("Duplicate artifacts or catalog size limit exceeded.")
        entries[pair] = entry
    if (sdk, version) not in entries:
        raise ValueError("Selected SDK and version are absent from the manifest.")
    return entries[sdk, version]


def verify(bundle, sdk, version, public_key):
    if not valid_selection(sdk, version):
        raise ValueError("Choose a supported SDK and stable major.minor.patch version.")
    name = stage.FILENAMES[sdk].format(version)
    files = read_bundle(bundle, name)
    verify_signature(files["manifest.json"], files["manifest.sig"], public_key)
    entry = selected_artifact(files["manifest.json"], sdk, version, datetime.now(UTC))
    package = files[name]
    if len(package) != entry["size"] or hashlib.sha256(package).hexdigest() != entry["sha256"]:
        raise ValueError("Package does not match the signed size and SHA-256.")
    # Publish the exact bytes verified above, with manifest.json last.
    return {name: package, "manifest.sig": files["manifest.sig"], "manifest.json": files["manifest.json"]}


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--bundle", type=Path, required=True)
    parser.add_argument("--sdk", required=True, choices=stage.FILENAMES)
    parser.add_argument("--version", required=True)
    parser.add_argument("--public-key", type=Path, required=True, help="Independently trusted public PEM")
    parser.add_argument("--output", type=Path, required=True, help="New directory under a trusted parent")
    args = parser.parse_args()
    try:
        files = verify(args.bundle, args.sdk, args.version, args.public_key)
        stage.stage(args.output, files)
    except subprocess.CalledProcessError:
        sys.exit("Verification failed: OpenSSL rejected the public key or manifest signature.")
    except (ValueError, OSError, zipfile.BadZipFile, RuntimeError) as error:
        sys.exit(f"Verification failed: {error}")
    print(f"Verified {stage.FILENAMES[args.sdk].format(args.version)} in {args.output}")


if __name__ == "__main__":
    main()
