"""What stands around a hub in a real installation, on loopback: HTTPS, a sign-in provider, a remote MCP server."""

import base64
import http.client
import json
import secrets
import ssl
import subprocess
import threading
import time
from collections.abc import Iterator
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

EMAIL = "owner@example.test"
SUBJECT = "account-1"


def _b64(data: bytes) -> str:
    return base64.urlsafe_b64encode(data).rstrip(b"=").decode()


class Certificate:
    """For localhost. Programs trust it when SSL_CERT_FILE names it."""

    def __init__(self, directory: Path) -> None:
        self.key = directory / "localhost.key"
        self.file = directory / "localhost.crt"
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2",
             "-keyout", self.key, "-out", self.file, "-subj", "/CN=localhost",
             "-addext", "subjectAltName=DNS:localhost"],
            check=True, capture_output=True)


class HttpsServer:
    def __init__(self, certificate: Certificate, port: int = 0) -> None:
        self._server = ThreadingHTTPServer(("127.0.0.1", port), self._handler())
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.load_cert_chain(certificate.file, certificate.key)
        self._server.socket = context.wrap_socket(self._server.socket, server_side=True)
        self.address = f"https://localhost:{self._server.server_port}"
        threading.Thread(target=self._server.serve_forever, daemon=True).start()

    def close(self) -> None:
        self._server.shutdown()
        self._server.server_close()

    def answer(self, method: str, target: str, headers: http.client.HTTPMessage,
               body: bytes) -> tuple[int, list[tuple[str, str]], bytes | Iterator[bytes]]:
        """Status, headers and body. A body in parts goes out part by part, and ends with the connection."""
        raise NotImplementedError

    def _handler(self) -> type[BaseHTTPRequestHandler]:
        server = self

        class Handler(BaseHTTPRequestHandler):
            def _any(self) -> None:
                body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
                status, headers, answer = server.answer(self.command, self.path, self.headers, body)
                self.send_response_only(status)
                for name, value in headers:
                    self.send_header(name, value)
                if isinstance(answer, bytes):
                    self.send_header("Content-Length", str(len(answer)))
                    answer = iter([answer])
                self.end_headers()
                try:
                    for part in answer:
                        self.wfile.write(part)
                except (BrokenPipeError, ConnectionResetError, ssl.SSLEOFError):
                    pass  # the other end no longer listens, for example because the check has ended it

            do_GET = do_POST = do_DELETE = _any

            def log_message(self, *_: object) -> None:
                pass

        return Handler


class Proxy(HttpsServer):
    """Takes HTTPS for a hub, which itself listens on plain HTTP."""

    def __init__(self, certificate: Certificate, port: int) -> None:
        self._port = port
        super().__init__(certificate)

    def answer(self, method: str, target: str, headers: http.client.HTTPMessage,
               body: bytes) -> tuple[int, list[tuple[str, str]], bytes | Iterator[bytes]]:
        connection = http.client.HTTPConnection("127.0.0.1", self._port, timeout=60)
        try:
            connection.putrequest(method, target, skip_host=True, skip_accept_encoding=True)
            for name, value in headers.items():
                if name.lower() not in ("content-length", "transfer-encoding", "connection"):
                    connection.putheader(name, value)
            connection.putheader("X-Forwarded-Proto", "https")
            connection.putheader("X-Forwarded-For", "127.0.0.1")
            connection.putheader("Content-Length", str(len(body)))
            connection.endheaders(body)
            response = connection.getresponse()
        except BaseException:
            connection.close()
            raise

        def parts() -> Iterator[bytes]:
            try:
                while part := response.read1():
                    yield part
            finally:
                connection.close()
        kept = [(name, value) for name, value in response.getheaders()
                if name.lower() not in ("transfer-encoding", "connection")]
        return response.status, kept, parts()


class RemoteServer(HttpsServer):
    """An MCP server with one tool, which the owner adds to the hub by its address."""

    def __init__(self, certificate: Certificate) -> None:
        self.calls = 0
        # While this is not set, the calls of the tool wait.
        self.answers = threading.Event()
        self.answers.set()
        super().__init__(certificate, 8443)  # the hub calls no other port than this one and 443

    def close(self) -> None:
        self.answers.set()
        super().close()

    def answer(self, method: str, target: str, headers: http.client.HTTPMessage,
               body: bytes) -> tuple[int, list[tuple[str, str]], bytes]:
        if method != "POST":
            return 405, [], b""
        request = json.loads(body)
        if "id" not in request:
            return 202, [], b""
        match request["method"]:
            case "initialize":
                result = {"protocolVersion": request["params"]["protocolVersion"],
                          "capabilities": {"tools": {}}, "serverInfo": {"name": "remote", "version": "1"}}
            case "tools/list":
                result = {"tools": [{"name": "read_note", "inputSchema": {"type": "object"}}]}
            case "tools/call":
                self.calls += 1
                self.answers.wait()
                result = {"content": [{"type": "text", "text": f"note {request['params']['arguments']['id']}"}]}
            case _:
                result = {}
        answer = {"jsonrpc": "2.0", "id": request["id"], "result": result}
        return 200, [("Content-Type", "application/json")], json.dumps(answer).encode()


