# Direct Runbooks checks with installed Codex CLI

From the repository root on macOS, use Python 3.11+, `sandbox-exec` and
Codex CLI 0.144.5 on PATH outside `/Users`. The default checks need no arguments.
Each Codex app-server runs in a temporary profile limited to the fixture's
loopback port. It does not need a login, model turn or user configuration.

```sh
python3 -IB operations/employee/codex_http_check.py
python3 -IB operations/employee/codex_paired_read.py
```

The first script checks one successful read followed by an explicit unavailable
result. The fixture then stops listing its tool. The script asks for status in
the original thread, closes that client and checks again in a fresh profile
on the same URL. Expect `originalThreadRelistedEmpty` and
`freshProfileRelistedEmpty` to be true, with two calls and one read in total.
During each explicit status check, the fixture must return an empty
`tools/list`. It assigns a temporary server title at initialization. That
title must be new and match the CLI status and the source's record of the
empty listing. Overlapping initializations after the unavailable result
invalidate the check. This serial fixture cannot show whether the client
updates automatically or attribute concurrent requests to distinct sessions.

The second script uses two independent processes on one local URL. Anna and
Boris each discover the read-only tool and read the synthetic rollback runbook.
The source holds Anna's second response for up to 15 seconds. The driver waits
for that hold, checks Boris's fresh response, then releases and checks Anna's.
Client startup can discover tools more than once before the first read.
Only this paired fixture adds a per-read `sourceReceipt` alongside the unchanged
[Runbooks v1 fields](../../sdks/conformance/runbooks-v1.json). It must match
in the text, structured content and metadata of each reply.

Require exit code 0 for both scripts. For the paired check, require
`peerReadWhileHeld` and `heldReplyMatched` true, and
`distinctReceipts` equal to 4. A timeout, mismatched request tag, replayed
receipt or a new initialization after reads begin fails the check. Only the
default paired check emits a summary without document contents. The reader names
are synthetic labels. These checks establish no Hub sign-in, Space permissions,
revocation, cross-node delivery or desktop UI behavior.

The paired script also runs a second round in two new temporary profiles.
The source reads the guide for Anna again, holds that response as above,
then sends an empty HTTP 404. Boris must receive another fresh copy in the
same thread after the failure. In `emptyHeldReply`, require `heldHttp404`,
`peerReadWhileHeld` and `peerReadAfterFailure` to be true. Five distinct
source reads yield four delivered documents. The check matches the tool,
request ID and exact transport diagnostic from the pinned CLI against the
fixture's confirmation. A timeout, a 503 or a normal tool error fails it.
A 404 alone cannot establish why a document was unavailable.

To check a new request in Anna's original thread after the 404, run the
following separately. The request has its own tag. The held call is complete.

```sh
python3 -IB operations/employee/codex_paired_read.py --post-failure-call
```

Require exit code 0 and `postFailureCall.sourceRefusalConfirmed` set to true.
The fixture receives Anna's third call and returns only `Synthetic runbook unavailable`.
Her source read count stays at two. Boris then reads a fresh document in his
original thread. Six distinct calls produce five source reads and four documents.
Here the HTTP counts refer to tagged `tools/call` deliveries. If the client
reports a tool error and the fixture sees no matching call, the diagnostic
`clientErrorWithoutHttp` leaves the check unconfirmed and the script exits 1.

To check what a replacement client sees while Boris keeps his original
thread, run this separate scenario.

```sh
python3 -IB operations/employee/codex_paired_read.py --reconnect-after-refusal
```

The replacement-profile checks remove Anna's tool after the source has returned
`Synthetic runbook unavailable` on her third call. The earlier 404 alone
leaves the tool listed. The driver closes Anna's first process, checks that
its temporary profile is gone and opens another one with the same reader
label and local URL. The new profile must report an empty tool list with
the fresh server title issued by the fixture. Every tool list must be empty.
For each replacement the driver waits for the pinned CLI's startup list before
requesting status, even if the thread starts before the first HTTP request arrives.
The report counts startup and the explicit status check together. The empty
profile must make no tool calls. In this mode Boris then reads a third
document with a new matching receipt.

