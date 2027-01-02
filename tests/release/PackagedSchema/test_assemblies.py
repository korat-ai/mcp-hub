"""Check packaged-schema validation against the actual Debug assemblies."""
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[3]
PROJECT = ROOT / "tests/release/PackagedSchema"
PRODUCT_BUILD = ROOT / "apps/Korat.Cloud/bin/Debug/net10.0"
ASSEMBLIES = ("Korat.Cloud.dll", "Korat.Persistence.dll", "Korat.Persistence.pdb")
MIGRATIONS = Path("src/Korat.Persistence/Migrations")
SQL = Path("apps/Korat.Cloud/Clustering/Sql")


class PackagedSchemaTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        for name in ASSEMBLIES:
            path = PRODUCT_BUILD / name
            if not path.is_file():
                raise FileNotFoundError(f"Required product assembly missing: {path}")

        subprocess.run(
            ["dotnet", "build", str(PROJECT), "--configuration", "Debug"],
            cwd=ROOT,
            check=True,
            timeout=180,
        )

    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.assemblies = Path(temporary.name) / "assemblies"
        self.assemblies.mkdir()
        self.source = Path(temporary.name) / "source"

        for name in ASSEMBLIES:
            shutil.copy2(PRODUCT_BUILD / name, self.assemblies / name)
        for directory in (MIGRATIONS, SQL):
            shutil.copytree(ROOT / directory, self.source / directory)

        self.migrations = sorted(
            path for path in (self.source / MIGRATIONS).iterdir()
            if path.is_file()
            and re.fullmatch(r"[0-9]{14}_.+\.cs", path.name)
            and not path.name.endswith(".Designer.cs")
        )
        self.sql = sorted((self.source / SQL).glob("*.sql"))
        self.assertGreaterEqual(len(self.migrations), 3)
        self.assertTrue(self.sql)

    def invoke(self, *args):
        return subprocess.run(
            ["dotnet", "run", "--project", str(PROJECT), "--configuration", "Debug",
             "--no-build", "--", *map(str, args)],
            cwd=ROOT,
            capture_output=True,
            text=True,
            timeout=60,
        )

    def verify(self):
        return self.invoke(self.assemblies, self.source)

    def assert_verified(self):
        result = self.verify()
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertIn(
            f"Packaged schema verified: {len(self.migrations)} EF migrations, "
            f"{len(self.sql)} embedded SQL files.",
            result.stdout,
        )

    def assert_rejected(self, result, *messages):
        output = result.stdout + result.stderr
        self.assertNotEqual(result.returncode, 0, output)
        for message in messages:
            self.assertIn(message, output)
        self.assertNotIn("Packaged schema verified:", output)

    def test_real_assemblies_with_matching_sources(self):
        self.assert_verified()

    def test_non_cs_file_does_not_count_as_a_migration(self):
        migration = self.migrations[0]
        shutil.copy2(migration, migration.with_name(f"{migration.stem}_Copy.txt"))
        self.assert_verified()

    def test_replaced_intermediate_migration_with_same_count_and_latest_id(self):
        migration = self.migrations[len(self.migrations) // 2]
        replacement = migration.with_name(f"{migration.stem}_Replacement.cs")
        migration.rename(replacement)

        self.assert_rejected(
            self.verify(), "EF migration list mismatch.",
            f"Missing: {replacement.stem}.", f"Unexpected: {migration.stem}."
        )

    def test_changed_sql_contents_with_same_name(self):
        sql = self.sql[0]
        with sql.open("ab") as stream:
            stream.write(b"\n-- Schema validation test\n")

        self.assert_rejected(
            self.verify(), "Embedded SQL file mismatch.",
            f"Changed: Korat.Cloud.Clustering.Sql.{sql.name}.",
        )

    def test_changed_ef_attribute_only_with_unchanged_file_names(self):
        migration = self.migrations[len(self.migrations) // 2]
        designer = migration.with_suffix(".Designer.cs")
        text = designer.read_text(encoding="utf-8")
        declaration = f'[Migration("{migration.stem}")]'
        self.assertEqual(text.count(declaration), 1)
        designer.write_text(text.replace(declaration, f'[Migration("{migration.stem}_Renamed")]'),
                            encoding="utf-8")
        self.assert_rejected(self.verify(), f"Unexpected EF designer attributes for {migration.stem}.")

    def test_changed_migration_body_with_unchanged_id(self):
        migration = self.migrations[len(self.migrations) // 2]
        declaration = rb"(protected override void Up\(MigrationBuilder migrationBuilder\)\s*\{)"
        content, replacements = re.subn(
            declaration, rb'\1\n            migrationBuilder.Sql("SELECT 1");', migration.read_bytes()
        )
        self.assertEqual(replacements, 1)
        migration.write_bytes(content)
        self.assert_rejected(self.verify(), "Migration source mismatch", migration.name)

    def test_changed_designer_model_with_unchanged_attributes(self):
        designer = self.migrations[len(self.migrations) // 2].with_suffix(".Designer.cs")
        declaration = b'.HasAnnotation("Relational:MaxIdentifierLength", 63)'
        content = designer.read_bytes()
        self.assertEqual(content.count(declaration), 1)
        designer.write_bytes(content.replace(declaration, b'.HasAnnotation("Relational:MaxIdentifierLength", 62)'))
        self.assert_rejected(self.verify(), "Migration source mismatch", designer.name)

    def test_changed_model_snapshot(self):
        snapshot = self.source / MIGRATIONS / "KoratDbContextModelSnapshot.cs"
        declaration = b'.HasAnnotation("Relational:MaxIdentifierLength", 63)'
        content = snapshot.read_bytes()
        self.assertEqual(content.count(declaration), 1)
        snapshot.write_bytes(content.replace(declaration, b'.HasAnnotation("Relational:MaxIdentifierLength", 62)'))
        self.assert_rejected(self.verify(), "Migration source mismatch", snapshot.name)

    def test_missing_model_snapshot(self):
        snapshot = self.source / MIGRATIONS / "KoratDbContextModelSnapshot.cs"
        snapshot.unlink()
        self.assert_rejected(self.verify(), "Migration source mismatch", snapshot.name)

    def test_extra_migration_source(self):
        extra = self.source / MIGRATIONS / "ExtraSource.cs"
        extra.write_text("// Extra migration source for verification.\n", encoding="utf-8")
        self.assert_rejected(self.verify(), "Migration source mismatch", extra.name)

    def test_missing_persistence_symbols(self):
        symbols = self.assemblies / "Korat.Persistence.pdb"
        symbols.unlink()
        self.assert_rejected(self.verify(), symbols.name)

    def test_invalid_persistence_symbols(self):
        symbols = self.assemblies / "Korat.Persistence.pdb"
        symbols.write_bytes(b"Not a portable PDB.")
        self.assert_rejected(self.verify(), symbols.name)

    def test_persistence_symbols_from_another_assembly(self):
        symbols = self.assemblies / "Korat.Persistence.pdb"
        shutil.copy2(PRODUCT_BUILD / "Korat.Cloud.pdb", symbols)
        self.assert_rejected(self.verify(), symbols.name)

    def test_missing_designer(self):
        self.migrations[0].with_suffix(".Designer.cs").unlink()
        self.assert_rejected(self.verify(), "Expected a matching EF designer for each migration.")

    def test_missing_embedded_sql_resource(self):
        sql = self.sql[0]
        missing = sql.with_name(f"{sql.stem}_Missing.sql")
        shutil.copy2(sql, missing)

        self.assert_rejected(
            self.verify(), "Embedded SQL file mismatch.",
            f"Missing: Korat.Cloud.Clustering.Sql.{missing.name}.",
        )

    def test_unexpected_embedded_sql_resource(self):
        sql = self.sql[0]
        sql.unlink()

        self.assert_rejected(
            self.verify(), "Embedded SQL file mismatch.",
            f"Unexpected: Korat.Cloud.Clustering.Sql.{sql.name}.",
        )

    def test_missing_assembly(self):
        missing = self.assemblies / "Korat.Cloud.dll"
        missing.unlink()

        self.assert_rejected(self.verify(), "Unable to verify packaged schema:", missing.name)

    def test_wrong_assembly_identity(self):
        shutil.copy2(
            self.assemblies / "Korat.Cloud.dll",
            self.assemblies / "Korat.Persistence.dll",
        )

        self.assert_rejected(self.verify(), "Expected assembly identity 'Korat.Persistence'.")

    def test_no_arguments(self):
        self.assert_rejected(self.invoke(), "Usage:")


if __name__ == "__main__":
    unittest.main()
