import contextlib
import io
import tomllib
import unittest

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