Require exit code 0, `freshProfileRelistedEmpty`, `peerOriginalThread` and
`peerReadAfterReconnect` all true. In `postFailureCall`, check
`sourceRefusalConfirmed`, two `freshDiscoveries`, two source reads
for Anna and three for Boris. Both readers made three tagged calls each.
The fixture controls availability. This exercises CLI discovery and reads
without signing anyone in or checking actual revocation through Hub.

To check a **separate, explicit change in the fixture** after the empty
listing, use this mode on its own.

```sh
python3 -IB operations/employee/codex_paired_read.py --restore-after-refusal
```

Anna's second profile must still see only empty lists. After that process
exits and its temporary profile is gone, the driver makes the read-only tool
available again in the local fixture. Anna's third profile uses the same
reader label and URL. It must discover the tool with a new server title,
then read `Synthetic release rollback runbook` with a new matching receipt.
Boris must read again on his original thread after Anna's third profile exits.

Require exit code 0 and `freshProfileRelistedEmpty`, `fixtureRestoredByDriver`,
`restoredProfileRead` and `peerReadAfterRestore` all true. In `postFailureCall`,
`annaHttpCalls` and `annaSourceReads` still cover the first two profiles.
`restoredAnnaHttpCalls` and `restoredAnnaSourceReads` must both be one.
Seven tagged calls produce six distinct source reads and five delivered
documents. The fixture simulates availability. This check cannot establish
that an owner granted new access or that a previous grant was revoked.

## Check two surviving clients during the same interruption

```sh
python3 -IB operations/employee/codex_paired_read.py --restore-with-owner
```

This variant adds a third temporary CLI profile on the same local URL.
Boris and Marina each read the guide in their original thread at four points.

1. Before Anna's second read.
2. While the fixture holds that reply.
3. After the explicit refusal and empty discovery, before restoration.
4. After Anna reads a fresh copy in a new profile.

The driver checks both complete documents and their individual receipts
at each point. The two reads in a pair run in sequence. Each client keeps
its CLI process, profile and thread ID. A closure notice for that thread
fails the check even if it arrives before the start reply or is already
buffered or readable after the final read. The last sample is taken just
before the driver closes stdin. Notices first observed after that sample
can be part of normal shutdown. The check also rejects new MCP initialization
or tool discovery after that client's initial status. It cannot detect an
unreported closure or measure TCP connection lifetime.

Require exit code 0 and `peerOriginalThread`, `ownerOriginalThread`,
`bothReadWhileToolAbsent`, `peerReadAfterRestore` and `ownerReadAfterRestore`
all true. In `postFailureCall`, check `verifiedOrder` and four source reads
each for Boris and Marina. Expect 12 tagged calls, 11 distinct source reads
and 10 delivered documents. The fixture reads the held document but returns
an empty HTTP 404. A separate refused call reads nothing.

The names identify local fixture slots. This mode does not sign in, test
owner permissions, revoke an actual grant or observe a second Hub node.

## Two connections in one profile

Check whether one installed CLI can keep using the second connection
when the first stops listing the tool. Run from the repository root.

```sh
python3 -IB operations/employee/codex_same_profile.py
```

The temporary profile has two local names for one loopback URL. Both list
`runbooks__get_runbook`. The driver reads the synthetic guide through each
name in the same thread. The driver waits for both startup lists, then
matches each name in the first status response to the fresh title from
its own source. The fixture returns an empty HTTP 404 for a held
reply on the first connection, then refuses a separate call without another
source read. The second connection must still return a fresh guide before
an explicit refresh, with no intervening discovery on that connection.

The status refresh initializes both connections again. Each list must
match its own new server title. Only the first is empty. The second must
return one more fresh guide in the original thread. Require exit code 0,
`firstRefused`, `onlyFirstRelistedEmpty`, `secondReadBeforeRefresh` and
`secondReadAfterRefresh` all true. Six calls produce five source reads and
four received documents. After shutdown, the driver checks the complete
method sequence of both connections for extra calls or reconnects.

