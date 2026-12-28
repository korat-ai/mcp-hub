# Organization product contract

Proposed scope for [organization sharing](https://github.com/korat-ai/mcp-hub/issues/13) and
[hosted and self-managed deployments](https://github.com/korat-ai/mcp-hub/issues/19).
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

Korat Hub has one feature set for personal use and teamwork. Hosted and
self-managed installations differ in who operates the service. Apply the
same access rules in both. A pricing plan, account segment, commercial
subscription or build label must never determine which features are available.
See the [product decision](https://github.com/korat-ai/mcp-hub/issues/19).
The [source license](../LICENSE) and [licensing notes](licensing-notes.md)
are unchanged.

Document the public interfaces and provide reproducible tests for external
contributors. The public test suite must run without private infrastructure,
private packages or a commercial subscription.

| Deployment | Operational responsibility |
| --- | --- |
| Hosted | The provider runs the service, maintains it and handles backups. Keep each organization's data and export destinations isolated. |
| Self-managed | The operator installs, monitors, updates and backs up the service. Support disconnected installation from a local artifact mirror. |

In both cases, administrators configure identity sources, publications and
permissions. A directory needs an authorized source and current data.
An employee needs an approved application and a live grant. Personal Spaces
stay independent when a user joins or leaves an organization.

The earlier proposal for paid extensions is on hold. Treat experiments with
subscription checks for scheduled directory imports as design history. Before
enabling scheduling, verify that it works without a commercial entitlement.
Keep source approval, freshness limits, suspension and revocation in force.

## Release checks for both deployments

1. Use the same release, synthetic data, equivalent settings and approved
   identities. Compare the catalog and a known read-only tool response.
   Record missing dependencies, unsupported paths and skipped checks for
   each deployment. Keep any unverified outcome open.
2. Confirm that an unrelated user cannot see or call the tool. Revoke one
   employee's grant. Check the open client and a new connection, a colleague
   who can still read, and the permitted audit history. Repeat across two
   organizations and check data and telemetry isolation.
3. Install in an isolated network from the mirror. Verify local administration,
   export, backup and restore without a subscription service. Exercise upgrades
   and rollback on both deployments with a compatible reader and a verified
   backup. Preserve assignment generations, audit records, revocations,
   pending invalidations and data-protection material.
4. Reconcile identity changes and invalidate stale sessions before resuming
   service. Keep affected access closed on stale directory data or incompatible
   policies. Test customer-facing traffic limits while an internal client works.

The first proof targets one read-only service. It does not establish upstream
row-level permissions, universal client compatibility, continuous availability
of a developer laptop or a cluster capacity figure.
