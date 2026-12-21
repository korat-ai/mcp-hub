import { Buffer } from 'node:buffer';
import { isDeepStrictEqual } from 'node:util';
import type { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { Server } from '@modelcontextprotocol/sdk/server/index.js';
import type { Transport } from '@modelcontextprotocol/sdk/shared/transport.js';
import {
  CallToolRequestSchema,
  CallToolResultSchema,
  ListToolsRequestSchema,
  ListToolsResultSchema,
  RELATED_TASK_META_KEY,
  ResultSchema,
  ToolSchema,
  type CallToolResult,
  type TextContent,
  type Tool,
} from '@modelcontextprotocol/sdk/types.js';

export const CONTRACT_VERSION = '1';
const MAX_TOOLS = 32;
const MAX_BODY_BYTES = 128 * 1024;
const DISCOVERY_TIMEOUT_MS = 15_000;
const MAX_DISCOVERY_PAGES = 8;
const MAX_DISCOVERED_TOOLS = 256;

export type JsonObject = Record<string, unknown>;
export type ArgumentParser<T> = (arguments_: Readonly<JsonObject>) => T;

const registration = Symbol('registration');
interface Registration {
  readonly definition: Tool;
  readonly invoke: (arguments_: JsonObject, signal: AbortSignal) => Promise<CallToolResult>;
}
export interface PublishedTool {
  readonly [registration]: Registration;
}

class BodyLimitError extends Error {
  constructor() { super('Publisher JSON exceeds the size limit.'); }
}

function boundedJson(value: unknown): string {
  const json = JSON.stringify(value);
  if (json === undefined) throw new Error('Expected JSON.');
  if (Buffer.byteLength(json, 'utf8') > MAX_BODY_BYTES) throw new BodyLimitError();
  return json;
}

function jsonObject(value: unknown): value is JsonObject {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function validToolName(name: string): boolean {
  return name.length >= 1 && name.length <= 128 && /^[a-zA-Z0-9_.-]+$/u.test(name);
}

// The reviewed definition permits only ordinary tools, including an explicit task-forbidden descriptor.
function snapshotDefinition(tool: Tool): Tool {
  const input: unknown = JSON.parse(boundedJson(tool));
  const parsed = ToolSchema.safeParse(input);
  if (!parsed.success || !isDeepStrictEqual(input, parsed.data)) {
    throw new Error('Invalid tool definition.');
  }
  const definition = parsed.data;
  const { inputSchema } = definition;
  if (!validToolName(definition.name) || definition.outputSchema !== undefined ||
      (definition.execution?.taskSupport !== undefined && definition.execution.taskSupport !== 'forbidden') ||
      definition._meta !== undefined || definition.icons !== undefined ||
      inputSchema.additionalProperties !== false || !jsonObject(inputSchema.properties) ||
      inputSchema.required?.some(key => !Object.hasOwn(inputSchema.properties!, key))) {
    throw new Error('Expected an ordinary tool with a closed object input schema.');
  }
  return definition;
}

function checkArguments(definition: Tool, arguments_: JsonObject): void {
  const properties = definition.inputSchema.properties!;
  if (Object.keys(arguments_).some(key => !Object.hasOwn(properties, key)) ||
      definition.inputSchema.required?.some(key => !Object.hasOwn(arguments_, key))) {
    throw new Error('Invalid arguments.');
  }
}

function toolError(message: string): CallToolResult {
  return { content: [{ type: 'text', text: message }], isError: true };
}

function createTool<T>(
  definition: Tool,
  parseArguments: ArgumentParser<T>,
  handler: (input: T, signal: AbortSignal) => Promise<CallToolResult>,
): PublishedTool {
  return Object.freeze({
    [registration]: {
      definition,
      async invoke(arguments_: JsonObject, signal: AbortSignal) {
        let input: T;
        try {
          checkArguments(definition, arguments_);
          input = parseArguments(arguments_);
        } catch {
          return toolError('Invalid tool arguments.');
        }
        signal.throwIfAborted();
        return handler(input, signal);
      },
    },
  });
}

/** Register a handler with caller-provided runtime argument parsing and a fixed tool definition. */
export function typedTool<T, R extends string | object>(
  definition: Tool,
  parseArguments: ArgumentParser<T>,
  handler: (input: T, signal: AbortSignal) => R | Promise<R>,
): PublishedTool {
  if (typeof parseArguments !== 'function' || typeof handler !== 'function') {
    throw new Error('A parser and handler are required.');
  }
  return createTool(snapshotDefinition(definition), parseArguments, async (input, signal) => {
    const result = await handler(input, signal);
    if (typeof result === 'string') return { content: [{ type: 'text', text: result }] };
    const text = boundedJson(result);
    const structuredContent: unknown = JSON.parse(text);
    if (!jsonObject(structuredContent)) return toolError('The tool did not return a JSON object.');
    return { content: [{ type: 'text', text }], structuredContent };
  });
}

export interface ReviewedTextTool {
  readonly definition: Tool;
  readonly parseArguments: ArgumentParser<JsonObject>;
}

function checkCatalog(definitions: readonly Tool[]): void {
  if (definitions.length === 0 || definitions.length > MAX_TOOLS ||
      new Set(definitions.map(tool => tool.name)).size !== definitions.length) {
    throw new Error('Expected a unique, nonempty publisher tool catalog of at most 32 tools.');
  }
  boundedJson({ tools: definitions });
}

/** Select ordinary text tools using an initialized, host-owned MCP client. */
export async function selectTextTools(
  upstream: Client,
  reviewed: readonly ReviewedTextTool[],
  cancellation?: AbortSignal,
): Promise<PublishedTool[]> {
  if (reviewed.length === 0 || reviewed.length > MAX_TOOLS) throw new Error('Invalid reviewed tool catalog.');
  const selection = reviewed.map(({ definition, parseArguments }) => {
    if (typeof parseArguments !== 'function') throw new Error('A parser is required for each reviewed tool.');
    return { definition: snapshotDefinition(definition), parseArguments };
  });
  checkCatalog(selection.map(tool => tool.definition));
  const selected = new Map(selection.map(tool => [tool.definition.name, tool.definition]));
  const transport = upstream.transport;
  if (!transport || !upstream.getServerVersion()) throw new Error('An initialized upstream client is required.');
  const signal = cancellation
    ? AbortSignal.any([cancellation, AbortSignal.timeout(DISCOVERY_TIMEOUT_MS)])
    : AbortSignal.timeout(DISCOVERY_TIMEOUT_MS);
  const seenNames = new Set<string>();
  const seenCursors = new Set<string>();
  let cursor: string | undefined;
  try {
    for (let pageIndex = 0; pageIndex < MAX_DISCOVERY_PAGES; pageIndex++) {
      signal.throwIfAborted();
      // Keep the decoded result's fields until comparison: ToolSchema strips unknown descriptor fields.
      // The official request API also avoids compiling unselected upstream output schemas.
      const response = await upstream.request(
        { method: 'tools/list', params: cursor === undefined ? {} : { cursor } },
        ResultSchema,
        { signal, timeout: DISCOVERY_TIMEOUT_MS },
      );
      signal.throwIfAborted();
      if (upstream.transport !== transport) throw new Error();
      const decoded: unknown = JSON.parse(boundedJson(response));
      if (!jsonObject(decoded) || !Array.isArray(decoded.tools)) throw new Error();
      const page = ListToolsResultSchema.parse(decoded);
      if (seenNames.size + page.tools.length > MAX_DISCOVERED_TOOLS) throw new Error();
      for (const [index, tool] of page.tools.entries()) {
        if (seenNames.has(tool.name)) throw new Error();
        seenNames.add(tool.name);
        const expected = selected.get(tool.name);
        if (expected !== undefined && !isDeepStrictEqual(decoded.tools[index], expected)) throw new Error();
      }
      cursor = page.nextCursor;
      if (cursor === undefined) {
        if (selection.some(tool => !seenNames.has(tool.definition.name))) throw new Error();
        return selection.map(({ definition, parseArguments }) => createTool(
          definition,
          parseArguments,
          async (input, callSignal) => {
            if (upstream.transport !== transport) return toolError('Upstream tool call failed.');
            // Use fresh call parameters only; caller metadata and identity are not propagated.
            const arguments_: unknown = JSON.parse(boundedJson(input));
            if (!jsonObject(arguments_)) return toolError('Invalid tool arguments.');
            try {
              checkArguments(definition, arguments_);
            } catch {
              return toolError('Invalid tool arguments.');
            }
            const response = await upstream.request(
              { method: 'tools/call', params: { name: definition.name, arguments: arguments_ } },
              ResultSchema,
              { signal: callSignal, timeout: 300_000 },
            );
            // Validate before dropping response metadata, and reject fields the SDK would strip.
            const decoded: unknown = JSON.parse(boundedJson(response));
            const parsed = CallToolResultSchema.safeParse(decoded);
            if (!parsed.success || !isDeepStrictEqual(decoded, parsed.data)) {
              return toolError('Upstream tool call failed.');
            }
            const result = parsed.data;
            if (result.isError || result.structuredContent !== undefined ||
                Object.keys(result).some(key => !['content', 'isError', '_meta'].includes(key)) ||
                (result._meta && Object.hasOwn(result._meta, RELATED_TASK_META_KEY))) {
              return toolError('Upstream tool call failed.');
            }
            const content: TextContent[] = [];
            for (const block of result.content) {
              if (block.type !== 'text' || (block._meta && Object.hasOwn(block._meta, RELATED_TASK_META_KEY))) {
                return toolError('Upstream tool call failed.');
              }
              content.push({ type: 'text', text: block.text });
            }
            if (!content.some(block => block.text.length > 0)) return toolError('Upstream tool call failed.');
            return { content };
          },
        ));
      }
      if (cursor.length === 0 || seenCursors.has(cursor)) throw new Error();
      seenCursors.add(cursor);
    }
  } catch {
    throw new Error('Publisher could not load the reviewed upstream tools.');
  }
  throw new Error('Publisher could not load the reviewed upstream tools.');
}

export interface PublisherOptions {
  readonly maxConcurrentCalls?: number;
  readonly deadlineMs?: number;
}

export interface PublisherSession {
  close(): Promise<void>;
}

// Transport callbacks are owned by one SDK session. Closing a session does not make it reusable.
const attachedTransports = new WeakSet<Transport>();

export class PublisherEndpoint {
  private readonly name: string;
  private readonly tools: ReadonlyMap<string, Registration>;
  private readonly catalog: string;
  private readonly maxConcurrentCalls: number;
  private readonly deadlineMs: number;
  private active = 0;

  constructor(name: string, tools: readonly PublishedTool[], options: PublisherOptions = {}) {
    if (!name.trim() || name.length > 128) throw new Error('Invalid publisher name.');
    const entries = tools.map(tool => tool[registration]);
    const definitions = entries.map(entry => entry.definition);
    checkCatalog(definitions);
    this.name = name;
    this.tools = new Map(entries.map(entry => [entry.definition.name, entry]));
    this.catalog = boundedJson({ tools: definitions });
    this.maxConcurrentCalls = options.maxConcurrentCalls ?? 4;
    this.deadlineMs = options.deadlineMs ?? 30_000;
    if (!Number.isInteger(this.maxConcurrentCalls) || this.maxConcurrentCalls < 1 || this.maxConcurrentCalls > 128 ||
        !Number.isInteger(this.deadlineMs) || this.deadlineMs < 1 || this.deadlineMs > 300_000) {
      throw new Error('Invalid publisher limits.');
    }
  }

  /** Attach one fresh host-admitted transport. The session owns that transport until it closes. */
  async attach(transport: Transport, cancellation?: AbortSignal): Promise<PublisherSession> {
    cancellation?.throwIfAborted();
    if (attachedTransports.has(transport)) throw new Error('Publisher transport is already attached.');
    attachedTransports.add(transport);
    const lifetime = new AbortController();
    const server = new Server({ name: this.name, version: CONTRACT_VERSION }, { capabilities: { tools: {} } });
    server.setRequestHandler(ListToolsRequestSchema, async () => JSON.parse(this.catalog));
    server.setRequestHandler(CallToolRequestSchema, (request, extra) => this.call(
      request.params.name,
      request.params.arguments ?? {},
      AbortSignal.any([extra.signal, lifetime.signal]),
    ));
    let closing: Promise<void> | undefined;
    const cleanup = () => {
      lifetime.abort();
      cancellation?.removeEventListener('abort', cancel);
    };
    const close = () => {
      cleanup();
      closing ??= server.close();
      return closing;
    };
    const cancel = () => { void close().catch(() => undefined); };
    server.onclose = cleanup;
    cancellation?.addEventListener('abort', cancel, { once: true });
    try {
      await server.connect(transport);
      if (lifetime.signal.aborted) throw new Error('Publisher session closed.');
      return { close };
    } catch {
      await close().catch(() => undefined);
      throw new Error('Publisher could not attach the transport.');
    }
  }

  private async call(name: string, arguments_: JsonObject, requestSignal: AbortSignal): Promise<CallToolResult> {
    const tool = this.tools.get(name);
    if (!tool) return toolError('Unknown publisher tool.');
    let input: JsonObject;
    try {
      input = JSON.parse(boundedJson(arguments_)) as JsonObject;
      if (!jsonObject(input)) return toolError('Invalid tool arguments.');
    } catch (error) {
      return toolError(error instanceof BodyLimitError ? 'Tool arguments exceed the size limit.' : 'Invalid tool arguments.');
    }
    if (requestSignal.aborted) return toolError('Publisher tool call cancelled.');
    if (this.active >= this.maxConcurrentCalls) return toolError('Publisher is at capacity.');
    this.active++;
    const deadline = new AbortController();
    const timer = setTimeout(() => deadline.abort(), this.deadlineMs);
    const signal = AbortSignal.any([requestSignal, deadline.signal]);
    let onAbort: () => void = () => undefined;
    const cancelled = new Promise<CallToolResult>(resolve => {
      onAbort = () => resolve(toolError(deadline.signal.aborted ? 'Publisher tool call timed out.' : 'Publisher tool call cancelled.'));
      signal.addEventListener('abort', onAbort, { once: true });
      if (signal.aborted) onAbort();
    });
    const pending = Promise.resolve().then(async () => {
      try {
        signal.throwIfAborted();
        const result = await tool.invoke(input, signal);
        return JSON.parse(boundedJson(result)) as CallToolResult;
      } catch (error) {
        return toolError(error instanceof BodyLimitError ? 'Tool result exceeds the size limit.' : 'Publisher tool call failed.');
      } finally {
        // Release only when the registered operation exits, even if the caller has stopped waiting.
        this.active--;
      }
    });
    try {
      return await Promise.race([pending, cancelled]);
    } finally {
      clearTimeout(timer);
      signal.removeEventListener('abort', onAbort);
    }
  }
}
