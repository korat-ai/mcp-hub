const DOWNLOADS_PATH = '/downloads/v1';
const MAX_ARCHIVE_BYTES = 64 * 1024 * 1024;
const PLATFORMS = {
  'darwin-arm64': { label: 'macOS (ARM64)', extension: 'tar.gz' },
  'darwin-x64': { label: 'macOS (x64)', extension: 'tar.gz' },
  'linux-arm64': { label: 'Linux (ARM64)', extension: 'tar.gz' },
  'linux-x64': { label: 'Linux (x64)', extension: 'tar.gz' },
  'win-x64': { label: 'Windows (x64)', extension: 'zip' },
} as const;

type Platform = keyof typeof PLATFORMS;

export type CliArtifact = {
  version: string;
  platform: Platform;
  size: number;
  sha256: string;
};

export type CliCatalog = {
  expiresAt: number;
  artifacts: CliArtifact[];
  manifest: Uint8Array<ArrayBuffer>;
  signature: Uint8Array<ArrayBuffer>;
  signatureSha256: string | null;
};

function isRecord(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isPlatform(value: unknown): value is Platform {
  return typeof value === 'string' && Object.hasOwn(PLATFORMS, value);
}

function invalidCatalog(): never {
  throw new Error('Invalid CLI download catalog');
}

function readCatalogMetadata(manifest: Uint8Array<ArrayBuffer>) {
  const value: unknown = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(manifest));
  if (!isRecord(value) || Object.keys(value).length !== 3 || value.schemaVersion !== 1
    || typeof value.expiresAt !== 'string' || !Array.isArray(value.artifacts)
    || value.artifacts.length < 1 || value.artifacts.length > 32) {
    return invalidCatalog();
  }

  const expiresAt = Date.parse(value.expiresAt);
  if (value.expiresAt.length !== 20 || !Number.isFinite(expiresAt) || expiresAt <= Date.now()
    || value.expiresAt !== new Date(expiresAt).toISOString().replace(/\.000Z$/, 'Z')) {
    return invalidCatalog();
  }

  let totalBytes = 0;
  const selections = new Set<string>();
  const artifacts = value.artifacts.map((entry: unknown): CliArtifact => {
    if (!isRecord(entry) || Object.keys(entry).length !== 4) return invalidCatalog();
    const { version, platform, size, sha256 } = entry;
    if (typeof version !== 'string' || version.length > 64
      || !/^v(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[a-z0-9]+(?:[.-][a-z0-9]+)*)?$/.test(version)
      || !isPlatform(platform) || typeof size !== 'number' || !Number.isInteger(size)
      || size < 1 || size > MAX_ARCHIVE_BYTES
      || typeof sha256 !== 'string' || !/^[0-9a-f]{64}$/.test(sha256)) {
      return invalidCatalog();
    }

    const key = `${version}/${platform}`;
    totalBytes += size;
    if (selections.has(key) || totalBytes > 2 * MAX_ARCHIVE_BYTES) return invalidCatalog();
    selections.add(key);
    return { version, platform, size, sha256 };
  });

  return { expiresAt, artifacts };
}

// The Hub supplies signed bytes on fixed routes. Reject redirects before making any request
// to a different location, and limit buffering before consuming an arbitrary response body.
export async function fetchDownload(path: string, limit: number, signal: AbortSignal) {
  signal.throwIfAborted();
  const response = await fetch(path, {
    mode: 'same-origin',
    redirect: 'error',
    cache: 'no-store',
    credentials: 'omit',
    signal,
  });
  signal.throwIfAborted();
  if (response.status !== 200 || response.redirected || !response.body) {
    throw new Error('Download unavailable');
  }

  const reader = response.body.getReader();
  const bytes = new Uint8Array(limit);
  let size = 0;
  try {
    for (;;) {
      const chunk = await reader.read();
      signal.throwIfAborted();
      if (chunk.done) return { bytes: bytes.subarray(0, size), headers: response.headers };
      if (chunk.value.length > limit - size) {
        await reader.cancel();
        throw new Error('Download exceeded its declared size');
      }
      bytes.set(chunk.value, size);
      size += chunk.value.length;
    }
  } finally {
    reader.releaseLock();
  }
}

export async function fetchDownloadBytes(path: string, limit: number, signal: AbortSignal) {
  return (await fetchDownload(path, limit, signal)).bytes;
}

