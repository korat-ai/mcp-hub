# Korat developer architecture

**Audience:** contributors changing the Cloud, CLI, console, persistence, or
relay protocol.

Read [../../ARCHITECTURE.md](../../ARCHITECTURE.md) first. It is the
source-of-truth product and system overview; this document maps that model to
code.

## Repository map

```text
apps/
  Korat.Cloud/              ASP.NET host, auth, API, Orleans silo, gRPC relay
  Korat.App/                React browser console
  Korat.Cli/                operator CLI, publisher runtime, consumer bridge
  Korat.Demo.EchoMcp/       deterministic MCP subprocess used by tests

src/
  Korat.Domain/             entities, IDs, state and presence rules
  Korat.GrainInterfaces/    Orleans contracts
  Korat.Grains/             distributed control-plane behavior
  Korat.Persistence/        EF Core/PostgreSQL metadata
  Korat.Protocol/           protobuf, frame limits, optional E2E
  Korat.Mcp/                shared MCP plumbing
  Korat.Marketing.*/        marketing-site/domain support compiled into Cloud

tests/
  Korat.Domain.Tests/
  Korat.Protocol.Tests/
  Korat.Cli.Tests/
  Korat.Persistence.Tests/
  Korat.Auth.Tests/
  Korat.Cloud.ContractTests/
  Korat.Cloud.IntegrationTests/
```

`Korat.slnx` contains the current build and unit/integration projects. The SPA
is an npm project; a Cloud release build invokes its Vite build and copies the
output under `apps/Korat.Cloud/wwwroot/app`.

## Entry points

- `apps/Korat.Cloud/Program.cs` configures Kestrel, auth, persistence, Orleans,
  gRPC, REST endpoints, observability, and SPA hosting.
- `apps/Korat.Cloud/Gateways/NodeGatewayService.cs` owns the bidirectional node
  stream and frame/control-message adapters.
- `apps/Korat.Cloud/Gateways/Admission/SessionAdmission.cs` is the shared
  admission policy for gRPC consumers and Space-MCP consumers.
- `apps/Korat.Cloud/Web/Endpoints.cs` contains the core owner-facing Space,
  server, access-request, permission, and activity projections.
- `apps/Korat.Cloud/Mcp/Space/` contains the aggregated Space-MCP endpoint and
  backend-session adapter.
- `apps/Korat.Cli/Program.cs` registers the CLI command tree.
- `apps/Korat.Cli/Service/NodeServiceHost.cs` runs the publisher runtime.
- `apps/Korat.Cli/Commands/ConnectCommand.cs` and bridge helpers implement MCP
  client consumption.
- `apps/Korat.App/src/routes/` contains file-based console routes.

## Domain and persistence

The relay model lives in `src/Korat.Domain/Entities/Entities.cs`:

```text
Space
  ├─ Node                 public term: runtime
  ├─ McpServer
  ├─ AgentClient          public term: consumer
  ├─ AccessRequest
  ├─ Grant                public term: permission
  └─ Session              public console section: activity
```

Strongly typed IDs prevent accidental cross-entity substitution in .NET.
PostgreSQL records use flattened IDs; REST projections may expose either an
`{ value }` ID struct or a plain string. Frontend DTOs must match the actual
projection rather than assuming one universal shape.

`IMetadataRepository` is the persistence abstraction. Orleans grains are the
normal read/write boundary for control-plane behavior:

- `SpaceGrain` scopes collection operations and approvals.
- `NodeGrain` owns connection presence and capabilities.
- `McpServerGrain` owns publication, disable/enable, assertion, HTTP config, and
  OAuth-recovery state. Disabling also closes the server's open sessions, on
  every instance. A session that opens meanwhile looks at the server again after
  it is saved, and is closed before the app learns its ID. Both disabling and
  enabling restart the proxy of an HTTP server, which reads the server only once.
  If the restart fails, disabling goes on, and enabling leaves the server disabled.
- `AgentClientGrain` owns the durable consumer-to-runtime binding.
- `SessionGrain` owns lifecycle, route participants, and byte counters. When it
  restarts, it closes its session and tells nobody, and so does the reaper of
  abandoned sessions. The instances go on using that route until their next check,
  however late it is. So disabling a server and revoking a permission also end the
  sessions that were closed this way since the oldest running instance started.
  Routes are kept only in memory, so no instance can know an earlier one.

Do not add a direct repository read in a web/gateway path when the relevant
grain contract already provides the scoped operation.

