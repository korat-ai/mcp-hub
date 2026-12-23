/// <reference types="node" />
import { createHash, webcrypto } from 'node:crypto';
import { unzipSync } from 'fflate';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fetchSdkBundle, fetchSdkCatalog, getSdkBundleName } from './verifiedSdkDownloads';

const path = '/downloads/sdk/v1';
const signature = new Uint8Array(256).map((_, i) => i);
const hash = (data: Uint8Array) => createHash('sha256').update(data).digest('hex');
const names = {
  dotnet: 'Korat.Publisher.0.2.0.nupkg',
  typescript: 'korat-ai-publisher-0.2.0.tgz',
  python: 'korat_publisher-0.2.0-py3-none-any.whl',
  go: 'publisher-go-v0.2.0.zip',
  rust: 'korat-publisher-0.2.0.crate',
  swift: 'korat-publisher-swift-0.2.0.zip',
  kotlin: 'korat-publisher-kotlin-0.2.0.aar',
};

function asBytes(blob: Blob) {
  return new Promise<Uint8Array>((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(new Uint8Array(reader.result as ArrayBuffer));
    reader.onerror = () => reject(reader.error);
    reader.readAsArrayBuffer(blob);
  });
}

async function fixture(sdk: string, bytes = new Uint8Array([0, 255, 13, 10]),
  binding: string | null = hash(signature), served = bytes) {
  const controller = new AbortController();
  const { signal } = controller;
  const entry = { sdk, version: '0.2.0', size: bytes.length, sha256: hash(bytes) };
  const manifest = new TextEncoder().encode('  ' + JSON.stringify({
    schemaVersion: 1, expiresAt: '2099-01-01T00:00:00Z',
    artifacts: [{ ...entry, version: '0.1.0' }, entry],
  }, null, 2) + '\n');
  const get = vi.fn(async (url: string) => {
    if (url === path + '/manifest.json') {
      return new Response(manifest, { headers: binding === null ? {} : { 'Korat-SDK-Signature-SHA256': binding } });
    }
    if (url === path + '/manifest.sig') return new Response(signature);
    if (url === path + '/artifacts/' + sdk + '/0.2.0') return new Response(served);
    throw new Error('Unexpected download');
  });
  vi.stubGlobal('fetch', get);
  const catalog = await fetchSdkCatalog(signal);
  const selected = catalog.artifacts[1];
  return { make: () => fetchSdkBundle(catalog, selected, signal), catalog, selected, manifest, controller, get };
}

beforeEach(() => vi.stubGlobal('crypto', webcrypto));
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('SDK transfer', () => {
  it.each(Object.entries(names))('preserves the exact selected %s package and both metadata files', async (sdk, name) => {
    const payload = new Uint8Array([1, 0, 128, 255, 13, 10]);
    const { make, manifest, selected } = await fixture(sdk, payload);
    const bundle = await make();
    expect(getSdkBundleName(selected)).toBe(`korat-publisher-${sdk}-0.2.0-transfer.zip`);
    expect(getSdkBundleName(selected)).not.toBe(name);
    expect(bundle.type).toBe('application/zip');
    const original = await asBytes(bundle);
    const files = unzipSync(original);
    expect(Object.keys(files).sort()).toEqual(['manifest.json', 'manifest.sig', name].sort());
    expect(Array.from(files['manifest.json'])).toEqual(Array.from(manifest));
    expect(Array.from(files['manifest.sig'])).toEqual(Array.from(signature));
    expect(Array.from(files[name])).toEqual(Array.from(payload));
    expect(await asBytes(await make())).toEqual(original);
  });

  it.each([null, 'incomplete', hash(new Uint8Array(256))])('requires a matching signature binding (%s)', async binding => {
    const { make, get } = await fixture('swift', undefined, binding);
    await expect(make()).rejects.toThrow();
    expect(get).toHaveBeenCalledTimes(2);
  });

  it('rejects an entry from a previous catalog before requesting the package', async () => {
    const first = await fixture('swift');
    const second = await fixture('swift');
    await expect(fetchSdkBundle(second.catalog, first.selected, second.controller.signal)).rejects.toThrow();
    expect(second.get).toHaveBeenCalledTimes(2);
  });

  it.each([3, 4, 5])('rejects a mismatched package of length %i', async length => {
    const { make } = await fixture('go', undefined, undefined, new Uint8Array(length));
    await expect(make()).rejects.toThrow();
  });

  it('keeps every byte across a chunk boundary', async () => {
    const payload = new Uint8Array(4 * 1024 * 1024 + 1);
    payload[payload.length - 1] = 123;
    const { make } = await fixture('kotlin', payload);
    const files = unzipSync(await asBytes(await make()));
    expect(hash(files[names.kotlin])).toBe(hash(payload));
  });

  it.each(['abort', 'expire'])('stops assembly after a yield on %s', async reason => {
    const { make, controller, catalog } = await fixture('go', new Uint8Array(4 * 1024 * 1024 + 1));
    const original = globalThis.setTimeout;
    let interrupted = false;
    vi.stubGlobal('setTimeout', (fn: () => void, ms: number) => original(() => {
      if (ms === 0) {
        interrupted = true;
        if (reason === 'abort') controller.abort();
        else catalog.expiresAt = Date.now();
      }
      fn();
    }, ms));
    await expect(make()).rejects.toThrow();
    expect(interrupted).toBe(true);
  });
});
