"""Runs an older CLI with the current hub and the current CLI with an older hub.

    python3 tests/versions/check_versions.py <older checkout> <current checkout>

Build apps/Korat.Cloud and apps/Korat.Cli in both checkouts first. Every hub is a real process
with a database of its own, HTTPS and a sign-in provider (surroundings.py) and home directories of
its own, all on loopback. Needs Docker for PostgreSQL, and openssl. All accounts and data are made up.

Prints which scenarios work and which are refused. Ends with 1 when one of them does not do that.
"""

import base64
import hashlib
import html
import http.client
import json
import os
import queue
import re
import secrets
import shutil
import signal
import socket
import ssl
import subprocess
import sys
import tempfile
import threading
import time
from collections.abc import Callable
from dataclasses import dataclass
from pathlib import Path
from urllib.parse import parse_qs, urlencode, urlsplit

from surroundings import EMAIL, Certificate, Provider, Proxy

HERE = Path(__file__).resolve().parent
WAIT = 60.0


class Failure(Exception):
    pass


def expect(condition: object, message: str) -> None:
    if not condition:
        raise Failure(message)


def wait_for[T](what: str, attempt: Callable[[], T | None], seconds: float = WAIT) -> T:
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if (result := attempt()) is not None:
            return result
        time.sleep(0.2)
    raise Failure(f"Waited {seconds:.0f} s for {what}.")


def free_port() -> int:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]


class Program:
    """A program that runs in the background and writes to a file."""

    def __init__(self, arguments: list[str], environment: dict[str, str], directory: Path, log: Path) -> None:
        self._log = log
        with log.open("wb") as output:
            self._process = subprocess.Popen(
                arguments, env=environment, cwd=directory, stdin=subprocess.DEVNULL,
                stdout=output, stderr=subprocess.STDOUT)

    @property
    def text(self) -> str:
        return self._log.read_text(encoding="utf-8", errors="replace")

    def says(self, pattern: str) -> re.Match[str]:
        def look() -> re.Match[str] | None:
            ended = self._process.poll() is not None
            found = re.search(pattern, self.text)
            expect(found or not ended, f"It ended before it said {pattern!r}:\n{self.text[-3000:]}")
            return found
        return wait_for(f"{pattern!r} in {self._log.name}", look)

    @property
    def id(self) -> int:
        return self._process.pid

    @property
    def exit_code(self) -> int | None:
        return self._process.poll()

    def pause(self) -> None:
        self._process.send_signal(signal.SIGSTOP)

    def resume(self) -> None:
        self._process.send_signal(signal.SIGCONT)

    def stop(self, seconds: float = 10) -> None:
        if self._process.poll() is None:
            self._process.terminate()
            try:
                self._process.wait(seconds)
            except subprocess.TimeoutExpired:
                self.kill()

    def kill(self) -> None:
        self._process.kill()
        self._process.wait()


RESULT, PROTOCOL_ERROR, TOOL_ERROR = "result", "protocol error", "tool error"


@dataclass(frozen=True)
class Answer:
    """What an app gets for a request. A tool that fails sends a result too, marked as an error."""
    kind: str
    text: str

    @staticmethod
    def read(message: dict[str, object]) -> "Answer":
        if error := message.get("error"):
            return Answer(PROTOCOL_ERROR, error["message"])
        result = message["result"]
        text = " ".join(part.get("text", "") for part in result.get("content", []))
        return Answer(TOOL_ERROR if result.get("isError") else RESULT, text)


