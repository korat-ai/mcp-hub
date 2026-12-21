"""Check the operator command and its manifest without a release key."""

from datetime import UTC, datetime
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import stage

NAMES = {
    "dotnet": "Korat.Publisher.1.2.3.nupkg",
    "typescript": "korat-ai-publisher-1.2.3.tgz",
    "python": "korat_publisher-1.2.3-py3-none-any.whl",
    "go": "publisher-go-v1.2.3.zip",
    "rust": "korat-publisher-1.2.3.crate",
    "swift": "korat-publisher-swift-1.2.3.zip",
    "kotlin": "korat-publisher-kotlin-1.2.3.aar",
}
EXPIRY = "2099-12-31T12:30:00Z"
CLOCK = datetime(2030, 5, 1, tzinfo=UTC)


class StagingTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.out = self.root / "unsigned"
        self.packages = []
        for sdk, name in NAMES.items():
            path = self.root / name
            path.write_bytes(b"sample\x00" + sdk.encode())
            self.packages.append((sdk, "1.2.3", path))

    def invoke(self, packages, output):
        command = [sys.executable, "-IB", stage.__file__, "--output", output, "--expires-at", EXPIRY]
        for package in packages:
            command.extend(["--package", *package])
        return subprocess.run(command, capture_output=True, text=True, timeout=20)

    def test_command_matches_exact_package_names_sizes_and_hashes_in_any_order(self):
        old = self.root / "publisher-go-v1.1.0.zip"
        old.write_bytes(b"previous")
        packages = [*self.packages, ("go", "1.1.0", old)]
        other = self.root / "second"
        for order, directory in [(packages, self.out), (reversed(packages), other)]:
            result = self.invoke(order, directory)
            self.assertEqual(result.returncode, 0, result.stderr)
        manifest = (self.out / "manifest.json").read_bytes()
        self.assertEqual(manifest, (other / "manifest.json").read_bytes())
        artifacts = []
        files = {"manifest.json"}
        for sdk, version, path in sorted(packages):
            data = path.read_bytes()
            digest = hashlib.sha256(data).hexdigest()
            files.add(digest + ".blob")
            self.assertEqual((self.out / (digest + ".blob")).read_bytes(), data)
            artifacts.append(dict(sdk=sdk, version=version, size=len(data), sha256=digest))
        self.assertEqual(json.loads(manifest),
                         dict(schemaVersion=1, expiresAt=EXPIRY, artifacts=artifacts))
        self.assertEqual({p.name for p in self.out.iterdir()}, files)

    def test_rejects_bad_entries_before_creating_output(self):
        valid = self.packages[0]
        source = valid[2]
        for bad in [valid, ("cli", "1.2.3", source), ("go", "1.2.3", source),
                    ("dotnet", "1.2.4", source), ("dotnet", "v1.2.3", source)]:
            with self.subTest(case=bad):
                self.assertNotEqual(self.invoke([valid, bad], self.out).returncode, 0)
                self.assertFalse(self.out.exists())

    def test_stable_versions_and_expiry(self):
        for version in ("1.2", "01.2.3", "1.02.3", "1.2.03", "1.2.3-beta", "1.2.3\n",
                        "١.٢.٣", "0.0." + "1" * 61):
            path = self.root / f"publisher-go-v{version}.zip"
            path.write_bytes(b"a")
            with self.assertRaises(ValueError):
                stage.prepare([("go", version, path)], EXPIRY, CLOCK)
        for date in ("2030-05-01T00:00:00Z", "2029-10-11T00:00:00Z",
                     "2032-01-01T00:00:00+00:00", "2032-01-1T00:00:00Z", "2031-02-29T00:00:00Z"):
            with self.assertRaises(ValueError):
                stage.prepare(self.packages, date, CLOCK)

    def test_regular_nonempty_bounded_inputs(self):
        file = self.packages[0][2]
        file.write_bytes(b"")
        with self.assertRaises(ValueError):
            stage.prepare(self.packages, EXPIRY, CLOCK)
        with file.open("wb") as stream:
            stream.truncate(64 * 1024 * 1024 + 1)
        with self.assertRaises(ValueError):
            stage.prepare(self.packages, EXPIRY, CLOCK)
        file.unlink()
        file.mkdir()
        with self.assertRaises(ValueError):
            stage.prepare(self.packages, EXPIRY, CLOCK)
        file.rmdir()
        file.symlink_to(self.packages[1][2])
        with self.assertRaises(ValueError):
            stage.prepare(self.packages, EXPIRY, CLOCK)

    def test_count_and_total_are_per_entry_even_for_repeated_content(self):
        packages = []
        for i in range(33):
            file = self.root / f"publisher-go-v0.0.{i}.zip"
            file.write_bytes(b"same")
            packages.append(("go", f"0.0.{i}", file))
        self.assertEqual(len(stage.prepare(packages[:32], EXPIRY, CLOCK)), 2)
        for group in [[], packages]:
            with self.assertRaises(ValueError):
                stage.prepare(group, EXPIRY, CLOCK)
        with patch.object(stage, "MAX_TOTAL", 8):
            stage.prepare(packages[:2], EXPIRY, CLOCK)
            with self.assertRaises(ValueError):
                stage.prepare(packages[:3], EXPIRY, CLOCK)

    def test_existing_directory_and_previous_release_remain_unchanged(self):
        self.out.mkdir()
        file = self.out / "manifest.json"
        file.write_bytes(b"old")
        self.assertNotEqual(self.invoke(self.packages, self.out).returncode, 0)
        self.assertEqual(file.read_bytes(), b"old")
        self.assertEqual(list(self.out.iterdir()), [file])

    def test_records_exact_snapshot_and_removes_incomplete_output(self):
        files = stage.prepare(self.packages, EXPIRY, CLOCK)
        self.packages[0][2].write_bytes(b"replaced")
        self.assertIn(b"sample\x00dotnet", files.values())
        original = Path.open

        def fail_manifest(path, *a, **k):
            if path.name == "manifest.json":
                raise OSError("synthetic write error")
            return original(path, *a, **k)

        with patch.object(Path, "open", fail_manifest), self.assertRaises(OSError):
            stage.stage(self.out, files)
        self.assertFalse(self.out.exists())
