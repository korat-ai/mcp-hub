// Compiled and run in a fresh directory with the packed npm archive.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { PublisherEndpoint, typedTool } from '@korat-ai/publisher';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { InMemoryTransport } from '@modelcontextprotocol/sdk/inMemory.js';
import { CallToolResultSchema, type Tool } from '@modelcontextprotocol/sdk/types.js';

const fixture = JSON.parse(readFileSync('runbooks-v1.json', 'utf8'));
assert.equal(fixture.fixtureVersion, 1);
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
const title = 'Synthetic release rollback runbook';
const marker = 'SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1';

function parse(args: Record<string, unknown>) {
  if (typeof args.runbook_id !== 'string') throw new Error('Expected a runbook ID');
  return { id: args.runbook_id };
}
const tool = typedTool(definition, parse, async ({ id }) => {
  if (id !== 'release-rollback') throw new Error('Unknown example ID');
  return {
    title, marker,
    document: `# ${title}\n\nFixture: ${marker}\n\nThis is a synthetic document. Reading it performs no rollback.`,
  };
});

const endpoint = new PublisherEndpoint('runbooks', [tool]);
const [clientSide, publisherSide] = InMemoryTransport.createLinkedPair();
const session = await endpoint.attach(publisherSide);
const client = new Client({ name: 'consumer', version: '1' });
try {
  await client.connect(clientSide);
  assert.equal(client.getServerVersion()?.version, '1');
  const catalog = await client.listTools();
  assert.deepEqual(catalog.tools, [fixture.tool]);
  assert.equal(catalog.nextCursor, undefined);
  const call = async (args: Record<string, unknown>) => CallToolResultSchema.parse(
    await client.callTool({ name: 'get_runbook', arguments: args }),
  );
  assert.equal((await call({ runbook_id: 'not-found' })).isError, true);
  const reply = await call(fixture.arguments);
  assert.ok(!reply.isError);
  assert.ok(reply.structuredContent);
  assert.deepEqual(reply.structuredContent, fixture.result);
  assert.equal(reply.content.length, 1);
  const [block] = reply.content;
  assert.ok(block.type === 'text');
  assert.deepEqual(JSON.parse(block.text), fixture.result);
  console.log('npm consumer matched runbooks-v1:', reply.structuredContent.title);
} finally {
  await client.close();
  await session.close();
}
