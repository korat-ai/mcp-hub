import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { setImmediate } from 'node:timers/promises';
import test from 'node:test';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { InMemoryTransport } from '@modelcontextprotocol/sdk/inMemory.js';
import { Server } from '@modelcontextprotocol/sdk/server/index.js';
import { CallToolRequestSchema, CallToolResultSchema, ListToolsRequestSchema, RELATED_TASK_META_KEY } from '@modelcontextprotocol/sdk/types.js';
import { CONTRACT_VERSION, PublisherEndpoint, selectTextTools, typedTool } from '../dist/index.js';

const fixture = JSON.parse(readFileSync(new URL('../../conformance/runbooks-v1.json', import.meta.url), 'utf8'));
const definition = fixture.tool;
const args = fixture.arguments;
const name = definition.name;
const result = fixture.result;

function parseArguments(input) {
  if (input.runbook_id !== args.runbook_id) throw new Error('Private parser detail');
  return { runbook_id: input.runbook_id };
}

function deferred() {
  let resolve;
  const promise = new Promise(done => { resolve = done; });
  return { promise, resolve };
}

async function connect(t, endpoint, cancellation) {
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  const session = await endpoint.attach(serverTransport, cancellation);
  t.after(() => session.close());
  const client = new Client({ name: 'synthetic-client', version: '1' });
  t.after(() => client.close());
  await client.connect(clientTransport);
  return { client, session, serverTransport };
}

async function upstream(t, list, call, onSend) {
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  if (onSend) {
    const send = serverTransport.send.bind(serverTransport);
    serverTransport.send = (message, options) => send(onSend(message), options);
  }
  const server = new Server({ name: 'synthetic-upstream', version: '1' }, { capabilities: { tools: {} } });
  server.setRequestHandler(ListToolsRequestSchema, list);
  server.setRequestHandler(CallToolRequestSchema, call);
  t.after(() => server.close());
  const client = new Client({ name: 'upstream-client', version: '1' });
  t.after(() => client.close());
  await server.connect(serverTransport);
  await client.connect(clientTransport);
  return client;
}

function call(client, arguments_ = args, options) {
  return client.callTool({ name, arguments: arguments_ }, CallToolResultSchema, options);
}

function expectError(response, message) {
  assert.deepEqual(response, { content: [{ type: 'text', text: message }], isError: true });
}

function published(handler = () => result, parser = parseArguments, tool = definition) {
  return typedTool(tool, parser, handler);
}

function reviewed(tool = definition) {
  return [{ definition: tool, parseArguments }];
}

test('typed path exactly matches the shared Runbooks fixture', async t => {
  assert.equal(CONTRACT_VERSION, String(fixture.fixtureVersion));
  const local = structuredClone(definition);
  const tool = published(input => {
    assert.deepEqual(input, args);
    return result;
  }, parseArguments, local);
  local.inputSchema.properties.runbook_id.type = 'boolean';
  const { client } = await connect(t, new PublisherEndpoint('runbooks', [tool]));
  assert.equal(client.getServerVersion().version, CONTRACT_VERSION);
  const listing = await client.listTools();
  assert.deepEqual(listing.tools, [definition]);
  listing.tools[0].annotations.readOnlyHint = false;
  assert.deepEqual((await client.listTools()).tools, [definition]);
  const actual = await call(client);
  assert.deepEqual(actual.structuredContent, result);
  assert.deepEqual(JSON.parse(actual.content[0].text), result);
});

test('reviewed adapter lists the fixture and forwards only the validated arguments and text', async t => {
  const upstreamRequests = [];
  const other = { ...definition, name: 'unselected' };
  const remote = await upstream(t,
    ({ params }) => params?.cursor === undefined
      ? { tools: [other], nextCursor: 'second' }
      : { tools: [definition] },
    ({ params }) => {
      upstreamRequests.push(params);
      return {
        content: [{ type: 'text', text: JSON.stringify(result), annotations: { priority: 1 }, _meta: { private: true } }],
        _meta: { private: true },
      };
    });
  const local = structuredClone(definition);
  const selecting = selectTextTools(remote, reviewed(local));
  local.annotations.readOnlyHint = false;
  const tools = await selecting;
  const { client, session } = await connect(t, new PublisherEndpoint('runbooks', tools));
  assert.deepEqual((await client.listTools()).tools, [definition]);
  const bad = await call(client, { ...args, hidden: true });
  expectError(bad, 'Invalid tool arguments.');
  const actual = await client.callTool({ name, arguments: args, _meta: { private: 'do not forward' } });
  assert.deepEqual(actual, { content: [{ type: 'text', text: JSON.stringify(result) }] });
  assert.deepEqual(JSON.parse(actual.content[0].text), result);
  assert.deepEqual(upstreamRequests, [{ name, arguments: args }]);
  await session.close();
  await session.close();
  assert.equal((await call(remote)).isError, undefined, 'upstream remains host-owned');
});

