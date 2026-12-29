# Runtime and operations

Proposed runtime contracts for [organization access](README.md). Preserve
the ASP.NET Core host, Orleans control plane, PostgreSQL metadata, local
stream routing and Core NATS delivery between gateways. NATS notifications
may accelerate cleanup. Durable policy and pending work must survive losing
the backplane.

## Publisher compatibility

The current wire authority is [node-gateway.proto](../../protocol/node-gateway.proto).
The [.NET publisher](../../apps/Korat.Cli/Service/NodeServiceHost.cs) remains
the reference. A lightweight runtime or embedded SDK must declare the subset
it implements and reject incompatible modes.

At the baseline, [the gateway](../../apps/Korat.Cloud/Gateways/NodeGatewayService.cs)
requires a valid bearer and resolves the user's default Space. The legacy
HMAC fallback described in earlier protocol notes cannot enroll a publisher.
A non-default organization Space needs a new scoped enrollment path. Sending
a different Space in a hello cannot select it.

| Phase | Established interface | Proposed organization requirement |
| --- | --- | --- |
| Connect | `korat.relay.v1.NodeGatewayService.Connect`, one `NodeHello`, then `GatewayHello` | Use TLS and an independently enrolled publisher credential scoped to one Space and node. Resolve the Space server-side. Stop on an unexpected binding. |
| Register | `PublishMcpServer` or `SyncMcpServers`, then `PublishMcpServerAck` | Authorize the actor as publisher. Sync only a complete, validated configuration for that node. Map assigned service IDs to locally approved launch profiles or typed handlers. |
| Serve | Heartbeat, admitted session, bounded `RelayFrame` messages | Verify session, direction, service, sequence and size before delivery. Reject unsupported framing or encryption. No relay message can specify a local command. |
| Stop | `CloseSession`, stream disconnect or loss of authorization | Cancel pending work, stop children within a deadline, discard per-session state and release capacity. Reauthenticate and reconcile on reconnect. |

### Additive wire proposal

