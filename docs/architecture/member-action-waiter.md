# Returning one selected action to its original Space request

Anna opens two applications. Both send request 17. She closes the first
while its read is in progress. Only the second application may receive
the second result. Reopening the first application and asking again
requires a fresh decision, even with the same ID.

This is the [aggregation step](https://github.com/korat-ai/mcp-hub/issues/353)
of the [response design](https://github.com/korat-ai/mcp-hub/issues/348#issuecomment-8090083378).
Both existing public dispatch methods still refuse selected calls.
Only the isolated fixtures use the internal entry. There is no schema change.

## From selection to receipt

1. The [Space aggregator](../../apps/Korat.Cloud/Mcp/Space/SpaceMcpAggregatorGrain.ActionReplies.cs)
   parses one request with an integer or string ID. Capture the client ID
   and type, backend object, opening, registration, service, route and
   observed definition before yielding. Check that basis after awaits.
   An idle or replacement backend cannot resume the old request. Require
   a selected ticket and verify it again before forwarding.
2. The [backend](../../apps/Korat.Cloud/Mcp/Space/SpaceBackendSession.Actions.cs)
   allocates a fresh numeric source ID. Freeze the complete server dispatch
   and register one waiter by attempt ID before sending. Share the ordinary
   handoff gate until the [start decision](member-action-start.md) returns
   or the local wait ends. If the callback arrives first, keep its waiter
   reachable by teardown until forwarding ends. Never hold the gate for
   a late acknowledgement after cancellation or expiry. The waiter never
   enters the ordinary line decoder or its pending map.
   Enforce one deadline across selection, queueing, receipt and the last
   recheck. A caller can shorten the five-minute limit.
3. An observed employee opening keeps the ordinary tracked writer and
   adds a [distinct callback](../../apps/Korat.Cloud/Gateways/CallbackServerStreamWriter.cs)
   on the same grain key. [Local](member-action-output.md) and
   [remote](member-action-transfer.md) callbacks carry a
   [typed receipt](../../apps/Korat.Cloud/Gateways/MemberActionReceipt.cs).
   Require the entire original dispatch, canonical JSON-RPC line with LF,
   numeric source ID, digest and refusal flag. Ignore unrelated, malformed,
   late and duplicate input. The restricted HTTP read and normalized line
   each have a 1 MiB limit. The complete remote packet must also fit
   1 MiB including its header. A remote withhold can be silent.
4. [Check durable evidence](../../apps/Korat.Cloud/Web/Spaces/OrganizationPublications.ActionReceipt.cs)
   while the exact waiter is live. Bind the confirmed start and the
   matching local or receiver output to the original execution and digest.
   Publication alone cannot satisfy a waiter. A callback can precede
   recording its invocation. Allow both four-second progress attempts
   plus one second, bounded by the request deadline. Waiting for callback
   return here would deadlock.
5. [Map the result](../../apps/Korat.Cloud/Mcp/Space/MemberActionResult.cs)
   to the original ID. Rewrite resource links using the original server.
   Preserve absent, null and nested error data separately. Bind the
   receipt digest, refusal flag, client ID, outcome and exact transformed
   bytes into a second digest. Keep both forms internal. Recheck authority
   for source data at receipt and after forwarding returns. Replacing a
   grant, registration or definition invalidates the old result.

| Observation | Outcome |
| --- | --- |
| Missing or mismatched proof | The callback cannot consume a waiting request. |
| Matching pending output, invocation still unconfirmed after the wait | Withhold the result. Preserve the outstanding record for drain. |
| Matching invoked or returned output | Compete to complete only the exact live waiter after rechecking authority. |
| Canonical refusal with no output or a proven local skip | Only the generic refusal can complete that attempt. Never copy source details. |
| Cancellation, closure, replacement or deadline | Retire that waiter. A late callback cannot complete a new read. |

## Cancellation and remaining work

[Orleans forwards cancellation](https://learn.microsoft.com/en-us/dotnet/orleans/grains/cancellation-tokens)
during the original call. If a forwarded request ends without a result,
allow up to three seconds for a separate cancellation command addressed
to the frozen worker. This cleanup cannot extend permission to return
data. The [worker](../../apps/Korat.Cloud/Gateways/HttpMcpProxyGrain.ActionCancellation.cs)
matches session, connection and execution. An early command reserves the
exact dispatch digest until dequeue. An active command signals only that
attempt. A duplicate cannot reopen a slot. Early and seen attempts share
the per-execution limit. A full set refuses new work. Its practical memory
cost remains to be measured. A handler may ignore cancellation. Keep
tracking its return and any outstanding callback independently of the
caller. Never infer that a source stopped, discard uncertain history or
retry the operation on this basis.

[Ordering](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.Ordering.cs),
[lifetime](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.Lifetime.cs),
[delayed acknowledgement](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.Acknowledgement.cs),
[receipt evidence](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionWaiter.Evidence.cs)
and [cancellation](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.ActionCancellation.cs)
tests use isolated providers. The [Orleans test](../../tests/Korat.Auth.Tests/SessionRoutingTableTests.ActionReceipt.Rpc.cs)
checks grain reference identity and serialization through a separate
in-process probe. It does not run the production aggregator across hosts.

Keep employee activation closed. [HTTP admission](https://github.com/korat-ai/mcp-hub/issues/354)
must still order the final transformed response against edits and record
its own invocation and return in both telemetry modes. No earlier success
proves the device received data. [Recovery and capacity](https://github.com/korat-ai/mcp-hub/issues/349)
must exercise mixed versions, stalled handlers, cancellation loss,
restarts, outstanding records and per-organization load before rollout.
