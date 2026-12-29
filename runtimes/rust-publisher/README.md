# Experimental Rust stdio publisher

Opt-in foreground publisher for a single locally preapproved stdio MCP server.
The default .NET publisher and the Node Gateway protocol are unchanged.

| Session type | Behavior |
| --- | --- |
| Agent peer that completes the existing `e2e-v1` exchange | Eligible to use the configured stdio server after normal gateway admission |
| Plaintext agent, failed key exchange, or unsupported encryption | Session refused before launching a local process |
| Cloud-terminated Space MCP, including ChatGPT and other direct Space MCP clients | Unsupported because this path cannot perform the agent-to-publisher E2E exchange. The publisher declares its server as encrypted-only, so a Hub that knows the setting does not offer it there |
| HTTP servers, multiple publications, or a second simultaneous session | Unsupported |

The macOS arm64 build and tests ran on a real host. The synthetic gateway exercised the existing wire protocol and the same-scenario .NET reference path. Native Linux and Windows builds have a dedicated CI check. Runtime tests and measurements on those platforms remain pending, including process-group and Job Object teardown. Hosted and self-managed deployment compatibility, access grants and revocation in a running cloud, and Codex or other client UX are unverified.

## Build and run

Build with Rust 1.88 or later, a native toolchain, and `protoc` on PATH
(or set `PROTOC` before building). Compiler and `protoc` are build-time dependencies only.
Run from this directory:

```sh
cargo build --locked --release
```

### Linux and Windows build check

The [Rust publisher workflow](../../.github/workflows/test-rust-publisher.yml)
runs on GitHub-hosted x64 Ubuntu and Windows runners for pull requests that
touch the publisher, gateway schema or build inputs. It uses Rust 1.88.0,
the committed `Cargo.lock`, and the platform-specific `protoc` from the
`Grpc.Tools` version pinned in `Directory.Packages.props`. The compiler
package is restored using the SDK in `global.json` into a temporary folder.

Run these commands from this directory with Rust 1.88.0 installed and
`PROTOC` set to the native compiler.

```sh
cargo +1.88.0 build --locked --release --no-default-features --bin korat-rust-publisher
cargo +1.88.0 test --locked --features synthetic --all-targets --no-run
```

The job logs show the runner, compiler versions, native executable format
and byte size, and the result of building the synthetic test targets.
The workflow uses no application credentials and produces no uploads.
These checks provide compile and link evidence. Runtime behavior and
client acceptance require separate tests.

### Run the publisher

Provide a private, local JSON config for a dedicated publisher node. The
URI is the gRPC HTTPS origin, and `space_id` is the expected default Space
for the configured Bearer credential. Generate a fresh UUID without dashes
and a random 32-byte approval key for this node. Keep this config private
and preserve its approval key between equivalent runs.

```json
{
  "gateway": "https://relay.example.invalid",
  "space_id": "REPLACE_WITH_EXPECTED_SPACE_ID",
  "node_id": "REPLACE_WITH_32_HEX_DIGITS",
  "server_name": "Read-only Runbooks",
  "executable": "/absolute/path/to/approved-runbooks-server",
  "args": [],
  "approval_key_hex": "REPLACE_WITH_64_RANDOM_HEX_DIGITS",
  "approval_revision": "v1",
  "session_idle_timeout_seconds": 120
}
```

Supply an existing CLI Bearer token via a protected launcher environment
variable named `KORAT_RUST_PUBLISHER_BEARER`. The publisher handles no
enrollment, token storage or refresh. Set optional `ca_certificate` to
a local PEM CA path for a gateway using a private CA. Otherwise the
publisher validates TLS against the built-in public root set. Windows
requires an absolute path to a native `.exe` and uses the `.exe` suffix
for the publisher binary as well.

```sh
./target/release/korat-rust-publisher /absolute/path/to/publisher.json
```

The gateway admits sessions and grants independently. The configuration
is the local launch authority. It names an operator-vetted MCP executable
and fixed arguments. Use an actual MCP server trusted to process incoming
MCP data, especially tool arguments. The fixture in this repository
has only a synthetic read-only tool. The runtime runs the approved
process directly with piped stdio and without the parent credential
environment. Windows receives its local `SystemRoot`. The process
runs from its executable directory with normal OS permissions. This
is a process boundary and leaves OS or network sandboxing to the
operator. Keep the executable, its parent directory, and its dependencies
under trusted local control.

