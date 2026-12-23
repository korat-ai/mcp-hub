"""Check synthetic .NET observations through real OTLP log and Prometheus pipelines."""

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
LATENCY_TEST = "Korat.Auth.Tests.Telemetry.LatencyReporter.ExportToLocalCollector"
LOG_TEST = "Korat.Auth.Tests.Telemetry.LogReporter.ExportToLocalCollector"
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
            if child.poll() is not None and (name.startswith("collector-") or name == "prometheus" or child.returncode):
                raise RuntimeError(f"{name} exited with {child.returncode} while waiting for {reason}")
        try:
            if check():
                return
        except OSError as exc:
            error = exc
        time.sleep(0.2)
    raise TimeoutError(reason) from error


def start_reporter(start, tmp, name, role, test, grpc, flags):
    folder = tmp / name
    folder.mkdir()
    start(name, ["dotnet", "test", PROJECT, "--no-build", "--no-restore",
                 "--filter", "FullyQualifiedName=" + test, "--logger", "trx;LogFileName=report.trx",
                 "--results-directory", tmp / ("results-" + name)],
          OTEL_EXPORTER_OTLP_ENDPOINT=f"http://127.0.0.1:{grpc}", OTEL_EXPORTER_OTLP_PROTOCOL="grpc",
          OTEL_METRIC_EXPORT_INTERVAL="600000", REPORTER_ROLE=role, REPORTER_DIR=str(folder), **flags)


def finish_reporter(tmp, name, child, test):
    assert child.wait(timeout=60) == 0, name
    trx = ET.parse(tmp / ("results-" + name) / "report.trx")
    results = trx.findall(".//{*}UnitTestResult")
    assert [(r.get("testName"), r.get("outcome")) for r in results] == [(test, "Passed")], name


def start_monitor(start, tmp, binaries, profile, web, targets, port=9464):
    settings = {f"127.0.0.1:{port}": targets[0], "scrape_interval: 15s": "scrape_interval: 1s",
                "scrape_timeout: 10s": "scrape_timeout: 800ms"}
    if len(targets) == 2:
        settings["korat_deployment: primary"] = (
            f"korat_deployment: primary\n      - targets: ['{targets[1]}']\n"
            "        labels:\n          korat_deployment: secondary"
        )
    prometheus = render(tmp, profile, settings)
    subprocess.run([binaries / "promtool", "check", "config", prometheus], check=True, env=child_env())
    start("prometheus", [binaries / "prometheus", f"--config.file={prometheus}",
                         f"--web.listen-address=127.0.0.1:{web}", f"--storage.tsdb.path={tmp / 'data'}"])
    client = urllib.request.build_opener(urllib.request.ProxyHandler({}))

    def query(expr, at=None):
        params = {"query": expr}
        if at is not None:
            params["time"] = at
        url = f"http://127.0.0.1:{web}/api/v1/query?" + urllib.parse.urlencode(params)
        with client.open(url, timeout=5) as response:
            result = json.load(response)
        assert result["status"] == "success" and result["data"]["resultType"] == "vector", expr
        assert not result.get("warnings"), f"Prometheus warning for {expr}"
        return result["data"]["result"]

    return query