class Connector:
    """`korat connect` as an app runs it. It stays open, and the app talks to it on stdin and stdout."""

    def __init__(self, arguments: list[str], environment: dict[str, str], directory: Path, log: Path) -> None:
        with log.open("wb") as output:
            self._process = subprocess.Popen(
                arguments, env=environment, cwd=directory, text=True,
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=output)
        self._lines: queue.Queue[str] = queue.Queue()
        self._id = 0
        threading.Thread(target=self._read, daemon=True).start()

    def __enter__(self) -> "Connector":
        try:
            opened = self.answer(self._ask("initialize", {
                "protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "checker", "version": "1"}}))
            expect(opened.kind == RESULT, f"The app could not open its session: {opened}")
            self._send({"method": "notifications/initialized"})
        except BaseException:
            self.close()
            raise
        return self

    def __exit__(self, *_: object) -> None:
        self.close()

    def close(self) -> None:
        self._process.kill()
        self._process.wait()

    def _read(self) -> None:
        for line in self._process.stdout:
            self._lines.put(line)
        self._lines.put("")

    def _send(self, message: dict[str, object]) -> None:
        self._process.stdin.write(json.dumps({"jsonrpc": "2.0", **message}) + "\n")
        self._process.stdin.flush()

    def _ask(self, method: str, parameters: dict[str, object]) -> int:
        self._id += 1
        self._send({"id": self._id, "method": method, "params": parameters})
        return self._id

    def answer(self, request: int, seconds: float = WAIT) -> Answer:
        try:
            line = self._lines.get(timeout=seconds)
        except queue.Empty:
            raise Failure(f"The app got no answer within {seconds:.0f} s.") from None
        expect(line, "The connector ended without an answer.")
        message = json.loads(line)
        expect(message.get("id") == request, f"The app got something else than the answer to {request}: {line}")
        return Answer.read(message)

    def ask_for_note(self, **more: object) -> int:
        return self._ask("tools/call", {"name": "read_note", "arguments": {"id": "7", **more}})

    def read_note(self, seconds: float = WAIT) -> Answer:
        return self.answer(self.ask_for_note(), seconds)

    def pause(self) -> None:
        self._process.send_signal(signal.SIGSTOP)

    def resume(self) -> None:
        self._process.send_signal(signal.SIGCONT)


class Browser:
    """The owner's browser."""

    def __init__(self, hub: str, certificate: Certificate) -> None:
        self.hub = hub
        self._trust = ssl.create_default_context(cafile=str(certificate.file))
        self._cookies: dict[str, str] = {}

    def open(self, method: str, address: str, body: bytes | None = None,
             headers: dict[str, str] | None = None) -> http.client.HTTPResponse:
        """Returns with the start of the answer. The rest can still be on its way."""
        target = urlsplit(address if "://" in address else self.hub + address)
        host, port = target.hostname or "", target.port
        connection = (http.client.HTTPSConnection(host, port, timeout=WAIT, context=self._trust)
                      if target.scheme == "https" else http.client.HTTPConnection(host, port, timeout=WAIT))
        cookies = "; ".join(f"{name}={value}" for name, value in self._cookies.items())
        connection.request(method, target.path + (f"?{target.query}" if target.query else ""), body,
                           {"Cookie": cookies, **(headers or {})})
        response = connection.getresponse()
        for cookie in response.headers.get_all("Set-Cookie") or []:
            name, _, value = cookie.partition(";")[0].partition("=")
            self._cookies[name] = value
        return response

    def send(self, method: str, address: str, body: bytes | None = None,
             headers: dict[str, str] | None = None) -> tuple[int, http.client.HTTPMessage, str]:
        with self.open(method, address, body, headers) as response:
            return response.status, response.headers, response.read().decode("utf-8", "replace")

    def submit(self, address: str, fields: list[tuple[str, str]]) -> tuple[int, http.client.HTTPMessage, str]:
        return self.send("POST", address, urlencode(fields).encode(),
                         {"Content-Type": "application/x-www-form-urlencoded"})

    def sign_in(self, provider: Provider) -> None:
        status, headers, text = self.send("GET", "/signin/korat")
        expect(status == 302, f"The hub did not send the browser to the provider: {status} {text[:500]}")
        callback, form = provider.authorize(headers["Location"])
        status, headers, text = self.submit(callback, list(form.items()))
        for _ in range(3):
            if status != 302 or "/app/" in headers["Location"]:
                break
            status, headers, text = self.send("GET", headers["Location"])
        expect("__Host-korat_session" in self._cookies, f"The browser is not signed in: {status} {headers} {text[:500]}")

    def get(self, path: str) -> object:
        status, _, text = self.send("GET", path)
        expect(status == 200, f"GET {path}: {status} {text[:500]}")
        return json.loads(text)

    def allow_app(self, address: str) -> str:
        """Agrees on the consent page and returns the address that the hub sends the browser to."""
        status, _, page = self.send("GET", address)
        expect(status == 200, f"No consent page: {status} {page[:500]}")
        fields = [(html.unescape(name), html.unescape(value)) for name, value in
                  re.findall(r'<input type="hidden" name="([^"]+)" value="([^"]*)" />', page)]
        if space := re.search(r'name="korat_space"[^>]*value="([^"]+)"|<option value="([^"]+)"', page):
            fields.append(("korat_space", html.unescape(space[1] or space[2])))
        status, headers, text = self.submit("/connect/authorize", [*fields, ("submit", "allow")])
        expect(status in (302, 303), f"The hub did not accept the consent: {status} {text[:500]}")
        return headers["Location"]

    def _change(self, path: str, body: bytes = b"") -> None:
        self.send("GET", "/app/access")  # any page of the console hands out the token that a change needs
        status, _, text = self.send("POST", path, body, {
            "X-XSRF-TOKEN": self._cookies["__Host-XSRF-TOKEN"], "Content-Type": "application/json"})
        expect(status in (200, 204), f"POST {path}: {status} {text[:500]}")

    def approve_pending(self, server: str) -> bool:
        """Approves a request for the server, if there is one."""
        requests = [item for item in self.get("/api/access-requests") if server in json.dumps(item)]
        for request in requests:
            self._change(f"/api/access-requests/{request['id']['value']}/approve")
        return bool(requests)

    def approvals(self) -> list[str]:
        return [grant["id"] for grant in self.get("/api/grants") if grant["status"] == "Active"]

    def withdraw(self, approval: str) -> None:
        self._change(f"/api/grants/{approval}/revoke")

    def add_remote_server(self, name: str, address: str) -> None:
        self._change("/api/mcp-servers", json.dumps(
            {"displayName": name, "remoteUrl": address, "authMode": "none"}).encode())


class App:
    """An MCP client that uses the hub's own endpoint, so its sessions end in the hub."""

    def __init__(self, owner: Browser) -> None:
        self._owner = owner
        self._id = 0
        hub = owner.hub
        resource = json.loads(owner.send("GET", "/.well-known/oauth-protected-resource/mcp")[2])["resource"]
        redirect = "http://127.0.0.1:45123/callback"
        _, _, text = owner.send("POST", "/connect/register", json.dumps({
            "client_name": "version-check", "redirect_uris": [redirect], "token_endpoint_auth_method": "none",
            "grant_types": ["authorization_code", "refresh_token"], "response_types": ["code"],
        }).encode(), {"Content-Type": "application/json"})
        client = json.loads(text)["client_id"]
        verifier = secrets.token_hex(32)
        challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b"=").decode()
        location = owner.allow_app(f"{hub}/connect/authorize?" + urlencode({
            "response_type": "code", "client_id": client, "redirect_uri": redirect, "scope": "korat:mcp",
            "resource": resource, "code_challenge": challenge, "code_challenge_method": "S256", "state": "s"}))
        code = parse_qs(urlsplit(location).query)["code"][0]
        _, _, text = owner.submit("/connect/token", [
            ("grant_type", "authorization_code"), ("code", code), ("code_verifier", verifier),
            ("redirect_uri", redirect), ("client_id", client), ("resource", resource)])
        self._headers = {
            "Authorization": f"Bearer {json.loads(text)['access_token']}", "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream", "MCP-Protocol-Version": "2025-06-18"}
        self.start_session()

    def start_session(self) -> None:
        """An app does this again when the hub no longer knows its session."""
        self._headers.pop("Mcp-Session-Id", None)
        self._call("initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                  "clientInfo": {"name": "version-check", "version": "1"}})
        self._send({"jsonrpc": "2.0", "method": "notifications/initialized"})

    def _send(self, message: dict[str, object]) -> str:
        status, headers, text = self._owner.send("POST", "/mcp", json.dumps(message).encode(), self._headers)
        expect(status in (200, 202), f"{message['method']}: {status} {text[:500]}")
        if session := headers["Mcp-Session-Id"]:
            self._headers["Mcp-Session-Id"] = session
        return text

    def _call(self, method: str, parameters: dict[str, object]) -> dict[str, object]:
        self._id += 1
        text = self._send({"jsonrpc": "2.0", "id": self._id, "method": method, "params": parameters})
        if text.startswith(("event:", "data:")):
            text = next(line[5:] for line in text.splitlines() if line.startswith("data:"))
        return json.loads(text)

    def tools(self) -> list[str]:
        return [tool["name"] for tool in self._call("tools/list", {})["result"]["tools"]]

    def use(self, tool: str, arguments: dict[str, object]) -> Answer:
        return Answer.read(self._call("tools/call", {"name": tool, "arguments": arguments}))

    def ask_and_use(self, server: str) -> Answer:
        """Asks for access, the owner agrees, and it calls the tool."""
        ask, tool = f"request-access__{server}", f"{server}__read_note"
        wait_for(f"'{server}' in the app", lambda: ask in self.tools() or None)
        self.use(ask, {})
        wait_for(f"a request for '{server}'", lambda: self._owner.approve_pending(server) or None)
        wait_for(f"the tool of '{server}' in the app", lambda: tool in self.tools() or None)
        return self.use(tool, {"id": "7"})

    def open_events(self) -> http.client.HTTPResponse:
        """The stream on which the hub announces changes. An app keeps it open all the time."""
        response = self._owner.open("GET", "/mcp", headers=self._headers)
        expect(response.status == 200, f"No stream of events: {response.status}")
        return response


class Database:
    def __init__(self) -> None:
        self._container = subprocess.run(
            ["docker", "run", "--rm", "--detach", "--publish", "127.0.0.1::5432", "--env", "POSTGRES_PASSWORD=test",
             "postgres:16-alpine", "-c", "fsync=off"], check=True, capture_output=True, text=True).stdout.strip()
        try:
            port = subprocess.run(["docker", "port", self._container, "5432"],
                                  check=True, capture_output=True, text=True).stdout.strip().rsplit(":", 1)[1]
            self._server = f"Host=127.0.0.1;Port={port};Username=postgres;Password=test"
            # The image starts the server a first time to set it up, on its Unix socket only.
            wait_for("PostgreSQL", lambda: self._psql("select 1").returncode == 0 or None)
        except BaseException:
            self.close()
            raise

    def _psql(self, command: str) -> subprocess.CompletedProcess[bytes]:
        return subprocess.run(["docker", "exec", self._container, "psql", "-h", "127.0.0.1", "-U", "postgres",
                               "-c", command], capture_output=True)

    def create(self, name: str) -> str:
        expect(self._psql(f"create database {name}").returncode == 0, f"No database {name}.")
        return f"{self._server};Database={name}"

    def close(self) -> None:
        subprocess.run(["docker", "rm", "--force", self._container], capture_output=True)


def built(checkout: Path, app: str) -> Path:
    found = list((checkout / "apps" / app / "bin").glob(f"*/net*/{app}.dll"))
    expect(found, f"Build apps/{app} in {checkout} first.")
    return max(found, key=lambda path: path.stat().st_mtime)


class Computer:
    """A home directory with one version of the CLI."""

    def __init__(self, name: str, checkout: Path, stage: "Stage") -> None:
        self._dll = built(checkout, "Korat.Cli")
        self._stage = stage
        self._name = name
        self.home = stage.directory / name
        self.home.mkdir()
        self._environment = {
            **{key: value for key, value in os.environ.items() if not key.startswith("KORAT_")},
            "HOME": str(self.home), "XDG_CONFIG_HOME": str(self.home / ".config"),
            "KORAT_CONFIG": str(self.home / "config.json"), "KORAT_TELEMETRY": "0",
            "SSL_CERT_FILE": str(stage.certificate.file), "NO_PROXY": "127.0.0.1,localhost"}
        self._runs = 0

    def _log(self, command: str) -> Path:
        self._runs += 1
        return self._stage.directory / f"{self._name}-{self._runs}-{command}.log"

    def start(self, *arguments: str) -> Program:
        program = Program(["dotnet", str(self._dll), *arguments], self._environment, self.home, self._log(arguments[0]))
        self._stage.programs.append(program)
        return program

    def run(self, *arguments: str) -> str:
        program = self.start(*arguments)
        code = wait_for(f"the end of `korat {arguments[0]}`", lambda: program.exit_code)
        expect(code == 0, f"`korat {' '.join(arguments)}` ended with {code}:\n{program.text}")
        return program.text

    def sign_in(self, gateway: str | None = None) -> None:
        self.run("login", "--cloud", self._stage.hub, "--grpc", gateway or self._stage.gateway,
                 "--issuer", self._stage.provider.issuer, "--no-browser")

    def add(self, server: str, *options: str) -> None:
        command = f'"{sys.executable}" "{HERE / "notes_server.py"}" "{self._events(server)}"'
        self.run("mcp", "add", server, "--command", command, *options)

    def publish(self, *servers: str) -> Program:
        program = self.start("up")
        for server in servers:
            program.says(f"published: '{server}'")
        return program

    def connect(self, server: str) -> Connector:
        return Connector(["dotnet", str(self._dll), "connect", server, "--agent", "checker"],
                         self._environment, self.home, self._log("connect"))

    def call_encrypted(self, server: str) -> Answer:
        with self.connect(server) as connector:
            return connector.read_note()

    @property
    def profile(self) -> str:
        """What `korat connect` keeps for the app: its sign-in and the keys that it trusts."""
        return self._profile.read_text(encoding="utf-8")

    @property
    def app_token(self) -> str:
        return json.loads(self.profile)["AccessToken"]

    @app_token.setter
    def app_token(self, token: str) -> None:
        saved = json.loads(self.profile)
        self._profile.write_text(json.dumps(saved | {"AccessToken": token}), encoding="utf-8")

    @property
    def _profile(self) -> Path:
        return self.home / ".korat" / "apps" / "checker.json"

    def _events(self, server: str) -> Path:
        return self.home / f"{server}.txt"

    def events(self, server: str) -> list[str]:
        """Every start of the server and every call of its tool, in order."""
        file = self._events(server)
        return file.read_text(encoding="utf-8").splitlines() if file.exists() else []


class Stage:
    """A hub of one version, with its database, provider and owner."""

    def __init__(self, checkout: Path, database: Database, directory: Path) -> None:
        self.directory = directory
        self.directory.mkdir()
        self.programs: list[Program] = []
        port, grpc = free_port(), free_port()
        self.certificate = Certificate(self.directory)
        self.provider = Provider(self.certificate)
        self._proxy = Proxy(self.certificate, port)
        self.hub, self.gateway = self._proxy.address, f"http://localhost:{grpc}"
        self._app = checkout / "apps" / "Korat.Cloud"
        self._dll = built(checkout, "Korat.Cloud")
        self._environment = {
            **{key: value for key, value in os.environ.items() if not key.startswith("KORAT_")},
            "ASPNETCORE_ENVIRONMENT": "Development", "ASPNETCORE_URLS": f"http://127.0.0.1:{port}",
            "Korat__Cloud__GrpcPort": str(grpc), "ConnectionStrings__Korat": database.create(directory.name),
            "Bootstrap__AdminEmail": EMAIL, "SSL_CERT_FILE": str(self.certificate.file),
            "Sso__Issuer": self.provider.issuer, "Sso__AllowedClients__0": "korat-cli",
            "Sso__ClientId": "hub", "Sso__ClientSecret": "test",
            "Korat__Cloud__TrustForwardedIp": "true", "Korat__Cloud__TrustedProxies__0": "127.0.0.1",
            "Korat__Inference__Outbound__AllowPrivateNetworks": "true",  # for a remote server on loopback
            "NO_PROXY": "127.0.0.1,localhost"}
        try:
            self.start_hub()
            self.owner = Browser(self.hub, self.certificate)
            self.owner.sign_in(self.provider)
        except BaseException:
            self.close()
            raise

    def start_hub(self) -> None:
        """Starts the hub. After it has ended, starts it again with the same address and database."""
        self.running = Program(["dotnet", str(self._dll)], self._environment, self._app,
                               self.directory / f"hub-{len(self.programs)}.log")
        self.programs.append(self.running)
        self.running.says("Application started")

    def __enter__(self) -> "Stage":
        return self

    def __exit__(self, *_: object) -> None:
        self.close()

    def close(self) -> None:
        for program in reversed(self.programs):
            program.stop()
        self._proxy.close()
        self.provider.close()


# ── What a person does ────────────────────────────────────────────────────────

def use_without_encryption(owner: Browser, server: str) -> Answer:
    return App(owner).ask_and_use(server)


def set_up_encryption(stage: Stage, app: Computer, server: str) -> tuple[int, str]:
    """`korat connect --setup`, with the owner agreeing to everything that it asks for."""
    program = app.start("connect", server, "--agent", "checker", "--setup", "--no-browser",
                        "--cloud", stage.hub, "--grpc", stage.gateway)
    consent = program.says(r"https://localhost:\d+/connect/authorize\S+")[0]
    stage.owner.send("GET", stage.owner.allow_app(consent))

    def ended() -> int | None:
        stage.owner.approve_pending(server)
        return program.exit_code
    return wait_for("the end of the setup", ended), program.text


THE_NOTE = Answer(RESULT, "note 7")


def expect_call(answer: Answer) -> None:
    expect(answer == THE_NOTE, f"The app got {answer}.")


# ── Checks ────────────────────────────────────────────────────────────────────

WORKS, REFUSED = "works", "refused"


class Report:
    def __init__(self) -> None:
        self.failed = 0

    def check(self, expected: str, what: str, attempt: Callable[[], object]) -> None:
        started = time.monotonic()
        try:
            attempt()
            outcome = expected
        except Exception as error:  # report every check, also after one that broke the script
            self.failed += 1
            outcome = f"FAILED, expected: {expected}"
            print(f"{type(error).__name__}: {error}", file=sys.stderr)
        print(f"  {outcome:<9} {what} ({time.monotonic() - started:.0f} s)", flush=True)


def with_current_hub(stage: Stage, older: Path, current: Path, report: Report) -> None:
    publisher = Computer("older-publisher", older, stage)
    app = Computer("app", current, stage)

    print("Older CLI, current hub", flush=True)

    def ordinary() -> None:
        publisher.sign_in()
        publisher.add("notes")
        publisher.publish("notes")
        expect_call(use_without_encryption(stage.owner, "notes"))
    report.check(WORKS, "sign in, publish a server, approve it and call its tool", ordinary)

    def encrypted() -> None:
        before = publisher.events("notes")
        code, text = set_up_encryption(stage, app, "notes")
        expect(code == 1 and "did not say who it is. Upgrade korat there." in text, f"The setup ended with {code}:\n{text}")
        expect(publisher.events("notes") == before, "The refused session reached the server.")
    report.check(REFUSED, "an app that requires encryption: it says to upgrade the older CLI", encrypted)

    print("Current CLI, current hub, to see that the same steps can succeed", flush=True)
    current_publisher = Computer("current-publisher", current, stage)
    another_app = Computer("another-app", current, stage)

    def encrypted_call() -> None:
        current_publisher.sign_in()
        current_publisher.add("diary", "--encrypted-only")
        current_publisher.publish("diary")
        code, text = set_up_encryption(stage, another_app, "diary")
        expect(code == 0, f"The setup ended with {code}:\n{text}")
        expect_call(another_app.call_encrypted("diary"))
    report.check(WORKS, "an app that requires encryption calls the tool", encrypted_call)

    def renewed() -> None:
        renewing = Computer("renewing-publisher", current, stage)
        stage.provider.cli_token_seconds = 30
        renewing.sign_in()
        renewing.add("recipes")
        program = renewing.publish("recipes")
        # The first check comes with the connection, the next ones every 30 seconds.
        before = stage.provider.renewals
        wait_for("a renewal while the publisher is connected", lambda: stage.provider.renewals > before or None)
        stage.provider.cli_token_seconds = 3600
        expect_call(use_without_encryption(stage.owner, "recipes"))
        expect("Could not renew" not in program.text, f"The hub did not take the new sign-in:\n{program.text}")
        expect(program.text.count(" online -> ") == 1, f"The publisher connected again:\n{program.text}")
    report.check(WORKS, "a publisher renews its sign-in and stays connected", renewed)

    def ended() -> None:
        late = Computer("late-publisher", current, stage)
        stage.provider.cli_token_seconds = stage.provider.cli_token_expires = 5
        late.sign_in()
        late.add("letters")
        program = late.publish("letters")
        stage.provider.is_down = True
        # The hub allows 30 seconds for clocks that differ.
        wait_for("the hub to end the connection", lambda: "Disconnected" in program.text or None, 60)
        wait_for("another attempt", lambda: "The gateway refused this runtime" in program.text or None)
        stage.provider.cli_token_seconds = stage.provider.cli_token_expires = 3600
        stage.provider.is_down = False
        wait_for("a new connection", lambda: program.text.count(" online -> ") == 2 or None, 60)
    report.check(WORKS, "a publisher whose sign-in expired is disconnected, and returns with a new one", ended)

    def expired() -> None:
        # The hub turns down this token with the words of an older hub. They must not stop the app.
        another_app.app_token = "expired"
        expect_call(another_app.call_encrypted("diary"))
        expect(another_app.app_token != "expired", "The sign-in was not renewed.")
    report.check(WORKS, "the same app renews a sign-in that the hub no longer accepts", expired)


def with_older_hub(stage: Stage, current: Path, report: Report) -> None:
    publisher = Computer("current-publisher", current, stage)
    app = Computer("app", current, stage)

    print("Current CLI, older hub", flush=True)
    running: list[Program] = []

    def ordinary() -> None:
        # The older hub cannot take a new sign-in over an open connection. That must not disturb it.
        stage.provider.cli_token_seconds = 30
        publisher.sign_in()
        publisher.add("notes")
        publisher.add("diary", "--encrypted-only")
        running.append(publisher.publish("notes", "diary"))
        stage.provider.cli_token_seconds = 3600
        expect_call(use_without_encryption(stage.owner, "notes"))
        expect("Could not renew" not in running[0].text, running[0].text)
    report.check(WORKS, "sign in, publish a server, approve it and call its tool", ordinary)

    def encrypted() -> None:
        before = publisher.events("notes")
        code, text = set_up_encryption(stage, app, "notes")
        expect(code == 1 and "check its version and upgrade it" in text, f"The setup ended with {code}:\n{text}")
        expect(publisher.events("notes") == before, "The refused session reached the server.")
    report.check(REFUSED, "an app that requires encryption: it says to check the version of the hub", encrypted)

    def in_the_open() -> None:
        owner_app = App(stage.owner)
        owner_app.use("request-access__diary", {})
        wait_for("a request for 'diary'", lambda: stage.owner.approve_pending("diary") or None)
        # The older hub does not know the declaration and tries. The reason is only in the output of
        # the publisher: the app gets no error and just never sees the tool.
        def tried() -> bool | None:
            owner_app.tools()
            return "'diary' accepts only encrypted sessions" in running[0].text or None
        wait_for("the refusal by the publisher", tried)
        expect("diary__read_note" not in owner_app.tools(), "The tool is offered without encryption.")
        expect(not publisher.events("diary"), "The refused session reached the server.")
    report.check(REFUSED, "an app without encryption, for a server that accepts only encrypted sessions: "
                          "the publisher says why, the app does not see the tool", in_the_open)


def run(checks: Callable[[Database, Path, Report], None]) -> int:
    """Gives the checks a database and a directory. Returns the exit code."""
    report = Report()
    directory = Path(tempfile.mkdtemp(prefix="korat-versions-"))
    database = Database()
    try:
        checks(database, directory, report)
    finally:
        database.close()
    if report.failed:
        for log in sorted(directory.glob("*/*.log")):
            print(f"\n--- the end of {log}\n{log.read_text(encoding='utf-8', errors='replace')[-2000:]}", file=sys.stderr)
        print(f"\n{report.failed} failed.", file=sys.stderr)
        return 1
    shutil.rmtree(directory)
    return 0


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__, file=sys.stderr)
        return 2
    older, current = (Path(argument).resolve() for argument in sys.argv[1:])

    def checks(database: Database, directory: Path, report: Report) -> None:
        # One hub at a time: every hub takes the same two ports for its cluster.
        with Stage(current, database, directory / "current_hub") as stage:
            with_current_hub(stage, older, current, report)
        with Stage(older, database, directory / "older_hub") as stage:
            with_older_hub(stage, current, report)
    return run(checks)


if __name__ == "__main__":
    sys.exit(main())