## Identity and isolation

A browser owner authenticates with a Korat session cookie. CLI/runtime
processes authenticate with a revocable bearer credential and prove their node
identity during Hello.

Space isolation is enforced at every entry point:

- Owner REST endpoints resolve the authenticated user's default Space.
- Space grain keys scope collection reads and writes.
- Session admission loads a target server, then checks the consumer Space
  before disclosing `Disabled` or `NeedsReauth`.
- Cross-Space lookups use `NotFound` to avoid an existence/state oracle.

Consumer identities are bound trust-on-first-use:

- A normal gRPC consumer binds to its requesting runtime.
- A Space-MCP consumer is server-minted in the `cagg_` namespace and binds to
  `cagg-sentinel`.
- Normal consumers cannot present a `cagg_` identity, and server-minted
  consumers cannot escape that namespace.

Display names are informational. They never authorize a request.

## Presence and projections

`NodePresenceRules` is the .NET source of truth for effective runtime presence.
`apps/Korat.App/src/lib/presence.ts` and
`NodesCommand.DeriveEffectiveStatus` mirror it with server-clock correction.

An `Online` row with no heartbeat timestamp is offline. A timestamp at or past
the stale threshold is offline.

`SessionPresenceRules` handles special session participants:

- runtime-to-runtime sessions require both real runtime rows online;
- `http_cloud` sessions do not require a publisher runtime;
- Space-MCP sessions do not require a sentinel runtime row.

The `/api/sessions` endpoint projects `effectiveStatus` without mutating stored
session lifecycle state.

## Server transports

### Local stdio

The publisher runtime sends its configured MCP server set to the Cloud. A row is
available only when it is `Published`, still asserted by the latest sync, and
its publisher runtime has fresh presence.

The runtime launches the server subprocess and pumps newline-delimited MCP
JSON-RPC between stdio and relay frames.

### HTTP cloud

An `http_cloud` server has no publisher `Node`. The Cloud validates outbound URL
and auth configuration, stores secrets/tokens through the envelope-crypto path,
and proxies MCP traffic.

OAuth failures can move the server to `NeedsReauth`, which is distinct from a
generic unavailable state and blocks new sessions until the owner reconnects.

The owner can change such a server in place. A permission belongs to the address
and the way of signing in, not to the name or the key:

| Change | Permissions and open sessions | Stored key or sign-in |
|---|---|---|
| Name | Stay | Stays |
| Another address on the same host | Suspended and closed | A key stays, a sign-in has to be repeated |
| Another host | Suspended and closed | The old key is not sent there, so a new one has to be entered or the old one removed. A sign-in has to be repeated |
| Sign-in method or header name | Suspended and closed | A key stays unless it is removed too, a sign-in is removed |
| New key | Stay | Replaced |
| Client ID or client secret of a provider | Stay | Used until the new sign-in is finished |

The hub renews a sign-in while the server is in use. The result is stored only
in place of the sign-in that was renewed. So a late answer of the provider,
also a refusal, does not undo what the owner has chosen in the meantime.

A name that is taken refuses the whole change before anything is saved. Employees
use a published revision of a server. Every change in this table makes another
revision, which the owner has to publish again.

### Space-MCP

The Space-MCP endpoint presents multiple approved backend servers behind one
MCP connection. Its consumer is a durable, server-minted identity. Backend
sessions are cloud-terminated and cannot use runtime-to-runtime E2E.

The aggregator negotiates backend capabilities before discovery, so a
resource-only or prompt-only server does not need to implement tools. Backend
catalog pages are collected with size/page limits. Resource URIs and prompt
names identify their source server; requests are routed only to an approved
server in the session's Space. A read never makes the Cloud fetch an arbitrary
URI. Permissions are checked again before returning content received after an
await, including after a permission or server-definition change.

`McpContentCatalog` preserves resource/template/prompt metadata and namespaces
MCP-managed resource links in results, leaving direct HTTP/HTTPS links unchanged.
`SpaceBackendSession` handles
upstream discovery and notifications. The session grain coalesces catalog
invalidations and subscribed-resource updates; the HTTP dispatcher carries
them over its GET SSE stream. Subscriptions belong to one MCP session, not to
the whole Space. [MCP content](../mcp-content.md) documents the client contract.

## Relay routing and confidentiality

`SessionRoutingTable` owns writers for streams connected to one Cloud instance.
The session control plane supplies the authoritative peer; a sender-provided
target is never trusted.