def run(tmp, binaries, *, latency=False):
    # A second collector shares the scrape job only in the isolation test.
    deployments = ("primary", "secondary") if latency else ("primary",)
    web, *ports = local_ports(1 + 2 * len(deployments))
    collectors = {}
    targets = []
    for name in deployments:
        grpc, scrape = ports.pop(), ports.pop()
        folder = tmp / name
        folder.mkdir()
        collectors[name] = (grpc, render(folder, "collector.yaml", {
            "127.0.0.1:4317": f"127.0.0.1:{grpc}", "127.0.0.1:9464": f"127.0.0.1:{scrape}",
        }))
        targets.append(f"127.0.0.1:{scrape}")

    with contextlib.ExitStack() as stack:
        children = {}

        def start(name, command, **env):
            children[name] = stack.enter_context(process(tmp, name, command, **env))

        for deployment, (_, config) in collectors.items():
            start("collector-" + deployment, [binaries / "otelcol", "--config", config])
        profile = "prometheus-latency.yml" if latency else "prometheus.yml"
        query = start_monitor(start, tmp, binaries, profile, web, targets)
        up = 'up{job="korat-hub"}'
        wait_until("first successful scrape", children,
                   lambda: [row["value"][1] for row in query(up)] == ["1"] * len(deployments))

        test = LATENCY_TEST if latency else TEST

        def report(roles):
            for name in roles:
                role = "a" if name == "other" else name
                grpc = collectors["secondary" if name == "other" else "primary"][0]
                flags = {}
                if role != "off":
                    flags["Korat__Cloud__SpaceMcp__ExportToolOutcomes"] = "true"
                if latency and role != "legacy":
                    flags["Korat__Cloud__SpaceMcp__ExportToolLatency"] = "true"
                start_reporter(start, tmp, name, role, test, grpc, flags)

        def sample(roles, phase):
            if phase != "baseline":
                for role in roles:
                    (tmp / role / (phase + ".go")).touch(exist_ok=False)
            wait_until(f"{phase} export", children,
                       lambda: all((tmp / role / (phase + ".ready")).is_file() for role in roles),
                       timeout=180 if phase == "baseline" else 45)
            # Check at least two successful new scrapes for each target, even for series first seen now.
            # Apply timestamp to the raw series. A comparison inside timestamp()
            # carries the query evaluation time and can accept an old scrape.
            for _ in range(2):
                after = time.time()
                wait_until(f"{phase} scrapes", children, lambda: len(
                    query(f"(timestamp({up}) > {after}) and ({up} == 1)")) == len(deployments))
            at = time.time()
            return lambda expr: query(expr, at)

        def finish(roles):
            for role in roles:
                finish_reporter(tmp, role, children[role], test)

        if latency:
            from latency import verify_latency
            verify_latency(tmp, report, sample, finish)
            return

        roles = ("a", "b", "off")
        report(roles)
        previous = None
        for phase in ("baseline", "changed", "repeat"):
            previous = verify(sample(roles, phase), phase, previous)
            print(f"{phase}: 3 reporter identities, 2 enabled, 1 default-off, 5 dashboard queries checked",
                  flush=True)
        finish(roles)
        print("All three .NET reporters passed. Cumulative re-export kept counts unchanged.")


def check_telemetry_tests(tmp):
    # The product workflow selects a different set of suites. Run the provider
    # and dispatch contracts here too, including on instrumentation-only changes.
    suites = ("Korat.Auth.Tests.SpaceMcp.SpaceMcpTelemetryTests.",
              "Korat.Auth.Tests.SpaceMcp.SpaceMcpToolLogTelemetryTests.")
    selected = "|".join("FullyQualifiedName~" + suite for suite in suites)
    subprocess.run(["dotnet", "test", PROJECT, "--no-build", "--no-restore", "--filter", selected,
                    "--logger", "trx;LogFileName=contracts.trx", "--results-directory", tmp],
                   cwd=ROOT, check=True, env=child_env())
    results = ET.parse(tmp / "contracts.trx").findall(".//{*}UnitTestResult")
    assert all(result.get("outcome") == "Passed" for result in results), "Skipped or failed telemetry test"
    for suite in suites:
        count = sum(result.get("testName", "").startswith(suite) for result in results)
        assert count, f"No tests ran for {suite}"
        print(f"{suite} {count} passed", flush=True)