The two fixture labels select synthetic responses. They cannot establish
how the client handles two signed-in accounts, two grants, or a withdrawal
in Hub. The calls are serial. This check does not measure automatic updates
or delivery while another call is blocked.

The driver controls and HTTP fixture tests also run on Linux without a CLI.

```sh
python3 -IB -m unittest discover -v -s operations/employee
```

## Two different documents after a client restart

```sh
python3 -IB operations/employee/codex_service_restart.py
```

Use the same temporary profile for two successive CLI processes. Each has
two connections to one local address. Both offer `runbooks__get_runbook`
with the same arguments. The first returns **Synthetic release rollback
runbook** and the second returns **Release checklist**. The source stamps
each copy. The check compares the entire text, structured result and receipt.

The fixture withholds the next rollback document, sends an empty HTTP 404
and explicitly refuses a separate call. The checklist must still work
before and after refreshing the list in the original thread. The first
process must stop before starting the second with the unchanged profile.
Only the checklist should be listed there. The check requires separate complete
startup and status discoveries for both names without new reads, each with a
fresh fixture title. The fixture permits the two additional calls only after
the completed old process and these two discoveries. The driver also checks a direct
call by the known first name. Require another explicit refusal at the
source with no read, then a fresh checklist. Across both processes expect
eight HTTP calls, six source reads and five received documents.

The labels select two synthetic services. Neither process signs in. This
does not establish user permissions, renewal, automatic tool refresh or
what a conversation in the desktop app would choose.

### Read the checklist while the rollback reply is held

```sh
python3 -IB operations/employee/codex_service_restart.py --read-while-held
```

This variant moves the second checklist read into the hold. After the
source accepts the second rollback call, the driver asks for the checklist
in the same CLI thread. It must match the second HTTP request, the new
receipt, the full text and the structured result before releasing the
rollback response. The CLI must return the checklist reply first with
its own request ID. Immediately before release the driver samples buffered
and readable CLI output. If even the start of the first RPC reply is
visible, the check fails. A notification alone is allowed. This samples
the local output stream, with no timing guarantee between that observation
and the release itself. The driver then releases the first request, checks
its empty HTTP 404 and makes a separate call that must be refused without
a new read. The checklist must work after the list refresh and again
after restart. Require `firstProcess.secondReadWhileHeld` true and the
same totals as in the serial run. Run both variants to cover the read
after refusal but before refresh as well.

The fixture delays the first response. This does not measure two live
grants, a real withdrawal, a second Hub node or scheduling by a model.

## Two reader profiles and an unaffected owner

From the repository root, run the following with the same prerequisites.

```sh
python3 -IB operations/employee/codex_two_profiles.py
```

The script uses three temporary profiles on one loopback URL. The
`X-Runbooks-Reader` header selects a synthetic role. It provides no
authentication. The first reader can discover and read the rollback
instructions. The second reader sees an empty list and receives an explicit
refusal when calling the known tool. The fixture then lists the tool for
the second reader and both must read the full document.

One fixture switch hides the tool for both readers. Each reader must get
a fresh refusal before a manual refresh and after a fresh empty listing.
The script restarts each reader in its own original temporary directory,
one at a time, then calls the tool from both readers after each restart.
The owner reads from the original thread at eight checkpoints, including
while each reader is stopped. The script repeats with the restart order
reversed.

Expect two records with different `firstRestart` values. Each must contain
20 attempts, 11 documents and 9 refusals. The CLI result and the fixture
must agree for every call. Refused requests reach this fixture and never
increment its document read count. A disconnected client, an empty list
alone or a replayed response cannot stand in for a refusal.

This checks installed CLI behavior at specific checkpoints. It cannot
establish continuous availability, real employee identity, separate OAuth
registrations, membership removal or enforcement by a Hub before forwarding.

### Withdraw just one approval

