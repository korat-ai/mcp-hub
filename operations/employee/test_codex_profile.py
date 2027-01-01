import contextlib
import io
import subprocess
import sys
import tomllib
import unittest
from unittest import mock

import codex_profile


ENDPOINT = "https://team.example.test/mcp"
CALLBACK = "http://127.0.0.1:45127/callback/UsePy6Zzu6rj"


def arguments(command="callback", *, endpoint=ENDPOINT, port="45127",
              version="0.144.5", client_id="public-example", callback=CALLBACK):
    args = [command, "--codex-version", version, "--endpoint", endpoint, "--port", port]
    if command == "profile":
        args += ["--client-id", client_id, "--registered-callback", callback]
    return args


class CodexProfileTests(unittest.TestCase):
    def invoke(self, args):
        stdout, stderr = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
            status = codex_profile.main(args)
        return status, stdout.getvalue(), stderr.getvalue()

    def assert_rejected(self, args):
        status, stdout, stderr = self.invoke(args)
        self.assertNotEqual(status, 0)
        self.assertEqual(stdout, "")
        self.assertTrue(stderr.startswith("error: "))
        self.assertNotIn("DO_NOT_ECHO", stderr)

    def test_callback_vectors(self):
        # Fixed vectors independently computed using OpenSSL SHA-256 and Base64.
        # Two include characters that distinguish Base64url from ordinary Base64.
        vectors = [
            (ENDPOINT, "UsePy6Zzu6rj"),
            ("https://team.example.test:8443/mcp", "y3XUk0nSzNGq"),
            ("https://127.0.0.1:8443/mcp", "la66eJJ12g76"),
            ("https://192.0.2.1/mcp", "Llh9XL1y_8QH"),
            ("https://example.test/mcp", "XL1-L-pOtgjd"),
            ("https://team.example.test:65535/mcp", "QkY7SZYauH5H"),
        ]
        for endpoint, suffix in vectors:
            with self.subTest(endpoint=endpoint):
                expected = f"http://127.0.0.1:45127/callback/{suffix}\n"
                self.assertEqual(self.invoke(arguments(endpoint=endpoint)), (0, expected, ""))

    def test_callback_port_boundaries(self):
        for port in ("1024", "65535"):
            with self.subTest(port=port):
                expected = f"http://127.0.0.1:{port}/callback/UsePy6Zzu6rj\n"
                self.assertEqual(self.invoke(arguments(port=port)), (0, expected, ""))
        for port in ("0", "1023", "65536", "045127", "+45127", "45127 ", "４５１２７", "DO_NOT_ECHO"):
            with self.subTest(port=port):
                self.assert_rejected(arguments(port=port))

    def test_profile_exact_output_and_toml(self):
        status, stdout, stderr = self.invoke(arguments("profile"))
        self.assertEqual(status, 0)
        self.assertEqual(stderr, "")
        self.assertEqual(stdout, (
            "mcp_oauth_callback_port = 45127\n\n"
            "[mcp_servers.work_catalog]\n"
            'url = "https://team.example.test/mcp"\n'
            'scopes = ["korat:mcp"]\n\n'
            "[mcp_servers.work_catalog.oauth]\n"
            'client_id = "public-example"\n'
        ))
        self.assertEqual(tomllib.loads(stdout), {
            "mcp_oauth_callback_port": 45127,
            "mcp_servers": {
                "work_catalog": {
                    "url": ENDPOINT,
                    "scopes": ["korat:mcp"],
                    "oauth": {"client_id": "public-example"},
                },
            },
        })

    def compare(self, snippet, **options):
        args = ["compare", *arguments("profile", **options)[1:]]
        return subprocess.run(
            [sys.executable, "-IB", codex_profile.__file__, *args],
            input=snippet, capture_output=True, timeout=10,
        )

    def test_compare_accepts_catalog_and_it_copies(self):
        # Literal catalog example, independent of the Python renderer.
        copy = (
            b"mcp_oauth_callback_port = 45127\n\n"
            b"[mcp_servers.work_catalog]\n"
            b'url = "https://team.example.test/mcp"\n'
            b'scopes = ["korat:mcp"]\n\n'
            b"[mcp_servers.work_catalog.oauth]\n"
            b'client_id = "public-example"'
        )
        for ending in (b"\n", b"\r\n"):
            for final in (b"", ending):
                result = self.compare(copy.replace(b"\n", ending) + final)
                self.assertEqual(result.returncode, 0)
                self.assertEqual(result.stdout.splitlines(), [b"Profile matches the supplied settings."])
                self.assertEqual(result.stderr, b"")
        rendered = self.invoke(arguments("profile", client_id="public-second"))[1].encode()
        self.assertEqual(self.compare(rendered, client_id="public-second").returncode, 0)

    def test_compare_rejects_a_different_or_incomplete_copy_without_echo(self):
        copy = self.invoke(arguments("profile"))[1].encode()
        for snippet in (
            copy.replace(b"\n", b"\r\n") + b"x",
            b"", copy[:-2], copy + b"\n", copy + copy, copy + b"# DO_NOT_ECHO",
            copy.replace(b"public-example", b"public-second"),
            copy.replace(b"45127", b"45128"),
            copy.replace(b"/mcp", b"/mcp/personal"),
            copy.replace(b"team.", b"test."),
            copy.replace(b'"korat:mcp"', b'"korat:mcp", "offline_access"'),
            copy.replace(b"client_id", b"client_Id"),
            copy.replace(b"\n", b"\r"), b"\xffDO_NOT_ECHO", b"x" * 4096,
        ):
            with self.subTest(size=len(snippet)):
                result = self.compare(snippet)
                self.assertEqual(result.returncode, 2)
                self.assertEqual(result.stdout, b"")
                self.assertEqual(result.stderr.splitlines(),
                                 [b"error: The copy does not match the supplied settings."])

    def test_compare_requires_the_registered_profile_options(self):
        copy = self.invoke(arguments("profile"))[1].encode()
        for changed in ({"callback": CALLBACK + "/DO_NOT_ECHO"},
                        {"version": "0.144.6"}, {"port": "45128"},
                        {"client_id": "invalid/DO_NOT_ECHO"}):
            result = self.compare(copy, **changed)
            expected = self.invoke(arguments("profile", **changed))
            self.assertEqual((result.returncode, result.stdout, result.stderr),
                             (2, b"", expected[2].encode()))
            self.assertNotIn(b"DO_NOT_ECHO", result.stderr)

    def test_compare_does_not_prompt_or_report_read_errors_verbatim(self):
        args = ["compare", *arguments("profile")[1:]]
        with mock.patch("sys.stdin") as stream:
            stream.isatty.return_value = True
            self.assert_rejected(args)
            stream.buffer.read.assert_not_called()
            stream.isatty.return_value = False
            stream.buffer.read.side_effect = OSError("DO_NOT_ECHO")
            self.assert_rejected(args)
            stream.buffer.read.assert_called_once()

    def test_registered_callback_must_match_exactly(self):
        for callback in (
            "http://127.0.0.1:45127/callback",
            "http://127.0.0.1:45127/callback/UsePy6Zzu6rj/",
            "http://127.0.0.1:45127/callback/UsePy6Zzu6rj?DO_NOT_ECHO",
            "http://127.0.0.1:45127/callback/usePy6Zzu6rj",
            "http://localhost:45127/callback/UsePy6Zzu6rj",
            "http://127.0.0.1:45128/callback/UsePy6Zzu6rj",
            "http://127.0.0.1:45127/callback/y3XUk0nSzNGq",
            CALLBACK + "\n",
        ):
            with self.subTest(callback=callback):
                self.assert_rejected(arguments("profile", callback=callback))
        self.assert_rejected(arguments("profile", endpoint="https://team.example.test:8443/mcp"))
        self.assert_rejected(arguments("profile", port="45128"))

    def test_invalid_endpoints(self):
        for endpoint in (
            "http://team.example.test/mcp",
            "HTTPS://team.example.test/mcp",
            "https://TEAM.example.test/mcp",
            "https://team.example.test/mcp/",
            "https://team.example.test/MCP",
            "https://team.example.test/mcp/personal",
            "https://team.example.test/personal/mcp",
            "https://team.example.test/../mcp",
            "https://team.example.test/%6dcp",
            "https://team.example.test/mcp?DO_NOT_ECHO",
            "https://team.example.test/mcp#DO_NOT_ECHO",
            "https://DO_NOT_ECHO@team.example.test/mcp",
            "https://team.example.test/mcp\n",
            "https://team.exa\tmple.test/mcp",
            "https://team.example.test\\mcp",
            "https://team.example.test.:8443/mcp",
            "https://team.example.test:443/mcp",
            "https://team.example.test:0443/mcp",
            "https://team.example.test:0/mcp",
            "https://team.example.test:65536/mcp",
            "https://team.example.test:/mcp",
            "https://team..test/mcp",
            "https://team_.test/mcp",
            "https://-team.test/mcp",
            "https://team-.test/mcp",
            "https://tëam.test/mcp",
            "https://xn--bcher-kva.test/mcp",
            "https://[::1]/mcp",
            "https://127.1/mcp",
            "https://127.0.0.01/mcp",
            "https://0177.0.0.1/mcp",
            "https://127.0.0.1./mcp",
            "https://127.0.0.256/mcp",
            "https://2130706433/mcp",
            "https://0x7f000001/mcp",
            "https://0x7f.0x1/mcp",
            "https://example.0x/mcp",
            "https://example.123/mcp",
        ):
            with self.subTest(endpoint=endpoint):
                self.assert_rejected(arguments(endpoint=endpoint))

    def test_endpoint_hostname_boundaries(self):
        label = "a" * 63
        host = ".".join([label, label, label, "a" * 61])
        for endpoint in (f"https://{host}/mcp", "https://a-b.example:1/mcp"):
            with self.subTest(endpoint=endpoint):
                status, stdout, stderr = self.invoke(arguments(endpoint=endpoint))
                self.assertEqual((status, stderr), (0, ""))
                self.assertTrue(stdout.startswith("http://127.0.0.1:45127/callback/"))
        for endpoint in (f"https://{host}a/mcp", f"https://{label}a.test/mcp"):
            with self.subTest(endpoint=endpoint):
                self.assert_rejected(arguments(endpoint=endpoint))

    def test_public_client_id_boundaries(self):
        for client_id in ("a", "A0._-", "A" * 100):
            with self.subTest(client_id=client_id):
                status, stdout, stderr = self.invoke(arguments("profile", client_id=client_id))
                self.assertEqual((status, stderr), (0, ""))
                self.assertEqual(tomllib.loads(stdout)["mcp_servers"]["work_catalog"]["oauth"],
                                 {"client_id": client_id})
        for client_id in ("", "a" * 101, "-id", 'id"', "id\\", "id\n", "id id", "ид", "id/DO_NOT_ECHO"):
            with self.subTest(client_id=client_id):
                self.assert_rejected(arguments("profile", client_id=client_id))

    def test_version_and_argument_contract(self):
        for version in ("0.144.4", "0.144.6", "v0.144.5", "0.144.5 ", "DO_NOT_ECHO"):
            for command in ("callback", "profile"):
                with self.subTest(version=version, command=command):
                    self.assert_rejected(arguments(command, version=version))

        callback_args = arguments()
        profile_args = arguments("profile")
        for args in (
            [],
            ["DO_NOT_ECHO"],
            callback_args[:-1],
            callback_args[:-2],
            callback_args[:-2] + ["--endpoint", ENDPOINT],
            callback_args + ["--port", "45127"],
            callback_args + ["--DO_NOT_ECHO", "DO_NOT_ECHO"],
            callback_args + ["--client-id", "DO_NOT_ECHO"],
            ["callback", "--codex-version", "0.144.5", "--endp", ENDPOINT, "--port", "45127"],
            ["callback", "--codex-version", "0.144.5", "--endpoint", ENDPOINT, "--port=45127"],
            profile_args[:-2],
            profile_args[:-2] + ["--client-id", "public-example"],
            profile_args + ["--client-id", "DO_NOT_ECHO"],
            profile_args + ["--client-secret", "DO_NOT_ECHO"],
            profile_args + ["--bearer-token", "DO_NOT_ECHO"],
            profile_args + ["--registered-callback", CALLBACK],
        ):
            with self.subTest(args=args):
                self.assert_rejected(args)
        reordered = ["callback", "--port", "45127", "--endpoint", ENDPOINT, "--codex-version", "0.144.5"]
        self.assertEqual(self.invoke(reordered), (0, CALLBACK + "\n", ""))


if __name__ == "__main__":
    unittest.main()