## Publication identity and lifecycle

- The first message is `NodeHello` with the publisher role and `e2e-v1`.
  The daemon checks the gateway-resolved Space and waits for the expected
  single-server `SyncMcpServers` acknowledgement before accepting traffic.
  Use a dedicated node ID because a sync reconciles the full publication
  set for that node.
- The sync declares the server as encrypted-only. This tells the Hub where
  the server can be used and protects nothing by itself. The publisher
  refuses every session without a confirmed key exchange, also when a Hub
  ignores the declaration or is too old to know it.
- The command field carries an opaque, keyed definition fingerprint. The
  registration name also includes a fingerprint suffix. A change to the
  canonical path, argument vector, executable bytes, approval key or
  revision creates a separate registration that needs its own approval.
  Sync retires the previous definition. The separate registration also
  covers the case where an owner-disabled server acknowledges an upsert
  without updating its old definition. Returning to the exact prior
  definition may reuse that definition's registration and grants. Bump
  `approval_revision` for changes to dependencies, tool policy or assets
  outside the executable itself. The relay receives neither launch
  paths nor arguments nor the approval key.
- A confirmed key and authenticated frame for that server precede
  lazy launch. The publisher rechecks the executable before spawning
  and forwards payloads as byte chunks, preserving MCP newline framing
  across relay messages. It rejects replayed sequences and applies local
  1 MiB encrypted-frame and 250 MiB cumulative session limits. The gRPC
  decoder accepts the gateway's 16 MiB frame budget plus protobuf
  envelope space, so a frame over the local limit closes only its session.
  Messages larger than the transport envelope cap can still end the stream.
- A confirmed session expires after 120 seconds without an authenticated
  inbound frame. `session_idle_timeout_seconds` accepts 1–900 seconds.
  This frees the slot when an agent disconnects and the gateway sends no
  close message. Publisher heartbeats and child stdout do not extend the
  session. A quiet client must send an authenticated frame before the
  deadline, even if a long-running tool is still working.
- The publisher buffers four stdin frames, plus an in-flight write and one
  waiting frame. When the queue is full, it pauses gateway reads while
  continuing to drain stdout and handle timers and shutdown. Closing or
  revoking messages queued behind a waiting frame may be delayed until
  input resumes or the five-second write or backpressure timeout closes
  the session.
- The publisher sends 30-second heartbeats. Relay close, session idle
  expiration, process EOF, payload refusal, input timeout, terminal stream
  failure, Ctrl-C and Unix SIGTERM close the local child. Stdin closes first, followed by bounded
  process-group or Windows Job Object cleanup. A deliberately detached
  descendant on Unix can leave that group. The publisher exits on
  connection failure. Resuming requires a new invocation and
  a new admitted session.
- The relay passes on the ephemeral keys and could replace them. The
  publisher therefore signs every key exchange together with the server
  name, using a long-lived key derived from `approval_key_hex`. It prints
  `Publisher key: SHA256:…` when it starts. An app that checks the
  signature, such as `korat connect`, notices a replaced key. It
  remembers the key on first use, so compare the printed value with the
  one the app shows, or pass it with `--publisher-key`. Without that, the
  first contact relies on the relay. A changed approval key changes this
  key as well.
- The relay still decides who may open a session, and it sees the tool
  name, timing and size of messages. An app that does not check the
  signature has no protection against a relay that replaces keys. See
  [wire spec](../../protocol/SPEC.md) and [trust model](../../protocol/CRYPTO.md#27-trust-model).

## Offline verification

After fetching the locked dependencies once, the test needs no external
network or credentials. It starts a fake TLS gateway on an ephemeral
loopback port, generates a disposable certificate, runs the normal Rust
publisher executable with a synthetic Bearer value, and performs a real
encrypted MCP exchange with the local fixture. It checks authentication
denial, Space mismatch, registration identity, wrong-server and spoofed
frames, replay refusal, subprocess cleanup after close and disconnect,
idle recovery when the gateway omits close, oversized-frame isolation,
and ordered input recovery and timeout under backpressure.

```sh
cargo fetch --locked
cargo test --offline --locked --features synthetic
cargo clippy --offline --locked --features synthetic --all-targets -- -D warnings
```

See [measurements and reproduction commands](benchmark/RESULTS.md) for
the like-for-like local resource comparison.
