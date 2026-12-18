# TypeScript publisher SDK

`@korat-ai/publisher` is an ESM library for Node.js 22 and later. It uses the
[official MCP TypeScript SDK](https://github.com/modelcontextprotocol/typescript-sdk)
for MCP initialization, discovery, calls and cancellation. Version `0.1.0`
is available as a local package build. Run the [build](#reproduce) first.
In an ESM app, install the archive and the matching SDK used by the host.

```sh
npm install ./korat-ai-publisher-0.1.0.tgz @modelcontextprotocol/sdk@1.32.3
```

The [standalone consumer](../conformance/consume.mts) runs a complete local
example from the built package.

## Register a typed handler

```ts
import type { Tool } from '@modelcontextprotocol/sdk/types.js';
import type { Transport } from '@modelcontextprotocol/sdk/shared/transport.js';
import { PublisherEndpoint, typedTool, type JsonObject } from '@korat-ai/publisher';

const definition: Tool = {
  name: 'get_runbook',
  description: 'Read the synthetic release rollback runbook.',
  inputSchema: {
    type: 'object',
    properties: { runbook_id: { type: 'string' } },
    required: ['runbook_id'],
    additionalProperties: false,
  },
  annotations: { readOnlyHint: true },
};

function parseLookup(input: Readonly<JsonObject>): { runbook_id: string } {
  if (input.runbook_id !== 'release-rollback') throw new Error('Invalid lookup');
  return { runbook_id: input.runbook_id };
}

const tool = typedTool(definition, parseLookup, async (_lookup, signal) => {
  signal.throwIfAborted();
  return { title: 'Synthetic release rollback runbook' };
});
const endpoint = new PublisherEndpoint('runbooks', [tool]);

export function attach(transport: Transport, admission: AbortSignal) {
  return endpoint.attach(transport, admission);
}
```

The library requires a closed top-level object input schema with declared
properties. It rejects undeclared or missing required keys and calls the
explicit runtime parser on every admitted invocation. Use that parser to
check types, nested values and domain constraints and return your typed input.
General JSON Schema validation is the application's responsibility. A handler
returns text or a JSON object. JSON objects appear as `structuredContent` with
an equivalent JSON text fallback. Tool annotations describe the intended effects.

## Adapt reviewed tools from an existing MCP service

The host supplies an initialized, connected official MCP `Client` and the
full locally reviewed definitions. For the same synthetic lookup above:

```ts
import type { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { selectTextTools } from '@korat-ai/publisher';

export async function fromUpstream(upstream: Client) {
  const tools = await selectTextTools(upstream, [{ definition, parseArguments: parseLookup }]);
  return new PublisherEndpoint('runbooks', tools);
}
```

Discovery compares every decoded field of each selected tool against the
reviewed snapshot, including its name, description, titles, input schema and
annotations. Missing, duplicate or altered selections, tool metadata, icons,
output schemas and unsupported extensions fail setup. An explicitly reviewed
`execution.taskSupport: 'forbidden'` descriptor is accepted when it matches
exactly. Tool selection is fixed for its lifetime. Review each upstream
revision and rediscover with a fresh client when an execution identity or
upstream catalog changes. The parser
returns the validated JSON object to forward. The adapter accepts ordinary MCP
results consisting of text blocks with at least one nonempty text value.
Structured output, task-related result or block metadata, result extensions
and unsupported content fields produce generic errors. Successful text blocks
are copied without upstream annotations or metadata. The host owns and closes
the upstream client and supplies separate clients for separate execution
identities.

## Lifecycle and limits

`attach()` accepts one fresh, already admitted official MCP `Transport` per
session. Close the returned session on revocation, connection loss or shutdown,
or abort the admission signal. The transport must signal peer closure and
respect its own close contract. The endpoint shares one call limit across its
sessions. No transport listener, enrollment, sign-in or production gateway
connector is included. The host owns admission, authentication, access checks,
wire framing and byte limits before decoding, and session/process lifetimes.
Use a trusted upstream and enforce allowed side effects at the service. A
successful upstream's text can contain arbitrary service data.

| Bound | SDK behavior |
| --- | --- |
| Contract | Version `1` in MCP implementation info. MCP protocol version negotiation uses the official SDK. |
| Catalog | At most 32 tools and 128 KiB serialized list response. |
| Upstream discovery | Eight pages, 256 tools, 128 KiB per decoded page and a 15-second overall deadline. |
| Arguments and result | At most 128 KiB each in serialized JSON, including the complete result (structured and text representations). |
| Execution | Four concurrent calls across sessions by default, with no waiting queue, and a 30-second deadline. Configure `maxConcurrentCalls` (1–128) and `deadlineMs` (1–300,000) when constructing the endpoint. |

Cancellation reaches local handlers and sends standard MCP cancellation to an
upstream. A local async handler that ignores cancellation retains its slot until
its promise completes. Synchronous blocking work can delay the JavaScript event
loop, including deadlines. An upstream MCP client can finish its local wait
before the remote operation stops. The service owns cancellation compliance
and operation semantics. Never replay a cancelled call automatically.

## Reproduce

From the repository root:

```sh
cd sdks/typescript
npm ci
npm test
npm run build
npm pack
```

The package includes JavaScript, TypeScript declarations, README and Apache-2.0
license. The tests use official SDK in-memory transports and the shared
[Runbooks fixture](../conformance/runbooks-v1.json) for both publisher paths.
They exercise discovery drift, validation, limits and cancellation. Run
`bash sdks/conformance/check-typescript.sh` from the repository root to test
the packed library as well. Raw framing limits, remote processes, real
client sign-in, deployed endpoints and Codex require separate verification.