export async function fetchCliCatalog(signal: AbortSignal): Promise<CliCatalog> {
  const { bytes: manifest, headers } = await fetchDownload(`${DOWNLOADS_PATH}/manifest.json`, 64 * 1024, signal);
  const metadata = readCatalogMetadata(manifest);
  const hash = headers.get('Korat-CLI-Signature-SHA256');
  const signatureSha256 = hash && /^[0-9a-f]{64}$/.test(hash) ? hash : null;
  const signature = await fetchDownloadBytes(`${DOWNLOADS_PATH}/manifest.sig`, 512, signal);
  if (signature.length < 256 || metadata.expiresAt <= Date.now()) return invalidCatalog();
  return { ...metadata, manifest, signature, signatureSha256 };
}

export function getArtifactLabel(artifact: CliArtifact) {
  return `${artifact.version} · ${PLATFORMS[artifact.platform].label}`;
}

export function getArtifactName(artifact: CliArtifact) {
  return `korat-cli-${artifact.version}-${artifact.platform}.${PLATFORMS[artifact.platform].extension}`;
}

export function getCliBundleName(artifact: CliArtifact) {
  return `korat-cli-${artifact.version}-${artifact.platform}-transfer.zip`;
}

export async function sha256(bytes: Uint8Array<ArrayBuffer>, signal: AbortSignal) {
  const digest = await crypto.subtle.digest('SHA-256', bytes);
  signal.throwIfAborted();
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, '0')).join('');
}

export async function fetchCliArchive(artifact: CliArtifact, signal: AbortSignal) {
  const path = `${DOWNLOADS_PATH}/artifacts/${artifact.version}/${artifact.platform}`;
  const bytes = await fetchDownloadBytes(path, artifact.size, signal);
  if (bytes.length !== artifact.size || await sha256(bytes, signal) !== artifact.sha256) {
    throw new Error('CLI archive does not match the manifest');
  }
  return bytes;
}

export async function fetchCliBundle(catalog: CliCatalog, artifact: CliArtifact, signal: AbortSignal) {
  function checkActive() {
    signal.throwIfAborted();
    if (Date.now() >= catalog.expiresAt) invalidCatalog();
  }

  checkActive();
  // A rollout can serve the detached signature and manifest from different replicas.
  if (!catalog.artifacts.includes(artifact) || !catalog.signatureSha256
    || await sha256(catalog.signature, signal) !== catalog.signatureSha256) return invalidCatalog();
  checkActive();
  const bytes = await fetchCliArchive(artifact, signal);
  checkActive();
  return createTransferZip(catalog.manifest, catalog.signature, getArtifactName(artifact), bytes, checkActive);
}

export async function createTransferZip(
  manifest: Uint8Array<ArrayBuffer>,
  signature: Uint8Array<ArrayBuffer>,
  artifactName: string,
  bytes: Uint8Array<ArrayBuffer>,
  checkActive: () => void,
) {
  const { Zip, ZipPassThrough } = await import('fflate');
  checkActive();

  // Store the already packed artifact in chunks. Avoid a second contiguous copy of a 64 MiB archive.
  const parts: BlobPart[] = [];
  const zip = new Zip((error, chunk) => {
    if (error) throw error;
    parts.push(chunk);
  });
  const chunkSize = 4 * 1024 * 1024;
  for (const [name, content] of [
    ['manifest.json', manifest],
    ['manifest.sig', signature],
    [artifactName, bytes],
  ] as const) {
    const file = new ZipPassThrough(name);
    // ZIP stores local time. A fixed value keeps repeat transfers byte-for-byte identical.
    file.mtime = new Date(2000, 0, 1);
    zip.add(file);
    for (let i = 0; i < content.length; i += chunkSize) {
      if (i > 0) {
        await new Promise<void>((resolve) => setTimeout(resolve, 0));
        checkActive();
      }
      file.push(content.subarray(i, i + chunkSize), i + chunkSize >= content.length);
    }
  }
  zip.end();
  checkActive();
  const blob = new Blob(parts, { type: 'application/zip' });
  checkActive();
  return blob;
}

export function saveDownload(bytes: Uint8Array<ArrayBuffer> | Blob, fileName: string) {
  const url = URL.createObjectURL(bytes instanceof Blob ? bytes : new Blob([bytes], { type: 'application/octet-stream' }));
  const link = document.createElement('a');
  link.href = url;
  link.download = fileName;
  document.body.append(link);
  link.click();
  link.remove();
  // Give the browser time to consume the object URL before releasing the archive bytes.
  window.setTimeout(() => URL.revokeObjectURL(url), 1_000);
}
