"""Stage the standalone Android fixture from a separately verified AAR."""
import argparse
import hashlib
import io
import re
import shutil
from pathlib import Path
from zipfile import BadZipFile, ZipFile

HERE = Path(__file__).resolve().parent
MAX_PACKAGE_SIZE = 64 * 1024 * 1024
SDK_CLASSES = {
    "ai/korat/publisher/AdmittedMcpChannel.class",
    "ai/korat/publisher/PublishedTool.class",
    "ai/korat/publisher/PublisherSession.class",
    "ai/korat/publisher/ToolDefinition.class",
}
FIXTURE = (
    "settings.gradle.kts",
    "app/build.gradle.kts",
    "app/src/main/AndroidManifest.xml",
    "app/src/main/java/ai/korat/conformance/android/MainActivity.kt",
)


def verified_aar(source, expected_digest, version):
    if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}", version) or len(version) > 64:
        raise ValueError("Expected a stable SDK version (major.minor.patch).")
    expected_name = f"korat-publisher-kotlin-{version}.aar"
    if source.name != expected_name:
        raise ValueError(f"Expected transfer AAR name {expected_name}.")
    if not re.fullmatch(r"[0-9a-f]{64}", expected_digest):
        raise ValueError("Expected a 64-digit lowercase SHA-256.")
    if not source.is_file():
        raise ValueError("Transfer AAR file is missing.")

    with source.open("rb") as file:
        data = file.read(MAX_PACKAGE_SIZE + 1)
    if not 0 < len(data) <= MAX_PACKAGE_SIZE:
        raise ValueError("Unexpected AAR size.")
    actual_digest = hashlib.sha256(data).hexdigest()
    if actual_digest != expected_digest:
        raise ValueError(f"AAR SHA-256 mismatch: got {actual_digest}.")

    with ZipFile(io.BytesIO(data)) as aar:
        if aar.namelist().count("AndroidManifest.xml") != 1 or aar.namelist().count("classes.jar") != 1:
            raise ValueError("Expected one Android manifest and classes.jar in the AAR.")
        if aar.getinfo("classes.jar").file_size > MAX_PACKAGE_SIZE:
            raise ValueError("Unexpected classes.jar size.")
        with ZipFile(io.BytesIO(aar.read("classes.jar"))) as jar:
            if not SDK_CLASSES.issubset(jar.namelist()):
                raise ValueError("AAR lacks the Kotlin publisher SDK classes.")
    print(f"Verified transfer AAR {expected_name}, SHA-256 {actual_digest}")
    return data


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("aar", type=Path)
    parser.add_argument("expected_sha256")
    parser.add_argument("version")
    parser.add_argument("new_app_dir", type=Path)
    args = parser.parse_args()

    try:
        data = verified_aar(args.aar, args.expected_sha256, args.version)
        destination = args.new_app_dir.resolve()
        if destination.is_relative_to(HERE.parents[2]):
            raise ValueError("Stage the independent app outside the source checkout.")
        args.new_app_dir.mkdir()
        for relative in FIXTURE:
            target = destination / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(HERE / relative, target)
        aar = destination / "app/libs/publisher.aar"
        aar.parent.mkdir()
        aar.write_bytes(data)
    except (BadZipFile, OSError, ValueError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
