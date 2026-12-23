"""Install, upgrade, and roll back the .NET SDK from supplied local packages."""

import argparse
from dataclasses import dataclass
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET
from zipfile import ZipFile


HERE = Path(__file__).resolve().parent
SDK_ID = "Korat.Publisher"
DLL_ENTRY = "lib/net10.0/Korat.Publisher.dll"


def sha256(data):
    return hashlib.sha256(data).hexdigest()


@dataclass(frozen=True)
class Package:
    id: str
    version: str
    data: bytes

    @classmethod
    def read(cls, path):
        data = path.read_bytes()
        with ZipFile(io.BytesIO(data)) as archive:
            nuspec = [name for name in archive.namelist() if name.endswith(".nuspec") and "/" not in name]
            if len(nuspec) != 1:
                raise RuntimeError(f"Expected one package manifest in {path.name}")
            metadata = ET.fromstring(archive.read(nuspec[0])).find("{*}metadata")
            package_id = metadata.findtext("{*}id")
            version = metadata.findtext("{*}version")
            if not all(value and re.fullmatch(r"[A-Za-z0-9._+-]+", value) for value in (package_id, version)):
                raise RuntimeError(f"Invalid package identity in {path.name}")
        return cls(package_id, version, data)

    @property
    def key(self):
        return f"{self.id}/{self.version}".lower()

    @property
    def filename(self):
        return f"{self.id}.{self.version}.nupkg"

    def sdk_dll_hash(self):
        with ZipFile(io.BytesIO(self.data)) as archive:
            if archive.namelist().count(DLL_ENTRY) != 1:
                raise RuntimeError(f"Expected one {DLL_ENTRY} in {self.filename}")
            return sha256(archive.read(DLL_ENTRY))


def sdk_package(path, version):
    package = Package.read(path)
    if package.key != f"{SDK_ID}/{version}".lower():
        raise RuntimeError(f"Expected {SDK_ID} {version} in {path.name}")
    return package


def mirror_packages(directory):
    dependencies = {}
    for path in sorted(directory.iterdir()):
        if not path.is_file() or path.suffix.lower() != ".nupkg":
            raise RuntimeError(f"Expected a flat mirror of .nupkg files: {path.name}")
        package = Package.read(path)
        if package.id.lower() == SDK_ID.lower():
            raise RuntimeError(f"The dependency mirror contains an SDK package: {path.name}")
        if package.key in dependencies:
            raise RuntimeError(f"Duplicate mirror package: {package.key}")
        dependencies[package.key] = package
    return dependencies


def isolated_environment(stage):
    # Avoid inherited NuGet/MSBuild overrides, shared stores, startup hooks and caches.
    env = {key: os.environ[key] for key in ("PATH", "SystemRoot", "WINDIR") if key in os.environ}
    for key, directory in {
        "HOME": "home",
        "USERPROFILE": "home",
        "DOTNET_CLI_HOME": "cli-home",
        "NUGET_PACKAGES": "packages",
        "NUGET_HTTP_CACHE_PATH": "http-cache",
        "NUGET_PLUGINS_CACHE_PATH": "plugin-cache",
        "NUGET_SCRATCH": "nuget-scratch",
        "TMPDIR": "tmp",
        "TMP": "tmp",
        "TEMP": "tmp",
    }.items():
        path = stage / directory
        path.mkdir(exist_ok=True)
        env[key] = str(path)
    env.update({
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "true",
        "DOTNET_NOLOGO": "1",
        "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
        "NUGET_CERT_REVOCATION_MODE": "offline",
        "MSBUILDDISABLENODEREUSE": "1",
    })
    return env


