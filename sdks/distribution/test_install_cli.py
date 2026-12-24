"""Exercise offline CLI transfers with inert text and disposable signing keys."""

from datetime import UTC, datetime, timedelta
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import stat
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch
import zipfile

import install_cli

VERSION = "v1.2.3"
PLATFORM = "linux-x64"
BINARY = b"Synthetic release fixture.\n"


def tar_package(content=BINARY, members=None):
    storage = io.BytesIO()
    with tarfile.open(fileobj=storage, mode="w:gz") as archive:
        if members is None:
            info = tarfile.TarInfo("Korat.Cli")
            info.size = len(content)
            members = [(info, content)]
        for info, data in members:
            archive.addfile(info, io.BytesIO(data))
    return storage.getvalue()


def zip_package(content=BINARY, names=("Korat.Cli.exe",)):
    storage = io.BytesIO()
    with zipfile.ZipFile(storage, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        for name in names:
            archive.writestr(name, content)
    return storage.getvalue()


class OfflineCliTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.keys = Path(temp.name)
        for name in ("trusted", "other"):
            subprocess.run(["openssl", "genrsa", "-out", cls.keys / (name + ".pem"), "2048"],
                           check=True, capture_output=True)
            subprocess.run(["openssl", "rsa", "-in", cls.keys / (name + ".pem"),
                            "-pubout", "-out", cls.keys / (name + ".pub.pem")],
                           check=True, capture_output=True)
        cls.public_key = cls.keys / "trusted.pub.pem"

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.output = self.root / VERSION
        self.bundle = self.root / f"korat-cli-{VERSION}-{PLATFORM}-transfer.zip"

    def entry(self, package, platform=PLATFORM, version=VERSION):
        return dict(platform=platform, version=version, size=len(package),
                    sha256=hashlib.sha256(package).hexdigest())

    def files(self, package, platform=PLATFORM, version=VERSION, catalog=None, manifest=None):
        if manifest is None:
            if catalog is None:
                catalog = dict(schemaVersion=1,
                               expiresAt=(datetime.now(UTC) + timedelta(days=1)).strftime("%Y-%m-%dT%H:%M:%SZ"),
                               artifacts=[self.entry(package, platform, version)])
            manifest = json.dumps(catalog).encode("utf-8")
        signature = subprocess.run(["openssl", "dgst", "-sha256", "-sign", self.keys / "trusted.pem"],
                                   input=manifest, capture_output=True, check=True).stdout
        return {install_cli.archive_name(platform, version): package,
                "manifest.json": manifest, "manifest.sig": signature}

    def write_bundle(self, files, compression=zipfile.ZIP_STORED):
        with zipfile.ZipFile(self.bundle, "w", compression=compression) as archive:
            for name, data in files.items():
                archive.writestr(name, data)

    def invoke(self, platform=PLATFORM, version=VERSION, output=None, key=None):
        return subprocess.run([sys.executable, "-IB", install_cli.__file__, "--bundle", self.bundle,
                               "--platform", platform, "--version", version,
                               "--public-key", key or self.public_key, "--output", output or self.output],
                              capture_output=True, text=True, timeout=20)

    def assert_installed(self, platform=PLATFORM, version=VERSION, output=None, content=BINARY):
        destination = output or self.output
        result = self.invoke(platform=platform, version=version, output=destination)
        self.assertEqual(result.returncode, 0, result.stderr)
        binary = destination / ("korat.exe" if platform == "win-x64" else "korat")
        self.assertEqual(list(destination.iterdir()), [binary])
        self.assertEqual(binary.read_bytes(), content)
        if os.name == "posix":
            self.assertEqual(stat.S_IMODE(destination.stat().st_mode) & 0o077, 0)
            if platform != "win-x64":
                self.assertEqual(stat.S_IMODE(binary.stat().st_mode), 0o700)

    def assert_rejected(self, **kwargs):
        result = self.invoke(**kwargs)
        self.assertNotEqual(result.returncode, 0, result.stdout)
        self.assertFalse(self.output.exists())
        self.assertIn("Installation failed", result.stderr)

    def test_all_platforms_and_prerelease_version(self):
        platforms = ("linux-x64", "linux-arm64", "darwin-x64", "darwin-arm64", "win-x64")
        version = "v2.3.4-rc.1-test"
        for platform in platforms:
            with self.subTest(platform=platform):
                package = zip_package() if platform == "win-x64" else tar_package()
                self.write_bundle(self.files(package, platform, version))
                self.assert_installed(platform, version, self.root / (platform + "-" + version))

    def test_explicit_update_and_return_preserve_existing_installations(self):
        old = tar_package()
        new_content = b"Synthetic next version.\n"
        new = tar_package(new_content)
        next_version = "v1.2.4"
        catalog = dict(schemaVersion=1, expiresAt="2099-01-01T00:00:00Z",
                       artifacts=[self.entry(old), self.entry(new, version=next_version)])
        self.write_bundle(self.files(old, catalog=catalog))
        self.assert_installed()
        new_output = self.root / next_version
        self.write_bundle(self.files(new, version=next_version, catalog=catalog))
        self.assert_installed(version=next_version, output=new_output, content=new_content)
        self.assertEqual((self.output / "korat").read_bytes(), BINARY)
        self.write_bundle(self.files(old, catalog=catalog))
        self.assert_installed(output=self.root / (VERSION + "-return"))
        self.assertNotEqual(self.invoke().returncode, 0)
        self.assertEqual((self.output / "korat").read_bytes(), BINARY)
        self.assertEqual((new_output / "korat").read_bytes(), new_content)

    def test_unix_release_tar_variants(self):
        for format in (tarfile.USTAR_FORMAT, tarfile.GNU_FORMAT, tarfile.PAX_FORMAT):
            with self.subTest(format=format):
                storage = io.BytesIO()
                with tarfile.open(fileobj=storage, mode="w:gz", format=format) as archive:
                    info = tarfile.TarInfo("Korat.Cli")
                    info.mode = 0o755
                    info.size = len(BINARY)
                    info.mtime = 1_700_000_000.25
                    archive.addfile(info, io.BytesIO(BINARY))
                self.write_bundle(self.files(storage.getvalue()))
                self.assert_installed(output=self.root / (VERSION + "-" + str(format)))

    def test_windows_release_zip_with_dos_attributes_and_stored_entry(self):
        storage = io.BytesIO()
        with zipfile.ZipFile(storage, "w") as archive:
            info = zipfile.ZipInfo("Korat.Cli.exe")
            info.create_system = 0
            info.external_attr = 0x20
            archive.writestr(info, BINARY)
        self.write_bundle(self.files(storage.getvalue(), "win-x64"))
        self.assert_installed(platform="win-x64")

    def test_rejects_wrong_version_platform_signature_digest_and_outer_members(self):
        package = tar_package()
        files = self.files(package)
        self.write_bundle(files)
        self.assert_rejected(version="v1.2.4")
        self.assert_rejected(platform="darwin-arm64")
        self.assert_rejected(key=self.keys / "other.pub.pem")
        name = install_cli.archive_name(PLATFORM, VERSION)
        for invalid in (dict(files, unexpected=b"fixture"),
                        {k: v for k, v in files.items() if k != "manifest.sig"},
                        dict(files, **{name: package + b"changed"}),
                        dict(files, **{name: b"x" * len(package)}),
                        dict(files, **{"manifest.json": files["manifest.json"] + b"\n"})):
            self.write_bundle(invalid)
            self.assert_rejected()
        self.write_bundle(files, zipfile.ZIP_DEFLATED)
        self.assert_rejected()

    def test_rejects_invalid_signed_manifest_anywhere_in_catalog(self):
        package = tar_package()
        good = self.entry(package)
        catalog = dict(schemaVersion=1, expiresAt="2099-01-01T00:00:00Z", artifacts=[good])
        for invalid in (dict(good, platform="other"), dict(good, version="1.0.0"),
                        dict(good, version="v01.0.0"), dict(good, version="v1.0.0-RC"),
                        dict(good, size=True), dict(good, size=0),
                        dict(good, size=64 * 1024 * 1024 + 1), dict(good, sha256="A" * 64),
                        dict(good, extra="fixture"), good):
            self.write_bundle(self.files(package, catalog=dict(catalog, artifacts=[good, invalid])))
            self.assert_rejected()
        for invalid in (dict(catalog, schemaVersion=True), dict(catalog, expiresAt="2000-01-01T00:00:00Z"),
                        dict(catalog, expiresAt="2099-01-1T00:00:00Z"),
                        dict(catalog, artifacts=[self.entry(package, version=f"v1.0.{i}") for i in range(33)]),
                        dict(catalog, artifacts=[good, *[dict(good, version=f"v1.0.{i}", size=64 * 1024 * 1024)
                                                        for i in range(2)]]),
                        dict(catalog, artifacts=[dict(good, platform="darwin-x64")])):
            self.write_bundle(self.files(package, catalog=invalid))
            self.assert_rejected()
        duplicated = json.dumps(catalog).replace('"schemaVersion": 1', '"schemaVersion": 1, "schemaVersion": 1')
        self.write_bundle(self.files(package, manifest=duplicated.encode("utf-8")))
        self.assert_rejected()

    def test_rejects_unsupported_tar_contents_and_cleans_destination(self):
        file = tarfile.TarInfo("Korat.Cli")
        file.size = len(BINARY)
        second = tarfile.TarInfo("extra")
        second.size = len(BINARY)
        renamed = tarfile.TarInfo("nested/Korat.Cli")
        renamed.size = len(BINARY)
        link = tarfile.TarInfo("Korat.Cli")
        link.type = tarfile.SYMTYPE
        link.linkname = "extra"
        for package in (tar_package(members=[]), tar_package(members=[(file, BINARY), (second, BINARY)]),
                        tar_package(members=[(renamed, BINARY)]), tar_package(members=[(link, b"")]),
                        tar_package(b""), tar_package()[:-8],
                        gzip.compress(gzip.decompress(tar_package()) + b"unexpected")):
            self.write_bundle(self.files(package))
            self.assert_rejected()

    def test_rejects_unsupported_windows_zip_contents_and_cleans_destination(self):
        for package in (zip_package(names=()), zip_package(names=("Korat.Cli.exe", "extra")),
                        zip_package(names=("nested/Korat.Cli.exe",)), zip_package(b""), b"invalid zip"):
            self.write_bundle(self.files(package, "win-x64"))
            self.assert_rejected(platform="win-x64")
        storage = io.BytesIO()
        with zipfile.ZipFile(storage, "w") as archive:
            info = zipfile.ZipInfo("Korat.Cli.exe")
            info.create_system = 3
            info.external_attr = (stat.S_IFLNK | 0o700) << 16
            archive.writestr(info, BINARY)
        self.write_bundle(self.files(storage.getvalue(), "win-x64"))
        self.assert_rejected(platform="win-x64")

    def test_uncompressed_size_limits_and_cleanup(self):
        for platform in (PLATFORM, "win-x64"):
            package = tar_package() if platform == PLATFORM else zip_package()
            self.write_bundle(self.files(package, platform))
            with patch.object(install_cli, "MAX_EXECUTABLE", len(BINARY) - 1):
                with self.assertRaises(ValueError):
                    install_cli.install(self.bundle, platform, VERSION, self.public_key, self.output)
            self.assertFalse(self.output.exists())
        self.write_bundle(self.files(tar_package()))
        with patch.object(install_cli, "MAX_TAR", 1024):
            with self.assertRaises(ValueError):
                install_cli.install(self.bundle, PLATFORM, VERSION, self.public_key, self.output)
        self.assertFalse(self.output.exists())


if __name__ == "__main__":
    unittest.main()
