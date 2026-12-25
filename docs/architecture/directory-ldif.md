# Import one approved Active Directory export

[AdLdifExportSource](../../src/Korat.Persistence/DirectoryImport/AdLdifExportSource.cs)
converts a frozen [LDIF content file](https://www.rfc-editor.org/rfc/rfc2849.txt)
into a complete [SCIM import](directory-import.md). The host opts in per
organization and connector. The same importer reconciles departments, direct
groups and member status in PostgreSQL. Space assignments, publication approval,
agent access and login remain separate decisions.

This is a library entry point. A host still needs an authorized exporter,
a trusted approval channel and verified account links. There is no new listener,
upload route, LDAP bind, domain enrollment, login flow or default schedule.
The test fixture uses a synthetic LDAP implementation. Compatibility with a
particular AD installation requires a separate check.

## What to approve

1. Obtain a consistent, complete observation of **both** employee and group
   records, including disabled users, every direct member and the department
   mapping. Verify scope, visibility and completeness at the producer. Finish
   [all membership ranges](https://learn.microsoft.com/en-us/windows/win32/ad/enumerating-groups-that-contain-many-members)
   there. Stop on partial visibility, paging errors or uncertainty. Concatenating
   pages collected at different times cannot establish consistency.
2. Freeze the exact file bytes. Persist one independently authenticated
   `AdLdifApproval` with the fields below. Do not accept an approval or calculate
   the expected digest from the file submitted for import. Matching digests
   alone establish neither provenance nor completeness.
3. Bind the two callbacks to that specific source. Return the same operation,
   approval, original observation time and bytes on retries, including after
   restarts. Give each new observation a new operation and strictly increasing
   revision shared with explicit suspensions. Keep the producer's raw data,
   paths and exception details out of logs and status responses.

| Approval | Required evidence |
| --- | --- |
| `Source`, `OperationId`, `Revision`, `ObservedAt` | Configured organization and connector, durable nonempty operation ID, positive revision and original observation time. |
| `ContentSha256` | 64 hexadecimal digits for the exact LDIF bytes, including line breaks and wrapping. |
| `Accounts` | One unique binary object GUID per current user, an existing account with verified issuer and subject, and explicit department presence. |
| `Departments` | Approved source values, stable department IDs and the complete acyclic parent tree. A DN move cannot select a department on its own. |
| `Groups` | Every group's object GUID and exact direct user count, including zero. The approved bytes bind the actual member identities. |
| `RemovedObjectGuids` | Independently confirmed former user IDs. Never compute removals by subtracting received users. |

An approved department can also carry an optional
[display name](directory-import.md#approve-display-names-separately).
The administrator may see this label and the group's common name. Review
both when approving the export. The adapter never derives labels from a DN.

[AD object GUIDs survive moves and renames](https://learn.microsoft.com/en-us/windows/win32/ad/object-names-and-identities).
The adapter converts their 16 bytes in AD GUID byte order to lowercase, hyphenated
IDs for users, groups and removals. Use a connector with that same identity
namespace throughout its lifetime. An existing SCIM deployment with different IDs
needs an explicit migration plan. Names, addresses and DNs cannot link accounts.
The host must reject a change of source or scope before issuing an approval.

## Supported content

- Supply LDIF records separated by blank lines. Use LF or CRLF, terminate the
  last line and fold long values with a leading space. A single `version: 1`
  header is optional for a nonempty export. For zero records it is mandatory,
  together with [explicit removal approvals](directory-import.md#when-a-read-fails)
  for exactly the remaining directory members, including suspended employees.
  Exclude local accounts and already removed employees. After the last removal,
  retry the same approved operation if needed. When no members remain and there
  is no new observation to apply, return `null` from the approval callback.
  A new empty revision without any approved removals is rejected.
- The first field of each record is `dn`. Include the binary `objectGUID::`
  as canonical base64. Use canonical base64 of UTF-8 for non-ASCII values.
  Only the projected attributes below are supported. Exclude operational
  metadata, URL values, controls, attribute options, ranges and change records.
- A user has class `user`, optionally with the full `top`, `person`,
  `organizationalPerson` chain. Supply decimal
  [userAccountControl](https://learn.microsoft.com/en-us/troubleshoot/windows-server/active-directory/useraccountcontrol-manipulate-account-properties)
  with `NORMAL_ACCOUNT` set. The adapter rejects conflicting account types,
  including read-only domain controllers. `ACCOUNTDISABLE` suspends the member.
  Optional fields are `cn` and an approved `department`. Other sign-in conditions,
  such as locks or password expiration, remain with the identity provider.
- A group has class `group`, optionally with `top`, a `cn` and zero or more
  unique `member` fields. Each value must exactly match one user DN in the
  same export. Nested groups, external references and inferred primary group
  membership are outside this profile. Verify the intended effective scope
  before projecting the records.
- [RFC 4514](https://www.rfc-editor.org/rfc/rfc4514#section-1) allows multiple
  spellings for a DN. Both `dn` and `member` here require a single `CN` leaf,
  optional `OU` or `CN` containers and one or more trailing `DC` labels.
  Use Unicode NFKC, letters or decimal digits, single interior ASCII spaces
  and only `- _ . ' ( ) @` as punctuation in names. Domain labels contain
  1–63 ASCII letters, digits or interior hyphens. Escapes, multi-valued
  components, decomposed accents and case-insensitive duplicate DNs cause
  rejection. This deliberately narrow subset may reject valid directory names.
  Do not silently drop those entries or rewrite their links.
- The [reader](../../src/Korat.Persistence/DirectoryImport/AdLdifReader.cs)
  accepts at most 64 MiB, 50,000 users, 10,000 groups and 500,000 direct links.
  DN and other text limits are 4,096 and 256 UTF-16 code units respectively.
  The [projection](../../src/Korat.Persistence/DirectoryImport/AdScimPages.cs)
  sorts by stable ID, preserves whole groups and emits explicit empty lists.
  The generated SCIM pages have their own 4 MiB per-page and 64 MiB total limits.

## Use the existing write path

The host supplies `source`, `nextApproval`, `openFrozenStream`, the configured
`importer` and a cancellation token. The adapter owns each new stream from
its first byte through disposal. Use the manual path in Community or paid editions.

```csharp
var input = new AdLdifExportSource(source, nextApproval, openFrozenStream);
var export = await input.ReadAsync(source, ct);
if (export is not null)
{
    await importer.ApplyAsync(export.OperationId, export.Manifest,
        export.UserPages, export.GroupPages, ct);
}
```

For [managed scheduling](directory-automation.md) pass the same `input`
as the source of `DirectoryAutomationJob` with the installation, policy and
clock. Reading alone performs no write. A producer failure or rejected LDIF
read reports `SourceUnavailable`. A subsequent validation failure in the importer
can return `InvalidExport`. Failed reads preserve the last accepted snapshot and
its freshness deadline. Handle uncertain writes through the existing receipt
and recovery workflow. A retry cannot extend freshness.

## Reproduce the checks

Regenerate the [synthetic file](../../tests/directory-fixtures/README.md) with
JDK 21. The [directory workflow](../../.github/workflows/test-directory-import.yml)
checks its bytes and runs the domain and persistence suites with an isolated
PostgreSQL 16 database, rejecting skipped tests. The
[account lifecycle tests](../../tests/Korat.Persistence.Tests/ScimDirectoryImportTests.ActiveDirectory.cs)
exercise both paths across two organizations. The
[fixture and scale tests](../../tests/Korat.Persistence.Tests/ScimDirectoryImportTests.AdExport.cs)
check a disabled member, explicit removals, incomplete input, error reporting,
bounded reads and 20,000 users in three large groups. The scale run excludes
account seeding, file generation and directory network latency. It cannot
predict production throughput or prove client-side revocation.
