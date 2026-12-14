# Organization product contract

Proposed scope for [organization sharing](https://github.com/korat-ai/mcp-hub/issues/13) and
[Community compatibility](https://github.com/korat-ai/mcp-hub/issues/19).
This document describes acceptance criteria. See the [Orleans design](architecture/README.md)
for the current baseline, schema changes, rollout and limitations.

All user-facing journeys must support [English, Russian and Spanish](localization.md)
in both hosted and self-managed installations. Include localization in design
review and role-based acceptance. Track incomplete surfaces independently.

## The first useful outcome

A service owner publishes a read-only reference in a project. An employee
opens their catalog, chooses an approved client and retrieves the correct
instruction without receiving the owner's credentials. The owner removes the
employee. Both the employee's open client and a new sign-in lose access to
this service. An unaffected user can still read it. Repeat in hosted and
self-managed installations. A connected node, successful sign-in or visible
tool alone does not satisfy this test.

| Actor | Decision | Required evidence |
| --- | --- | --- |
| Organization administrator | Bind an identity source and select groups and departments | Preview added and removed assignments. Keep personal Spaces independent. |
| Service publisher | Submit a reviewed HTTP endpoint, local MCP profile or embedded handler | The submitted revision cannot make itself available to a team. Show absent publishers as offline. |
| Security reviewer | Approve the revision, audience and execution identity | Verify separation of duties, including when one person has multiple roles. Recheck changes. |
| Space owner or access manager | Authorize a particular consumer and scope | Explain the access path and revoke one person without disrupting another. |
| Employee | Discover eligible services and connect an application | Distinguish pending, unavailable and authorized states without disclosing other services. |
| Workload owner | Deploy an agent for external customers | Bind a workload identity, a trusted customer context and a separate budget. Prevent cross-customer access under load. |
| Operator and auditor | Investigate a failure or refusal | Correlate authorized metadata without credentials, tool input, output or document contents. Report unknown upstream attribution explicitly. |

An executive sponsor or billing contact has no implied product privilege.
Tags organize the catalog. Only an enforceable assignment, policy and live
grant can authorize an operation. The same rule applies to SDKs and built-in clients.

## Distribution

These are proposed delivery boundaries. The repository remains under
[Apache-2.0](../LICENSE). See [licensing notes](licensing-notes.md).
No entitlement is required to build, modify, run or redistribute the current
Community code under its license.

| Surface | Proposed responsibility |
| --- | --- |
| Community self-managed | Keep the protocol, publisher, SDK interfaces, ordinary sharing, access enforcement, revocation, local audit access, basic operational export, backup and recovery usable without vendor contact. Provide reproducible tests and documented interfaces for community contributors. |
| Hosted | The operator owns availability, maintenance and backups. Customers manage their own identities, publications and permissions. Isolate data and operational export destinations per organization. |
| Optional self-managed extensions | Enable separately delivered services such as supported directory automation, managed retention and fleet administration. Support offline installations. Never require private infrastructure for the Community test suite. |

An optional extension may request a named capability. The capability is
scoped to a deployment and organization, validated locally against pinned
public keys and a defined time window, then combined with normal authorization.
Neither a subscription nor a license claim can grant data access. The issuer
and private signing keys remain outside this repository.

## Release tests for each edition

1. Install Community in an isolated network. Use a local artifact mirror.
   Share a fixture, deny an unrelated user, revoke, inspect history, export
   configuration and create a backup without any licensing service.
2. Restore into an empty environment. Preserve assignment generations, audit
   records, revocation state and data-protection material. Reconcile identity
   changes and revoke stale sessions before serving. Test rollback with an
   older compatible reader and a verified backup. Reject incompatible policy
   versions rather than assuming more permissive defaults.
3. Add an optional extension without changing Community data ownership.
   Try expired, malformed, tampered, wrong-installation and wrong-organization
   evidence. Deny new paid actions, allow administrative recovery, auditing and
   revocation. Keep previously configured enforcement active. If freshness can
   no longer be established, suspend affected access until revalidated.
4. Renew offline, rotate a verification key and test removal of the extension.
   Preserve historical evidence. Require an explicit, reviewed replacement
   for mandatory policies before removing their enforcement. Verify that a
   failed renewal cannot turn enterprise restrictions into unrestricted access.
5. Repeat denial and continuity checks across two hosted organizations, with
   independent billing and telemetry routing. Test the customer-facing traffic
   budget while the internal client is working. Report what was measured on
   each installation separately.

The first proof targets one read-only service. It does not establish upstream
row-level permissions, universal client compatibility, continuous availability
of a developer laptop or a cluster capacity figure.
