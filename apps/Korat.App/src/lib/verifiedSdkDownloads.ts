import { fetchDownload, fetchDownloadBytes } from './verifiedDownloads';

const DOWNLOADS_PATH = '/downloads/sdk/v1';
const MAX_PACKAGE_BYTES = 64 * 1024 * 1024;

const SDK_NAMES = {
  dotnet: { label: '.NET', fileName: (version: string) => `Korat.Publisher.${version}.nupkg` },
  typescript: { label: 'TypeScript', fileName: (version: string) => `korat-ai-publisher-${version}.tgz` },
  python: { label: 'Python', fileName: (version: string) => `korat_publisher-${version}-py3-none-any.whl` },
  go: { label: 'Go', fileName: (version: string) => `publisher-go-v${version}.zip` },
  rust: { label: 'Rust', fileName: (version: string) => `korat-publisher-${version}.crate` },
  swift: { label: 'Swift', fileName: (version: string) => `korat-publisher-swift-${version}.zip` },
  kotlin: { label: 'Kotlin', fileName: (version: string) => `korat-publisher-kotlin-${version}.aar` },
} as const;

export type Sdk = keyof typeof SDK_NAMES;

export type SdkArtifact = {
  sdk: Sdk;
  version: string;
  size: number;
  sha256: string;
};

export type SdkCatalog = {
  expiresAt: number;
  artifacts: SdkArtifact[];
  manifest: Uint8Array<ArrayBuffer>;
  signature: Uint8Array<ArrayBuffer>;
  signatureSha256: string | null;
};

function isRecord(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function isSdk(value: unknown): value is Sdk {
  return typeof value === 'string' && Object.hasOwn(SDK_NAMES, value);
}

function invalidCatalog(): never {
  throw new Error('Invalid SDK download catalog');
}

function readCatalogMetadata(manifest: Uint8Array<ArrayBuffer>) {
  const value: unknown = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(manifest));
  if (!isRecord(value) || Object.keys(value).length !== 3 || value.schemaVersion !== 1
    || typeof value.expiresAt !== 'string' || !Array.isArray(value.artifacts)
    || value.artifacts.length < 1 || value.artifacts.length > 32) return invalidCatalog();

  const expiresAt = Date.parse(value.expiresAt);
  if (value.expiresAt.length !== 20 || !Number.isFinite(expiresAt) || expiresAt <= Date.now()
    || value.expiresAt !== new Date(expiresAt).toISOString().replace(/\.000Z$/, 'Z')) return invalidCatalog();

  let totalBytes = 0;
  const selections = new Set<string>();
  const artifacts = value.artifacts.map((entry: unknown): SdkArtifact => {
    if (!isRecord(entry) || Object.keys(entry).length !== 4) return invalidCatalog();
    const { sdk, version, size, sha256 } = entry;
    if (!isSdk(sdk) || typeof version !== 'string' || version.length > 64
      || !/^(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)$/.test(version)
      || typeof size !== 'number' || !Number.isInteger(size) || size < 1 || size > MAX_PACKAGE_BYTES
      || typeof sha256 !== 'string' || !/^[0-9a-f]{64}$/.test(sha256)) return invalidCatalog();

    const key = `${sdk}/${version}`;
    totalBytes += size;
    if (selections.has(key) || totalBytes > 2 * MAX_PACKAGE_BYTES) return invalidCatalog();
    selections.add(key);
    return { sdk, version, size, sha256 };
  });

  return { expiresAt, artifacts };
}

export async function fetchSdkCatalog(signal: AbortSignal): Promise<SdkCatalog> {
  const { bytes: manifest, headers } = await fetchDownload(`${DOWNLOADS_PATH}/manifest.json`, 64 * 1024, signal);
  const metadata = readCatalogMetadata(manifest);
  const hash = headers.get('Korat-SDK-Signature-SHA256');
  const signatureSha256 = hash && /^[a-f0-9]{64}$/.test(hash) ? hash : null;
  const signature = await fetchDownloadBytes(`${DOWNLOADS_PATH}/manifest.sig`, 512, signal);
  if (signature.length < 256 || metadata.expiresAt <= Date.now()) return invalidCatalog();
  return { ...metadata, manifest, signature, signatureSha256 };
}

export function getSdkLabel(sdk: Sdk) {
  return SDK_NAMES[sdk].label;
}

export function getSdkArtifactName(artifact: SdkArtifact) {
  return SDK_NAMES[artifact.sdk].fileName(artifact.version);
}

async function sha256(bytes: Uint8Array<ArrayBuffer>, signal: AbortSignal) {
  const digest = await crypto.subtle.digest('SHA-256', bytes);
  signal.throwIfAborted();
  return Array.from(new Uint8Array(digest), (b) => b.toString(16).padStart(2, '0')).join('');
}

export async function fetchSdkPackage(artifact: SdkArtifact, signal: AbortSignal) {
  const path = `${DOWNLOADS_PATH}/artifacts/${artifact.sdk}/${artifact.version}`;
  const bytes = await fetchDownloadBytes(path, artifact.size, signal);
  if (bytes.length !== artifact.size || await sha256(bytes, signal) !== artifact.sha256) {
    throw new Error('SDK package does not match the manifest');
  }
  return bytes;
}

export function getSdkBundleName(artifact: SdkArtifact) {
  return `korat-publisher-${artifact.sdk}-${artifact.version}-transfer.zip`;
}

export async function fetchSdkBundle(catalog: SdkCatalog, artifact: SdkArtifact, signal: AbortSignal) {
  function checkActive() {
    signal.throwIfAborted();
    if (Date.now() >= catalog.expiresAt) invalidCatalog();
  }

  checkActive();
  // The manifest and detached signature may come from different replicas during a rollout.
  if (!catalog.artifacts.includes(artifact) || !catalog.signatureSha256
    || await sha256(catalog.signature, signal) !== catalog.signatureSha256) return invalidCatalog();
  checkActive();
  const bytes = await fetchSdkPackage(artifact, signal);
  checkActive();
  const { Zip, ZipPassThrough } = await import('fflate');
  checkActive();

  // Store the already packed SDK in chunks. Avoid a second contiguous copy of a 64 MiB package.
  const parts: BlobPart[] = [];
  const zip = new Zip((error, chunk) => {
    if (error) throw error;
    parts.push(chunk);
  });
  const chunkSize = 4 * 1024 * 1024;
  for (const [name, content] of [
    ['manifest.json', catalog.manifest],
    ['manifest.sig', catalog.signature],
    [getSdkArtifactName(artifact), bytes],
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
  return new Blob(parts, { type: 'application/zip' });
}
