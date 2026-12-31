# Check Runbooks at the HTTP source

Run from the repository root with Python 3.11 or later.

```sh
python3 -IB -m unittest discover -v -s operations/employee -p test_runbooks_source.py
```

The tests open one temporary loopback URL. The source lists `get_runbook`.
The qualified name `runbooks__get_runbook` belongs to the consumer side.
The request and both forms of the document match the
[portable fixture](../../sdks/conformance/runbooks-v1.json). A fresh receipt
travels separately in `_meta.sourceReceipt`. The tool takes only a runbook ID.

## What counts as a read

1. Follow the [backend handshake](../../apps/Korat.Cloud/Mcp/Space/SpaceBackendSession.cs)
   for each client. Send `initialize`, the initialized notification and
   `tools/list`. The [HTTP transport](../../apps/Korat.Cloud/Mcp/Http/HttpMcpClient.cs)
   echoes the negotiated `Mcp-Session-Id` and `MCP-Protocol-Version`.
   The fixture requires both on subsequent calls and rejects the test
   reader header. Discovery must leave the source read count at zero.
2. Read once from each of three sessions. Match the full document and its
   receipt against one new entry in `source.reads`. Use that entry's local
   session number to select a reader. The same request ID can occur in all
   three sessions. Initialization order does not identify the reader.
3. Call `source.hold_next(session)` once. Start that reader's next call in
   a worker. Wait for `source.held`. Check both other sessions' fresh replies
   while the first is pending. Always set `source.release` in a `finally`
   block. Verify the waiting reply against its own entry, then read again.
4. Check `source.valid` after closing the fixture. Timeout (15 seconds)
   or teardown while waiting invalidates the run and returns an empty 503.
   An entry alone records acceptance at the source, not client delivery.

This is a local HTTP exercise with the message shapes in the linked code.
The Python tests do not start the .NET transport, an installed app or Hub.
The receipt distinguishes whole replies. It cannot distinguish identical
document bytes copied into a reply with fresh metadata. Session numbers
are temporary test observations. They establish no identity, permission
or revocation. Keep the source local and omit URLs, session IDs, receipts
and documents from reports.
