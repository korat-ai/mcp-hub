# Organization access on Orleans

**Design proposal for [#14](https://github.com/korat-ai/mcp-hub/issues/14).**
The acceptance case for [#13](https://github.com/korat-ai/mcp-hub/issues/13)
is a colleague using their own account and client to read an approved project
instruction. Removing that colleague must stop their next call while the
owner's client continues to work. Runbooks are one possible MCP service.

Start with [the current topology](../../ARCHITECTURE.md). The baseline below
is commit `c1dca3b`. The decisions and tests that follow are proposed work.
This document adds no production permissions or deployment steps.

For the current owner workflow, see [assignment retirement](member-assignment-retirement.md),
[confirmation of earlier work](member-invalidation-completion.md) and
[removal history](member-removal-history.md).

## Current boundaries

| Boundary | What the implementation establishes | What sharing still requires |
| --- | --- | --- |
| Account and Space | [Provisioning](../../apps/Korat.Cloud/Web/Auth/Services/UserProvisioningService.cs) creates an owner membership. [EF](../../src/Korat.Persistence/KoratDbContext.cs) has an owner-only role enum and a filtered unique index for a default Space per owner. | Explicit organization membership, group assignments and a safe upgrade path for the default Space. |
| Console | [RequireSpaceOwner](../../apps/Korat.Cloud/Web/RequireAuthExtensions.cs) authenticates a full-scope principal. [SpaceResolver](../../apps/Korat.Cloud/Web/Auth/SpaceResolver.cs) resolves the user's owned default. | Authorize a specific operation on a specific selected Space. Retain existing default routes. |
| Client | [Consent](../../apps/Korat.Cloud/Web/Oauth/KoratAuthorizeEndpoints.cs) selects owned Spaces. [SpaceMcpAuth](../../apps/Korat.Cloud/Web/Mcp/Space/SpaceMcpAuth.cs) validates the exact OAuth audience, scope, Space claim and live owner. [DeriveOAuth](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpConsumerIdentity.cs) binds the client ID, owner and Space. | Evaluate the signed-in member independently of the owner at consent, refresh and use. |
| Catalog and call | [Discovery](../../apps/Korat.Cloud/Mcp/Space/SpaceServerDiscovery.cs) lists published services and marks each grant. [Admission](../../apps/Korat.Cloud/Gateways/Admission/SessionAdmission.cs) checks the consumer, Space, grant and [definition digest](../../src/Korat.Domain/McpServerDefinition.cs). The [aggregator](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.Content.cs) rechecks grants for content. | Filter visibility before exposing names or request options. Apply organization policy and revocation to every delivery path. |
| Transport | The [.NET publisher](../../apps/Korat.Cli/Service/NodeServiceHost.cs) connects over gRPC. The Cloud terminates Space-MCP and proxies remote HTTP. Runtime peers can negotiate E2E. | Bind a reviewed revision and execution identity to an audience. Separate internal and customer-facing capacity. |

## Decisions

1. Keep ASP.NET Core, Orleans and PostgreSQL. The organization governs
   people, directory connections and review. The Space remains the data
   boundary. Every shared Space belongs to exactly one organization. A
   personal Space has no organization binding.
2. Separate sign-in, Space membership, service publication, client consent
   and server permission. Each has its own lifecycle. Record the actual
   caller and the effective upstream identity independently.
3. Keep established grain keys and API responses. Introduce explicit
   organization operations and Space-scoped routes behind a rollout gate.
   Continue supporting the .NET CLI and ordinary MCP clients.
4. Start with one private Space and managed human access. Enable shared
   publication and customer-facing workloads only after their separate
   acceptance cases pass. Keep optional packaging separate from enforcement.

[Membership, review, grants and migration](access-lifecycle.md) describes
the durable records and decision order. [Runtime and operations](runtime-and-operations.md)
covers the publisher wire contract, limits, telemetry and failure tests.
[Employee response delivery](member-delivery.md) describes how a local
receiver retires while another connection takes over its address.
The [member connection plan](member-connection.md) follows the shipped
[employee catalog](personal-catalog.md) through selection, client consent,
grant approval and delivery. It identifies which steps still require runtime work.
The [tool permissions guide](tool-permissions.md) separates upstream tool metadata from
the proposed review and enforcement of individual calls.

## Delivery and ownership

| Owner area | Issue and evidence needed |
| --- | --- |
| Identity and directory | [#20](https://github.com/korat-ai/mcp-hub/issues/20) — reconcile two directories, suspend a member and preserve unrelated access. |
| Space and OAuth | [#21](https://github.com/korat-ai/mcp-hub/issues/21) — migrate one Space, then demonstrate selective revocation with two accounts. |
| Publication governance | [#22](https://github.com/korat-ai/mcp-hub/issues/22) — enforce independent review of local and HTTP revisions, including reconnect. |
| Runtime admission | [#23](https://github.com/korat-ai/mcp-hub/issues/23) — prove identity and capacity isolation under multi-replica load. |
| Observability | [#15](https://github.com/korat-ai/mcp-hub/issues/15) — correlate a call and a denial without recording content. |
| Publisher and SDKs | [#16](https://github.com/korat-ai/mcp-hub/issues/16) and [#17](https://github.com/korat-ai/mcp-hub/issues/17) — test each supported transport and platform against the same fixture. |
| Packaging and operations | [#18](https://github.com/korat-ai/mcp-hub/issues/18) and [#19](https://github.com/korat-ai/mcp-hub/issues/19) — verify artifact origin and offline installation. Test upgrades, rollback, recovery and access revocation in both hosted and self-managed deployments. |

Keep [Codex setup](https://github.com/korat-ai/mcp-hub/issues/2),
[per-tool permissions](https://github.com/korat-ai/mcp-hub/issues/9),
[Takt UX](https://github.com/korat-ai/mcp-hub/issues/10) and
[ChatGPT compatibility](https://github.com/korat-ai/mcp-hub/issues/12) as
separate deliverables. A working protocol fixture cannot certify a particular
client, an organization's identity provider or the production deployment.