test('adapter refuses absent, drifting, task/output, duplicate and unbounded discovery', async t => {
  const cases = {
    absent: () => ({ tools: [] }),
    description: () => ({ tools: [{ ...definition, description: 'changed' }] }),
    nestedSchema: () => ({ tools: [{ ...definition, inputSchema: { ...definition.inputSchema, properties: { runbook_id: { type: 'number' } } } }] }),
    annotation: () => ({ tools: [{ ...definition, annotations: { readOnlyHint: false } }] }),
    missingAnnotation: () => ({ tools: [{ ...definition, annotations: undefined }] }),
    outputSchema: () => ({ tools: [{ ...definition, outputSchema: { type: 'object' } }] }),
    taskOnly: () => ({ tools: [{ ...definition, execution: { taskSupport: 'required' } }] }),
    optionalTask: () => ({ tools: [{ ...definition, execution: { taskSupport: 'optional' } }] }),
    unreviewedForbiddenTask: () => ({ tools: [{ ...definition, execution: { taskSupport: 'forbidden' } }] }),
    addedMetadata: () => ({ tools: [{ ...definition, _meta: { context: 'synthetic' } }] }),
    addedIcons: () => ({ tools: [{ ...definition, icons: [{ src: 'https://example.invalid/icon.svg' }] }] }),
    unknownDescriptorField: () => ({ tools: [{ ...definition, extension: 'synthetic' }] }),
    unknownAnnotationField: () => ({ tools: [{ ...definition, annotations: { ...definition.annotations, extension: 'synthetic' } }] }),
    duplicate: ({ params }) => params?.cursor === undefined ? { tools: [definition], nextCursor: 'next' } : { tools: [definition] },
    emptyCursor: () => ({ tools: [definition], nextCursor: '' }),
    repeatedCursor: () => ({ tools: [], nextCursor: 'repeat' }),
    pageLimit: ({ params }) => ({ tools: [], nextCursor: String(Number(params?.cursor ?? '0') + 1) }),
    toolLimit: () => ({ tools: Array.from({ length: 257 }, (_, i) => ({ ...definition, name: `tool_${i}` })) }),
    oversized: () => ({ tools: [{ ...definition, description: 'x'.repeat(128 * 1024) }] }),
    secretError: () => { throw new Error('private connection detail'); },
  };
  for (const [label, list] of Object.entries(cases)) {
    await t.test(label, async t => {
      let calls = 0;
      const remote = await upstream(t, list, () => { calls++; return { content: [] }; });
      await assert.rejects(selectTextTools(remote, reviewed()), /^Error: Publisher could not load the reviewed upstream tools\.$/);
      assert.equal(calls, 0);
    });
  }
  const disconnected = new Client({ name: 'disconnected', version: '1' });
  await assert.rejects(selectTextTools(disconnected, reviewed()), /initialized upstream/);
});

test('explicit task-forbidden descriptor must be reviewed and match exactly', async t => {
  const ordinary = { ...definition, execution: { taskSupport: 'forbidden' } };
  const remote = await upstream(t, () => ({ tools: [ordinary] }), () => ({ content: [{ type: 'text', text: JSON.stringify(result) }] }));
  const { client, session } = await connect(t, new PublisherEndpoint('runbooks', await selectTextTools(remote, reviewed(ordinary))));
  assert.deepEqual((await client.listTools()).tools, [ordinary]);
  assert.deepEqual(JSON.parse((await call(client)).content[0].text), result);
  await session.close();
  assert.deepEqual(JSON.parse((await call(remote)).content[0].text), result);
  for (const actual of [definition, { ...ordinary, execution: { ...ordinary.execution, extension: 'synthetic' } }]) {
    const drifted = await upstream(t, () => ({ tools: [actual] }), () => ({ content: [] }));
    await assert.rejects(selectTextTools(drifted, reviewed(ordinary)), /could not load/);
  }
  for (const taskSupport of ['optional', 'required']) {
    const unsafe = { ...definition, execution: { taskSupport } };
    assert.throws(() => published(() => '', parseArguments, unsafe), /ordinary tool/);
    await assert.rejects(selectTextTools(remote, reviewed(unsafe)), /ordinary tool/);
  }
});