def run_logs(tmp, binaries):
    from tool_logs import attributes, filter_examples, receiver, records, source_config, verify_logs

    roles = ("a", "b", "off", "logs-only")
    with contextlib.ExitStack() as receivers:
        sinks = {role: receivers.enter_context(receiver()) for role in ("a", "b")}
        ports = local_ports(4)
        children = {}
        collectors = {}
        with contextlib.ExitStack() as stack:
            def start(name, command, **env):
                children[name] = stack.enter_context(process(tmp, name, command, **env))

            for role, sink in sinks.items():
                folder = tmp / ("collector-" + role)
                folder.mkdir()
                grpc, scrape = ports.pop(), ports.pop()
                collectors[role] = (grpc, scrape)
                base = render(folder, "collector.yaml", {
                    "127.0.0.1:4317": f"127.0.0.1:{grpc}", "127.0.0.1:9464": f"127.0.0.1:{scrape}",
                })
                logs = render(folder, "collector-tool-logs.yaml", {"127.0.0.1:4318": sink.address})
                start("collector-" + role, [binaries / "otelcol", "--config", base, "--config", logs,
                                            "--config", source_config(folder, sink)])

            client = urllib.request.build_opener(urllib.request.ProxyHandler({}))

            def metrics(role):
                with client.open(f"http://127.0.0.1:{collectors[role][1]}/metrics", timeout=5) as response:
                    return response.read().decode()

            for role in sinks:
                wait_until("log collector startup", children, lambda: metrics(role) is not None)
            for role in roles:
                flags = {}
                if role != "logs-only":
                    flags["Korat__Cloud__SpaceMcp__ExportToolOutcomes"] = "true"
                if role != "off":
                    flags["Korat__Cloud__SpaceMcp__ExportToolLogs"] = "true"
                grpc = collectors["b" if role == "b" else "a"][0]
                start_reporter(start, tmp, role, role, LOG_TEST, grpc, flags)
            wait_until("log reporters", children, lambda: all(children[r].poll() == 0 for r in roles), timeout=180)
            for role in roles:
                finish_reporter(tmp, role, children[role], LOG_TEST)
                assert (tmp / role / "shutdown.ready").is_file()
            for role in sinks:
                samples = metrics(role)
                assert "korat_space_mcp_tool_calls_total" in samples
                assert all(value not in samples for value in ("PRIVATE_INPUT", "sp_log_overlap", "oauth-"))
        # A graceful shutdown drains pending exports before checking for duplicates or late records.
        for role, sink in sinks.items():
            assert children["collector-" + role].returncode == 0
            verify_logs(role, sink)
        print("OTLP logs: two isolated receivers, three outcomes each, unsampled denial and both off controls passed.")

    # A separate HTTP input lets us exercise the overlay with unrelated records
    # that the isolated .NET provider must never emit.
    with receiver() as sink:
        web, scrape = local_ports(2)
        base = render(tmp, "collector.yaml", {
            "grpc:": "http:", "127.0.0.1:4317": f"127.0.0.1:{web}", "127.0.0.1:9464": f"127.0.0.1:{scrape}",
        })
        logs = render(tmp, "collector-tool-logs.yaml", {"127.0.0.1:4318": sink.address})
        with process(tmp, "collector-filter", [binaries / "otelcol", "--config", base, "--config", logs]) as child:
            def ready():
                with client.open(f"http://127.0.0.1:{scrape}/metrics", timeout=5) as response:
                    return response.status == 200

            wait_until("filter startup", {"collector-filter": child}, ready)
            request = urllib.request.Request(f"http://127.0.0.1:{web}/v1/logs", data=filter_examples(),
                                             headers={"Content-Type": "application/json"})
            with client.open(request, timeout=5) as response:
                assert response.status == 200 and not json.load(response).get("partialSuccess")
        assert child.returncode == 0 and not sink.invalid
        event, = records(sink.batches["/v1/logs"])
        assert event["eventName"] == "korat.space_mcp.tool.call"
        assert event["body"] == {"stringValue": "korat.space_mcp.tool.call"}
        assert attributes(event) == {"korat.outcome": "failed"}
        print("OTLP filter: four unrelated events dropped and extra resource, scope and log fields removed.")


def check_delivery_profile(binaries):
    # Check the actual operator files before adding temporary ports or changing queue sizing.
    cmd = [binaries / "otelcol", "print-config", "--format=json", "--config", CONFIG / "collector.yaml",
           "--config", CONFIG / "collector-tool-logs.yaml"]
    before = json.loads(subprocess.check_output(cmd, env=child_env()))
    after = json.loads(subprocess.check_output(
        [*cmd, "--config", CONFIG / "collector-tool-log-health.yaml"], env=child_env()))
    assert before["service"]["telemetry"].pop("metrics")["level"] == "None"
    metrics = after["service"]["telemetry"].pop("metrics")
    assert before == after, "Delivery monitoring must leave the log pipeline and queue settings intact"
    reader, = metrics["readers"]
    exporter = reader["pull"]["exporter"]["prometheus"]
    assert metrics["level"] == "Normal" and (exporter["host"], exporter["port"]) == ("127.0.0.1", 8888)
    subprocess.run([binaries / "promtool", "check", "config", CONFIG / "prometheus-tool-log-health.yml"],
                   check=True, env=child_env())