def verify_restore(consumer, feed, cache, packages, selected):
    assets = json.loads((consumer / "obj/project.assets.json").read_text())
    sources = assets["project"]["restore"]["sources"]
    if {Path(source).resolve() for source in sources} != {feed}:
        raise RuntimeError(f"Unexpected restore sources: {list(sources)}")
    if {Path(folder).resolve() for folder in assets["packageFolders"]} != {cache}:
        raise RuntimeError("The restore used a package folder outside this stage")

    libraries = assets["libraries"]
    resolved_sdk = [key.lower() for key in libraries if key.split("/", 1)[0].lower() == SDK_ID.lower()]
    if resolved_sdk != [selected.key]:
        raise RuntimeError(f"Unexpected SDK versions in restore: {resolved_sdk}")
    for key, library in libraries.items():
        if library["type"] != "package" or key.lower() not in packages:
            raise RuntimeError(f"Unapproved library in restore: {key}")
        package = packages[key.lower()]
        archive = cache / library["path"] / package.filename.lower()
        if sha256(archive.read_bytes()) != sha256(package.data):
            raise RuntimeError(f"Restored archive differs from supplied bytes: {key}")
    print(f"Restored {selected.id} {selected.version} / archive SHA-256 {sha256(selected.data)}", flush=True)


def exercise(dotnet, stage, consumer, package, dependencies):
    print(f"\n{stage.name}: {package.id} {package.version}", flush=True)
    for name in ("bin", "obj"):
        output = consumer / name
        if output.exists():
            shutil.rmtree(output)

    stage.mkdir()
    feed = stage / "feed"
    feed.mkdir()
    packages = {**dependencies, package.key: package}
    for entry in packages.values():
        (feed / entry.filename).write_bytes(entry.data)

    config = stage / "NuGet.Config"
    root = ET.Element("configuration")
    for section in ("packageSources", "fallbackPackageFolders"):
        element = ET.SubElement(root, section)
        ET.SubElement(element, "clear")
        if section == "packageSources":
            ET.SubElement(element, "add", key="local", value=str(feed))
    ET.ElementTree(root).write(config, encoding="utf-8")

    env = isolated_environment(stage)
    cache = stage / "packages"
    version = f"-p:PublisherVersion={package.version}"
    subprocess.run([dotnet, "restore", "--configfile", str(config), "--source", str(feed),
                    "--packages", str(cache), "--no-http-cache", "--disable-build-servers", version],
                   cwd=consumer, env=env, check=True)
    verify_restore(consumer, feed, cache, packages, package)
    subprocess.run([dotnet, "build", "-c", "Release", "--no-restore", "--disable-build-servers", version],
                   cwd=consumer, env=env, check=True)
    assembly = consumer / "bin/Release/net10.0/Consumer.dll"
    subprocess.run([dotnet, str(assembly), package.version, package.sdk_dll_hash()],
                   cwd=consumer, env=env, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--previous", type=Path, required=True, help="Verified 0.1.0 .nupkg")
    parser.add_argument("--current", type=Path, required=True, help="Verified 0.2.0 .nupkg")
    parser.add_argument("--mirror", type=Path, required=True, help="Flat, approved dependency mirror")
    args = parser.parse_args()
    previous = sdk_package(args.previous, "0.1.0")
    current = sdk_package(args.current, "0.2.0")
    dependencies = mirror_packages(args.mirror)
    dotnet = shutil.which("dotnet")
    if dotnet is None:
        raise RuntimeError("Put the .NET 10 SDK on PATH")

    with tempfile.TemporaryDirectory(prefix="publisher-offline-") as temporary:
        work = Path(temporary).resolve()
        # Keep repository-wide package versions and build customizations out of the external project.
        for name in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props"):
            (work / name).write_text("<Project />")
        consumer = work / "consumer"
        consumer.mkdir()
        shutil.copyfile(HERE / "Consumer.csproj.in", consumer / "Consumer.csproj")
        shutil.copyfile(HERE / "Program.cs", consumer / "Program.cs")
        shutil.copyfile(HERE.parents[3] / "global.json", consumer / "global.json")
        for stage, package in (("install", previous), ("upgrade", current), ("rollback", previous)):
            exercise(dotnet, work / stage, consumer, package, dependencies)
    print("Offline .NET install, upgrade and rollback passed.", flush=True)


if __name__ == "__main__":
    main()