test('local validation and limits fail safely without invoking handlers', async t => {
  let calls = 0;
  const { client } = await connect(t, new PublisherEndpoint('runbooks', [published(() => { calls++; return 'ok'; })]));
  for (const invalid of [{}, { runbook_id: null }, { runbook_id: 3 }, { runbook_id: 'wrong' }, { ...args, extra: 1 }]) {
    expectError(await call(client, invalid), 'Invalid tool arguments.');
  }
  expectError(await call(client, { runbook_id: 'é'.repeat(70_000) }), 'Tool arguments exceed the size limit.');
  expectError(await client.callTool({ name: 'other', arguments: args }), 'Unknown publisher tool.');
  assert.equal(calls, 0);
  assert.deepEqual(await call(client), { content: [{ type: 'text', text: 'ok' }] });
  assert.equal(calls, 1);
  assert.throws(() => new PublisherEndpoint('runbooks', [published(), published()]), /unique/);
  assert.throws(() => new PublisherEndpoint('runbooks', []), /nonempty/);
  assert.throws(() => new PublisherEndpoint('runbooks', [published()], { maxConcurrentCalls: 0 }), /limits/);
  assert.throws(() => published(() => '', parseArguments, { ...definition, inputSchema: { type: 'object' } }), /closed object/);
});

test('handler failures and oversized or invalid results are generic', async t => {
  const handlers = [
    [() => { throw new Error('private handler detail'); }, 'Publisher tool call failed.'],
    [() => 'é'.repeat(70_000), 'Tool result exceeds the size limit.'],
    [() => ['unexpected'], 'The tool did not return a JSON object.'],
    [() => null, 'The tool did not return a JSON object.'],
  ];
  for (const [handler, message] of handlers) {
    const { client } = await connect(t, new PublisherEndpoint('runbooks', [published(handler)]));
    expectError(await call(client), message);
  }
});

test('adapter strips raw failures and rejects unexpected result types', async t => {
  const replies = [
    () => { throw new Error('private upstream error'); },
    () => ({ isError: true, content: [{ type: 'text', text: 'private failure' }] }),
    () => ({ content: [{ type: 'text', text: 'private' }], structuredContent: { private: true } }),
    () => ({ content: [{ type: 'image', data: 'YWJj', mimeType: 'image/png' }] }),
    () => ({ content: [{ type: 'text', text: 'text' }], task: { taskId: 'unexpected' } }),
  ];
  const remote = await upstream(t, () => ({ tools: [definition] }), () => replies.shift()());
  const { client } = await connect(t, new PublisherEndpoint('runbooks', await selectTextTools(remote, reviewed())));
  const thrown = await call(client);
  expectError(thrown, 'Publisher tool call failed.');
  for (let i = 0; i < 4; i++) expectError(await call(client), 'Upstream tool call failed.');
});

test('adapter refuses partial task text, extensions and empty text without leaking them', async t => {
  const partial = { type: 'text', text: 'synthetic partial text' };
  const task = { [RELATED_TASK_META_KEY]: { taskId: 'synthetic-task' } };
  const extensionText = 'synthetic block extension text';
  const invalidResults = [
    { content: [partial], _meta: task },
    { content: [partial, { ...partial, _meta: task }] },
    { content: [partial], taskId: 'synthetic-task' },
    { content: [{ ...partial, text: extensionText }] },
    { content: [] },
    { content: [{ type: 'text', text: '' }] },
    { content: [{ type: 'text', text: '' }, { type: 'text', text: '' }] },
  ];
  const valid = { content: [{ type: 'text', text: '' }, { type: 'text', text: JSON.stringify(result) }] };
  const replies = [...invalidResults, valid];
  // The official server strips unknown block fields. Inject one into a synthetic
  // in-memory reply to verify the adapter rejects it at its decoding boundary.
  const remote = await upstream(t, () => ({ tools: [definition] }), () => replies.shift() ?? valid, message => {
    const block = message.result?.content?.[0];
    if (block?.text === extensionText) block.status = 'working';
    return message;
  });
  const { client, session } = await connect(t, new PublisherEndpoint('runbooks', await selectTextTools(remote, reviewed())));
  for (const [index] of invalidResults.entries()) {
    assert.deepEqual(await call(client), {
      isError: true, content: [{ type: 'text', text: 'Upstream tool call failed.' }],
    }, `invalid response ${index}`);
  }
  assert.deepEqual(await call(client), valid);
  await session.close();
  assert.deepEqual(await call(remote), valid);
});