class Provider(HttpsServer):
    """OpenID Connect code flow for the browser and device flow for the CLI.

    It knows one account and approves everything at once.
    """

    def __init__(self, certificate: Certificate) -> None:
        self._key = certificate.key
        modulus = subprocess.run(
            ["openssl", "rsa", "-in", self._key, "-noout", "-modulus"],
            check=True, capture_output=True, text=True).stdout.strip().removeprefix("Modulus=")
        self._modulus = _b64(bytes.fromhex(modulus))
        self._codes: dict[str, dict[str, str]] = {}
        # What it says about the tokens for the CLI, and how long they really last.
        self.cli_token_seconds = 3600
        self.cli_token_expires = 3600
        self.is_down = False
        self.renewals = 0
        super().__init__(certificate)
        self.issuer = self.address + "/"

    def authorize(self, address: str) -> tuple[str, dict[str, str]]:
        """What the provider's page sends the browser back with: the callback and its form."""
        query = {name: values[0] for name, values in parse_qs(urlsplit(address).query).items()}
        code = secrets.token_urlsafe(16)
        self._codes[code] = {"nonce": query["nonce"], "client": query["client_id"]}
        return query["redirect_uri"], {"code": code, "state": query["state"]}

    def _token(self, claims: dict[str, object]) -> str:
        now = int(time.time())
        header = {"alg": "RS256", "kid": "1", "typ": "JWT"}
        body = {"iss": self.issuer, "sub": SUBJECT, "email": EMAIL, "email_verified": True,
                "iat": now, "nbf": now, "exp": now + 3600, "jti": secrets.token_urlsafe(8), **claims}
        text = f"{_b64(json.dumps(header).encode())}.{_b64(json.dumps(body).encode())}"
        signature = subprocess.run(
            ["openssl", "dgst", "-sha256", "-sign", self._key],
            input=text.encode(), check=True, capture_output=True).stdout
        return f"{text}.{_b64(signature)}"

    def answer(self, method: str, target: str, headers: http.client.HTTPMessage,
               body: bytes) -> tuple[int, list[tuple[str, str]], bytes]:
        form = {name: values[0] for name, values in parse_qs(body.decode()).items()}
        document = self._document(urlsplit(target).path, form)
        return 404 if document is None else 200, [("Content-Type", "application/json")], json.dumps(document).encode()

    def _document(self, path: str, form: dict[str, str]) -> dict[str, object] | None:
        match path:
            case "/.well-known/openid-configuration":
                return {
                    "issuer": self.issuer,
                    "authorization_endpoint": self.issuer + "authorize",
                    "token_endpoint": self.issuer + "token",
                    "device_authorization_endpoint": self.issuer + "device",
                    "jwks_uri": self.issuer + "keys",
                    "response_types_supported": ["code"],
                    "subject_types_supported": ["public"],
                    "id_token_signing_alg_values_supported": ["RS256"],
                }
            case "/keys":
                return {"keys": [{"kty": "RSA", "use": "sig", "alg": "RS256", "kid": "1",
                                  "n": self._modulus, "e": "AQAB"}]}
            case "/device":
                return {"device_code": secrets.token_urlsafe(16), "user_code": "TEST-CODE",
                        "verification_uri": self.issuer + "activate", "interval": 1, "expires_in": 60}
            case "/token" if form.get("grant_type") == "authorization_code":
                issued = self._codes.pop(form["code"])
                return {"token_type": "Bearer", "expires_in": 3600, "access_token": "unused",
                        "id_token": self._token({"aud": issued["client"], "nonce": issued["nonce"]})}
            case "/token" if self.is_down:
                return None
            case "/token":
                self.renewals += form["grant_type"] == "refresh_token"
                return {"token_type": "Bearer", "expires_in": self.cli_token_seconds,
                        "refresh_token": secrets.token_urlsafe(16),
                        "access_token": self._token({
                            "client_id": form["client_id"], "scope": "openid email",
                            "exp": int(time.time()) + self.cli_token_expires})}
        return None
