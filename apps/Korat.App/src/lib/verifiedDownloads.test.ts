/// <reference types="node" />
import { createHash, webcrypto } from 'node:crypto';
import { unzipSync } from 'fflate';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fetchCliArchive, fetchCliBundle, fetchCliCatalog, getCliBundleName } from './verifiedDownloads';

const path = '/downloads/v1';
const signature = Uint8Array.from({ length: 256 }, (_, i) => i);
const hash = (data: Uint8Array) => createHash('sha256').update(data).digest('hex');
const platforms = {
  'darwin-arm64': 'tar.gz',
  'darwin-x64': 'tar.gz',
  'linux-arm64': 'tar.gz',
  'linux-x64': 'tar.gz',
  'win-x64': 'zip',
};

function asBytes(blob: Blob) {
  return new Promise<Uint8Array>((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(new Uint8Array(reader.result as ArrayBuffer));
    reader.onerror = () => reject(reader.error);
    reader.readAsArrayBuffer(blob);
  });
}

async function fixture(platform: string, bytes = new Uint8Array([0, 128, 255, 13, 10]),
  binding: string | null = hash(signature), served = bytes) {
  const controller = new AbortController();
  const { signal } = controller;
  const entry = { platform, version: 'v1.2.3-dev.1', size: bytes.length, sha256: hash(bytes) };
  const manifest = new TextEncoder().encode('  ' + JSON.stringify({
    schemaVersion: 1,
    expiresAt: '2099-01-01T00:00:00Z',
    artifacts: [{ ...entry, version: 'v1.2.2' }, entry],
  }, null, 2) + '\n');
  const get = vi.fn(async (url: string) => {
    if (url === path + '/manifest.json') {
      return new Response(manifest, { headers: binding === null ? {} : { 'Korat-CLI-Signature-SHA256': binding } });
    }
    if (url === path + '/manifest.sig') return new Response(signature);
    if (url === path + `/artifacts/${entry.version}/${platform}`) return new Response(served);
    throw new Error('Unexpected download');
  });
  vi.stubGlobal('fetch', get);
  const catalog = await fetchCliCatalog(signal);
  const selected = catalog.artifacts[1];
  return { make: () => fetchCliBundle(catalog, selected, signal), catalog, selected, manifest, controller, get };
}

beforeEach(() => vi.stubGlobal('crypto', webcrypto));
afterEach(() => {
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('CLI transfer ZIP', () => {
  it.each(Object.entries(platforms))('stores precisely the original three files for %s', async (platform, extension) => {
    const payload = new Uint8Array([1, 0, 128, 255, 13, 10]);
    const { make, selected, manifest } = await fixture(platform, payload);
    const name = `korat-cli-v1.2.3-dev.1-${platform}.${extension}`;
    expect(getCliBundleName(selected)).toBe(`korat-cli-v1.2.3-dev.1-${platform}-transfer.zip`);
    const bundle = await make();
    expect(bundle.type).toBe('application/zip');
    const original = await asBytes(bundle);
    const methods: number[] = [];
    const files = unzipSync(original, { filter: ({ compression }) => { methods.push(compression); return true; } });
    expect(methods).toEqual([0, 0, 0]);
    expect(Object.keys(files).sort()).toEqual(['manifest.json', 'manifest.sig', name].sort());
    expect(Array.from(files['manifest.json'])).toEqual(Array.from(manifest));
    expect(Array.from(files['manifest.sig'])).toEqual(Array.from(signature));
    expect(Array.from(files[name])).toEqual(Array.from(payload));
    expect(await asBytes(await make())).toEqual(original);
  });

  it.each([null, 'incomplete', hash(signature).toUpperCase(), hash(new Uint8Array(256))])(
    'requires an exact signature binding for the ZIP while preserving raw downloads (%s)', async binding => {
      const { make, catalog, selected, controller, get } = await fixture('win-x64', undefined, binding);
      await expect(make()).rejects.toThrow();
      expect(get).toHaveBeenCalledTimes(2);
      expect(await fetchCliArchive(selected, controller.signal)).toEqual(new Uint8Array([0, 128, 255, 13, 10]));
      expect(catalog.signature).toEqual(signature);
    },
  );

  it('rejects an entry from another catalog before requesting the archive', async () => {
    const first = await fixture('linux-arm64');
    const second = await fixture('linux-arm64');
    await expect(fetchCliBundle(second.catalog, first.selected, second.controller.signal)).rejects.toThrow();
    expect(second.get).toHaveBeenCalledTimes(2);
  });

  it.each([4, 5, 6])('rejects an archive with different bytes or length %i', async size => {
    const { make } = await fixture('linux-x64', undefined, undefined, new Uint8Array(size));
    await expect(make()).rejects.toThrow();
  });

  it('checks expiry before downloading the archive', async () => {
    const { make, catalog, get } = await fixture('linux-x64');
    catalog.expiresAt = Date.now();
    await expect(make()).rejects.toThrow();
    expect(get).toHaveBeenCalledTimes(2);
  });

  it('keeps the exact archive bytes across a chunk boundary', async () => {
    const payload = new Uint8Array(4 * 1024 * 1024 + 1);
    payload[payload.length - 1] = 123;
    const { make } = await fixture('darwin-x64', payload);
    const files = unzipSync(await asBytes(await make()));
    expect(hash(files['korat-cli-v1.2.3-dev.1-darwin-x64.tar.gz'])).toBe(hash(payload));
  });

  it.each(['abort', 'expire'])('stops assembly after a yield on %s', async reason => {
    const { make, controller, catalog } = await fixture('win-x64', new Uint8Array(4 * 1024 * 1024 + 1));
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
