# Employee service publication review

This is the policy increment for [#22](https://github.com/korat-ai/mcp-hub/issues/22). It combines the organization membership check from #20 with the shared service policy from #21. The [reviewed listings pilot](../operations/reviewed-services.md) persists one identity-bound assignment, candidate, verdict, operation receipt and audit event stream in PostgreSQL. Its web catalog covers an individual audience and two execution modes.

## Policy

Submitter and reviewer must be active members of the same organization with live, explicit permissions scoped to the target Space and service. The reviewer must be a different account from the publisher. The current membership generation and the ID of each scoped permission bind the decision to continuous authority. Revoking and reissuing a permission requires a fresh review, as does a departure and rejoin.

A pending candidate captures the service and publisher, definition revision and digest, effective execution identity binding, policy revision, and exact assignment set. Assignment order is immaterial. Membership, group and department eligibility and expiration are checked by the access policy. An identical authorized decision replay returns the existing immutable decision. Conflicting verdicts and decisions against a superseded candidate are rejected. Reconciliation contributes a review revision to the service policy view when the current state agrees with the approved decision. A separate consent and grant binding are still required for a call.

A different definition or execution identity, an edit to the assignment set, or a new policy revision requires a new review and grant. A new definition revision also prevents an old approval from returning after the bytes are restored. Credential rotation can preserve a verified effective principal binding. If a resolver cannot prove the binding, it supplies no source. Offline status is carried into the service policy, which may show an eligible service while dispatch stays blocked. Disabled, soft-retired and absent services are hidden. Ordinary personal publishing continues through its existing policy.

Review records carry IDs and the definition digest. Raw arguments, endpoint URLs, credentials, masked secret hints and free-text audit fields are excluded. The digest pins the existing transport configuration fields. Executable contents, credential ownership and endpoint behavior require separate verification. Definitions with the delimiter reserved by the existing digest are ineligible for central review.

## Who delegated publication

An active independent reviewer needs to distinguish the Space owner who
assigned the service from the publisher who submitted it. For a pending
decision, the Services overview includes `work[].spaceOwner` with the
verified owner's `accountId` and nullable `displayName`. The existing
`PublicationAuthority` supplies both values in the same read transaction.
The publisher may also be the owner. The execution identity is a separate
binding. Names may be absent or shared.

Only the current reviewer gets this field while `canDecide` holds. The
field is omitted from the other roles' views, catalog entries, stale or
closed work and all commands. Older servers can omit it. The UI reads
the owner from the current review for both the card and the confirmation.
On return to a visible tab or a restored page, close the confirmation,
discard any outstanding Services read and request current work. Keep the
action receipt while its target is rechecked. A delayed response from
before the return cannot make an old decision actionable again.
During a retry it resolves the original publication and roles again.
An already recorded decision can return its original receipt without
revealing the former owner context or issuing a grant.

## Preparing a replacement

The [owner workflow](../operations/reviewed-services.md#prepare-a-new-review)
can prepare a form for a fresh review. The Services overview includes an
optional `work[].recovery` only for the current manager of a stale,
withdrawable row. The binding must still be managed, the row must be free
of invalidation and the original service definition and execution identity
must match an eligible source. This is the same check used before deriving
the retained service name. A missing or masked label cannot identify a
source. Older servers omit the object and manual withdrawal remains available.

The server returns `serverId`, `ownerAsPublisher` and the three nullable
assignment IDs. Each retained assignment must still identify the original
account and membership generation. A null publisher assignment selects the
owner only when `ownerAsPublisher` is true. All other nulls require manual
selection. Preserving a delegated publisher requires three distinct eligible
teammates. Two suffice when the owner can publish. The overview supplies
no new permission. The form keeps the source fixed and uses its ID
internally. A missing retained label stays masked even if the managed
inventory has a display name.

The browser holds the choices in memory and rechecks the account, managed
binding, service ID, source revision, mode, local profile and original roles
before withdrawal. The form opens only after a confirmed 204 and a fresh
authorized read that no longer contains the old publication and still
supports the retained choices. A concurrent removal or lost response cannot
establish that outcome. A change in scope or authority discards preparation.
An exact retry uses the original withdrawal operation ID and does not
recreate a draft. An explicit assignment has its own operation ID, followed
by normal submission, independent review and separate app approval. The
existing uniqueness constraint still arbitrates competing assignments.

## Comparing two reviews

The [review screen](../operations/reviewed-services.md#choosing-between-services-with-the-same-name)
uses the current publication ID to distinguish assignments even when display
names coincide. The overview first resolves the current reviewer and pending
candidate under the normal authority checks. A single additional query in
the same read transaction compares all such rows. Catalog-only reads and
views without pending review work skip that query.

For the same Space binding, source server and recipient, consider the most
recently withdrawn assignment. It must have a complete decision, consistent
timing, no invalidation, and the same publisher, reviewer and recipient
accounts, assignments and membership generations. A tie, overlap, missing
decision or change of participants suppresses the comparison. Never search
further back for a more convenient match. Each assignment still receives
fresh permissions and requires its own decision.

| Field | What the reviewer learns |
| --- | --- |
| `source` | The source revision changed, including after a change followed by a restore. |
| `definition` | The stored definition digests differ. |
| `executionMode` | The source switched between anonymous HTTP and local execution. |
| `localProfile` | Both versions use local execution and their profile revisions differ. |

The query projects the current record ID and change flags. Previous verdicts,
record IDs, profile contents, raw configuration and digests stay out of the
response. Neither the comparison nor its absence affects eligibility, grants
or the update endpoint. Capability verification is outside this comparison.
Older clients can ignore this field. Reverting the web and API change needs
no data conversion.

## Integration and recovery

Submission and review compare authority revisions around the permission reads.
An adapter must resolve both version counters consistently from the same authority,
including membership, account suspensions and scoped role changes. It must return
an invalid revision when freshness is unknown. This prevents accepting a mixture
of revisions during evaluation. A concurrent change after that evaluation still
requires a transactional write fence and a fresh delivery decision.

The pilot uses a fresh permission ID for each role, a unique candidate per policy, serializable decisions and chained audit in the same database transaction. PostgreSQL issues fresh source and local profile revisions. The projection checks membership again on each catalog read. The reviewer approves inclusion of the listing only.

The following requirements apply when extending this pilot to live agent access.

- Persist a scoped permission grant with a unique ID per continuous authorization, the candidate and decision under a unique revision, and the current candidate and active revision pointers. Persist typed audience fields and a discriminant. Issuing, withdrawing, changing owner or retiring a publication must use a conditional durable write. When any relevant server definition, binding, authority, assignments or policy change supersedes a candidate, advance its generation even if a subsequent edit restores the previous values.
- In the decision transaction, reread and compare the authenticated membership and role grants, source, assignments and current candidate revision. Include the expected decision state in the atomic write. Commit an audit outbox event with the result so retries after interruption can reread the committed decision and deduplicate the event. Reject mismatched generations. Rollback disables organization publication until this authority is available and reconciled.
- Populate the source from authoritative Space ownership and a verified stdio execution profile or remote HTTP principal. A local profile binds the effective execution context to the authenticated publisher node. An HTTP binding represents anonymous execution or the resolved downstream principal. The caller must be unable to supply either as proof. Keep ownership transfer explicit after departure. Issue a replacement candidate and new grants for the successor.
- Reconcile on initial publication, sync and reconnect, HTTP edits, disable/enable and deletion. Respect existing tombstones and preserve a fresh source revision across deletion and recreation. Serve discovery, admission, cached discovery and call, reconnect, in-flight delivery and notification paths from fresh authoritative reads. Pass the reconciled view directly into shared service access checks. Persist any approved consumer grant on its own path. Complete runtime fencing and protocol compatibility in coordination with #16.
- Extend the scoped review screen with verified capability information in #10. Store and route typed transition reasons and scoped identifiers via #15, including denial, withdrawal, suspension and recovery. Verify safe formatting and retention without recording secrets, raw launch arguments, URLs or tool payloads.

The in-memory cases exercise both policies against synthetic local and HTTP definitions. OrganizationPublicationWebTests covers the listing endpoints, membership, competing decisions, rollback and the audit chain with a synthetic issuer and PostgreSQL. The account-services route tests cover the web interaction. External identity attestation, operational audit delivery and runtime enforcement still require separate integration verification.