- Local peer: direct writer fast path.
- Remote peer: Core NATS backplane.
- No NATS: local-development fallback, requiring both runtime peers on one
  Cloud instance.

A publisher that lost its network connects anew while an instance may still hold
its earlier stream. The newest stream takes over, and it announces that on the
backplane to the other instances. The sessions of the earlier stream end, and
their apps hear it: the publisher has stopped the servers of those sessions and
cannot go on with them. A request that was under way is never sent again.

The node's grain decides which stream is the newest: it gives every connection a
later time than the last one, and the announcement carries that time. So the
order in which the announcements arrive does not matter. NATS delivers a message
at most once, so the announcement goes out again with every heartbeat of the
publisher. An instance that missed it stops using the earlier stream after 25
seconds at the latest. When a stream ends, its cleanup ends the sessions of this
stream only, and the grain marks the node offline only if no newer connection
has replaced it. A restart makes the grain forget the connection. It then compares
the time when the node was last seen, which the stream has kept. If the node has been
seen since, the cleanup leaves the status and the other sessions alone.
A new stream asks the grain before it takes its place. Until the answer has come,
and also when it does not come, it ends no session.

The earlier stream may stay open, because two programs of one computer can run at the
same time: the service and `korat up`. The instance tells the replaced program that its
sessions are over, so that it stops their servers. After that the program waits. Its
heartbeats are answered, but they change neither the node's status nor the time when it
was last seen, and the instance refuses its list of servers. It gets no work and cannot
renew any. It can still confirm that work which it had started has stopped.

With each heartbeat the grain also looks whether somebody serves. The newer program may
have ended, or have been silent for so long that the node counts as offline
(`NodePresenceRules`, 90 seconds). Then the instance ends the waiting stream, and the
program connects again as a new publisher. A heartbeat alone never gives it the place
back. It serves again within 30 seconds after the regular end of the newer program, and within
two minutes after a silent one.

Sessions of `korat connect` are end-to-end encrypted with keys from an ECDH
exchange that the publisher signs. HTTP and Space-MCP legs terminate at the Cloud
and are intentionally not described as end-to-end encrypted.

No relay payload is persisted. Telemetry must use explicit safe metadata and
byte counts. Be careful when changing plaintext inspection: E2E frames
offer only their permitted cleartext metadata to the Cloud.

## Browser console

The default console has five core sections:

```text
Overview · MCP servers · Access · Activity · Runtimes
```

`Access` groups permission grants and connected Space-MCP OAuth clients.
Synthetic consumer nodes are excluded from runtime counts and onboarding.
Server cards/counts use derived availability, not stored `Published` alone.

The optional agent-platform navigation is controlled at build time by
`VITE_ENABLE_AGENT_PLATFORM=true`. Direct routes and backend contracts remain
available for compatible deployments.

Relevant frontend files:

- `src/types/api.ts` — REST contracts.
- `src/lib/presence.ts` — presence and availability.
- `src/lib/features.ts` — optional module flags.
- `src/components/layout/AppShell.tsx` and `MobileTabBar.tsx` — navigation.
- `src/routes/index.tsx` — overview counts and onboarding.
- `src/routes/grants.tsx` / `connected-apps.tsx` — Access area.
- `src/routes/sessions.tsx` — activity.
- `src/routes/nodes*.tsx` — owner-facing runtime views.

## Local development topology

```text
localhost:5191  REST + auth + SPA
localhost:5192  gRPC runtime gateway (h2c)
localhost:5432  PostgreSQL from docker compose
```

```bash
docker compose up -d
dotnet run --project apps/Korat.Cloud

cd apps/Korat.App
npm ci
npm run dev
```

The Cloud's two local ports are deliberate: plaintext Kestrel cannot multiplex
the REST HTTP/1.1 and prior-knowledge h2c workloads on one listener in this
configuration.

## Verification

Use the narrowest test first, then the solution/CI gate:

```bash
dotnet test tests/Korat.Domain.Tests
dotnet test tests/Korat.Cli.Tests
dotnet test tests/Korat.Cloud.ContractTests
dotnet test tests/Korat.Cloud.IntegrationTests
dotnet build Korat.slnx -c Release

cd apps/Korat.App
npm run build
npm test
npm run lint
```

Persistence/auth tests require Docker. A production-shaped change should also
build the Dockerfile and consider trimmed CLI warnings.
