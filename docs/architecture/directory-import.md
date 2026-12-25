# Import a frozen SCIM directory

[The first connector boundary for #20](https://github.com/korat-ai/mcp-hub/issues/20#issuecomment-7848496025)
accepts one organization's complete Users and flat Groups export through a
[.NET importer](../../src/Korat.Persistence/DirectoryImport/ScimDirectoryImporter.cs).
The caller supplies a trusted manifest and the exact
UTF-8 pages it describes. A successful change updates organization membership.
Space assignments, publication review, consent and MCP grants have their
[own lifecycle](access-lifecycle.md).

For a frozen Active Directory projection, use the [LDIF adapter](directory-ldif.md).
It supplies the same manifest and pages after validating the approved file.

The importer runs on demand. A host can opt into
[recurring imports](directory-automation.md). Neither path supplies provider
credentials, a network client, an Entra provisioning endpoint or setup UI.
Connector authentication, verified account linking and production rollout
remain upstream work.

## What the connector must establish

[SCIM pagination is stateless](https://www.rfc-editor.org/rfc/rfc7644.html#section-3.4.2.4).
An employee can move between two page requests while every count still adds
up. Obtain an immutable export or equivalent consistent read covering **both**
collections, all direct memberships and the department mapping. If the source
cannot guarantee this, stop and request a new export. Hashing a series of live
responses afterwards cannot establish that guarantee.

Authenticate the export producer and the manifest independently of the page
contents. Bind the following fields together in that trusted channel. Never
deserialize the manifest from a user request or accept a checksum alongside a
page as proof of origin.

| Manifest field | Connector responsibility |
| --- | --- |
| `Source` | Select the configured organization and connector together. Each organization has one connector and one issuer. |
| `Revision`, `ObservedAt` | Allocate a positive, strictly increasing revision across reads and suspension events for this source. Record when the source was observed. The default timestamp is rejected even with an unlimited freshness window. A retry retains both values. |
| `UserPageSha256`, `GroupPageSha256` | Pin the ordered SHA-256 digests of the original bytes for each collection as 64 hexadecimal digits per page. Preserve whitespace and encoding in transit. |
| `Accounts` | Supply exactly one approved link per current User, including inactive users. Bind the immutable object ID to an existing account ID and a verified issuer and subject. |
| `Departments` | Supply stable organization-scoped department IDs, unique source values and parent IDs forming an acyclic tree. A root has no parent. |
| `GroupIds` | Enumerate the exact external Group IDs in this read. Never reuse an ID for a new group. |
| `RemovedObjectIds` | Independently confirm each former employee to remove in this revision. Never generate this list by subtracting the received Users from the previous directory. |

A digest detects replacement or reordering against this manifest. The caller
is responsible for the truth of the manifest, including the export scope and
approved removals. Use [stable SCIM IDs](https://www.rfc-editor.org/rfc/rfc7643.html#section-3.1).
Email, display name and user name cannot establish a link. A new link cannot
take over another account's subject or object ID, including a removed account's
reserved identity. Local members stay separate.

## Approve display names separately

Use `ScimDepartment.DisplayName` for an optional label the local administrator
may read in [Employee access](../operations/organization-sharing.md#check-one-employees-directory-membership).
For example, a mapping for source value `cost-centre-14` can display **Operations**.
The matching value alone never supplies a label. Omit the property when
unknown. An explicit name must be nonblank, at most 80 UTF-16 code units and
free of control, format, replacement and line or paragraph separator characters.

Approve group display names in the frozen export as well. SCIM supplies
`displayName` and the AD adapter uses the group common name. Keep identifiers,
DNs, addresses and sensitive text out of these labels. The reader suppresses
several recognizable patterns, but a short arbitrary string can still look
like a legitimate team name. Names have no role in identity or authorization.

The stored JSON and both replay digests keep their legacy shape when the
department label is absent. Adding or renaming a label requires a higher
revision and a fresh operation ID. Upgrade all readers and writers before
sending named mappings. Older writers can drop a label when rewriting state
and cannot reproduce a labelled export's digest. If reverting, pause imports,
use a new approved revision without optional labels for the older deployment
and issue a fresh labelled export after upgrading. Never reuse a revision with
a different payload. No schema change is needed for these labels.

## Accepted export profile

Supply an ordered list of [ListResponse pages](https://www.rfc-editor.org/rfc/rfc7644.html#section-3.4.2)
for each collection. Start at index 1, advance by the actual page length,
and keep `totalResults` constant within each collection. Every page includes
`schemas`, `startIndex`, `itemsPerPage`, `totalResults` and `Resources`.
The declared page size must equal the array length. For zero groups send
one page with start index 1, both counts zero, `Resources: []` and its
matching digest. The manifest's `GroupIds` is then empty.

The [page reader](../../src/Korat.Persistence/DirectoryImport/ScimPageReader.cs)
requires more information than a generic SCIM response. Use the canonical
schema URIs below. Attribute names are case-insensitive and must be unique
within an object. For trusted keys use at most 256 UTF-16 code units and
exclude blank values, controls, malformed Unicode and U+FFFD.

- Every [User](https://www.rfc-editor.org/rfc/rfc7643.html#section-4.1)
  includes the core User schema, an ID, a nonempty `userName` and an explicit
  Boolean `active`. To assign a department, declare the
  [enterprise User extension](https://www.rfc-editor.org/rfc/rfc7643.html#section-4.3)
  and put `department` in its namespaced object. The declaration and object
  must either both be present or both be absent. The value must match
  `ScimDepartment.Value` exactly, including case. The mapped `Id` and
  `Parent` define the department and its ancestry. An absent or null
  department clears the assignment. Reject an export upstream if the
  provider merely omitted this attribute from its projection.
- Every [Group](https://www.rfc-editor.org/rfc/rfc7643.html#section-4.2)
  includes the core Group schema, an ID, `displayName` and an explicit
  `members` array. Each direct member has `type` equal to `User` and `value`
  equal to a User ID in this read. Use `[]` for an empty group. Nested
  groups, duplicate edges and dangling references are rejected. Only
  Group membership is authoritative. User-side `groups`, member `$ref` and
  display attributes cannot add members. `ScimDirectoryImporter.GroupId`
  derives the local ID from the source and case-sensitive Group ID, so
  renaming a group preserves its identity.
- Budget for the entire export in memory. Limits are 4,096 pages per
  collection, 4 MiB per page, 64 MiB combined, 50,000 users, 10,000 groups,
  10,000 departments, 50,000 approved removals and 500,000 membership edges.
  Limit JSON depth to 16 and attributes per object to 256. Enforce transport limits
  before buffering. Never split one read into multiple reconciliations.

## Synthetic first import

Use a fresh test organization with the configured local administrator and
a separate, existing test account. In this example `directory` is an
`EfOrganizationDirectory`, `configuration` matches the organization,
`employee` is that account's verified `LinkedIdentity` and `observedAt` is
the test clock's observation time. Use the following blocks as `users` and
`groups` respectively, each a `ReadOnlyMemory<byte>` encoded in UTF-8 with
LF line endings, no BOM and no final newline.

```json
{
  "schemas": ["urn:ietf:params:scim:api:messages:2.0:ListResponse"],
  "startIndex": 1, "totalResults": 1, "itemsPerPage": 1,
  "Resources": [{
    "schemas": ["urn:ietf:params:scim:schemas:core:2.0:User"],
    "id": "emp-7", "userName": "sam", "active": true
  }]
}
```

```json
{
  "schemas": ["urn:ietf:params:scim:api:messages:2.0:ListResponse"],
  "startIndex": 1, "totalResults": 1, "itemsPerPage": 1,
  "Resources": [{
    "schemas": ["urn:ietf:params:scim:schemas:core:2.0:Group"],
    "id": "grp-1", "displayName": "Release",
    "members": [{"type": "User", "value": "emp-7"}]
  }]
}
```

The fixed digests below allow a test to detect even a whitespace change.
The real connector supplies these values through the trusted channel.

```csharp
using Korat.Persistence.DirectoryImport;

var importer = new ScimDirectoryImporter(directory, configuration);
var manifest = new ScimExportManifest(
    configuration.Source, 1, observedAt,
    ["31FEBA3DF4501C7EECB166277F812952C46FA09909DE4732B978168F42E64F11"],
    ["BB5A1DB4479C48517731B804CCBD661A296126D2AE2C59FEAB0655C217E18BE3"],
    Accounts: [new ScimAccountLink("emp-7", employee)],
    Departments: [], GroupIds: ["grp-1"], RemovedObjectIds: []);
var operation = Guid.NewGuid();
var revision = await importer.ApplyAsync(operation, manifest, [users], [groups], ct);
```

Retry with the same operation and inputs. Expect the same policy revision
and a single pending change. For a separate verified suspension at revision
2, call `importer.SuspendAsync` with a new operation ID and
`new SuspendDirectoryObject(configuration.Source, 2, "emp-7")` from
`Korat.Domain.Organizations`. A replay of revision 1 cannot reactivate the
employee.

## When a read fails

- **A page or mapping is missing, invalid or inconsistent.** Discard the
  entire read. Keep the previous committed policy and observation time. Do
  not stamp cached pages with a new time. For a fresh read use a new revision
  and operation ID, even if the directory contents have not changed.
- **A known employee is missing.** For a new snapshot, the set of absent
  directory members, including suspended members, must exactly equal
  `RemovedObjectIds`. Already removed members and local accounts are excluded.
  A zero-user export requires one explicit empty Users page, an empty account
  map and a nonempty approval naming every remaining managed account. An
  unapproved empty read fails with `InvalidDataException`. Local administrators
  are outside the managed set. To pause just the last employee, keep the
  inactive User in the export or send a separate suspension.
- **A suspension arrives while a read is incomplete.** Call `SuspendAsync`
  immediately with an independently verified source, revision and object ID.
  A partial page cannot authorize this call. A suspension takes precedence
  over a positive snapshot at the same or lower revision. A late suspension
  within a period believed continuous invalidates the prior generation even
  when a newer snapshot already confirms reactivation.
- **The source is unavailable.** Directory sign-in and session resolution
  require `ObservedAt <= now < ObservedAt + MaximumAge`. At expiry, dependent
  access stops. Local administration remains available independently. Pause
  imports to roll back a faulty adapter, continue processing trusted
  suspensions and recover with a fresh verified read. Never rewind revisions
  or clear a local suspension to recover access.

## Concurrent writes and retries

Use a unique nonempty operation ID per action. If commit status is unknown,
retry the same intent with the same ID. The result is the **policy revision**
recorded for that operation, which may predate the current policy. Reuse for
a different intent fails. An obsolete snapshot cannot roll back state.
Replaying the current snapshot cannot extend its freshness. A no-op with a
new operation ID can still leave a receipt.

Each submission must pass its own ordered byte checks. After validation,
the importer sorts the projected memberships, groups and departments and
converts the observation time to UTC. An equivalent approved export with
different page boundaries can therefore have the same intent. Changing
the observation time or membership at the current revision conflicts.

The [repository](../../src/Korat.Persistence/EfOrganizationDirectory.cs)
uses the organization's [policy revision](../../src/Korat.Persistence/OrganizationRecords.cs)
as an [EF Core concurrency token](https://learn.microsoft.com/en-us/ef/core/saving/concurrency).
Suppose a writer adds employee B at source revision 10 after the importer
checks revision 11 containing only A. The old policy revision cannot commit
over that change. The retry checks removals against the new state. Without
explicit approval to remove B, revision 11 fails. Refetch the export and
investigate the discrepancy instead of expanding the approval automatically.

PostgreSQL commits the policy, member records, operation receipt and pending
invalidation together. The receipt records a digest of the intent. Keep
payloads, identity claims and credentials out of operator logs. Correlate
with the organization, operation ID and policy revision. A pending
invalidation is work awaiting delivery. It does not establish client
disconnection, token revocation or notification delivery.

## What happens to a session

An employee moves to a new department and leaves a group in organization A.
An otherwise continuous membership can retain its session generation.
Resolving it returns the current department and group edges. A changed
department path gets a new generation, and leaving then rejoining a group
creates a new edge. Access decisions must recheck these generations.

Suspension or removal in A prevents fresh sign-in and resolution of the old
session there. Rejoining with the verified identity requires a new session.
A positive read cannot override a local suspension or restore delegated
administration lost on departure. The same account's membership in
organization B and ownership of a personal Space remain independent.

## Reproduce the PostgreSQL checks

Use an isolated PostgreSQL 16 test cluster whose local role can create and
drop disposable databases. Set the socket directory to an absolute path
for that cluster only. From the repository root run

```sh
KORAT_TEST_POSTGRES_SOCKET=/absolute/path/to/test/socket \
  dotnet test tests/Korat.Persistence.Tests/Korat.Persistence.Tests.csproj \
  --filter 'FullyQualifiedName~Scim' --logger 'console;verbosity=detailed'
```

Check the output for skipped tests before treating the run as evidence.
The 20,000-user case measures a synthetic workload on the local machine.
Record the build configuration, database version and timing with the
result. It establishes no production latency target or upper capacity bound.
These checks exercise the import boundary. A real provider, authenticated
transport, invalidation delivery and end-to-end client behavior require
separate verification.
