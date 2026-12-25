# Comparing two saved action lists

Part of [#183](https://github.com/korat-ai/mcp-hub/issues/183) and
[#143](https://github.com/korat-ai/mcp-hub/issues/143). The
[comparison](../../apps/Korat.Cloud/Mcp/Space/MemberToolComparison.cs) is an
internal, read-only operation over two complete
[snapshots](../../apps/Korat.Cloud/Mcp/Space/MemberToolSnapshot.cs).
It creates no session, reads no database and makes no permission decision.
The [owner route](employee-grant-review.md#comparing-actions) uses a separate
display projection. The storage format is unchanged.

## Preconditions for the owner view

The caller must authorize the exact employee grant and select the current
and previous slots of that observation together. Verify that the current
list is complete and confirmed. Apply the [organization review lifetime](member-tool-observations.md#optional-review-lifetime)
before decoding. A missing or time-ineligible predecessor is passed as null.
Decode eligible slots with the existing strict decoder. An unavailable
current list, a corrupt eligible prior slot, mismatched IDs or a partial upstream read
must suppress the comparison. The model cannot check provenance or freshness
from definition bytes. A complete empty list is valid evidence.

## What the comparison means

The baseline is the **previous saved version**. A successful, identical read
can advance the completion time without moving either slot. A gap can renew
generations even when the two definitions are equal.

| Evidence for one exact source name | Internal outcome |
| --- | --- |
| No prior slot | No baseline for comparison |
| Only in current, with a prior slot | Added relative to that version |
| Only in prior | Removed relative to that version |
| Equal definitions, same generation | Definitions match |
| Equal definitions, different generations | Definitions match across a generation change |
| Different definitions | Changed, with one or more change categories |

Two slots cannot distinguish a return from a first appearance. For example,
both `A → empty → A` and `empty → empty → A` end with the pair `empty → A`.
Likewise, `A → B → A` and `C → B → A` both yield `B → A`.
Never infer restoration, continuous availability or the exact time of a change.

The owner [changes filter](employee-grant-review.md#showing-only-changes)
in [#286](https://github.com/korat-ai/mcp-hub/issues/286) selects added,
changed and removed rows after comparing the whole union. Equal definitions
across a generation change remain available in the full view. A suppressed
name does not remove a qualifying row from this filter or its count.
Without a baseline, the owner cannot compare versions. An empty saved
baseline is valid evidence and can establish additions.

Names match and sort by ordinal source name. Display labels have no role in
identity. Compare complete JSON definitions using `JsonElement.DeepEquals`.
Property order is immaterial, while a missing property differs from JSON null.
Changes are grouped by input schema, output schema, titles, annotations and
other properties. A changed annotation title counts under both annotations
and titles. Multiple flags may be set. The comparison records these flags.
The owner projection can separately inspect the two saved definitions for
[field changes](#input-and-output-fields) on the requested page.

Each side has four nullable source hints. An absent side has no hint record.
Missing and non-boolean values are unknown. A hint is a claim from the source.
It cannot prove the effects of an action, the effective policy or actual use.
Permission still covers the service.

## Limits and integration boundary

Two snapshots of up to 10,000 entries yield at most 20,000 distinct names.
Build the entire comparison before page one. Validly encoded JSON can still
contain a number that the runtime cannot compare. If the union comparison fails,
discard every row and report unavailable evidence with no definition details.
Only the derived rows are retained after construction.
Each page contains 1–200 requested positions, capped by the remaining rows.
An empty union yields an empty page. A name longer than 256 UTF-16 code units
is suppressed after matching. Its row remains in the total, including when
several names share the same prefix. The caller must never use a truncated
label or an index as the identity for a decision.

The continuation belongs to exactly one in-memory comparison. It carries
no upstream cursor or authority. Discard the comparison on revalidation.
The browser receives a separate protected continuation. Only display
fields leave the [owner route](employee-grant-review.md#comparing-actions).

## Owner display

The [projection](../../apps/Korat.Cloud/Web/Spaces/EmployeeActionComparisonDto.cs)
maps a row to a nullable original name, status, change categories and current
and previous source summaries. A missing side is null. `noBaseline` means
there is no previous saved version. Only a known baseline permits `added`
or `removed`. The remaining states are `changed`, `same` and `sameAfterGap`.
The latter reports equal definitions across different generations.
The possible change labels are `inputSchema`, `outputSchema`, `titles`,
`annotations` and `other`. No schema, examples, descriptions, extension
contents, arguments or results are copied.

Each source has four nullable boolean hints. The [requested view](employee-grant-review.md#reading-both-titles)
determines which text is visible. The original view uses `title` if that
key is present, even when its value is invalid. Only an absent key allows
fallback to `annotations.title`. Both extended views validate the two fields
independently and return them as `title` and `annotationTitle`. A missing,
invalid or overlong title becomes null. Each limit is 160 UTF-16 units.
Suppress all titles on both sides if the
name is suppressed. Controls, formatting and selected invisible characters
are excluded. Render text literally with isolated direction and preserve
spaces. This cannot recognize sensitive text embedded in a valid label or
distinguish all visually similar glyphs. Restrict this pilot to sources
whose action names, titles and input and output field names are suitable
for disclosure to their Space owner.

Each new page repeats the bounded comparison. At maximum size this can
read 20 MiB of snapshot bytes before decoding. The output limit does not
bound the total cost of browsing all pages. Concurrent workload measurement,
physical deletion and per-organization capacity controls remain rollout work.

[Focused tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberToolComparisonTests.cs)
cover complete and missing evidence, changed definitions, long names and
the maximum disjoint union. They do not exercise the owner UI or delivery
to an employee application.

## Input and output fields

In [#318](https://github.com/korat-ai/mcp-hub/issues/318), the
[field projection](../../apps/Korat.Cloud/Web/Spaces/EmployeeActionFieldsDto.cs)
compares input and output independently. It describes what the service wrote
in two saved schemas. It never resolves references, infers a return after a
gap, assesses compatibility or grants permission on a field.

For each changed schema, both versions must be objects with an explicit
`properties` object. The schema's `type` may be absent or equal to `"object"`.
An empty `properties` object is evidence of zero explicit keys. A missing one
does not establish that every field was added or removed. Each version allows
up to 256 keys on the schema itself, 256 properties and 256 entries in
`required`. If present, `required` must
be an array of distinct strings naming properties in that version. Missing,
unsupported, malformed, excessive or incomparable evidence for a changed
schema gives only `{ unavailable: true }` for that schema. The action's change
category remains visible.

Otherwise the summary contains `items`, `omittedCount` and `otherChanges`.
Compare immediate property names by ordinal equality. Each item has `name`,
`previousRequired`, `currentRequired` and `definitionChanged`.

| Explicit property | Required flags | Definition change |
| --- | --- | --- |
| Added | Previous is null. Current records membership in `required`. | False |
| Removed | Previous records membership. Current is null. | False |
| Present in both | Each flag records membership in that version. | True if the two property definitions differ under `JsonElement.DeepEquals`. |

An absent `required` list declares no required keys. For a property present
in both versions, report a change in membership, definition or both. A nested
edit can change the enclosing property's definition. Never copy nested paths,
schema values, examples, descriptions, defaults or extension data.
`otherChanges` indicates differences outside the explicit property comparisons,
such as a changed constraint on the enclosing object. It can be true alongside
named changes or with no named changes.

Take names only from `properties`. In addition to the action display checks,
require at most 32 UTF-16 units, starting with a Unicode letter or underscore
and continuing with letters, decimal digits, underscores or hyphens. Show up
to three eligible changed names per schema in ordinal order. Count every
other changed key, including an undisplayable one, in `omittedCount`.
Never truncate a name or derive one from a reference or a `required` entry.
See the [field tests](../../tests/Korat.Auth.Tests/SpaceMcp/EmployeeActionFieldsTests.cs)
and the [owner read contract](employee-grant-review.md#reading-both-titles).
