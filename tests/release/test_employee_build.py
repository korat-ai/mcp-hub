"""Exercise build diagnostics through a synthetic dotnet executable."""
import os
from pathlib import Path
import shlex
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest


PRIVATE = "/synthetic/private path/Worker.cs: error FA12345: internal message"
DRIVER = """
from pathlib import Path
import sys

import check_employee_versions as versions

try:
    versions.build(Path(sys.argv[1]), Path(sys.argv[2]))
except RuntimeError as failure:
    print(str(failure))
    sys.exit(1)
"""


class EmployeeBuildTests(unittest.TestCase):
    def check_build(self, role, stdout, stderr, exit_code, reason=""):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            fake = root / "dotnet"
            called = root / "called"
            stdout_file = root / "stdout"
            stderr_file = root / "stderr"
            stdout_file.write_text(stdout)
            stderr_file.write_text(stderr)
            fake.write_text(
                "#!/bin/sh\n"
                'if [ "$1" != build ]; then exit 99; fi\n'
                f"printf '%s' called > {shlex.quote(str(called))}\n"
                f"/bin/cat {shlex.quote(str(stdout_file))}\n"
                f"/bin/cat {shlex.quote(str(stderr_file))} >&2\n"
                f"exit {exit_code}\n"
            )
            fake.chmod(0o700)
            # A separate Python process captures both its own diagnostics
            # and any accidental output inherited directly by dotnet.
            result = subprocess.run(
                [sys.executable, "-B", "-c", DRIVER, str(root / "source"), str(root / role)],
                cwd=Path(__file__).resolve().parent,
                env={**os.environ, "PATH": str(root)},
                capture_output=True, text=True, timeout=15,
            )
            self.assertEqual(result.stderr, "")
            if exit_code:
                self.assertEqual(result.returncode, 1)
                self.assertEqual(
                    result.stdout,
                    f"Build {role} employee test worker failed (exit {exit_code}{reason})\n",
                )
            else:
                self.assertEqual(result.returncode, 0)
                self.assertEqual(result.stdout, "")
            self.assertEqual(called.read_text(), "called")

    def test_sanitizes_known_build_failures_on_both_streams_for_both_versions(self):
        diagnostics = (
            ("Permission denied", ", access denied"),
            ("UnauthorizedAccessException", ", access denied"),
            ("error CS1002: [private]", ", C# compiler error"),
            ("error NU1301: [private]", ", NuGet error"),
            ("error MSB3021: [private]", ", MSBuild error"),
            ("error NETSDK1045: [private]", ", .NET SDK error"),
        )
        for role in ("baseline", "candidate"):
            for marker, reason in diagnostics:
                for stream in ("stdout", "stderr"):
                    with self.subTest(role=role, marker=marker, stream=stream):
                        diagnostic = f"{PRIVATE}: {marker}\n"
                        other = f"{PRIVATE}\n"
                        stdout, stderr = (diagnostic, other) if stream == "stdout" else (other, diagnostic)
                        self.check_build(role, stdout, stderr, 7, reason)

    def test_large_private_output_reports_only_exit_code_and_known_reason(self):
        # Each stream exceeds the usual OS pipe buffer. Waiting without
        # draining the streams would block before reaching the exit.
        private_output = (PRIVATE + "\n") * 8192
        for role in ("baseline", "candidate"):
            with self.subTest(role=role):
                self.check_build(role, private_output, private_output, 7)
                self.check_build(
                    role, private_output, private_output + "Permission denied\n", 7, ", access denied",
                )

    def test_success_remains_quiet_even_when_output_contains_error_markers(self):
        for role in ("baseline", "candidate"):
            with self.subTest(role=role):
                self.check_build(
                    role,
                    f"{PRIVATE}: Permission denied; error CS1002: [private]\n",
                    f"{PRIVATE}: UnauthorizedAccessException\n",
                    0,
                )


if __name__ == "__main__":
    unittest.main()
