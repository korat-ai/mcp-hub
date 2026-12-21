"""Send synthetic observations from isolated .NET processes through real OTLP and Prometheus."""

import argparse
import contextlib
import json
import os
from pathlib import Path
import signal
import socket
import subprocess
import sys
import tempfile
import time
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
CONFIG = ROOT / "operations/telemetry"
PROJECT = ROOT / "tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj"
TEST = "Korat.Auth.Tests.Telemetry.DeliveryReporter.ExportToLocalCollector"
sys.path.insert(0, str(HERE))
from samples import verify


def local_ports(count):
    with contextlib.ExitStack() as stack:
        sockets = [stack.enter_context(socket.socket()) for _ in range(count)]
        for sock in sockets:
            sock.bind(("127.0.0.1", 0))
        return [sock.getsockname()[1] for sock in sockets]


def render(tmp, name, settings):
    data = (CONFIG / name).read_text()
    for original, replacement in settings.items():
        assert data.count(original) == 1, f"{name}: expected a single {original}"
        data = data.replace(original, replacement)
    path = tmp / name
    path.write_text(data)
    return path


def child_env():
    allowed = ("PATH", "HOME", "TMPDIR", "LANG", "DOTNET_ROOT", "DOTNET_CLI_HOME",
               "DOTNET_PROCESSOR_COUNT", "NUGET_PACKAGES", "DOTNET_GENERATE_ASPNET_CERTIFICATE")
    return {**{k: os.environ[k] for k in allowed if k in os.environ},
            "NO_PROXY": "localhost,127.0.0.1", "DOTNET_NOLOGO": "1",
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE": "true"}


@contextlib.contextmanager
def process(tmp, name, command, **settings):
    log = tmp / (name + ".log")
    with log.open("wb") as stream:
        child = subprocess.Popen(command, cwd=ROOT, stdin=subprocess.DEVNULL, stdout=stream,
                                 stderr=subprocess.STDOUT, env={**child_env(), **settings},
                                 start_new_session=True)
        try:
            yield child
        finally:
            if child.poll() is None:
                os.killpg(child.pid, signal.SIGTERM)
                try:
                    child.wait(timeout=8)
                except subprocess.TimeoutExpired:
                    os.killpg(child.pid, signal.SIGKILL)
                    child.wait(timeout=5)
            if child.returncode > 0:
                print(name, "failed:", log.read_text(errors="replace")[-1800:], file=sys.stderr)


def wait_until(reason, children, check, timeout=45):
    deadline = time.monotonic() + timeout
    error = None
    while time.monotonic() < deadline:
        for name, child in children.items():
            if child.poll() is not None and (name in ("collector", "prometheus") or child.returncode):
                raise RuntimeError(f"{name} exited with {child.returncode} while waiting for {reason}")
        try:
            if check():
                return
        except OSError as exc:
            error = exc
        time.sleep(0.2)
    raise TimeoutError(reason) from error


def run(tmp, binaries):
    grpc, scrape, web = local_ports(3)
    collector = render(tmp, "collector.yaml", {"127.0.0.1:4317": f"127.0.0.1:{grpc}",
                                              "127.0.0.1:9464": f"127.0.0.1:{scrape}"})
    prometheus = render(tmp, "prometheus.yml", {"127.0.0.1:9464": f"127.0.0.1:{scrape}",
                                               "scrape_interval: 15s": "scrape_interval: 1s",
                                               "scrape_timeout: 10s": "scrape_timeout: 800ms"})
    subprocess.run([binaries / "promtool", "check", "config", prometheus], check=True, env=child_env())
    client = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def query(expr, at=None):
        params = {"query": expr}
        if at is not None:
            params["time"] = at
        url = f"http://127.0.0.1:{web}/api/v1/query?" + urllib.parse.urlencode(params)
        with client.open(url, timeout=3) as response:
            result = json.load(response)
        assert result["status"] == "success" and result["data"]["resultType"] == "vector", expr
        assert not result.get("warnings"), f"Prometheus warning for {expr}"
        return result["data"]["result"]

    with contextlib.ExitStack() as stack:
        children = {}

        def start(name, command, **env):
            children[name] = stack.enter_context(process(tmp, name, command, **env))

        start("collector", [binaries / "otelcol", "--config", collector])
        start("prometheus", [binaries / "prometheus", f"--config.file={prometheus}",
                             f"--web.listen-address=127.0.0.1:{web}", f"--storage.tsdb.path={tmp / 'data'}"])
        up = 'up{job="korat-hub"}'
        wait_until("first successful scrape", children,
                   lambda: [row["value"][1] for row in query(up)] == ["1"])

        roles = ("a", "b", "off")
        for role in roles:
            folder = tmp / role
            folder.mkdir()
            start(role, ["dotnet", "test", PROJECT, "--no-build", "--no-restore",
                         "--filter", "FullyQualifiedName=" + TEST, "--logger", "trx;LogFileName=report.trx",
                         "--results-directory", tmp / ("results-" + role)],
                  OTEL_EXPORTER_OTLP_ENDPOINT=f"http://127.0.0.1:{grpc}", OTEL_EXPORTER_OTLP_PROTOCOL="grpc",
                  OTEL_METRIC_EXPORT_INTERVAL="600000", REPORTER_ROLE=role, REPORTER_DIR=str(folder),
                  **({"Korat__Cloud__SpaceMcp__ExportToolOutcomes": "true"} if role != "off" else {}))

        previous = None
        for phase in ("baseline", "changed", "repeat"):
            if phase != "baseline":
                for role in roles:
                    (tmp / role / (phase + ".go")).touch(exist_ok=False)
            wait_until(f"{phase} export", children,
                       lambda: all((tmp / role / (phase + ".ready")).is_file() for role in roles),
                       timeout=180 if phase == "baseline" else 45)
            # Require multiple fresh observations even for a series that first appears this phase.
            after = time.time()
            wait_until(f"{phase} scrapes", children, lambda: any(
                float(row["value"][1]) > after + 2 for row in query(f"timestamp({up} == 1)")))
            # Freeze one evaluation time across the dashboard and its reference calculations.
            at = time.time()
            previous = verify(lambda expr: query(expr, at), phase, previous)
            print(f"{phase}: 3 reporter identities, 2 enabled, 1 default-off, 5 dashboard queries checked",
                  flush=True)

        for role in roles:
            assert children[role].wait(timeout=30) == 0, role
            trx = ET.parse(tmp / ("results-" + role) / "report.trx")
            results = trx.findall(".//{*}UnitTestResult")
            assert [(r.get("testName"), r.get("outcome")) for r in results] == [(TEST, "Passed")], role
        print("All three .NET reporters passed. Cumulative re-export kept counts unchanged.")


def main():
    if not __debug__:
        raise SystemExit("Run without -O. Assertions are required.")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--bin-dir", type=Path, required=True)
    parser.add_argument("--no-restore", action="store_true")
    args = parser.parse_args()
    build = ["dotnet", "build", PROJECT, f"-p:CustomAfterMicrosoftCommonTargets={HERE / 'Reporter.targets'}"]
    if args.no_restore:
        build.append("--no-restore")
    subprocess.run(build, cwd=ROOT, check=True)
    with tempfile.TemporaryDirectory(prefix="delivery-") as tmp:
        run(Path(tmp), args.bin_dir.resolve())


if __name__ == "__main__":
    main()