Run `python3 -IB operations/employee/codex_two_profiles.py --withdraw-one`
to keep one reader and the owner connected. Both readers begin with the
same tool. After a simulated cancellation all three must still read the
document. Confirm one choice and ask again before refreshing any lists.
Only the selected reader must receive a new refusal. Repeat after refreshing
all three lists, then stop and restart just that reader in its original
profile. The other reader and the owner must each get fresh documents
while that process is stopped and again after it restarts.

The command runs once for each possible selection. Each record identifies
the `withdrawn` reader and lists 17 attempts. The selected reader receives
two documents and three refusals. The other reader and the owner each
receive six documents in their original threads. The standalone command
simulates both decisions in memory. It never changes an account or grant.

### Replace one approval with another

Run `python3 -IB operations/employee/codex_two_profiles.py --replace-approval`.
Start with one working reader, a second reader waiting for a decision and
an owner who keeps reading. The example withdraws the first approval,
then approves the second request. Both readers must get fresh refusals
until the example separately simulates the employee's confirmation.

After confirmation, the second reader must discover the tool and receive
the full guide in its original thread. Restart the first reader in its
original temporary profile. It must still receive a refusal. The second
reader and the owner must both read while the first reader is stopped
and after it returns.

Expect one record with 19 attempts. The first reader receives one
document and five refusals. Check it both before and after refreshing
the list. The second gets three refusals (initially, after refresh and
after approval) followed by three documents. The owner receives seven
documents. An approval alone must never count as a successful read.

The driver simulates all three decisions. This local example checks the
installed CLI against a read-only fixture. It cannot verify account
identity, OAuth consent or support for two simultaneous registrations
on a deployed Hub.

### Read in the next profile while the old reply is still pending

Run `python3 -IB operations/employee/codex_two_profiles.py --replace-while-held`.
The fixture holds the old profile's second read, retires that slot and
makes a new one available at the same URL. Only then does the driver
start the replacement client. The new client, Boris and Marina must each
receive a fresh copy **before** the old reply is released. They must
also read after the old client observes an empty HTTP 404, a separate
explicit refusal and an empty tool list. The refusal reply contains only
its request identifier and result. Boris and Marina stay in their
original threads. After each call the driver checks the original profile
directories and their temporary markers.

The report lists attempts in completion order. The held request starts
after the three `before` rows and finishes after the three `held` rows.
Expect 11 calls, 10 distinct source reads and 9 delivered documents.
`first` and `second` are synthetic slots for Anna's old and new profiles.
The driver samples the old client's pending output just before releasing
the fixture. It cannot order bytes arriving after that last sample.
If a read or the output sample fails before release, cancellation first
closes the fixture and then unblocks the held handler with HTTP 503.
This tests the installed CLI directly with a read-only source. It does
not test sign-in, reapproval in Hub, or the order of a two-node queue.

## Select one service when two guides have the same title

Run `python3 -IB operations/employee/codex_service_selection.py` from
the repository root. This uses the three documents from the
[owner revocation exercise](../../tests/Korat.Auth.Tests/OrganizationPublicationWebTests.OwnerRevocationReads.cs).
It uses one temporary CLI profile, one thread and one loopback URL.
Four local connection names represent three existing approvals and a
possible replacement. Each visible connection has the same read-only
tool and arguments.

| Step | Connections listing the tool | Explicit calls that must return no document |
| --- | --- | --- |
| Initial | original, sibling, south | fresh |
| After simulated withdrawal | sibling, south | original before and after refresh, fresh |
| After simulated approval | sibling, south, fresh | original |

The original and South guides have the same title. Check the body and
marker as well as the new receipt for every read. South must return
`SYNTHETIC-SOUTH-v1`. The sibling service must return **Release checklist**.
The replacement must receive a fresh copy of the original guide. Expect
13 matched HTTP calls, 8 documents and 5 explicit refusals without new
source reads. A missing tool in the refreshed list alone is insufficient.

The fixture selects documents by local labels. It has no identities or
authorization server. This check cannot establish access in real
organizations, perform a Hub withdrawal or confirm automatic refresh.
