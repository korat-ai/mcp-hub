# Customer reads at the source

The [source acceptance case for #23](https://github.com/korat-ai/mcp-hub/issues/23#issuecomment-7926168077)
asks which account actually read an order. A shop serves two customers of the
same bot and an employee through the same service. The shop decides which
orders belong to the signed-in customer. The gateway decides whether that
customer can use the service and receive the reply on this connection.

## Bind the source once

1. The trusted gateway verifies the caller and resolves the approved service
   revision as for [private sessions](workload-sessions.md). The
   [policy](../../apps/Korat.Cloud/Gateways/Admission/WorkloadPolicy.cs)
   supplies the traffic class, execution binding and expected upstream
   principal. Employees use the separate internal admission path.
2. A trusted connector establishes a read-only source connection. It obtains
   the authenticated customer and effective account from the source. It must
   never construct evidence by copying the expected grant. Its
   [IWorkloadReadSource](../../apps/Korat.Cloud/Gateways/Admission/CustomerWorkloadReads.cs)
   exposes an immutable identity and a revocation signal for that connection.
   Give each new connection a fresh ID and expiry. Revoke the old one on
   sign-out, reconnect, account change or loss of confidence in the binding.
3. Pass the verified route and connector to `OpenCustomerReadSession`.
   The source identity must match the entire route, including organization,
   Space, workload, credential generation, audience, consumer, customer,
   delegated user, service and revision. The binding and actual upstream
   principal must match the customer-facing grant. The local gate refuses
   an expired source, a token that cannot be cancelled or a second handle for
   the same source object, even after close. It checks for duplicate connection
   IDs among active sessions in this gate. The trusted connector must issue
   fresh IDs across reconnects, gates and restarts. Keep the handle with the
   original connection. It cannot dispatch callbacks or use discovery,
   subscriptions or queued events.

## Read and hand off a result

Call [ReadCustomerAsync](../../apps/Korat.Cloud/Gateways/Admission/CoordinatedWorkloadAdmission.cs)
with the original handle, freshly verified route, resource ID and response
limit. The only business input is a nonempty UUID. The gateway charges
16 bytes plus the maximum reply through
[local and shared admission](workload-capacity.md).
An overloaded request cannot start a source read. Every lookup goes back
to the bound source, including repeat lookups.

The connector receives the resource ID, byte limit and cancellation token.
It must enforce the limit while reading, report the identity that served
the request and return only after the read has stopped. The gateway checks
the receipt against the bound identity, including the connection ID and
expiry, and the requested resource ID. A missing approval or conflicting
receipt retires this connection and suppresses outstanding reads on it.
Reopen only with a freshly verified connection. A missing order on a
valid connection is an ordinary lookup. Oversized replies are withheld.
An uncertain worker outcome or unconfirmed finish yields
`Indeterminate` with no data. Never replay an uncertain read automatically.

After shared confirmation, the [local gate](../../apps/Korat.Cloud/Gateways/Admission/WorkloadSessions.cs)
checks the session, grant, revocation signal and source deadline under its
lock. Expiry by elapsed time or wall clock blocks delivery even when a timer
fires late. A locally observed withdrawal during the read or confirmation
also suppresses the reply. Connector code and remote queries run outside
the lock. Cancellation alone cannot confirm that a worker stopped.

## What the shop verifies

The [synthetic merchant](../../tests/Korat.Cloud.IntegrationTests/Admission/SyntheticMerchant.cs)
uses a second disposable PostgreSQL 16 database. The trusted test harness
selects one of two restricted `NOLOGIN` roles with `SET LOCAL ROLE` in a
read-only transaction. The roles access shop data only through
[security barrier views](https://www.postgresql.org/docs/16/sql-createview.html).
The views use [`CURRENT_USER`](https://www.postgresql.org/docs/16/functions-info.html)
to identify the effective database role. Role selection stays outside the
order request. This setup simulates an authenticated merchant connection.

The shop starts with the shared bot route. It issues each role its own
customer ID, account, binding, connection ID and expiry in PostgreSQL.
The test links Hub grants to those two identities. Orders belong to
merchant accounts. A single query reads the approval and the status of an
owned order in the same snapshot.

| Lookup on an authorized connection | Gateway decision | Response |
| --- | --- | --- |
| Own order | `Admitted` | Order status |
| Another customer's order | `Admitted` | One zero byte |
| Unknown order | `Admitted` | One zero byte |

The last two cases are indistinguishable by decision and payload. Timing
remains untested. A miss still requires a valid account and matching receipt.

The [two-customer test](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityClusterTests.CustomerReads.cs)
changes an order's status, transfers it between accounts and then changes
one role's account at the shop alone. The gateway must withhold the mismatched
receipt. The other customer and the internal worker can continue. The test
then removes the second customer's approval at the source. Its completed
denial releases concurrency. The test reconciles each customer's reads
with the finished slots and byte charges in the shared ledger. Both
Orleans silos run in one process.

The cancellation case holds the orders table until a customer read is
waiting in PostgreSQL. With one shared slot, another customer's read is
initially refused. Closing the first handle cancels the pending read.
The fixture reports a confirmed stop only when the matching cancellation
also carries PostgreSQL's query cancellation acknowledgement. The second
customer can then read. With only a local cancellation signal the gateway
keeps the slot charged until the worker's termination is confirmed.

The [lifetime tests](../../tests/Korat.Cloud.IntegrationTests/Admission/WorkloadCapacityClusterTests.CustomerReadLifetime.cs)
use a controlled source and coordinator to hold admission, execution and
confirmation open. They cover overload, cancellation, late expiry and
uncertain completion separately from the PostgreSQL checks.

## Deployment and evidence limits

Hosted and self-managed installations keep this path disabled. There is no
public endpoint, enrollment flow, application migration or production shop
connector. To withdraw the adapter, stop new reads, close bound sessions and
follow [capacity recovery](workload-capacity.md) for outstanding work. Keep
the ledger. Keep customer and order data out of logs. Restrict attribution
to [protected metadata](runtime-and-operations.md#operational-evidence).

Ownership is evaluated at the source read. A later transfer affects the
next lookup. A gateway with [shared authority](workload-authority.md)
also checks the current registration and grant after capacity confirms
completion. A source ownership change can still race handoff. A connector
must signal changes promptly and retire the connection when it can no
longer establish current authority.

The fixture starts with synthetic authenticated identities. External sign-in,
cross-host policy delivery, confirmed upstream termination and client receipt
still require separate evidence. Measure employee latency under customer
traffic on a shared dependency across two hosts before enabling this path.