Keep existing tags, reserved numbers, RPCs and default values intact. The
following fields describe a **future negotiation**, separate from the
initial publisher in [#16](https://github.com/korat-ai/mcp-hub/issues/16).
No field numbers are allocated by this document.

- Advertise `publication-review-v1` in existing `NodeHello.capabilities`.
  Add a repeated accepted-capabilities field to `GatewayHello`. A publisher
  requiring review waits for explicit acknowledgement before declaring
  services. A gateway enforces its own review policy even for legacy peers.
- Add the same optional revision descriptor to `PublishMcpServer` and
  `ServerDesc`. It contains an opaque local profile ID, a revision that
  changes with the executable, arguments, handler or identity binding,
  and the supported transport modes. Do not transmit raw secrets or local
  arguments in the new descriptor. Treat publisher assertions as untrusted.
- Extend `PublishMcpServerAck` with an optional candidate ID, revision and
  review state. Missing and unknown states mean no proof of approval. Persist
  review, identity binding and the execution decision in the control plane.
  The publisher cannot approve itself by echoing an acknowledgement.
- If either side lacks a required capability, withhold the managed route.
  Existing personal publishers can continue on v1. Verify new and old peers
  in both directions, including omitted fields, duplicate sync and reconnect
  after review withdrawal.

An E2E-required publisher can serve only compatible runtime peers after a
successful [handshake](../../protocol/CRYPTO.md). The
[Space-MCP admission mode](../../apps/Korat.Cloud/Gateways/Admission/ISessionAdmission.cs)
terminates at the Cloud. It cannot use that publisher profile. HTTP proxying
also terminates in the Cloud. Do not silently relax a required mode for
interoperability. Encrypted relay metadata cannot establish complete per-tool
enforcement or prove a tool's result.

For [portable SDKs](https://github.com/korat-ai/mcp-hub/issues/17), keep
publisher registration separate from ordinary MCP consumption. Support a
typed local handler or an adapter for an existing MCP server. Both obey
explicit cancellation, scoped credentials, payload bounds and teardown.
Test a mobile foreground client separately from long-lived publisher
availability.

## Execution identities and traffic classes

For every dispatch resolve a verified caller, application, consumer, Space,
approved service revision and execution binding. A workload also needs a
registered owner, audience, traffic class and revocable credential. Derive
customer context from authenticated state. Reject ambiguous delegation,
forged context and audience mismatches before projecting a catalog.

| Execution mode | Effective upstream identity |
| --- | --- |
| Per-user delegation | The caller's own upstream authorization scoped to this service. If it expires, request reconnection from that person. |
| Managed service account | A separately approved service principal. Record both the caller and the binding. Require an audience explicitly allowing this shared identity. |
| Local process | The reviewed runtime profile and operating-system execution context. Mark unverified upstream accounts as unknown. |

Never fall back to an employee's session or a broader service account.
An unknown upstream identity is acceptable as an observation. Deny any
operation whose policy requires a verified identity that cannot be resolved.

Separate internal and customer-facing work into distinct queues, worker
pools and reserved concurrency. Key downstream sessions, caches, subscriptions
and cancellation by organization, Space, class, workload or human subject,
customer, consumer, service revision and effective identity. Include the
policy version and grant generation. Bound cache lifetimes and entries.
Do not reuse a customer's upstream connection for another customer.

Use [partitioned ASP.NET Core limits](https://learn.microsoft.com/en-us/aspnet/core/performance/rate-limit?view=aspnetcore-10.0)
for local admission. For cluster-wide budgets issue expiring, versioned
allocations through a coordinator grain per organization and class. Persist
allocations before use. Bound aggregate requests, bytes, concurrency, queue
depth and wait time. Divide each class into per-tenant and per-workload
limits. Never multiply the configured budget by the replica count. Reject
overload promptly with a bounded retry indication. Reserve independent
capacity for revocation and health. Stop accepting work on expired leases,
cancel remaining work and fence old holders before reassigning concurrency.

[Shared workload capacity](workload-capacity.md) describes the optional
organization and traffic-class coordinator, its limits and the remaining
checks before enabling it for real workers.

[Private workload sessions](workload-sessions.md) bind discovery, replies and
queued events to the original connection. The first implementation checks
synthetic traffic with independent customer and staff identities.

[Customer reads](workload-source.md) compare the verified caller with the
account that served a resource. The source decides ownership. The gateway
checks the returned identity before releasing the result.

## Operational evidence

The first slice in [#15](https://github.com/korat-ai/mcp-hub/issues/15)
targets parsed, authenticated Space-MCP `tools/call`. It excludes early
authentication failures, pre-dispatch limits, malformed envelopes, discovery,
resource and prompt methods and ordinary runtime relay results.

- Count `korat.space_mcp.tool.calls` and record duration in seconds in
  `korat.space_mcp.tool.duration`. The only metric dimension is
  `korat.outcome` with values `succeeded`, `denied` and `failed`.
- Emit a protected `korat.space_mcp.tool.call` completion span with outcome,
  bounded reason, Space, caller, consumer, application, resolved server,
  opaque tool identifier and known upstream identity or `unknown`.
  A successful access request is distinct from a completed backend call.
  A tool fingerprint is correlatable metadata and needs access controls.
- For organization changes, record event ID, time, scope, actor, operation,
  target, revision, decision and bounded reason in the audit path. For
  managed calls add workload, class and effective binding IDs to protected
  events only. Restrict readers by scope, audit administrative reads and
  apply an explicit retention and deletion policy.
- Exclude arguments, results, raw tool names, secrets, launch strings, raw
  exception text and session credentials. Keep IDs out of metric dimensions.
  Configure the operator's OTLP endpoint and enable
  `Korat__Cloud__SpaceMcp__ExportToolOutcomes` only after all silos support
  the new RPC. Traces can be sampled or lost. They cannot replace durable audit records.

## Deployment and failure policy

Hosted operators manage shared capacity, isolated storage, updates and
recovery. Self-managed operators supply their own origin, trust roots,
identity provider, PostgreSQL, keys, collector and optional cross-instance
backplane. Serve verified, versioned artifacts from the configured origin.
Provide an offline trust and update path. Exercise backup and restore with
the matching keys, ACLs, invalidation history and audit chain before routing
traffic. In both deployments, verify that operators can recover data,
authorized users can inspect audit history and revoked access stays blocked
after an upgrade, rollback or restore. These checks must work without a
commercial subscription. See [distribution](https://github.com/korat-ai/mcp-hub/issues/18)
and [shared release checks](https://github.com/korat-ai/mcp-hub/issues/19).

| Failure | Required behavior |
| --- | --- |
| Policy store inaccessible or membership stale | Deny affected calls and deliveries. Resume only after authoritative revalidation. |
| Publisher offline, replaced or missing from sync | Withhold the affected backend. Reopen through admission after fresh presence and revision checks. |
| Lost gateway, backplane or client connection | Stop the broken route and reconcile sessions. Retry a tool only after proven non-delivery and fresh admission. An uncertain result must never trigger an automatic replay. |
| Collector down or overloaded | Bound buffers and drop optional telemetry. Preserve the MCP response and durable governance history. |
| Mixed release or rollback | Deploy compatible readers first. Enable new RPCs only after all silos support them. Disable new traffic and drain it before rolling back. Keep policy enforcement active. |

## Acceptance plan

Run the existing in-memory identity and catalog controls from the repository
root with the pinned SDK.

```sh
dotnet test tests/Korat.Auth.Tests/Korat.Auth.Tests.csproj \
  --filter 'FullyQualifiedName~SpaceMcpOAuthIdentityTests|FullyQualifiedName~SpaceAggregateCatalogTests'
```

These controls check deterministic consumer separation, catalog routing,
request stubs and removal. They do not sign in a second person. Add the
following acceptance cases for shared Spaces.

1. Start from the existing [Space-MCP](../../tests/Korat.Cloud.IntegrationTests/SpaceMcp)
   and [OAuth](../../tests/Korat.Cloud.IntegrationTests/SpaceMcpOAuth) suites.
   Add synthetic tests with two accounts using one application registration,
   two organizations and an unrelated Space. Check filtered lists, direct
   calls and subscriptions. Match an exact fixture title, then revoke while
   holding one response. Verify denial on the open stream, refresh, reconnect
   and rejoin. Repeat the unaffected owner's call.
2. Exercise default-Space upgrade and rollback against PostgreSQL. Race an
   approval with a definition edit and a directory move. Drop invalidation
   messages, restart a silo and verify that no revoked result is delivered.
   Repeat with another valid assignment still present.
3. Compare the .NET publisher and each candidate on the same supported
   transport, fixture and machine. Separate install size, startup time, idle
   and active CPU, resident memory, child cost, call latency and shutdown.
   Report unsupported modes and untested operating systems explicitly.
4. Record baseline throughput on one replica. Repeat on multiple gateways
   with local and cross-instance routes. Ramp one class from below its
   budget to saturation while holding the other steady, then swap. Capture
   offered, admitted and rejected rates, p50/p95/p99 latency, queue depth,
   CPU, memory, reconnects, lease expiry and time to recover after failure.
   Require bounded queues, aggregate limits, the configured reserve and zero
   cross-tenant deliveries. Declare targets before the run. Publish topology,
   versions, duration, fixture and observed limits alongside results.
5. Verify opt-in telemetry against a synthetic collector. Compare protocol
   responses with export on, off and unreachable. Vary tenant and tool counts
   and check the actual metric series. Inject recognizable synthetic content
   and verify that it never appears in exported data.

Record each result separately. No capacity figure, live client result or
release readiness follows from the design or the in-memory controls.
