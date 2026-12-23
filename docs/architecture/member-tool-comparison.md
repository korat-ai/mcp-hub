# Comparing two saved action lists

Part of [#183](https://github.com/korat-ai/mcp-hub/issues/183) and
[#143](https://github.com/korat-ai/mcp-hub/issues/143). The
[comparison](../../apps/Korat.Cloud/Mcp/Space/MemberToolComparison.cs) is an
internal, read-only operation over two complete
[snapshots](../../apps/Korat.Cloud/Mcp/Space/MemberToolSnapshot.cs).
It creates no session, reads no database and makes no permission decision.
There is no new browser endpoint or storage format.

## Preconditions for a future owner view

The caller must authorize the exact employee grant and select the current
and previous slots of that observation together. Verify that the current
list is complete and confirmed. Decode both with the existing strict decoder.
Only a known absent previous slot can be passed as null. An unavailable
current list, a corrupt prior slot, mismatched IDs or a partial upstream read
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

Names match and sort by ordinal source name. Display labels have no role in
identity. Compare complete JSON definitions using `JsonElement.DeepEquals`.
Property order is immaterial, while a missing property differs from JSON null.
Changes are grouped by input schema, output schema, titles, annotations and
other properties. A changed annotation title counts under both annotations
and titles. Multiple flags may be set. Only the flags leave the comparison.

Each side has four nullable source hints. An absent side has no hint record.
Missing and non-boolean values are unknown. A hint is a claim from the source.
It cannot prove the effects of an action, the effective policy or actual use.
Permission still covers the service.

## Limits and integration boundary

Two snapshots of up to 10,000 entries yield at most 20,000 distinct names.
Build the entire comparison before page one. Validly encoded JSON can still
contain a number that the runtime cannot compare. If any comparison fails,
discard every row and report unavailable evidence with no definition details.
Only the derived rows are retained after construction.
Each page contains 1–200 requested positions, capped by the remaining rows.
An empty union yields an empty page. A name longer than 256 UTF-16 code units
is suppressed after matching. Its row remains in the total, including when
several names share the same prefix. The caller must never use a truncated
label or an index as the identity for a decision.

The continuation belongs to exactly one in-memory comparison. It carries
no upstream cursor or authority. Discard the comparison on revalidation.
No continuation, untrusted source text or internal model should be
serialized directly to an owner. A future HTTP contract still needs a byte
limit, authorization and version checks per page, display handling for
untrusted text, audit scope and retention limits.

[Focused tests](../../tests/Korat.Auth.Tests/SpaceMcp/MemberToolComparisonTests.cs)
cover complete and missing evidence, changed definitions, long names and
the maximum disjoint union. They do not exercise the owner UI or delivery
to an employee application.
