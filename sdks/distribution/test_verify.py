"""Verify synthetic offline bundles without touching any installed SDK or release key."""

from datetime import UTC, datetime, timedelta
import hashlib
import io
import json
from pathlib import Path
import stat
import subprocess
import sys
import tempfile
import unittest
import warnings
import zipfile

import verify

VERSION = "0.2.0"
SDK = "dotnet"
NAME = "Korat.Publisher.0.2.0.nupkg"
PACKAGE = b"synthetic package bytes\x00\xff"


class OfflineBundleTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.keys = Path(temp.name)
        for name, bits in [("trusted", "2048"), ("other", "2048"), ("small", "1024")]:
            subprocess.run(["openssl", "genrsa", "-out", cls.keys / (name + ".pem"), bits],
                           check=True, capture_output=True)
            subprocess.run(["openssl", "rsa", "-in", cls.keys / (name + ".pem"),
                            "-pubout", "-out", cls.keys / (name + ".pub.pem")],
                           check=True, capture_output=True)
        cls.public_key = cls.keys / "trusted.pub.pem"

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.bundle = self.root / "bundle.zip"
        self.output = self.root / "verified"
        self.catalog = dict(schemaVersion=1,
                            expiresAt=(datetime.now(UTC) + timedelta(days=1)).strftime("%Y-%m-%dT%H:%M:%SZ"),
                            artifacts=[dict(sdk=SDK, version=VERSION, size=len(PACKAGE),
                                            sha256=hashlib.sha256(PACKAGE).hexdigest())])

    def files(self, catalog=None, manifest=None, signing_key="trusted", package=PACKAGE):
        if manifest is None:
            manifest = (json.dumps(self.catalog if catalog is None else catalog, indent=2) + "\n").encode("utf-8")
        signature = subprocess.run(
            ["openssl", "dgst", "-sha256", "-sign", self.keys / (signing_key + ".pem")],
            input=manifest, capture_output=True, check=True).stdout
        return {NAME: package, "manifest.json": manifest, "manifest.sig": signature}

    def write_bundle(self, files, compression=zipfile.ZIP_STORED):
        with zipfile.ZipFile(self.bundle, "w", compression=compression) as archive:
            for name, data in files.items():
                archive.writestr(name, data)

    def invoke(self, sdk=SDK, version=VERSION, key=None):
        return subprocess.run([sys.executable, "-IB", verify.__file__, "--bundle", self.bundle,
                               "--sdk", sdk, "--version", version,
                               "--public-key", key or self.public_key, "--output", self.output],
                              capture_output=True, text=True, timeout=20)

    def assert_rejected(self, **kwargs):
        result = self.invoke(**kwargs)
        self.assertNotEqual(result.returncode, 0, result.stdout)
        self.assertFalse(self.output.exists())
        self.assertIn("Verification failed", result.stderr)

    def test_exact_bytes_and_multi_version_catalog(self):
        self.catalog["artifacts"].append(dict(sdk="go", version="0.1.0", size=17, sha256="a" * 64))
        files = self.files()
        self.write_bundle(files)
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn(f"Verified {NAME}", result.stdout)
        self.assertEqual({file.name: file.read_bytes() for file in self.output.iterdir()}, files)

    def test_store_with_data_descriptors_and_no_posix_file_type(self):
        class NonSeekingBuffer(io.BytesIO):
            def seek(self, *args, **kwargs):
                raise io.UnsupportedOperation("non-seekable")

        files = self.files()
        buffer = NonSeekingBuffer()
        with zipfile.ZipFile(buffer, "w", compression=zipfile.ZIP_STORED) as archive:
            for name, data in files.items():
                info = zipfile.ZipInfo(name)
                info.create_system = 0
                info.external_attr = 0x20  # DOS archive bit; no POSIX file type.
                archive.writestr(info, data)
        self.bundle.write_bytes(buffer.getvalue())
        with zipfile.ZipFile(self.bundle) as archive:
            self.assertTrue(all(info.flag_bits & 0x08 for info in archive.infolist()))
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual({file.name: file.read_bytes() for file in self.output.iterdir()}, files)

    def test_rejects_wrong_selection_and_expired_catalog(self):
        self.write_bundle(self.files())
        self.assert_rejected(version="0.1.0")
        self.assert_rejected(sdk="go")
        self.assert_rejected(version="v0.2.0")
        self.catalog["artifacts"][0]["sdk"] = "go"
        self.write_bundle(self.files())
        self.assert_rejected()
        self.catalog["artifacts"][0]["sdk"] = SDK
        self.catalog["expiresAt"] = "2000-01-01T00:00:00Z"
        self.write_bundle(self.files())
        self.assert_rejected()

    def test_rejects_wrong_file_set_storage_and_nonregular_entries(self):
        files = self.files()
        for bad in [{k: v for k, v in files.items() if k != NAME},
                    dict(files, extra=b"extra"),
                    {("nested/" + k if k == NAME else k): v for k, v in files.items()}]:
            self.write_bundle(bad)
            self.assert_rejected()
        self.write_bundle(files, zipfile.ZIP_DEFLATED)
        self.assert_rejected()
        self.write_bundle(files)
        with warnings.catch_warnings(), zipfile.ZipFile(self.bundle, "a") as archive:
            warnings.simplefilter("ignore", UserWarning)
            archive.writestr(NAME, PACKAGE)
        self.assert_rejected()
        with zipfile.ZipFile(self.bundle, "w") as archive:
            archive.writestr("manifest.json", files["manifest.json"])
            archive.writestr("manifest.sig", files["manifest.sig"])
            info = zipfile.ZipInfo(NAME)
            info.create_system = 3
            info.external_attr = (stat.S_IFLNK | 0o777) << 16
            archive.writestr(info, PACKAGE)
        self.assert_rejected()

    def test_rejects_size_signature_and_integrity_failures(self):
        files = self.files()
        for bad in [dict(files, **{NAME: b""}),
                    dict(files, **{NAME: PACKAGE + b"x"}),
                    dict(files, **{NAME: b"x" * len(PACKAGE)}),
                    dict(files, **{"manifest.sig": b"x" * 513}),
                    dict(files, **{"manifest.sig": b"x" * len(files["manifest.sig"])}),
                    dict(files, **{"manifest.json": b"x" * (64 * 1024 + 1)}),
                    dict(files, **{"manifest.json": files["manifest.json"] + b"\n"})]:
            with self.subTest(case=tuple((key, len(value)) for key, value in bad.items())):
                self.write_bundle(bad)
                self.assert_rejected()
        self.write_bundle(files)
        self.assert_rejected(key=self.keys / "other.pub.pem")

    def test_rejects_rsa_key_below_minimum_size(self):
        self.write_bundle(self.files(signing_key="small"))
        self.assert_rejected(key=self.keys / "small.pub.pem")

    def test_rejects_actual_package_above_limit_and_unreadable_zip(self):
        files = self.files()
        with zipfile.ZipFile(self.bundle, "w", compression=zipfile.ZIP_STORED) as archive:
            archive.writestr("manifest.json", files["manifest.json"])
            archive.writestr("manifest.sig", files["manifest.sig"])
            with archive.open(NAME, "w") as package:
                chunk = b"x" * (1024 * 1024)
                for _ in range(64):
                    package.write(chunk)
                package.write(b"x")
        self.assert_rejected()
        self.bundle.write_bytes(b"not a ZIP")
        self.assert_rejected()

    def test_rejects_invalid_signed_metadata_anywhere_in_catalog(self):
        good = dict(self.catalog["artifacts"][0])
        for invalid in [dict(good, version="01.2.3"), dict(good, sdk="unknown"),
                        dict(good, size=True), dict(good, size=64 * 1024 * 1024 + 1),
                        dict(good, size=0), dict(good, sha256="A" * 64),
                        dict(good, unknown="extra"), good]:
            with self.subTest(case=invalid):
                catalog = dict(self.catalog, artifacts=[good, invalid])
                self.write_bundle(self.files(catalog=catalog))
                self.assert_rejected()
        bad_count = [dict(good, version=f"0.1.{i}") for i in range(33)]
        too_large = [dict(good, version=f"0.1.{i}", size=64 * 1024 * 1024) for i in range(2)]
        for catalog in [dict(self.catalog, artifacts=[good, *bad_count]),
                        dict(self.catalog, artifacts=[good, *too_large]),
                        dict(self.catalog, schemaVersion=True),
                        dict(self.catalog, expiresAt="2099-01-1T00:00:00Z"),
                        dict(self.catalog, unknown="extra")]:
            self.write_bundle(self.files(catalog=catalog))
            self.assert_rejected()
        manifest = json.dumps(self.catalog).replace('"schemaVersion": 1', '"schemaVersion": 1, "schemaVersion": 1')
        self.write_bundle(self.files(manifest=manifest.encode("utf-8")))
        self.assert_rejected()

    def test_existing_destination_is_never_replaced(self):
        self.write_bundle(self.files())
        self.output.mkdir()
        existing = self.output / NAME
        existing.write_bytes(b"previous package")
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0, result.stdout)
        self.assertEqual(existing.read_bytes(), b"previous package")
        self.assertEqual(list(self.output.iterdir()), [existing])
