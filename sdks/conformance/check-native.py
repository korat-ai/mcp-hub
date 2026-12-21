"""Check the Go module and Rust crate with standalone, directly connected consumers."""

import argparse
import json
import os
from pathlib import Path
import shutil
import socket
import subprocess
import tarfile
import tempfile
import tomllib
import zipfile

HERE = Path(__file__).resolve().parent
EXAMPLES = HERE / "native"
GO_MODULE = "github.com/korat-ai/mcp-hub/sdks/go"
VERSION = "0.1.0"


def command(cwd, *args, env=None, capture=False):
    result = subprocess.run(
        args, check=True, cwd=cwd, env=env, text=True,
        stdout=subprocess.PIPE if capture else None,
    )
    return result.stdout.strip() if capture else None


def build_go(tmp, out):
    sdk = HERE.parent / "go"
    env = dict(os.environ, GOWORK="off", GOTOOLCHAIN="local")
    for path in (sdk, EXAMPLES / "consume.go"):
        unformatted = command(sdk, "gofmt", "-l", path, env=env, capture=True)
        assert not unformatted, unformatted
    for args in [
        ("mod", "download"), ("mod", "verify"), ("vet", "-mod=readonly", "./..."),
        ("test", "-mod=readonly", "-count=1", "-v", "-race", "./..."),
    ]:
        command(sdk, "go", *args, env=env)

    # A local Go module proxy allows a real versioned import without publishing.
    version = "v" + VERSION
    proxy = tmp / "proxy"
    versions = proxy / GO_MODULE / "@v"
    versions.mkdir(parents=True)
    module_file = sdk / "go.mod"
    assert module_file.read_text().splitlines()[0] == f"module {GO_MODULE}"
    shutil.copyfile(module_file, versions / f"{version}.mod")
    (versions / f"{version}.info").write_text(json.dumps({"Version": version}))
    archive = versions / f"{version}.zip"
    with zipfile.ZipFile(archive, "w") as z:
        for path in sorted(sdk.iterdir()):
            if path.name in {"go.mod", "go.sum", "README.md", "LICENSE"} or (
                path.suffix == ".go" and not path.name.endswith("_test.go")
            ):
                entry = zipfile.ZipInfo(f"{GO_MODULE}@{version}/{path.name}")
                z.writestr(entry, path.read_bytes(), compress_type=zipfile.ZIP_DEFLATED)
    shutil.copyfile(archive, out / f"publisher-go-{version}.zip")
    cache = Path(command(sdk, "go", "env", "GOMODCACHE", env=env, capture=True))
    # Only the unpublished local version has no public checksum entry.
    env.update(GOMODCACHE=str(tmp / "modcache"), GONOSUMDB=GO_MODULE,
               GOPROXY=f"{proxy.as_uri()},{(cache / 'cache/download').as_uri()}",
               GOFLAGS="-modcacherw")
    app = tmp / "go"
    app.mkdir()
    for path in [module_file, sdk / "go.sum", EXAMPLES / "consume.go"]:
        shutil.copy(path, app)
    command(app, "go", "mod", "edit", "-module=example.org/runbooks",
            f"-require={GO_MODULE}@{version}", env=env)
    command(app, "go", "mod", "download", f"{GO_MODULE}@{version}", env=env)
    resolved = json.loads(command(app, "go", "list", "-m", "-json", GO_MODULE, env=env, capture=True))
    assert resolved["Version"] == version and "Replace" not in resolved
    check_package(Path(resolved["Dir"]), tmp)
    command(app, "go", "mod", "verify", env=env)
    command(app, "go", "build", "-mod=readonly", "-o", "consumer", ".", env=env)
    return app / "consumer"


