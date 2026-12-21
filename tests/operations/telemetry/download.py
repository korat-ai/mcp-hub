"""Download pinned OpenTelemetry Collector and Prometheus binaries for the smoke test."""

import argparse
import hashlib
import platform
import shutil
import sys
import tarfile
import tempfile
import urllib.parse
import urllib.request
from pathlib import Path


OTEL_VERSION = "0.167.0"
PROMETHEUS_VERSION = "3.13.7"

# SHA-256 values published for the corresponding official GitHub release assets.
PLATFORMS = {
    ("Linux", "x86_64"): (
        "linux", "amd64",
        "e8a6ff7207221f7db70772c3eb9fdacee8d90153c8809fb34cfc2bf3037b02b2",
        "69b8fa6c5edd912da5f5ad1d8a89520c325cd859a0838b30bf98621e593dac89",
    ),
    ("Darwin", "arm64"): (
        "darwin", "arm64",
        "ba39677e0979803ea29252961bc8ba502031aa84c9efa3b568eb8b62dffc0e40",
        "733f8142149191836043aad5b4c8a20f12f912b1d101cf9fe108c87b5843ef26",
    ),
}


class ReleaseRedirectHandler(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        target = urllib.parse.urlsplit(newurl)
        if target.scheme != "https" or target.hostname not in {
            "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"
        }:
            raise ValueError("Unexpected release asset redirect")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def download(url, archive, expected_digest):
    opener = urllib.request.build_opener(ReleaseRedirectHandler())
    digest = hashlib.sha256()
    with opener.open(url, timeout=60) as response, archive.open("xb") as output:
        while chunk := response.read(1024 * 1024):
            digest.update(chunk)
            output.write(chunk)
    if digest.hexdigest() != expected_digest:
        raise ValueError(f"SHA-256 verification failed for {archive.name}")


def extract_binaries(archive, destination, members):
    with tarfile.open(archive, "r:gz") as package:
        for name in members:
            member = package.getmember(name)
            if not member.isfile():
                raise ValueError(f"Expected regular executable in {archive.name}: {name}")
            binary = destination / Path(name).name
            with package.extractfile(member) as source, binary.open("xb") as output:
                shutil.copyfileobj(source, output)
            binary.chmod(0o755)


def install(destination):
    try:
        os_name, cpu, otel_digest, prometheus_digest = PLATFORMS[(platform.system(), platform.machine())]
    except KeyError:
        raise ValueError("Supported platforms: Linux x86_64 and native macOS arm64") from None

    otel = f"otelcol_{OTEL_VERSION}_{os_name}_{cpu}.tar.gz"
    prometheus = f"prometheus-{PROMETHEUS_VERSION}.{os_name}-{cpu}"
    # Stage the three binaries before creating the requested output directory.
    if destination.exists():
        raise ValueError(f"Destination must be a new directory: {destination}")
    with tempfile.TemporaryDirectory(dir=destination.parent) as temp:
        stage = Path(temp)
        download(
            f"https://github.com/open-telemetry/opentelemetry-collector-releases/releases/download/v{OTEL_VERSION}/{otel}",
            stage / otel,
            otel_digest,
        )
        extract_binaries(stage / otel, stage, ["otelcol"])
        download(
            f"https://github.com/prometheus/prometheus/releases/download/v{PROMETHEUS_VERSION}/{prometheus}.tar.gz",
            stage / f"{prometheus}.tar.gz",
            prometheus_digest,
        )
        extract_binaries(stage / f"{prometheus}.tar.gz", stage,
                         [f"{prometheus}/prometheus", f"{prometheus}/promtool"])
        destination.mkdir()
        try:
            for binary in ("otelcol", "prometheus", "promtool"):
                (stage / binary).rename(destination / binary)
        except OSError:
            shutil.rmtree(destination)
            raise


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path, help="new directory for the three binaries")
    args = parser.parse_args()
    try:
        install(args.destination)
    except (OSError, ValueError, KeyError, tarfile.TarError) as error:
        parser.exit(1, f"Download failed: {error}\n")
    print(f"Verified release binaries in {args.destination}")


if __name__ == "__main__":
    sys.exit(main())
