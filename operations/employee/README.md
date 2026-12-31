# Direct Runbooks checks with installed Codex CLI

From the repository root on macOS, use Python 3.11+, `sandbox-exec` and
Codex CLI 0.144.5 on PATH outside `/Users`. The two scripts take no arguments.
Each Codex app-server runs in a temporary profile limited to the fixture's
loopback port. It does not need a login, model turn or user configuration.

```sh
python3 -IB operations/employee/codex_http_check.py
python3 -IB operations/employee/codex_paired_read.py
```

The first script checks one successful read followed by an explicit unavailable
result. The second uses two independent processes on one local URL. Anna and
Boris each discover the read-only tool and read the synthetic rollback runbook.
The source holds Anna's second response for up to 15 seconds. The driver waits
for that hold, checks Boris's fresh response, then releases and checks Anna's.
Client startup can discover tools more than once before the first read.
Only this paired fixture adds a per-read `sourceReceipt` alongside the unchanged
[Runbooks v1 fields](../../sdks/conformance/runbooks-v1.json). It must match
in the text, structured content and metadata of each reply.

Require exit code 0, `peerReadWhileHeld` and `heldReplyMatched` true, and
`distinctReceipts` equal to 4. A timeout, mismatched request tag, replayed
receipt or a new initialization after reads begin fails the check. Only the
paired check emits a summary without document contents. The reader names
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

The driver controls and HTTP fixture tests also run on Linux without a CLI.

```sh
python3 -IB -m unittest discover -v -s operations/employee
```
