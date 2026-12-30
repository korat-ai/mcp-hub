# Korat CLI — Developer Reference

This document is the deep-dive companion for engineers working on or integrating with the Korat CLI (`apps/Korat.Cli`). It assumes you have read [docs/README.md](../README.md) and the current [architecture guide](architecture.md). Sibling pages covering the other major subsystems are [web-backend.md](web-backend.md) and [web-frontend.md](web-frontend.md).

> **Current consumer transport:** Connect remote MCP clients to the Space
> Streamable HTTP endpoint with OAuth. The historical `--bridge` flag has
> been removed. The other legacy consumer modes are disabled. See the
> [current user guide](../getting-started-user.en.md).

---

## Table of Contents

1. [Command Surface](#1-command-surface)
2. [Identity and Config Model](#2-identity-and-config-model)
3. [Login — Device Flow](#3-login--device-flow)
4. [Runtime Lifecycle — `up`](#4-runtime-lifecycle--up-and-service)
5. [`connect` — Encrypted Access for One App](#5-connect--encrypted-access-for-one-app)
6. [`mcp add` — Local Registration and Cloud Publish](#6-mcp-add--local-registration-and-cloud-publish)
7. [`upgrade` — Self-Updating Binary](#7-upgrade--self-updating-binary)
8. [Distribution Pipeline](#8-distribution-pipeline)
9. [Testing](#9-testing)

---

## 1. Command Surface

The CLI entry point is `apps/Korat.Cli/Program.cs`. The relay-focused command
surface is:

```
korat
  login       Authenticate with Korat Cloud via the device flow
  logout      Remove the stored credentials from this machine
  up          Start a publisher runtime in the foreground
  connect     Use a published MCP server from an app, end-to-end encrypted
  mcp
    add       Publish a local MCP server
    add-http  Register a cloud-hosted HTTP MCP server
    remove    Unpublish (hard-delete) a local MCP server
    list      List real local/cloud availability
  service
    run       Start the publisher runtime daemon (invoked by the OS unit)
    install   Install the publisher runtime daemon
    uninstall Remove the installed publisher runtime daemon
    reinstall Reinstall the publisher runtime daemon
    status    Show the installed daemon's status
  status      Show runtime and MCP server availability
  runtimes    List publisher runtimes (`nodes` compatibility alias)
    prune     Delete stale internal consumer identities
  runtime
    note      Set an owner note (`node` compatibility alias)
  doctor      Diagnose common setup problems
  version     Print the CLI version and embedded commit sha
  upgrade     Upgrade korat to the latest release
```

### Command map

```mermaid
graph LR
    korat --> login
    korat --> logout
    korat --> up
    korat --> connect
    korat --> mcp
    mcp --> mcpadd["mcp add"]
    mcp --> mcpaddhttp["mcp add-http"]
    mcp --> mcpremove["mcp remove"]
    mcp --> mcplist["mcp list"]
    korat --> service
    service --> svcrun["service run"]
    service --> svcinstall["service install"]
    service --> svcuninstall["service uninstall"]
    service --> svcreinstall["service reinstall"]
    service --> svcstatus["service status"]
    korat --> status
    korat --> runtimes
    runtimes --> runtimesprune["runtimes prune"]
    korat --> runtime
    runtime --> runtimenote["runtime note"]
    korat --> doctor
    korat --> version
    korat --> upgrade
```

`nodes` and `node` remain aliases for `runtimes` and `runtime`.

### Exit codes

Every command exits with `0` when it did what was asked and with `1` when it
failed. `status`, `mcp list` and `runtimes` fail without credentials.
`service install` and `service reinstall` fail when the service manager does not
start the runtime. `service run` and `up` keep reconnecting instead of failing,
except when the hub ends the sign-in (see [section 4](#4-runtime-lifecycle--up-and-service)).

A handler reports a failure by setting `Environment.ExitCode`. `Program.cs`
returns that value, because the runtime ignores it when the entry point returns
one of its own.

### Flag reference

| Command | Flag / Argument | Type | Default | Purpose |
|---|---|---|---|---|
| `login` | `--cloud` | `string` | `https://my.korat.ai` | Korat Cloud base URL |
| `login` | `--grpc` | `string?` | derived | Override gRPC gateway URL |
| `login` | `--issuer` | `string?` | `$KORAT_SSO_ISSUER`, or what the hub says | Sign-in provider to authenticate against |
| `login` | `--no-browser` | `bool` | `false` | Print URL instead of opening browser |
| `up` | `--name` | `string?` | machine name | Publisher runtime display name |
| `up` | `--serve` | `string?` | all servers | Serve only this locally registered MCP server |
| `connect` | `server-name` | argument | required | Name of the MCP server in the Space |
| `connect` | `--agent` | `string` | required | Name of the app; each has its own sign-in and permissions |
| `connect` | `--setup` | `bool` | `false` | Sign the app in, ask for permission and check the server's key |
| `connect` | `--publisher-key` | `string?` | key of the first session | Trust only this key (`SHA256:…`) |
| `connect` | `--cloud`, `--grpc` | `string?` | hub in use on this computer | With `--setup`: the hub and its relay gateway |
| `connect` | `--no-browser` | `bool` | `false` | With `--setup`: only print the addresses to open |
| `mcp add` | `name` | argument | required | Server display name |
| `mcp add` | `--command` | `string` | required | Full launch command (executable + args) |
| `mcp add` | `--encrypted-only` | `bool?` | keep, `false` for a new server | Refuse every session that is not end-to-end encrypted |
| `mcp add-http` | `name`, `--url` | strings | required | Register an HTTP MCP endpoint with no publisher runtime |
| `mcp add-http` | `--oauth`, `--bearer`, `--header <name>` | — | no auth | How the hub authenticates to the endpoint |
| `mcp add-http` | `--secret` | `string?` | prompt | Value for `--bearer` or `--header`; `-` reads it from stdin |
| `mcp remove` | `name` | argument | required | Server display name (case-insensitive); hard-deletes the local registration |
| `mcp list` | `--ids` | `bool` | `false` | Include stable server IDs in human output |
| `mcp list` | `--json` | `bool` | `false` | Emit IDs, transport, stored state, and derived availability |
| `mcp list` | `--no-emoji` | `bool` | `false` | ASCII symbols instead of emoji |
| `status`, `doctor` | `--json` | `bool` | `false` | Emit machine-readable output |
| `runtimes` | `--all` | `bool` | `false` | Include internal consumer-identity rows for diagnostics |
| `runtimes` | `--json` | `bool` | `false` | Emit machine-readable runtime diagnostics |
| `runtime note` | `[name] text` | argument | required | Set the owner note; empty text clears it |
| `runtime note` | `--id` | `string?` | none | Target runtime by ID, for names that are not unique |
| `service install` / `uninstall` / `reinstall` / `run` / `status` | — | — | — | Manage the OS-level publisher runtime daemon (launchd / systemd / Scheduled Task); no flags |
| `upgrade` | `--yes` | `bool` | `false` | Skip confirmation prompt |

---

## 2. Identity and Config Model

The CLI maintains two separate on-disk stores with distinct security properties.

### Files

| File | Class | Content | Unix mode |
|---|---|---|---|
| `~/.korat/credentials` | `CliCredentials` | Access and refresh token, scope, expiry, cloud URL, issuer | `0600` (atomic temp-rename write) |
| `~/.korat/credentials.lock` | — | Empty. Lets one process at a time renew the sign-in | umask |
| `~/.korat/credentials.write.lock` | — | Empty. Lets one process at a time change `credentials` | umask |
| `config.json` (see paths below) | `LocalIdentity` | NodeId, CloudUrl, CloudGrpcUrl, SpaceId, McpServers | `0600` |

`CliCredentials` is a positional record defined in `apps/Korat.Cli/Auth/CredentialStore.cs`:

```csharp
public sealed record CliCredentials(
    string AccessToken,
    string Scope,
    DateTimeOffset ExpiresAt,
    string CloudUrl,
    string? RefreshToken = null,
    string? Issuer = null);
```

`LocalIdentity` is a mutable class defined in `apps/Korat.Cli/Commands/LocalIdentityStore.cs`:

```csharp
public sealed class LocalIdentity
{
    public string SpaceId { get; set; }      // empty until the first connect
    public string NodeId { get; set; }       // stable UUID-like identifier
    public string CloudUrl { get; set; }     // REST base URL
    public string CloudGrpcUrl { get; set; } // gRPC gateway URL (separate port)
    public List<LocalMcpServer> McpServers { get; set; }
}
```

`LocalMcpServer` records the display name, launch command, and launch arguments of each server registered via `korat mcp add`. The background service (`korat service run`) watches this list and publishes/unpublishes servers live; `korat up` also reads it for its foreground debug mode.

### config.json search paths

`KoratConfigPaths` (`apps/Korat.Cli/Config/KoratConfigPaths.cs`) defines platform-aware locations:

| Platform | Primary path | Legacy fallback |
|---|---|---|
| macOS | `~/Library/Application Support/korat/config.json` | `~/.korat/config.json` |
| Windows | `%APPDATA%\korat\config.json` | `~/.korat/config.json` |
| Linux | `$XDG_CONFIG_HOME/korat/config.json` or `~/.config/korat/config.json` | `~/.korat/config.json` |

Reads search primary then legacy; writes always go to the primary platform path. The environment variable `KORAT_CONFIG` overrides all resolution when set — tests use this seam.

The credentials file always lives at `~/.korat/credentials` regardless of platform. `KoratConfigPaths.BaseDir` returns `~/.korat`.

### How login populates both stores, and gRPC URL derivation

```mermaid
flowchart TD
    A["korat login --cloud &lt;url&gt;\n[--grpc &lt;url&gt;]"] --> B["DeviceFlowClient.LoginAsync()"]
    B --> D["GET /api/auth/me\n(Bearer token)"]
    D -->|"401 or 403"| X["exit 1\nboth files unchanged"]
    D -->|"accepted or unreachable"| C["CredentialStore.SaveAsync()\n~/.korat/credentials\nmode 0600"]
    C --> E["LoginCommand.ResolveGrpcUrl()"]
    E -->|"scheme == https"| F["https://&lt;host&gt;:8443"]
    E -->|"scheme == http"| G["http://&lt;host&gt;:5192"]
    E -->|"--grpc flag set"| H["use verbatim"]
    F --> I["LocalIdentityStore.Save()\nconfig.json\nCloudUrl + CloudGrpcUrl\nmode 0600"]
    G --> I
    H --> I
```

`LoginCommand.ResolveGrpcUrl` (in `apps/Korat.Cli/Commands/LoginCommand.cs`) applies this rule: if the cloud URL uses `https`, the gRPC gateway is on port `8443` (Fly edge + Caddy reverse-proxy — Fly cannot speak h2c upstream so gRPC cannot share port 443); if `http`, the gRPC port is `5192` (Kestrel HTTP/2-only, alongside REST on `5191` for local dev).

To point the CLI at the dev cloud:

```sh
korat login --cloud https://my.korat.dev
# gRPC derived → https://my.korat.dev:8443
```

To override the gRPC URL (e.g. during local development):

```sh
korat login --cloud http://localhost:5191 --grpc http://localhost:5192
```

### A config.json that cannot be read

The CLI creates a new identity only when no `config.json` exists. When the file
exists but cannot be read or parsed, every command that needs it leaves it
untouched, prints its path and the reason, and exits with `1`. A new identity in
its place would be a different runtime with no servers, and the ones registered on
this machine would be lost. `korat version`, `--version` and `--help` do not need
the file.

To recover, repair the file, or move it aside and run `korat login` to start over
with a new identity.

A running daemon skips a config change that it cannot parse and picks the file up
again once it is whole.

### One hub at a time

`credentials` and `config.json` both name the hub they belong to.
`NodeGatewayConnection.ConnectAsync` refuses to open a stream when their origins
(scheme, host and port) differ, so one hub never sees the token of another.

`korat login --cloud` for another hub updates both files. A running daemon then
moves to that hub by itself; `korat up` moves on its next reconnect. Editing only
`config.json` redirects nothing.

---

## 3. Login — Device Flow

`korat login` runs the OAuth 2.0 Device Authorization Grant (RFC 8628). Where it runs depends on the hub:

| Hub | Who approves and issues the token | Client class |
|---|---|---|
| Has `Sso:Issuer` | The sign-in provider. The hub only verifies the signature (see `SsoTokenValidator` and the third branch of `PolymorphicAuthResolver`) | `DeviceFlowClient` |
| Has none | The hub itself, on its page `/app/cli/authorize` | `HubSignIn` |

The CLI asks `GET /api/auth/cli/sign-in`, which answers `{"method":"provider"}` or `{"method":"hub"}`. It does not ask when `--issuer` or `$KORAT_SSO_ISSUER` names a provider. A hub that does not answer the question, for example an older one, is treated like one with a provider. The answer deliberately has no provider address: a hub must not be able to send people to an address of its choice.

`DeviceApproval` is the part that both share: it shows the code, opens the browser and polls.

### Sign-in at the hub

The hub issues a `korat_cli_…` token. It has no refresh token, because the hub extends it while it is used: it ends after 90 days without use, and after 365 days in any case (`CliTokenService`). The stored `ExpiresAt` is the second date, since only that one is final. The token appears in the console under **Account → CLI tokens**. Revoking it there or with `korat logout` closes the runtime's stream at once.

While the person decides, a hub that is busy or restarting (429, 5xx, no connection, no answer within 20 seconds) does not end the sign-in. The CLI asks again until the code expires.

### Sign-in at a provider

The flow is orchestrated by `DeviceFlowClient` in `apps/Korat.Cli/Auth/DeviceFlowClient.cs`, then `LoginCommand.ExecuteAsync` in `apps/Korat.Cli/Commands/LoginCommand.cs` wraps it to save credentials and stitch config.

The provider address lives in exactly one place, `apps/Korat.Cli/Auth/SsoSettings.cs`: `--issuer` wins, then `$KORAT_SSO_ISSUER`, then `https://id.korat.dev/`. The client id (`korat-cli`, overridable via `$KORAT_SSO_CLIENT_ID`) is **public** — a CLI on someone else's machine cannot hold a secret, so no client secret is ever sent. Only the discovery path is hard-coded; the device and token endpoints are read from the provider's discovery document.

### Sequence

```mermaid
sequenceDiagram
    participant U as User / browser
    participant CLI as korat login
    participant CS as CredentialStore
    participant IS as LocalIdentityStore
    participant IdP as Korat SSO (id.korat.dev)
    participant Cloud as Korat Cloud API

    CLI->>IdP: GET /.well-known/openid-configuration
    IdP-->>CLI: device_authorization_endpoint, token_endpoint

    CLI->>IdP: POST /connect/device (client_id, scope=openid email offline_access)
    IdP-->>CLI: device_code, user_code, verification_uri[_complete], expires_in

    CLI->>U: print verification_uri + user_code
    alt --no-browser not set
        CLI->>U: BrowserLauncher.TryOpen(verification_uri_complete)
    end

    loop poll every interval seconds (RFC 8628 §3.5)
        CLI->>IdP: POST /connect/token (grant_type=device_code, device_code, client_id)
        alt authorization_pending
            IdP-->>CLI: 400 {error: "authorization_pending"}
            note over CLI: keep polling
        else slow_down
            IdP-->>CLI: 400 {error: "slow_down"}
            note over CLI: interval += 5 s
        else approved
            IdP-->>CLI: 200 {access_token, refresh_token, scope, expires_in}
            CLI->>Cloud: GET /api/auth/me (Bearer access_token)
            alt 401 or 403
                CLI->>U: error message, exit 1, nothing saved
            else {email}, or hub not reachable
                CLI->>CS: SaveAsync(CliCredentials) → ~/.korat/credentials 0600
                CLI->>IS: Save(identity with CloudUrl + CloudGrpcUrl)
            end
        else access_denied / expired_token / invalid_grant
            IdP-->>CLI: 400 {error: "..."}
            CLI->>U: throw / error message
        end
        U-->>IdP: user approves in browser
    end
```

Key implementation details:

- **The provider does not send `interval`.** Verified live on `id.korat.dev`: the `/connect/device` response has no such field. RFC 8628 §3.2 allows that and mandates a client-side default of 5 seconds — `DeviceApproval.DefaultPollIntervalSeconds`. Without the substitution the poll loop would run with no pause at all. When the provider *does* send an interval, it wins.
- On `slow_down` the client adds 5 seconds per RFC 8628 §3.5, and the increment compounds across repeats. The loop runs until the device code's `expires_in` deadline passes.
- The four poll outcomes are told apart deliberately, because a person needs to hear something different for each: keep waiting, slow down, *you* refused, the code expired. Anything else the provider returns (live it is `invalid_grant` for a code it does not know) is reported as itself rather than dressed up as expiry.
- `BrowserLauncher.TryOpen` (in `apps/Korat.Cli/Util/BrowserLauncher.cs`) uses `open` on macOS, `xdg-open` on Linux, and `UseShellExecute = true` on Windows. Failure is swallowed; the URL is always printed independently.
- Both tokens are written via an atomic temp-file rename: `CredentialStore.SaveAsync` opens a sibling `.credentials.<random>.tmp` with `UnixCreateMode = 0600` before writing any bytes, then renames it over the final path. This eliminates the window where another local user could read them at a looser umask. A program that is stopped in between leaves that temporary file behind. The next change of the file and `korat logout` remove it. They hold `credentials.write.lock`, so it cannot belong to a program that is still writing. The publisher key and the profiles in `~/.korat/apps` are written the same way, each under its own lock.
- Before it saves anything, `LoginCommand.ExecuteAsync` asks the hub at `/api/auth/me` whether it accepts the token. On a 401 or 403 the login fails with exit code 1, and the previous credentials and configuration stay as they were. The hub gives the same answer in two situations, so the message names both: it is not configured to accept sign-ins from this provider (`Sso:Issuer`), or the provider account is not linked to a Korat account yet, which one browser sign-in at `/signin/korat` fixes. A hub that cannot be reached has rejected nothing, and the credentials are saved.
- Scope is not a CLI parameter: it is fixed at `openid email offline_access`. `email` is what lets the hub name the person; `offline_access` is what makes the provider issue a refresh token at all.

### Renewal

The access token lives hours, not forever, so `CredentialStore.LoadAsync` renews it in place: if the token is expired (or within `DeviceFlowClient.ExpiryLeeway` of expiring), it exchanges the refresh token via `grant_type=refresh_token` and saves the result. Every command already calls `LoadAsync`, so none of them has to know about expiry.

Three properties are easy to get wrong and are covered by tests:

- The provider **rolls** the refresh token — the response carries a new one and the old is dead after the exchange. Storing the old one breaks the *next* renewal, hours later, with nothing wrong at the moment of the bug.
- When renewal fails (provider unreachable, no answer within 15 seconds, session ended), the store keeps the expired credentials rather than deleting them. A provider outage must not read as "you were never logged in". `korat doctor` then reports `renewal did not succeed` rather than a bare "expired".

- Only one process renews at a time, because the second one would present a refresh token that is already dead. `LoadAsync` takes `~/.korat/credentials.lock`, reads the file again, and asks the provider only if the token is still expired. If `korat login` or `korat logout` changed the file while the provider was asked, their result stays: the last comparison and the write happen under `credentials.write.lock`, which login and logout take as well. Nobody holds that one while the provider is asked, so logout does not wait for the network. A command that does not get it within five seconds changes nothing and says so.

`up` and `service run` also hand the renewed token to the hub over the open connection (`SignInRenewal`), so the sessions on it go on. The hub ends a connection whose token has expired, so they start 15 minutes before that at most: when less than half an hour is left, they start after half of that time. If the renewal fails, they say so once and try again after a pause of at most two minutes, and of at most half of the time that is left, but not less than five seconds. In the last minute they start at once. After the hub has ended the connection they go on trying to connect, with a new token as soon as the provider gives one. They stop only when the hub turns down a sign-in that has not expired. Older hubs do not announce `accepts_sign_in_renewal` and get no token this way.

A credentials file written before the move to the provider carries no usable token under the new field names; `LoadAsync` reports it as not-logged-in and asks for `korat login`.

### Logout

`korat logout` revokes a token that the hub issued and deletes `~/.korat/credentials`. If the hub does not confirm the revocation, the file is still deleted. The command then says that the token may still be valid, names the console page where it can be revoked, and exits with 1.

A token of a provider cannot be revoked from here: the provider has **no revocation endpoint** (there is no `revocation_endpoint` in its discovery document). The command deletes the file without a request, says that the token stays valid at the cloud until it expires, and points to the provider for ending the session everywhere.

---

## 4. Runtime Lifecycle — `up` and `service`

`korat up` is a **foreground debug mode**: it keeps the local publisher runtime online, serves all registered MCP servers, and exits when the terminal closes.

`korat service install` installs an OS-managed background daemon (`korat service run`) that does the same but persists across sessions, auto-starts at login, and reconciles live when `korat mcp add` / `korat mcp remove` edits `config.json`: it publishes new servers and servers whose command changed, and unpublishes removed ones. The OS also restarts it after a crash.

Both can run at the same time. The hub uses the one that has connected last. So `korat up` serves
the apps, and the service stays connected and waits. With `--serve`, the apps can use only
that server meanwhile. At its start `korat up` says that the service is running. When `korat up` has ended,
the hub ends the connection of the service at its next heartbeat. The service connects again and serves the
apps, usually within 30 seconds. If `korat up` vanished without a word, this takes up to two minutes. The
sessions of the one that no longer serves end, and its MCP servers with them. The apps need no restart.

The service mechanism differs by OS:

| OS | Mechanism | Details |
|---|---|---|
| macOS | launchd `LaunchAgent` | `~/Library/LaunchAgents/ai.korat.node.plist`; `KeepAlive=true`; PATH captured at install. |
| Linux | `systemd --user` | `~/.config/systemd/user/korat-node.service`; `Restart=on-failure`; PATH captured at install. A service installed before the CLI wrote paths with spaces correctly keeps its old file until `korat service reinstall`. |
| Windows | Per-user Scheduled Task | Task name `KoratNode`, without administrator rights. Runs in the user's interactive session so per-user `npx`/`uvx`/`node` installs resolve correctly. Starts at sign-in, and within a minute after the daemon has ended, for example after a crash. Also runs on battery power and without a time limit. A service installed by an earlier version keeps its old settings until `korat service reinstall`. Where the Task Scheduler is not available, a registry Run entry starts the daemon at sign-in instead, and nothing restarts it after a crash. The daemon records its process id in `~/.korat/service.pid`. `service status` reads it. One daemon runs at a time: one that starts, also with `korat service run` by hand, ends the recorded one. `service uninstall` ends the recorded one as well, whatever has started it, and no other `korat` process. When Windows does not tell whether the task exists, `service uninstall` still removes the registry entry, but fails with exit code 1. |

Source: `apps/Korat.Cli/Commands/UpCommand.cs`, `apps/Korat.Cli/Commands/ServiceCommand.cs`, `apps/Korat.Cli/Gateway/NodeGatewayConnection.cs`.

### Sequence

```mermaid
sequenceDiagram
    participant Operator
    participant Up as UpCommand
    participant NGC as NodeGatewayConnection
    participant GW as Cloud NodeGatewayService (gRPC)
    participant SB as SessionBridge
    participant MCP as McpServerProcess (subprocess)

    Operator->>Up: korat up [--name N] [--serve S (optional filter)]
    Up->>Up: load CliCredentials + LocalIdentity
    Up->>Up: resolve McpServerSpecs from LocalIdentity.McpServers (all, or filtered by --serve)
    Up->>NGC: ConnectAsync(identity, nodeName, cliCreds)
    NGC->>GW: gRPC Connect() [Authorization: Bearer access_token]
    NGC->>GW: NodeHello {SpaceId, NodeId, DisplayName}
    GW-->>NGC: GatewayHello
    NGC-->>Up: NodeGatewayConnection (background ReadLoop started)
    Up->>Up: print "Publisher runtime … online"

    par Heartbeat loop (every 25 s)
        loop until cancelled or error
            Up->>NGC: SendHeartbeatAsync()
            NGC->>GW: Heartbeat {NodeId, SentAtUnixMs}
            GW-->>NGC: HeartbeatAck
        end
    and Frame dispatch loop
        loop until cancelled or error
            GW-->>NGC: Frame or CloseSession
            alt Frame
                NGC->>SB: OnFrameReceivedAsync(sessionId, bytes) — queued per session
                SB->>MCP: WriteStdinAsync(bytes)
                MCP-->>SB: stdout bytes (StdoutChunks channel)
                SB->>NGC: SendFrameAsync(sessionId, bytes, direction="server_to_client")
                NGC->>GW: RelayFrame
            else CloseSession
                SB->>MCP: DisposeAsync() (close stdin → wait 3 s → kill)
            end
        end
    end

    Operator->>Up: Ctrl+C
    Up->>Up: cts.Cancel()
    Up->>SB: DisposeAsync() (ShutdownAllAsync)
    Up->>NGC: DisposeAsync()
```

The `NodeGatewayConnection` owns a single background `ReadLoopAsync` task that demultiplexes all incoming gRPC messages into two `System.Threading.Channels` channels: `HeartbeatAck` messages go to `_heartbeatAcks`; everything else (Frame, SessionOpened, AccessPending, AccessDenied, CloseSession) goes to `_incoming`. This prevents the heartbeat path from racing with the frame-dispatch path on a shared `MoveNext()` call.

All gRPC writes are serialized through a `SemaphoreSlim _writeLock` because the gRPC request stream is not concurrency-safe.

### Limits and timeouts

`GatewayTimeouts` in `NodeGatewayConnection.cs` holds the time limits.

| What | Value | Why |
|---|---|---|
| Largest gateway message | 16 MiB payload + 64 KiB envelope | The hub's payload policy (`PayloadLimitPolicy`). gRPC's own default of 4 MB would end the stream. |
| Connect and hello | 30 s | A gateway that accepts the connection and stays silent must not block the reconnect loop. |
| Heartbeat | every 25 s, answer within 90 s | After 90 seconds the hub shows the runtime as offline. The answer queues behind frames already on their way. |
| HTTP/2 ping | after 30 s of silence, answer within 15 s | Finds a connection that died without a sign, for example while a laptop slept. |

### When the connection ends

`up` and `service run` reconnect with a growing delay after every lost or failed
connection. They read the credentials again for each attempt, which also renews
an expired token.

| What happened | What the runtime does |
|---|---|
| Stream lost, no heartbeat answer, hub not reachable | Reconnects |
| Another `korat` of this computer has connected later | Stays connected and waits. The hub ends the stream when nobody serves any more, and the runtime reconnects. |
| Hello refused | Reconnects, and prints the hub's reason with a hint to run `korat login`. The hub also refuses while it cannot check a token, so this can pass. |
| Hub ends an open stream as `Unauthenticated` (the token was revoked or expired) | Reconnects once with the credentials now on disk. If the hub refuses those too, it asks for `korat login` and exits with 1, except for the service on Windows. |

On macOS and Linux the service manager starts the daemon again after that exit, so
it comes back by itself after `korat login`. On Windows the task would start it again
every minute, and before Windows 11 24H2 each start shows a window for a moment. So
`service run` does not exit there: it looks for a new sign-in every five seconds. It
does the same when nobody is signed in at its start. `korat up` always
exits, so start it again.

### The service on Windows: no window, but a log

Windows opens a window for a console program that the Task Scheduler or the registry
entry starts, and closing it would end the service together with its MCP servers. So
both start `korat service run --background`. A service installed by an earlier version
has no `--background` and keeps its window until `korat service reinstall`.

`app.manifest` asks Windows not to open the window (`consoleAllocationPolicy`, Windows
11 24H2 and Windows Server 2025), and every command without `--background` asks for it
again where Windows would have opened it. Earlier versions of Windows do not know that
setting. There the service closes the window at its start, so it shows for about a
quarter of a second.

With `--background` the service writes to `~/.korat/logs/service.log`, and
`korat service status` names the file. It holds at most 1 MB. A full one becomes
`service.log.1` and replaces the one before. Both stay after `service uninstall`. The
log has the messages that `service run` prints in a terminal: its start, connections
that were lost, servers that could not start. It has no MCP messages and no tokens.
What an MCP server writes to stderr is left out, because the server may repeat a
request there. To see it, run `korat service run` in a terminal. It takes the place of
the running service and writes to the terminal and not to the file.

Source: `apps/Korat.Cli/Util/ConsoleWindow.cs`, `apps/Korat.Cli/Service/ServiceLog.cs`.

### Declaring servers

After each connect the daemon sends its complete server list in one
`SyncMcpServers`. The hub answers each server with an ack, or with an
`AccessDenied` whose reason names the server, for example when another runtime
already uses the name. A denied server is logged and left out; the others are
served. An older hub denies the whole list instead. Two seconds after its last
answer, `NodeServiceHost` publishes the servers that got none one by one.

### Sessions

`SessionBridge` (`apps/Korat.Cli/Mcp/SessionBridge.cs`) maintains a `ConcurrentDictionary<string, Lazy<SessionContext>>` keyed by `sessionId`. The `Lazy` with `LazyThreadSafetyMode.ExecutionAndPublication` ensures at most one `McpServerProcess` is spawned per session even under concurrent inbound frames. Each `McpServerProcess` (`apps/Korat.Cli/Mcp/McpServerProcess.cs`) runs the configured executable, redirects stdin/stdout/stderr, and runs a background stdout pump that feeds chunks into an unbounded `Channel<byte[]>`. The bridge's `StdoutToFramePumpAsync` drains this channel and sends relay frames back to the gateway. MCP server stderr is forwarded to the operator's stderr prefixed with `[mcp]`.

All sessions share one dispatch loop, so nothing on it may wait for a server.
Incoming frames go into a queue per session, and a pump per session writes them to
the server's stdin. A server that cannot start, exits, or stops reading until its
queue is full (34 MiB) closes its own session, and the bridge tells the hub why.
Other sessions are not affected.

A service manager starts the daemon with a short `PATH`. `McpServerProcess` adds
the usual tool directories (`~/.local/bin`, Homebrew, `/usr/local/bin`;
`%APPDATA%\npm` on Windows) for the server and also looks its command up there.

When korat stops, it closes the stdin of each server and ends those that are still running after
three seconds. On Windows it first looks up everything that the server has started
(`Util/WindowsProcessTree.cs`): `npx` and `uvx` take only their own child with them, and the server
behind it would not be found any more. The Windows task scheduler, the task manager and `korat service uninstall` end korat
without a warning. So that no server is left, `korat up` and the service put themselves into a
Windows job (`Util/WindowsJob.cs`), and Windows then ends everything in it. After an orderly stop they
release what is left, for example a browser that a server has opened. They do not if the end of a
server could not be confirmed, also on an earlier connection.

On Windows and Linux, `korat service reinstall` and `uninstall` change nothing and exit with 1 when an
MCP server of the service runs them. Stopping the service would end the command as well, before it is done.

Windows lets only an administrator change or remove a scheduled task that was created in a terminal opened
as administrator. In an ordinary terminal both commands say so, change nothing and exit with 1.

---

## 5. `connect` — Encrypted Access for One App

`korat connect <server> --agent <app>` is an MCP server on stdio for an app on
this computer. It passes messages to a published server on another computer,
end-to-end encrypted: the hub relays them and cannot read them.
[protocol/CRYPTO.md](../../protocol/CRYPTO.md) describes the exchange and what
the hub can still see and do.

Source: `apps/Korat.Cli/Connector/`.

### Set up once

```sh
korat connect files --agent claude --setup
```

1. The app signs in at the hub in the browser, with OAuth and its own client ID.
   It does not use the credentials of `korat login`.
2. The owner of the Space allows the app to use the server.
3. The CLI opens an encrypted session and remembers the key that signed it. Pass
   `--publisher-key` to accept only a key you already know. `korat status` prints
   it on the computer that runs the server.
4. The CLI prints the entry for the app's MCP settings.

Setup waits ten minutes for the browser. Run it again to continue, to add another
server for the same app, or after 14 days without use, when the sign-in ends.

### Run

The app starts the same command without `--setup`. Nobody can answer questions
then, so everything that needs a person ends with an MCP error that says what to
do. After a lost connection the connector opens a new session and starts the
server's MCP session again. It does not repeat a call that may have run already.

While there is no session, the connector tries again after pauses of 1, 2, 4 and
more seconds, up to 30. While a request is waiting, a pause lasts 3 seconds at
most. So after a new approval or the return of the hub the next request works,
and many requests do not cause more attempts than one does.

Each request waits for 20 seconds at most, counted from when it came. In the
first 20 seconds after the loss it also outlasts attempts that fail. Later it gets
the error of the next attempt that begins. A request that got an error, or whose
time is up, is never sent. An app that is slow to read its errors does not delay
its other requests. Only the very first attempt has no limit, because its outcome
says what the owner has to do.

The new server process gets `initialize` and `notifications/initialized` again,
but nothing that came in one array with them.

There is no plaintext mode. Without a valid handshake, with another key than the
remembered one, or after a changed, repeated or missing frame, nothing more is
sent.

### Files

| File | Contents |
|---|---|
| `~/.korat/apps/<app>.json` | The app's sign-in and the keys it trusts, by server name |
| `~/.korat/apps/<app>.lock` | Lets one process at a time renew the sign-in |
| `~/.korat/publisher-key.pem` | On the computer that runs servers: the key that signs its sessions |

Only the current user can read them. Other programs of the same user can too.
When a publisher's key changes for a good reason, for example a new computer, run
`--setup` with `--publisher-key` and the new key.

### Limits

- Only an app of the Space's owner can sign in this way. Employees of an
  organization connect through `/mcp`, where the hub can read the messages.
- Web apps such as ChatGPT connect to `/mcp` themselves and cannot use a local
  command. HTTP servers added with `mcp add-http` are called by the hub.
- `--setup` needs a browser on the same computer.

### Retired consumer modes

`connect` used to have a stdio bridge (`--bridge`), an aggregator for a whole Space
(`--space`) and a one-shot test (`--send`, `--wait-response`). All of them signed in
with the machine's one token, so the hub could not tell one app from another. The
options are gone and stop the command. Their code in `Commands/ConnectCommand.cs`
and `Mcp/Aggregation/` cannot be reached from the command line. It stays until its
tests have a new place.

---

## 6. `mcp add` — Local Registration and Cloud Publish

`korat mcp add <name> --command "<executable> [args...]"` writes to `config.json` and lets the running service know:

1. Registers the server locally in `config.json`. The background service watches this file and publishes a new server, or one whose command or encryption setting changed, without a restart.
2. If the background service is not running, prints a hint to run `korat service install`.

Source: `apps/Korat.Cli/Commands/McpAddCommand.cs`.

### Command parsing

`McpAddCommand.ShellSplit` splits the `--command` string into `(executable, remaining-arguments-string)`. It honors one layer of double-quoting for the executable token. `TokenizeArgs` then breaks the remaining-arguments string into individual tokens for the `PublishMcpServer.Args` repeated field. It follows the rules of `ProcessStartInfo.Arguments`, which starts the process, so the hub is told exactly the arguments the server receives:

```
"dotnet run --project apps/Korat.Demo.EchoMcp"
  → ShellSplit  → ("dotnet", "run --project apps/Korat.Demo.EchoMcp")
  → TokenizeArgs → ["run", "--project", "apps/Korat.Demo.EchoMcp"]

"\"my server.exe\" --port 9000"
  → ShellSplit  → ("my server.exe", "--port 9000")
  → TokenizeArgs → ["--port", "9000"]
```

The hub writes the list as one string (`McpServerDefinition.Arguments`): an argument that is empty or holds a space or a quote is put in quotes. The owner sees and approves that string, so `["my server"]` and `["my", "server"]` need separate approvals.

The server receives exactly the approved list. On Windows, launchers such as `npx` are `.cmd`
scripts that only `cmd.exe` can run, so korat quotes every argument for it: `&`, `|`, `^` and `%`
arrive as they are. A line break cannot be passed to such a script, and the server does not start.

### Encrypted-only servers

`--encrypted-only` limits a server to [`korat connect`](#5-connect--encrypted-access-for-one-app).
The service on this computer refuses every other session, whatever the hub asks for.
A running service applies the setting at once and closes the server's plaintext
sessions.

It also tells the hub, which then leaves the server out of everything that ends in
the hub: the `/mcp` endpoint, the setup catalog and publications for an organization.
Existing permissions stay, and the owner does not have to approve the server again.

Adding the server again keeps the setting. Turn it off with `--encrypted-only=false`.

A CLI from before this setting does not know it. If you go back to one on this computer, it
serves the server to every app that the owner approves, encrypted or not, and removes the
setting when it next saves `config.json`. After the upgrade, add the server again with
`--encrypted-only`.

### Cloud publish flow

```mermaid
sequenceDiagram
    participant CLI as korat mcp add
    participant IS as LocalIdentityStore
    participant D as korat service run
    participant GW as NodeGatewayService (gRPC)

    CLI->>IS: LoadOrCreate() → identity
    CLI->>IS: upsert LocalMcpServer, Save()
    CLI->>CLI: print result and exit
    IS-->>D: config.json changed (ConfigWatcher, 500 ms debounce)
    D->>GW: PublishMcpServer {RequestId, NodeId, DisplayName, Command, Args[], EncryptedOnly}
    alt accepted
        GW-->>D: PublishMcpServerAck {RequestId, McpServerId}
        D->>D: route sessions for McpServerId to the new command
    else refused
        GW-->>D: AccessDenied {RequestId, Reason}
        D->>D: log the reason, keep the previous command if there was one
    end
```

`mcp add` itself does not contact the hub. Whether the hub accepted the server shows
in the daemon's log and in `korat mcp list`. Publishing an existing name again
keeps the server's ID.

The local config upsert uses case-insensitive name matching (`FindIndex` with `OrdinalIgnoreCase`) so re-running `mcp add` with the same name updates the existing entry rather than appending a duplicate.

### Restoring a deleted server

Deleting a server in the web UI is durable — the cloud writes a delete-tombstone and refuses to re-create that `(node, name)` even if the publishing node still has it in `config.json` and re-declares it on reconnect. To bring it back:

1. `korat mcp remove <name>` — drops the server from this node's `config.json`; the next `SyncMcpServers` call omits the name and the cloud clears the tombstone.
2. `korat mcp add <name> --command "..."` — re-declares the name; since the tombstone is gone, the cloud creates a fresh server record.

> **Note:** tombstone name-matching is case-sensitive (the cloud stores and compares names with `StringComparer.Ordinal`). Use the exact display name you registered with `mcp add`.

### `mcp list` — local (💻) + cloud (☁️) status

`korat mcp list` merges **two independent views** of each server and shows only the applicable legs:

- **💻 local daemon leg** — shown ONLY for servers *this machine* publishes (present in this machine's `config.json`):
  - `💻:✅` served — in local config **and** the publisher runtime is running.
  - `💻:⏸` declared but the daemon is not running (install/start it with `korat service install`).
- **☁️ cloud leg** — from `GET /api/space`, shown for every server:
  - `☁️:✅` available — `Published`, asserted, and the publisher runtime has a fresh heartbeat; an HTTP server is available from its own state because it has no publisher runtime.
  - `☁️:💤` unavailable — Published but the publisher is offline or no longer asserting it.
  - `☁️:⛔` disabled — taken out of service by the owner (re-enable in the console).
  - `☁️:🔒` needs reauthorization — reconnect the HTTP server's OAuth grant.
  - `☁️:—` not in the cloud catalog (declared locally but never published — e.g. daemon down).

Example on a machine that publishes `everything` while `work_mac_fs_home_dir` is published by *another* machine:

```
everything            💻:✅  ☁️:✅
work_mac_fs_home_dir  ☁️:✅
```

The 💻 leg is always "from this machine's point of view": the same server shows
`💻:✅` on its publisher machine and only `☁️:…` elsewhere. `--ids` exposes the
identifier needed by ID-based commands; JSON always includes it. Effective
availability uses the same server time and stale-heartbeat threshold as the
console.

Implementation: `McpListCommand` deserializes `/api/space` (camelCase) into `SpaceOverviewResponse` via the source-gen `KoratCliJsonContext`, which sets `PropertyNameCaseInsensitive = true` so the camelCase API binds to the PascalCase DTOs (the local `config.json` is PascalCase and round-trips unchanged). The local view comes from `LocalIdentityStore.LoadOrCreate()` + `IServiceController.GetStatusAsync()`.

---

## 7. `upgrade` — Self-Updating Binary

`korat upgrade [--yes]` downloads the latest release, verifies its SHA-256 digest, and atomically self-replaces the running binary. Source: `apps/Korat.Cli/Commands/UpgradeCommand.cs`.

```mermaid
flowchart TD
    A["korat upgrade"] --> B["HEAD https://github.com/.../releases/latest/download/SHA256SUMS\n(AllowAutoRedirect=false)"]
    B --> C["Parse Location header → latestVersion e.g. v0.1.2"]
    C --> D{"currentVersion == latestVersion?"}
    D -->|yes| E["print 'Already on latest'"]
    D -->|no| P{"a program of its own?"}
    P -->|"no, .NET runs it"| DOTNET["exit 1"]
    P -->|yes| F["print upgrade notice"]
    F --> G{"--yes?"}
    G -->|no| H["read the answer from the terminal → y/N"]
    H -->|cancelled| END
    G -->|yes| I["DetectPlatform()\nos=darwin/linux/win arch=arm64/x64"]
    H -->|confirmed| I
    I --> J["Download korat-cli-&lt;ver&gt;-&lt;platform&gt;.tar.gz (Windows: .zip) + SHA256SUMS\nfrom GitHub releases"]
    J --> K["SHA256.HashData(assetBytes)\ncompare vs ParseSha256Sums(sumsContent, assetName)"]
    K -->|mismatch| FAIL["exit 1 SHA-256 mismatch"]
    K -->|match| W{"Windows?"}
    W -->|yes| X["ProgramExchange.Replace\nrefused: exit 1, the old program stays"]
    X --> O
    W -->|no| L{"isHomebrew?"}
    L -->|yes| BREW["print 'brew upgrade korat'  exit 1"]
    L -->|no| M["Extract Korat.Cli from tar.gz → Environment.ProcessPath.new"]
    M --> N["File.Move(.new, processPath, overwrite:true)\nchmod 755 (macOS/Linux)\nxattr -d com.apple.quarantine (macOS only)"]
    N --> O["print 'Upgrade complete'"]
```

Key implementation details:

- **Version resolution**: a `HEAD` request to `https://github.com/korat-ai/mcp-hub/releases/latest/download/SHA256SUMS` with `AllowAutoRedirect = false` follows a 302 redirect whose `Location` header contains the concrete version tag. This avoids the GitHub API and its 60 req/hr anonymous rate limit.
- **Homebrew guard**: if `Environment.ProcessPath` contains `/Cellar/`, starts with `/opt/homebrew/`, or starts with `/usr/local/`, the binary was installed via Homebrew. Self-replacing it would corrupt Homebrew's package manifest. The user is directed to `brew upgrade korat` instead.
- **Atomic replace**: the binary is extracted to `<dir>/korat.new` in the same directory as the running binary, then renamed over the final path with `File.Move(..., overwrite: true)`. On POSIX, rename is atomic at the filesystem level.
- **While korat runs**: a released korat is one file, and .NET reads each part of the program from it when the part is first needed. After the replacement it would look for the rest in the new file and not find it. `service run`, `up` and `connect` therefore load the whole program when they start (`Util/ProgramFile.cs`, some 40 ms). They go on with the old version, also when an installer or a package manager replaces the file.
- **Starting during a replacement.** Wait for the installer to finish before starting another command. If the program file changes while .NET is still loading it, that command can fail at startup even when the replacement file is complete. This window also applies to the commands above until they finish loading.
- **Background service**: if it is installed, `korat upgrade` and the installers say that it is still the version before, if it runs, and that `korat service reinstall` starts the new one. They do not restart it, because that ends the sessions that are open.
- **Back to an earlier version**: a pinned installation (`KORAT_VERSION`) can also install an older korat. On Windows the installed service is then started with an option that versions before `--background` do not know. Once it has ended, it does not start again until `korat service reinstall`, which ends the sessions that are open. On Linux the older korat starts as usual.
- **macOS quarantine**: after extraction, `xattr -d com.apple.quarantine` removes the Gatekeeper quarantine attribute set by `curl`. Non-zero exit is silently ignored (attribute may not exist on a re-downloaded file).
- **Confirmation**: without `--yes`, the CLI opens `/dev/tty` directly (not stdin) on macOS/Linux so the prompt works even when stdin is redirected. On Windows, `Console.ReadLine()` is used (interactive terminal); stdin-redirected invocations must pass `--yes`.
- **Windows**: a program that runs can be neither overwritten nor removed there. `ProgramExchange` writes the new one beside it as `korat.exe.<id>.new`, gives the old one the second name `korat.exe.<id>.old`, and then moves the name `korat.exe` to the new one in a single step, as `install.ps1` does. If it is stopped before that step, `korat.exe` is still the old program. If Windows refuses a step, for example because a virus scanner holds the file, the old program stays and the exit code is 1. The `.old` file stays as long as a korat runs from it, at first the update itself. The next `korat upgrade` removes it, also when there is nothing newer, and so does the next installation.
- **Started through .NET**: `dotnet Korat.Cli.dll upgrade` changes no files, because the program of the process is then the one of .NET (`ProgramFile.Own`). If there is something newer, it exits with 1 before it asks or downloads.
- **Version normalization**: version comparison strips a leading `v` and build metadata after `+`. `v0.1.2+abc1234` compares equal to `v0.1.2+xyz9999`.

`DetectPlatform()` returns one of `darwin-arm64`, `darwin-x64`, `linux-arm64`, `linux-x64`, or `win-x64`, which Windows on ARM runs as well. Unsupported OSes cause `Environment.Exit(1)` with a descriptive message.

---

## 8. Distribution Pipeline

The CLI ships as a single-file, trimmed, self-contained .NET binary. No runtime installation is required on end-user machines.

### Build configuration

`dotnet publish` flags used in CI (`.github/workflows/release.yml`):

```
dotnet publish apps/Korat.Cli -c Release -r <rid> \
  --self-contained \
  -p:PublishSingleFile=true \
  -p:PublishTrimmed=true \
  -p:Version=<semver> \
  -p:InformationalVersion=<semver>+<sha7>
```

The `InformationalVersion` embeds the 7-character commit SHA; `korat version` reads it from `AssemblyInformationalVersionAttribute`.

### Platform matrix

| RID | Platform identifier | Build runner | Smoke runner | Notes |
|---|---|---|---|---|
| `osx-arm64` | `darwin-arm64` | `macos-14` | `macos-14` | Native Apple Silicon |
| `osx-x64` | `darwin-x64` | `macos-14` | `macos-14` | Cross-compiled on Apple Silicon; runs under Rosetta 2 in smoke |
| `linux-x64` | `linux-x64` | `ubuntu-24.04` | `ubuntu-24.04` | Native |
| `linux-arm64` | `linux-arm64` | `ubuntu-24.04` | `ubuntu-24.04-arm` | Cross-compiled on x64 (avoids Grpc.Tools protoc segfault on native arm64 runner) |
| `win-x64` | `win-x64` | `windows-latest` | `windows-latest` | Native; produces `.zip` (not `.tar.gz`); no codesign |

macOS binaries receive an ad-hoc codesign (`codesign --force -s -`) after publish. The `--force` flag is required because the .NET SDK auto-signs `osx-arm64` single-file output at publish time. Windows binaries are not codesigned.

Unix platforms produce `korat-cli-<tag>-<platform>.tar.gz` containing a single entry named `Korat.Cli`. The Windows platform produces `korat-cli-<tag>-win-x64.zip` containing `Korat.Cli.exe`.

### Release and distribution pipeline

```mermaid
flowchart TD
    TAG["git push tag v*"] --> BUILD["build job (4 × matrix)\ndotnet publish → tar.gz → upload artifact"]
    BUILD --> SMOKE["smoke job (4 × matrix)\nextract binary → verify version string"]
    SMOKE --> RELEASE["release job\ndownload all artifacts\nsha256sum → SHA256SUMS\ncreate GitHub release with tar.gz + SHA256SUMS"]
    RELEASE --> BUMPTAP["bump-tap job (stable tags only)\ncheckout korat-ai/homebrew-tap\nupdate Formula/korat.rb (version + urls + sha256s)\nopen PR via peter-evans/create-pull-request"]
    RELEASE --> INSTALL["get.korat.ai/install.sh\n(served from Cloudflare Worker,\nsynced from korat-ai/homebrew-tap)"]

    INSTALL --> USER["curl -fsSL https://get.korat.ai/install.sh | sh"]
    BREW["brew tap korat-ai/tap\nbrew install korat"] --> BUMPTAP
```

The pipeline runs only on `v*` tag pushes or `workflow_dispatch`. Branch pushes trigger only the `verify-served-script` job, which checks byte-identity of the served `install.sh` against `scripts/install.sh` in the repo.

Smoke tests are intentionally lightweight: they only verify that each platform binary starts and reports the correct version string. The live relay round-trip is verified manually post-release (`korat login → korat up → korat connect`). A pre-issued CLI token secret is needed to automate this in CI — see specs/008.

Pre-release tags (containing `-`, e.g. `v0.2.0-beta.1`) create a GitHub pre-release but skip the `bump-tap` job, so Homebrew users only see stable versions.

### One-line installer — macOS / Linux (`scripts/install.sh`)

Served at `https://get.korat.ai/install.sh`:

```sh
curl -fsSL https://get.korat.ai/install.sh | sh
```

The script:
1. Detects OS and architecture (uname -s / uname -m).
2. Resolves the latest version via a GitHub redirect (no API call).
3. Downloads `korat-cli-<version>-<platform>.tar.gz` and `SHA256SUMS`.
4. Verifies SHA-256 (mandatory, no skip path; uses `sha256sum` or `shasum`).
5. Extracts to `$KORAT_INSTALL_DIR` (default `~/.korat/bin`), renames `Korat.Cli` → `korat`, sets `chmod +x`.
6. On macOS: removes `com.apple.quarantine` xattr.
7. After an update: names `korat service reinstall` if the background service is installed.
8. Prints a PATH hint.

Environment overrides: `KORAT_VERSION` (default `latest`), `KORAT_INSTALL_DIR` (default `~/.korat/bin`).

### One-line installer — Windows (`scripts/install.ps1`)

Served at `https://get.korat.ai/install.ps1`. Run from PowerShell (Windows 10/11):

```powershell
irm https://get.korat.ai/install.ps1 | iex
```

The script:
1. Detects architecture (x64 only; arm64 is a noted follow-up).
2. Resolves the latest stable version via a GitHub redirect.
3. Downloads `korat-cli-<version>-win-x64.zip` and `SHA256SUMS`.
4. Verifies SHA-256 using `Get-FileHash` (mandatory, no skip path).
5. Extracts `Korat.Cli.exe` to `%LOCALAPPDATA%\Programs\korat`, renames to `korat.exe`. Windows does not let a running program be overwritten. An update gives it a second name, `korat.exe.<random>.old`, and then lets `korat.exe` lead to the new file, in a single step of Windows. So `korat.exe` is the old or the new program at every moment, also when the script is stopped. When Windows refuses the step, the script fails and the old program stays. The next installation removes the files with exactly these names that nothing uses any more.
6. After an update: names `korat service reinstall` if the background service is installed.
7. Adds the install directory to the user-scope `Path` registry entry (persisted; no admin required).
8. Prints next steps.

To use the `-Dev` pre-release channel:

```powershell
& ([scriptblock]::Create((irm https://get.korat.ai/install.ps1))) -Dev
```

Environment overrides: `$env:KORAT_VERSION` (default `latest`), `$env:KORAT_INSTALL_DIR` (default `%LOCALAPPDATA%\Programs\korat`), `$env:KORAT_CHANNEL` (`stable` | `dev`).

### Homebrew tap

```sh
brew tap korat-ai/tap
brew install korat
```

The Formula lives in `korat-ai/homebrew-tap`. The `bump-tap` CI job opens a PR against it after each stable release, updating `version`, the download URLs, and both SHA-256 digests (arm64 and x64). The Formula installs the binary with `bin.install "Korat.Cli" => "korat"`.

When installed via Homebrew, `korat upgrade` detects the path (contains `/Cellar/`, starts with `/opt/homebrew/` or `/usr/local/`) and defers to `brew upgrade korat`.

---

## 9. Testing

Tests live in `tests/Korat.Cli.Tests/` and use xUnit 2.9. The project references `apps/Korat.Cli` directly and can access `internal` members via `InternalsVisibleTo` in `Korat.Cli.csproj`.

### Where to look

| Files | What they cover |
|---|---|
| `LoginCommandTests`, `DeviceFlowClientTests`, `CredentialStoreTests`, `FreshBearerHandlerTests` | Sign-in, renewal, logout, and what is stored |
| `LocalConfigTests`, `ResolvedSpaceIdTests` | `config.json`: unreadable files, the Space id |
| `ExitCodeTests`, `LaunchdInstallTests`, `ScheduledTaskControllerTests`, `ServiceProcessFileTests` | Exit codes and the OS services |
| `UpBesideServiceTests` | What `korat up` says when the service runs |
| `LinuxServiceTests`, `WindowsServiceTests` | The installed service with the real systemd and Task Scheduler, see below |
| `UpdateTests` | An update while korat runs, see below |
| `GatewayConnectionTests` | Message size, hello, heartbeat and ping limits of the gateway stream |
| `PublisherLoopTests` | The reconnect loops of `service run` and `up` |
| `NodeServiceHost*Tests` | Sync, publish and live reconcile |
| `SessionBridge*Tests`, `McpServerProcessTests`, `PublisherProcessExitTests`, `MemberPublisherDispatchTests` | Relay sessions and server processes |
| `LauncherTests` | Servers that start with the real `npx` and `uvx`, see below |
| `E2e*Tests` | The encryption handshake and its failure modes |
| `McpAddCommandTests`, `ConnectCommandResolveTests`, `UpgradeCommandTests` | Parsing, name resolution, self-update |

Two helpers go beyond a single process:

- `FakeHub` runs the hub's side of the protocol on loopback: REST on one port and a
  real gRPC gateway on another. A test overrides only the answers it cares about.
- `KoratHome` starts the built `korat` executable in an isolated home directory. Use
  it for what an in-process test cannot show, such as exit codes, stderr, and
  whether a process survives.

### Running the tests

```sh
# From repo root — run all CLI tests
dotnet test tests/Korat.Cli.Tests/

# With coverage (requires coverlet)
dotnet test tests/Korat.Cli.Tests/ \
  --collect:"XPlat Code Coverage"

# Filter to a single class
dotnet test tests/Korat.Cli.Tests/ \
  --filter "FullyQualifiedName~DeviceFlowClientTests"
```

`LinuxServiceTests` is skipped there. It installs the service for the user who runs it, so it needs a user of its own. [`tests/service/check_linux_service.sh`](../../tests/service/check_linux_service.sh) builds the program as it is released, creates that user, runs the tests and removes the user again. Run it only on a machine that is thrown away, as the [workflow](../../.github/workflows/test-linux-service.yml) does. The same goes for `WindowsServiceTests` and [`tests/service/check_windows_service.ps1`](../../tests/service/check_windows_service.ps1), which installs the service for the user who runs it.

Both also take the checkout of an earlier version. They update an installed service from it to the current version and back. After each change they check three things one by one: the session that is open, the next start by the system, and `korat service reinstall`. The workflows pin the commit:

```sh
git worktree add ../earlier 71c051f0794b85164277186ddf521436c9a79547
tests/service/check_linux_service.sh ../earlier --throw-away-machine
```

`UpdateTests` is skipped there too. [`tests/update/check_update.sh`](../../tests/update/check_update.sh) builds two versions as they are released and runs it, together with the update of an app in `ConnectorSetupTests`. The installers and `korat upgrade` keep their addresses. A proxy that only these tests know leads them to a made-up release on the same machine (`MadeUpRelease`). On Windows `install.ps1` changes the `PATH` of the user, and the machine trusts the certificate of the made-up release during a step, so run it there only on a machine that is thrown away, as an administrator. The update of the installed service is in the service checks.

`LauncherTests` needs `npx`, `uvx` and the two small servers from `tests/launchers`, and is skipped without them. The [workflow](../../.github/workflows/test-launchers.yml) pins the versions. To run it yourself:

```sh
mkdir /tmp/launchers
npm pack ./tests/launchers/npm --pack-destination /tmp/launchers
uv build --wheel tests/launchers/python --out-dir /tmp/launchers
KORAT_TEST_LAUNCHERS=/tmp/launchers dotnet test tests/Korat.Cli.Tests --filter FullyQualifiedName~LauncherTests
```

The launchers keep their files in that directory and do not use the network during the test.

Other tests use in-process stub `HttpMessageHandler` implementations (`QueueHandler`, `CallbackHandler` defined in `LoginCommandTests`) and temp directories (`Path.GetTempPath()` + random name) so the real `~/.korat` is never touched. All tests that require specific platform behavior (Unix file modes, `DetectPlatform` on Windows) skip gracefully on unsupported hosts.

---

## Cross-links

- Architecture overview: [ARCHITECTURE.md](../../ARCHITECTURE.md)
- Claude Desktop integration: [docs/claude-desktop-integration.md](../claude-desktop-integration.md)
- Fly deployment and secrets: docs/deployment-fly.md
- Getting started for users: [docs/getting-started-user.en.md](../getting-started-user.en.md)
