"""Prepare a standalone Codex CLI 0.144.5 work profile offline.

Use the exact shared HTTPS /mcp URL, with lowercase ASCII DNS labels or
canonical IPv4. Internationalized labels, numeric DNS suffixes, IPv6,
explicit port 443 and other noncanonical forms are outside this contract.
Supply options as separate --name value pairs. The public client ID must
start with an ASCII alphanumeric character and contain at most 100 ASCII
alphanumeric, dot, underscore or hyphen characters. The supplied callback
is compared as text only; this utility cannot verify a live registration.
Use compare with the profile options and a standalone public copy on stdin.
"""

import base64
import hashlib
import ipaddress
import re
import sys


class InputError(ValueError):
    """An invalid input, with a fixed diagnostic that never echoes arguments."""


def shared_endpoint(value: str) -> str:
    match = re.fullmatch(r"https://([a-z0-9.-]+)(?::([1-9][0-9]{0,4}))?/mcp", value)
    if match is None:
        raise InputError("Expected a canonical shared HTTPS /mcp endpoint.")

    host, port = match.groups()
    if port is not None and (int(port) == 443 or int(port) > 65535):
        raise InputError("Invalid endpoint port.")

    try:
        ipaddress.IPv4Address(host)
    except ipaddress.AddressValueError:
        labels = host.split(".")
        # Special-scheme URL parsers can interpret numeric DNS suffixes as
        # IPv4, including shortened, octal and hexadecimal representations.
        if len(host) > 253 or re.fullmatch(r"(?:[0-9]+|0x[0-9a-f]*)", labels[-1]):
            raise InputError("Invalid or ambiguous endpoint hostname.") from None
        for label in labels:
            if label.startswith("xn--") or not re.fullmatch(
                r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", label
            ):
                raise InputError("Invalid or unsupported endpoint hostname.") from None

    return value


def callback_port(value: str) -> int:
    if not re.fullmatch(r"[1-9][0-9]{3,4}", value) or not 1024 <= int(value) <= 65535:
        raise InputError("Expected a canonical callback port from 1024 to 65535.")
    return int(value)


def callback_url(endpoint: str, port: int) -> str:
    digest = hashlib.sha256(endpoint.encode("ascii")).digest()[:9]
    suffix = base64.urlsafe_b64encode(digest).decode("ascii")
    return f"http://127.0.0.1:{port}/callback/{suffix}"


def render(argv: list[str]) -> str:
    if not argv or argv[0] not in {"callback", "profile"}:
        raise InputError("Expected the callback, profile or compare command.")

    command = argv[0]
    required = {"--codex-version", "--endpoint", "--port"}
    if command == "profile":
        required |= {"--client-id", "--registered-callback"}

    keys, values = argv[1::2], argv[2::2]
    if len(keys) != len(values) or len(keys) != len(required) or set(keys) != required:
        raise InputError("Supply each required option exactly once as --name value.")
    options = dict(zip(keys, values))

    if options["--codex-version"] != "0.144.5":
        raise InputError("Only Codex CLI version 0.144.5 is supported.")
    endpoint = shared_endpoint(options["--endpoint"])
    port = callback_port(options["--port"])
    callback = callback_url(endpoint, port)
    if command == "callback":
        return callback

    client_id = options["--client-id"]
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._-]{0,99}", client_id):
        raise InputError("Invalid public client ID.")
    if options["--registered-callback"] != callback:
        raise InputError("Registered callback must exactly match the expected callback.")

    return (
        f"mcp_oauth_callback_port = {port}\n\n"
        "[mcp_servers.work_catalog]\n"
        f'url = "{endpoint}"\n'
        'scopes = ["korat:mcp"]\n\n'
        "[mcp_servers.work_catalog.oauth]\n"
        f'client_id = "{client_id}"'
    )


def compare_copy(profile: str) -> str:
    if sys.stdin is None or sys.stdin.isatty():
        raise InputError("Pipe only the standalone public profile to standard input.")

    expected = profile.encode("ascii")
    # Allow a final line break and CRLF from a text editor. Read one byte
    # beyond the longest valid copy so an extra setting cannot go unnoticed.
    limit = len(expected) + expected.count(b"\n") + 2
    try:
        copy = sys.stdin.buffer.read(limit + 1)
    except OSError:
        raise InputError("Could not read the public profile.") from None
    if copy.replace(b"\r\n", b"\n") not in (expected, expected + b"\n"):
        raise InputError("The copy does not match the supplied settings.")
    return "Profile matches the supplied settings."


def main(argv: list[str]) -> int:
    try:
        if argv[:1] == ["compare"]:
            output = compare_copy(render(["profile", *argv[1:]]))
        else:
            output = render(argv)
    except InputError as error:
        print(f"error: {error}", file=sys.stderr)
        return 2
    print(output)
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
