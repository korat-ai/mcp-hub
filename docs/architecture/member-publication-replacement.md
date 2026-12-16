# Personal confirmation after publication withdrawal

Issue #91 permits a new publication of the same service without replacing an
employee's accepted Space assignment. Publication withdrawal still makes the old
service unavailable immediately. It does not itself issue access or reuse consent.

The existing activation transaction is the only writer. It validates a fresh
protected OAuth confirmation, current registration, approved request and live
replacement publication. Before occupying the same consumer/service slot it may
retire the previous member activation for `publication_withdrawn` under these conditions.

- The old and new requests belong to the same employee, login, membership
  generation, assignment, organization, binding, Space, owner authority, client
  registration and server. Their publication IDs differ.
- The old activation matches its approved request and the old request matches the
  durable publication, including its reviewed source revision, definition digest,
  candidate, execution binding and role assignments/permissions.
- The original review and approval precede issuance. The original publication
  has a withdrawal time and a committed `withdraw` operation for its exact ID
  and version. The replacement has its own review, request and owner approval.

Issuance holds the publication lock until commit. The unique index on live
publications prevents reassigning the same service to that recipient before
withdrawal. The withdrawal and its operation record commit together. These
database guarantees establish the order even if the issuing, withdrawing and
assigning hosts have different clocks. The retirement time must still be at
or after the original issuance.

A missing catalog entry, invalidation alone, or an unavailable source is never
proof of withdrawal. The new publication may review a different source revision
or definition. Each request must match its own publication. Equality of old and
new source revisions would incorrectly prevent a reviewed replacement. The
pilot's configured source revision remains an independent gate.

The inboxes and activation form use the same eligibility query only as a hint.
Confirmation repeats it inside the existing serializable PostgreSQL transaction.
Retirement revokes the matching grant and authorization, preserves history,
records the decision and queues cleanup before issuing the replacement.
An aborted transaction rolls back retirement and issuance together. The
in-memory mirrors publish only after commit. Delivery of the callback can fail
after commit. In that case the original request remains consumed and the
new approval has already been used.

Two approvals with different scope sets on a still-live publication continue to
compete for one slot (`otherConfirmed`). The existing expiry, registration-change
and closed-assignment paths retain their precedence and conditions. Other
assignments, other services, colleagues and legacy grants gain no new replacement
rule. No protocol, schema, scope, or automatic-consent change is introduced.

This design does not establish successful token exchange, connection, tool call,
cleanup completion, production deployment, or correctness of all concurrent
interleavings. Those require their own existing integration and acceptance checks.