def run_log_delivery(tmp, binaries):
    from log_delivery import check_records, pressure_config, send, snapshot
    from tool_logs import receiver

    check_delivery_profile(binaries)
    with contextlib.ExitStack() as receivers:
        sinks = {role: receivers.enter_context(receiver()) for role in ("a", "b")}
        web, *ports = local_ports(9)
        children, reporters, inputs, targets = {}, {}, {}, []
        with contextlib.ExitStack() as stack:
            def start(name, command, **env):
                children[name] = stack.enter_context(process(tmp, name, command, **env))

            for role, sink in sinks.items():
                folder = tmp / ("collector-" + role)
                folder.mkdir()
                grpc, scrape, http, health = (ports.pop() for _ in range(4))
                reporters[role], inputs[role] = grpc, http
                targets.append(f"127.0.0.1:{health}")
                base = render(folder, "collector.yaml", {
                    "127.0.0.1:4317": f"127.0.0.1:{grpc}", "127.0.0.1:9464": f"127.0.0.1:{scrape}",
                })
                logs = render(folder, "collector-tool-logs.yaml", {"127.0.0.1:4318": sink.address})
                metrics = render(folder, "collector-tool-log-health.yaml", {"port: 8888": f"port: {health}"})
                start("collector-" + role, [binaries / "otelcol", "--config", base, "--config", logs,
                                            "--config", metrics, "--config", pressure_config(folder, http)])

            query = start_monitor(start, tmp, binaries, "prometheus-tool-log-health.yml", web, targets, port=8888)

            def expect(reason, primary, secondary):
                last = None

                def matches():
                    nonlocal last
                    last = snapshot(query, targets)
                    return last == (primary, secondary)

                try:
                    wait_until(reason, children, matches)
                except TimeoutError as exc:
                    raise TimeoutError(f"{reason}: expected {(primary, secondary)}, observed {last}") from exc

            idle = {"up": 1, "capacity": 4, "size": 0}
            expect("two delivery scrapes", idle, idle)
            sinks["a"].failure = 503
            stack.callback(setattr, sinks["a"], "failure", None)
            send(inputs["a"], "a", 1)
            wait_until("retry on temporary refusal", children, lambda: len(sinks["a"].rejected[503]) >= 2)
            flags = {"Korat__Cloud__SpaceMcp__ExportToolOutcomes": "true",
                     "Korat__Cloud__SpaceMcp__ExportToolLogs": "true"}
            for role, grpc in reporters.items():
                start_reporter(start, tmp, role, role, LOG_TEST, grpc, flags)
            for role in reporters:
                finish_reporter(tmp, role, children[role], LOG_TEST)
            full = {**idle, "size": 4, "grpc": 3, "http": 1}
            expect("full primary queue", full, {**idle, "grpc": 3, "sent": 3})
            send(inputs["a"], "a", 2, refused=True)
            send(inputs["b"], "b", 1)
            healthy = {**idle, "grpc": 3, "http": 1, "sent": 4}
            failures = {"refused": 1, "enqueue_failed": 1}
            expect("visible overflow and separate delivery", {**full, **failures}, healthy)
            ratios = query('100 * otelcol_exporter_queue_size{job="korat-log-delivery"} '
                           '/ otelcol_exporter_queue_capacity{job="korat-log-delivery"}')
            assert sorted((r["metric"]["korat_deployment"], float(r["value"][1])) for r in ratios) == [
                ("primary", 100), ("secondary", 0)]
            assert not sinks["a"].batches["/v1/logs"]
            check_records("b", sinks["b"])
            print("Log delivery: primary 4/4 queued, extra input refused (503), secondary 4/4 received.", flush=True)

            sinks["a"].failure = None
            expect("recovery without replay", {**healthy, **failures}, healthy)
            check_records("a", sinks["a"])
            # A permanent downstream refusal is different from a full input queue.
            sinks["a"].failure = 400
            send(inputs["a"], "a", 3)
            expect("terminal export failure", {**healthy, **failures, "http": 2, "send_failed": 1}, healthy)

        for role, sink in sinks.items():
            assert children["collector-" + role].returncode == 0
            check_records(role, sink, final=True)
        print("Log delivery: both queues drained, 4 unique records each, no duplicates or cross-delivery. "
              "One additional primary record accepted then lost to a permanent 400.", flush=True)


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
    with tempfile.TemporaryDirectory(prefix="telemetry-contracts-") as tmp:
        check_telemetry_tests(Path(tmp))
    with tempfile.TemporaryDirectory(prefix="tool-logs-") as tmp:
        run_logs(Path(tmp), args.bin_dir.resolve())
    with tempfile.TemporaryDirectory(prefix="log-delivery-") as tmp:
        run_log_delivery(Path(tmp), args.bin_dir.resolve())
    with tempfile.TemporaryDirectory(prefix="delivery-") as tmp:
        run(Path(tmp), args.bin_dir.resolve())
    with tempfile.TemporaryDirectory(prefix="latency-") as tmp:
        from latency import verify_panel_gaps
        verify_panel_gaps(Path(tmp), args.bin_dir.resolve() / "promtool", child_env())
        run(Path(tmp), args.bin_dir.resolve(), latency=True)


if __name__ == "__main__":
    main()
