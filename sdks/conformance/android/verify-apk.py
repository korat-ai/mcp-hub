"""Inspect an unsigned release APK without installing or running it."""
import argparse
import hashlib
import re
import shutil
import subprocess
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import BadZipFile, ZipFile

APP_ID = "ai.korat.conformance.android"
ACTIVITY = "Lai/korat/conformance/android/MainActivity;"
SDK = "Lai/korat/publisher/"
SDK_DEFINITIONS = {
    f"{SDK}AdmittedMcpChannel;",
    f"{SDK}PublishedTool;",
    f"{SDK}PublishedTool$Companion;",
    f"{SDK}PublisherSession;",
    f"{SDK}PublisherSession$Companion;",
    f"{SDK}ToolDefinition;",
}
EXPECTED_CALLS = (
    ("onCreate", ACTIVITY, "rollbackTool"),
    ("rollbackTool", f"{SDK}PublishedTool$Companion;", "typed"),
    ("attach", ACTIVITY, "rollbackTool"),
    ("attach", f"{SDK}PublisherSession$Companion;", "open"),
)
CLASS = re.compile(r"^\s*Class descriptor\s*:\s*'([^']+)'")
MEMBER = re.compile(r"^\s*name\s*:\s*'([^']+)'")
INVOKE = re.compile(r"\|[0-9a-f]+: invoke-[a-z/-]+ \{[^}]*\}, (L[^;]+;)\.([^:]+):")


def verify_manifest(apk, build_tools):
    result = subprocess.run([build_tools / "aapt", "dump", "badging", apk], capture_output=True,
                            check=True, text=True)
    package = f"package: name='{APP_ID}' "
    launcher = f"launchable-activity: name='{APP_ID}.MainActivity' "
    lines = result.stdout.splitlines()
    for prefix in (package, "sdkVersion:'26'", "targetSdkVersion:'36'", launcher):
        match = next((line for line in lines if line.startswith(prefix)), None)
        if not match:
            raise ValueError(f"Expected APK metadata {prefix.strip()}.")
        print(match)
    if re.search(r"^uses-permission[^:]*: name='android\.permission\.INTERNET'", result.stdout, re.MULTILINE):
        raise ValueError("Offline fixture unexpectedly requests Internet permission.")


def verify_unsigned(file, archive):
    if any(re.fullmatch(r"META-INF/[^/]+\.(SF|RSA|DSA|EC)|META-INF/SIG-[^/]+", name, re.IGNORECASE)
           for name in archive.namelist()):
        raise ValueError("APK contains v1 signature entries.")

    # A v2/v3 APK Signing Block ends immediately before the ZIP central directory.
    file.seek(archive.start_dir - 16)
    if file.read(16) == b"APK Sig Block 42":
        raise ValueError("APK contains an APK Signing Block.")
    print("APK has no embedded signature.")


def inspect_dex(dex, dexdump, definitions, calls):
    owner = method = None
    with subprocess.Popen([dexdump, "-d", "-n", dex], stdout=subprocess.PIPE,
                          encoding="utf-8", errors="replace") as process:
        for line in process.stdout:
            if match := CLASS.match(line):
                owner = match[1]
                method = None
                definitions.add(owner)
            elif owner == ACTIVITY:
                if match := MEMBER.match(line):
                    method = match[1]
                elif match := INVOKE.search(line):
                    calls.add((method, match[1], match[2].removesuffix("$default")))
        if process.wait() != 0:
            raise ValueError(f"dexdump could not disassemble {dex.name}.")


def verify_apk(apk, build_tools):
    verify_manifest(apk, build_tools)
    definitions = set()
    calls = set()
    with apk.open("rb") as file, ZipFile(file) as archive, TemporaryDirectory(prefix="dex-") as temp:
        verify_unsigned(file, archive)
        dex_files = [name for name in archive.namelist() if re.fullmatch(r"classes(?:[0-9]+)?\.dex", name)]
        if "classes.dex" not in dex_files or len(dex_files) != len(set(dex_files)):
            raise ValueError("Expected a primary DEX and unique DEX entries.")
        for name in dex_files:
            dex = Path(temp) / name
            with archive.open(name) as source, dex.open("wb") as target:
                shutil.copyfileobj(source, target)
            inspect_dex(dex, build_tools / "dexdump", definitions, calls)
            dex.unlink()
    print(f"Disassembled {', '.join(dex_files)}")

    missing = SDK_DEFINITIONS - definitions
    if missing:
        raise ValueError(f"APK missing SDK definitions: {', '.join(sorted(missing))}")
    print(f"APK defines publisher SDK classes: {', '.join(sorted(SDK_DEFINITIONS))}")
    if ACTIVITY not in definitions:
        raise ValueError(f"APK missing consumer activity definition: {ACTIVITY}")
    print(f"APK defines consumer activity {ACTIVITY}")
    for call in EXPECTED_CALLS:
        caller, target, method = call
        if call not in calls:
            raise ValueError(f"APK missing consumer call: {caller} -> {target}.{method}")
        print(f"APK consumer invokes {caller} -> {target}.{method}")
    with apk.open("rb") as file:
        print(f"APK SHA-256 {hashlib.file_digest(file, 'sha256').hexdigest()}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("build_tools", type=Path)
    args = parser.parse_args()
    try:
        verify_apk(args.apk, args.build_tools)
    except subprocess.CalledProcessError as error:
        parser.exit(1, f"aapt failed: {error.stderr}\n")
    except (BadZipFile, OSError, ValueError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