for (const termination of ['deadline', 'client cancellation', 'session close', 'host abort', 'peer close']) {
  test(`${termination} cancels an ignored handler without releasing its slot early`, async t => {
    const entered = deferred();
    const exited = deferred();
    const release = deferred();
    const aborted = deferred();
    let first = true;
    const endpoint = new PublisherEndpoint('runbooks', [published(async (_, signal) => {
      if (first) {
        first = false;
        signal.addEventListener('abort', () => aborted.resolve(), { once: true });
        entered.resolve();
        await release.promise;
        exited.resolve();
      }
      return result;
    })], { maxConcurrentCalls: 1, deadlineMs: termination === 'deadline' ? 30 : 30_000 });
    t.after(() => release.resolve());
    const host = new AbortController();
    const { client, session, serverTransport } = await connect(t, endpoint, host.signal);
    const { client: other } = await connect(t, endpoint);
    await assert.rejects(endpoint.attach(serverTransport), /already attached/);
    const controller = new AbortController();
    const pending = call(client, args, { signal: controller.signal }).then(value => ({ value }), error => ({ error }));
    await entered.promise;
    if (termination === 'client cancellation') controller.abort();
    if (termination === 'session close') await session.close();
    if (termination === 'host abort') host.abort();
    if (termination === 'peer close') await client.close();
    const outcome = await pending;
    await aborted.promise;
    if (termination === 'deadline') expectError(outcome.value, 'Publisher tool call timed out.');
    else assert.ok(outcome.error instanceof Error);
    expectError(await call(other), 'Publisher is at capacity.');
    release.resolve();
    await exited.promise;
    await setImmediate();
    assert.deepEqual((await call(other)).structuredContent, result);
  });
}

test('adapter propagates cancellation upstream and leaves host client usable', async t => {
  const entered = deferred();
  const cancelled = deferred();
  let first = true;
  const remote = await upstream(t, () => ({ tools: [definition] }), async (_, extra) => {
    if (first) {
      first = false;
      entered.resolve();
      await new Promise(resolve => extra.signal.addEventListener('abort', resolve, { once: true }));
      cancelled.resolve();
    }
    return { content: [{ type: 'text', text: JSON.stringify(result) }] };
  });
  const { client, session } = await connect(t, new PublisherEndpoint('runbooks', await selectTextTools(remote, reviewed())));
  const controller = new AbortController();
  const pending = call(client, args, { signal: controller.signal });
  const rejection = assert.rejects(pending);
  await entered.promise;
  controller.abort();
  await rejection;
  await cancelled.promise;
  await session.close();
  assert.deepEqual(JSON.parse((await call(remote)).content[0].text), result);
});

test('MCP task request cannot invoke the ordinary handler', async t => {
  let calls = 0;
  const { client } = await connect(t, new PublisherEndpoint('runbooks', [published(() => { calls++; return result; })]));
  await assert.rejects(client.request({ method: 'tools/call', params: { name, arguments: args, task: { ttl: 1000 } } }, CallToolResultSchema));
  assert.equal(calls, 0);
});

test('adapter stops bounded discovery when its caller cancels', async t => {
  const entered = deferred();
  const cancelled = deferred();
  const remote = await upstream(t, async (_, extra) => {
    entered.resolve();
    await new Promise(resolve => extra.signal.addEventListener('abort', resolve, { once: true }));
    cancelled.resolve();
    return { tools: [definition] };
  }, () => ({ content: [] }));
  const controller = new AbortController();
  const pending = assert.rejects(selectTextTools(remote, reviewed(), controller.signal), /could not load/);
  await entered.promise;
  controller.abort();
  await pending;
  await cancelled.promise;
});