def build_rust(tmp, out):
    sdk = HERE.parent / "rust"
    env = dict(os.environ)
    target = Path(env.get("CARGO_TARGET_DIR", tmp / "target")).resolve()
    env["CARGO_TARGET_DIR"] = str(target)
    command(sdk, "cargo", "fetch", "--locked", env=env)
    env["CARGO_NET_OFFLINE"] = "true"
    command(sdk, "cargo", "fmt", "--check", env=env)
    command(sdk, "rustfmt", "--edition", "2024", "--check", EXAMPLES / "consume.rs", env=env)
    command(sdk, "cargo", "clippy", "--locked", "--all-targets", "--", "-D", "warnings", env=env)
    command(sdk, "cargo", "test", "--locked", env=env)
    command(sdk, "cargo", "package", "--locked", "--offline", env=env)
    stem = f"korat-publisher-{VERSION}"
    package = target / "package" / f"{stem}.crate"
    shutil.copy(package, out)
    app = tmp / "rust"
    app.mkdir()
    with tarfile.open(package) as crate:
        crate.extractall(app, filter="data")
    root = app / stem
    check_package(root, tmp)
    shutil.copy(root / "Cargo.lock", app)
    shutil.copy(EXAMPLES / "Cargo.toml.in", app / "Cargo.toml")
    shutil.copy(EXAMPLES / "consume.rs", app)
    # Add the example to the packaged lock, retaining the exact dependency set.
    command(app, "cargo", "metadata", "--format-version=1", "--offline", env=env, capture=True)

    def registry_packages(directory):
        lock = tomllib.loads((directory / "Cargo.lock").read_text())
        return {p["checksum"] for p in lock["package"] if "checksum" in p}

    assert registry_packages(app) == registry_packages(root) == registry_packages(sdk)
    command(app, "cargo", "build", "--locked", "--offline", env=env)
    return target / "debug/runbooks-example"


def check_package(directory, tmp):
    assert directory.resolve().is_relative_to(tmp.resolve())
    license_text = (HERE.parents[1] / "LICENSE").read_bytes().rstrip()
    assert (directory / "LICENSE").read_bytes().rstrip() == license_text
    assert (directory / "README.md").is_file()


def exchange(directory, publisher, client, fixture):
    directory.mkdir()
    (directory / "arguments.json").write_text(json.dumps(fixture["arguments"]))
    # Two anonymous endpoints. Neither program opens a listener or uses the Hub.
    left, right = socket.socketpair()
    with left, right:
        server = subprocess.Popen([publisher, "serve"], cwd=directory, stdin=left, stdout=left)
        left.close()
        try:
            subprocess.run([client], cwd=directory, stdin=right, stdout=right, check=True, timeout=25)
            right.close()
            if server.wait(timeout=10):
                raise RuntimeError("publisher did not close normally")
        finally:
            if server.poll() is None:
                server.kill()
                server.wait()

    observed = json.loads((directory / "observed.json").read_text())
    assert observed["version"] == "1" and observed["protocol"] == "2025-11-25"
    listing = observed["catalog"]
    assert listing["tools"] == [fixture["tool"]] and not listing.get("nextCursor"), listing
    for key, message in (("invalid", "Invalid tool arguments"), ("missing", "Tool call failed")):
        error = observed[key]
        assert set(error) == {"isError", "content"} and error["isError"] is True
        block, = error["content"]
        assert set(block) == {"type", "text"} and block["type"] == "text"
        assert block["text"] in (message, message + ".")
    reply = observed["reply"]
    assert not reply.get("isError") and reply["structuredContent"] == fixture["result"]
    block, = reply["content"]
    assert block["type"] == "text" and json.loads(block["text"]) == fixture["result"]
    print(directory.name, "matched runbooks-v1:", reply["structuredContent"]["title"], flush=True)
    return observed


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("language", choices=["go", "rust", "both"], default="both", nargs="?")
    parser.add_argument("--output", type=Path, help="New directory for the archives and observations")
    args = parser.parse_args()
    fixture = json.loads((HERE / "runbooks-v1.json").read_text())
    assert fixture["fixtureVersion"] == 1
    with tempfile.TemporaryDirectory() as scratch:
        tmp = Path(scratch)
        out = tmp / "artifacts"
        out.mkdir()
        programs = {
            name: build(tmp, out)
            for name, build in [("go", build_go), ("rust", build_rust)]
            if args.language in (name, "both")
        }
        for host, server in programs.items():
            for reader, client in programs.items():
                case = f"{host}-publisher-{reader}-client"
                result = exchange(tmp / case, server, client, fixture)
                (out / f"{case}.json").write_text(json.dumps(result, indent=2, sort_keys=True) + "\n")
        if args.output:
            shutil.copytree(out, args.output)


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run with assertions enabled")
    main()
