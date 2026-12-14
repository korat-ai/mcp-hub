# Publisher resource comparison

## Reproduction

Use the same checkout for both halves. From `runtimes/rust-publisher`, with
the repository's .NET SDK and the Rust dependencies already available:

```sh
scratch_dir="$(mktemp -d)"
dotnet build benchmark/ReferencePublisher.csproj -c Release \
  --artifacts-path "$scratch_dir/reference"
PUBLISHER_BENCHMARK_DOTNET="$(command -v dotnet)" \
PUBLISHER_BENCHMARK_REFERENCE="$scratch_dir/reference/bin/ReferencePublisher/release/Korat.Cli.Tests.dll" \
cargo test --offline --locked --release --features synthetic --test relay \
  compare_resources -- --ignored --nocapture
```

The benchmark invokes the Rust publisher binary and a .NET harness that
runs the reference CLI's `NodeGatewayConnection`, `SessionBridge`,
`McpServerProcess`, frame metadata and E2E implementation. The harness
injects a disposable certificate scoped to the loopback gateway and
replaces CLI enrollment, argument parsing and the long-running service
wrapper. Neither publisher uses user credentials or external endpoints.

Each runtime makes a fresh TLS gRPC connection to the synthetic gateway
and reaches the publication heartbeat. After two idle seconds the runner
samples publisher RSS and cumulative process CPU time with `ps` and checks
that no child has started. It then negotiates E2E, initializes MCP, lists
tools, verifies the synthetic read-only runbook title and issues 1,000
sequential calls. After the calls it samples publisher and child RSS and
CPU separately, then closes the session and verifies child EOF. This is
a single-session localhost test. RSS includes shared resident mappings.
The figure for child CPU is coarse at the platform timer resolution.
Gateway, agent, runner and build processes are outside runtime samples.

For build measurements, use fresh target and artifact directories with
the dependency caches populated. Record the same host and configuration.
On macOS, `/usr/bin/time -l` reports elapsed time and maximum RSS.

```sh
CARGO_TARGET_DIR="$scratch_dir/rust-target" /usr/bin/time -l \
  cargo build --offline --locked --release --bin korat-rust-publisher
/usr/bin/time -l dotnet build ../../apps/Korat.Cli/Korat.Cli.csproj \
  -c Release --artifacts-path "$scratch_dir/dotnet-cli"
```

## Scope

Run on Apple M1 Pro (arm64), macOS 26.6.2, Rust 1.95.0, protoc 35.0,
.NET SDK 10.0.402, .NET runtime 10.0.13. Reference CLI source matches
repository baseline `c1dca3b`.

The build comparison records the initial publisher build. The reference
build uses standard framework-dependent Release output. Its size excludes PDBs and the shared .NET runtime,
whose own directory was 82.20 MiB. The Rust executable has no .NET
runtime dependency. These figures do not describe a trimmed or
self-contained .NET release package. Runtime measurements cover a
single MCP child plus one active session in each publisher. They do
not establish multiclient capacity, durability under network failure,
or production latency.

| Build | Elapsed | Maximum RSS reported by macOS time | Output |
| --- | ---: | ---: | ---: |
| Rust native release | 33.59 s | 518.1 MiB | 4.53 MiB |
| .NET framework-dependent release | 13.73 s | 226.4 MiB | 16.45 MiB |

## Runtime results

Three trials per runtime, repeated after the session timeout, gRPC
envelope and stdin backpressure fixes. Medians are shown with throughput
ranges.

| Runtime | Idle publisher RSS | Active publisher RSS | Active MCP child RSS | Publisher CPU added during active sample | Active calls/s |
| --- | ---: | ---: | ---: | ---: | ---: |
| Rust | 4.09 MiB | 4.39 MiB | 1.75 MiB | 0.04 s | 7,162 (7,088–7,536) |
| .NET reference | 66.52 MiB | 76.59 MiB | 1.78 MiB | 0.56 s | 4,109 (3,942–4,203) |

The Rust publisher used about 94% less RSS in both samples. The child
process contributed similar RSS and approximately 0.01 s of cumulative
CPU time in both cases. Publisher CPU at the idle sample includes
startup and the handshake (0.01 s Rust, 0.19 s .NET reference).
The active sample includes the E2E setup, MCP startup and repeated calls.
The elapsed loopback call rate excludes initialization and teardown.

macOS arm64 is the only host measured or exercised.
Linux and Windows build, process teardown and resource numbers
require native verification.
