# Check directory freshness and the last import attempt

Open [Account → Team sharing](../operations/organization-sharing.md) as a
local administrator of a named organization. Refreshing the page reads
status without running an import, checking a subscription or changing access.

**Example.** A snapshot observed at 09:00 UTC with a one-hour lifetime
expires at 10:00 UTC even if the 09:58 attempt found no export. A failed
attempt can also coexist with a current snapshot.

## Read the two observations separately

The private, non-cacheable `GET /api/organization-sharing` includes
`organizations[].directory` only after the existing local administrator
check. An invitation or Space ownership alone gives no visibility.
The status exposes UTC ISO 8601 timestamps and fixed states only.

- `checkedAt` is the server's read time. Refresh to recheck an open tab.
- `snapshot` comes from the committed directory, including manual imports
  ([#20](https://github.com/korat-ai/mcp-hub/issues/20)). `observedAt` is
  when the source was observed. The `state` is `current` from that time
  until its maximum age, `stale` at expiry and `unconfirmed` if the server
  clock precedes the observation. `validUntil` shows the exclusive deadline,
  capped at the latest representable UTC time.
- `lastAttempt` gives `finishedAt` and `outcome` for the latest finished
  automation attempt **on this server**. A process restart loses that result.
  Another replica may show a different attempt or none. Manual imports
  leave it unchanged.

Either observation can be absent or null. With neither, `directory` is
absent or null. A job can finish during the database read. Refresh after
concurrent work and use receipts for commit history. This view cannot
confirm a running schedule, current entitlement or any user's access.

## Operator actions

| Observation | What to check |
| --- | --- |
| Missing or stale snapshot | Obtain a fresh, complete [verified export](directory-import.md). For a concurrent completion, refresh the view first. Reconcile any uncertain write before requesting a new export. |
| `unconfirmed` | Verify clocks and observation time. Never redate cached data. |
| `noChanges` | The source offered no export. Check the deadline. |
| `completed` | Check the observation time. Replaying an old receipt cannot advance it. |
| `unavailable`, `notIncluded`, `notYetActive`, `expired`, `revoked` | Check agreement scope, dates and confirmation with the host operator. Never automatically fall back to manual imports. |
| `invalidExport`, `sourceUnavailable` | Check the approved input or source upstream. Keep identities, connector details, payloads, secrets and raw errors out of logs. |
| `writeUnconfirmed` | The recurring loop stops. Reconcile the receipt and retry the same operation ID and frozen intent under current approval before restarting. |

Keep verified suspensions and local revocations available throughout
[recovery](directory-automation.md#upgrade-stop-and-recover).

## Optional host setup

The default host registers no jobs. Snapshots remain visible without
automation. For [local attempt reporting](https://github.com/korat-ai/mcp-hub/issues/19#issuecomment-7849689849),
register a singleton in the web process with the stable installation ID
and the **same job instances** the host runs. Bind one job to each
configured organization and connector using the existing directory settings.

```csharp
using Korat.Persistence.DirectoryImport;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddSingleton(new DirectoryAutomationMonitor(installation, jobs));
```

The optional monitor supplies results to `EfOrganizationSharing`. Registration
starts no work. `RunOnceAsync` and each `RunAsync` iteration publish an
immutable result on completion, before the loop calls its observer.
Busy rejections and cancellations without a result preserve the prior attempt.
If the host clock cannot timestamp the result, the job still returns it to
the host and clears the prior observation. Use the host's operational logs
and the durable receipt to investigate.

## Verify with synthetic data

Run the [PostgreSQL import checks](directory-import.md#reproduce-the-postgresql-checks)
and [sharing API and route tests](../operations/organization-sharing.md#recovery-and-verification).
Check for skips. Use two named organizations with different local
administrators and a fake clock for these checks.

1. Import into one organization without a monitor. Inspect the raw response.
   Only its local administrator should see its snapshot. Check an invitee
   and the other administrator for disclosure.
2. Register the monitor, run a job returning no export and advance to expiry.
   Expect `noChanges` alongside `stale`. Refresh and verify no source read or write.
3. Restart with new jobs against the same database. The snapshot should
   survive and the previous attempt should disappear.
