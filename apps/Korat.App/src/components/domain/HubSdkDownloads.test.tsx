/// <reference types="node" />
import { createHash, webcrypto } from 'node:crypto';
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { NodeSetupSteps } from '@/components/domain/NodeSetupSteps';
import { OnboardingEmptyState } from '@/components/domain/OnboardingEmptyState';
import { setLanguage } from '@/i18n';

const basePath = '/downloads/sdk/v1';
const manifestPath = `${basePath}/manifest.json`;
const signaturePath = `${basePath}/manifest.sig`;
const cliPath = '/downloads/v1/manifest.json';
const packageText = 'synthetic sdk package data';
const digest = createHash('sha256').update(packageText).digest('hex');
const dotnet = { sdk: 'dotnet', version: '1.2.3', size: packageText.length, sha256: digest };
const dotnetOlder = { ...dotnet, version: '1.2.2' };
const python = { ...dotnet, sdk: 'python', version: '2.3.4' };
const signature = new Uint8Array(256).fill(7);
const syntheticOrigin = 'https://hub.customer.test';
const packagePath = `${basePath}/artifacts/dotnet/1.2.3`;

const mockFetch = vi.fn<typeof fetch>();
const createObjectURL = vi.fn<(blob: Blob) => string>(() => 'blob:https://localhost/synthetic');
const downloadClick = vi.fn<(name: string) => void>();

function timestamp(ms = 60_000) {
  return new Date(Date.now() + ms).toISOString().replace(/\.\d{3}Z$/, 'Z');
}

function manifest(payload: Record<string, unknown> = {}) {
  // Deliberately preserve noncanonical JSON whitespace for exact metadata download.
  return JSON.stringify({ schemaVersion: 1, expiresAt: timestamp(), artifacts: [dotnet, dotnetOlder, python], ...payload }, null, 2) + '\n';
}

function respond(manifestText = manifest(), packageResponse = packageText) {
  mockFetch.mockImplementation(async (path) => {
    if (path === cliPath) return new Response(null, { status: 404 });
    if (path === manifestPath) return new Response(manifestText);
    if (path === signaturePath) return new Response(signature);
    if (typeof path === 'string' && path.startsWith(`${basePath}/artifacts/`)) return new Response(packageResponse);
    throw new Error('Unexpected request');
  });
}

function deferredResponse() {
  let resolve!: (response: Response) => void;
  const promise = new Promise<Response>((r) => { resolve = r; });
  return { promise, resolve };
}

function blobBytes(blob: Blob) {
  return new Promise<Uint8Array>((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(new Uint8Array(reader.result as ArrayBuffer));
    reader.onerror = () => reject(reader.error);
    reader.readAsArrayBuffer(blob);
  });
}

async function openSdk() {
  await userEvent.click(screen.getByRole('button', { name: 'Publisher SDK (for developers)' }));
}

async function selectSdk(sdk = 'dotnet', version = '1.2.3') {
  await userEvent.selectOptions(await screen.findByRole('combobox', { name: 'Language' }), sdk);
  await userEvent.selectOptions(screen.getByRole('combobox', { name: 'Version' }), version);
}

beforeEach(() => {
  mockFetch.mockReset();
  createObjectURL.mockClear();
  downloadClick.mockClear();
  vi.stubGlobal('fetch', mockFetch);
  vi.stubGlobal('crypto', webcrypto);
  vi.stubGlobal('URL', class extends URL {
    static createObjectURL = createObjectURL;
    static revokeObjectURL = vi.fn();
  });
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    downloadClick(this.download);
  });
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
  act(() => setLanguage('auto'));
});

describe('publisher SDK setup', () => {
  it.each(['https://my.korat.ai', syntheticOrigin])('offers SDKs on demand and saves exact bytes from %s', async (origin) => {
    const signedManifest = manifest();
    respond(signedManifest);
    render(<OnboardingEmptyState cloudOrigin={origin} />);
    expect(screen.getByText('Install the CLI')).toBeInTheDocument();
    expect(mockFetch.mock.calls.map(([path]) => path)).toEqual([cliPath]);

    await openSdk();
    const section = await screen.findByRole('region', { name: 'Publisher SDK packages' });
    expect(screen.queryByText('Install the CLI')).not.toBeInTheDocument();
    expect(screen.queryByText('korat service install')).not.toBeInTheDocument();

    const language = await within(section).findByRole('combobox', { name: 'Language' });
    const version = within(section).getByRole('combobox', { name: 'Version' });
    const download = within(section).getByRole('button', { name: 'Download SDK package' });
    expect(within(language).getAllByRole('option').map((option) => option.textContent)).toEqual([
      'Choose a language', '.NET', 'Python',
    ]);
    expect(version).toBeDisabled();
    expect(download).toBeDisabled();
    await userEvent.selectOptions(language, 'dotnet');
    expect(within(version).getAllByRole('option').map((option) => option.textContent)).toEqual([
      'Choose a version', '1.2.3', '1.2.2',
    ]);
    await userEvent.selectOptions(version, '1.2.2');
    expect(screen.getByText('Korat.Publisher.1.2.2.nupkg')).toBeInTheDocument();
    await userEvent.selectOptions(language, 'python');
    expect(version).toHaveValue('');
    expect(download).toBeDisabled();
    expect(within(version).getAllByRole('option').map((option) => option.textContent)).toEqual(['Choose a version', '2.3.4']);
    await selectSdk();
    expect(screen.getByText('Korat.Publisher.1.2.3.nupkg')).toBeInTheDocument();
    expect(screen.getByText(digest)).toBeInTheDocument();
    expect(screen.getByText(/The Hub verifies the manifest signature/)).toBeInTheDocument();
    await userEvent.click(download);
    await waitFor(() => expect(downloadClick).toHaveBeenCalledWith('Korat.Publisher.1.2.3.nupkg'));
    await userEvent.click(within(section).getByRole('button', { name: 'Download SDK manifest' }));
    await userEvent.click(within(section).getByRole('button', { name: 'Download SDK signature' }));
    expect(downloadClick.mock.calls).toEqual([
      ['Korat.Publisher.1.2.3.nupkg'], ['manifest.json'], ['manifest.sig'],
    ]);
    expect(Array.from(await blobBytes(createObjectURL.mock.calls[0][0]))).toEqual(Array.from(new TextEncoder().encode(packageText)));
    expect(Array.from(await blobBytes(createObjectURL.mock.calls[1][0]))).toEqual(Array.from(new TextEncoder().encode(signedManifest)));
    expect(Array.from(await blobBytes(createObjectURL.mock.calls[2][0]))).toEqual(Array.from(signature));
    expect(mockFetch.mock.calls.map(([path]) => path)).toEqual([cliPath, manifestPath, signaturePath, packagePath]);
    for (const [, options] of mockFetch.mock.calls) {
      expect(options).toMatchObject({ mode: 'same-origin', redirect: 'error', cache: 'no-store', credentials: 'omit' });
    }
  });

  it.each([
    ['dotnet', 'Korat.Publisher.1.2.3.nupkg'],
    ['typescript', 'korat-ai-publisher-1.2.3.tgz'],
    ['python', 'korat_publisher-1.2.3-py3-none-any.whl'],
    ['go', 'publisher-go-v1.2.3.zip'],
    ['rust', 'korat-publisher-1.2.3.crate'],
    ['swift', 'korat-publisher-swift-1.2.3.zip'],
    ['kotlin', 'korat-publisher-kotlin-1.2.3.aar'],
  ])('saves a staged %s with the fixed contract name', async (sdk, name) => {
    respond(manifest({ artifacts: [{ ...dotnet, sdk }] }));
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await openSdk();
    await selectSdk(sdk);
    await userEvent.click(screen.getByRole('button', { name: 'Download SDK package' }));
    await waitFor(() => expect(downloadClick).toHaveBeenCalledExactlyOnceWith(name));
    expect(mockFetch.mock.calls.map(([path]) => path)).toEqual([cliPath, manifestPath, signaturePath, `${basePath}/artifacts/${sdk}/1.2.3`]);
  });

  it.each([
    ['unknown catalog field', () => ({ url: 'https://vendor.invalid/' })],
    ['unknown artifact field', () => ({ artifacts: [{ ...dotnet, url: 'https://vendor.invalid/' }] })],
    ['unsupported language', () => ({ artifacts: [{ ...dotnet, sdk: 'java' }] })],
    ['leading zero', () => ({ artifacts: [{ ...dotnet, version: '01.2.3' }] })],
    ['version prefix', () => ({ artifacts: [{ ...dotnet, version: 'v1.2.3' }] })],
    ['prerelease version', () => ({ artifacts: [{ ...dotnet, version: '1.2.3-alpha' }] })],
    ['overlong version', () => ({ artifacts: [{ ...dotnet, version: `${'1'.repeat(61)}.2.3` }] })],
    ['path-like version', () => ({ artifacts: [{ ...dotnet, version: '../1.2.3' }] })],
    ['empty catalog', () => ({ artifacts: [] })],
    ['duplicate pair', () => ({ artifacts: [dotnet, dotnet] })],
    ['expired manifest', () => ({ expiresAt: timestamp(-60_000) })],
    ['invalid expiration format', () => ({ expiresAt: timestamp() + '0' })],
    ['invalid digest', () => ({ artifacts: [{ ...dotnet, sha256: digest.toUpperCase() }] })],
    ['oversized package', () => ({ artifacts: [{ ...dotnet, size: 64 * 1024 * 1024 + 1 }] })],
    ['oversized catalog', () => ({ artifacts: [dotnet, dotnetOlder, python].map((a) => ({ ...a, size: 64 * 1024 * 1024 })) })],
    ['excessive artifact count', () => ({ artifacts: Array.from({ length: 33 }, (_, i) => ({ ...dotnet, version: `1.2.${i}` })) })],
  ] as const)('rejects %s before requesting signature', async (_, payload) => {
    respond(manifest(payload()));
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await openSdk();
    expect(await screen.findByText('No verified SDK packages are available from this Hub.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Download SDK manifest' })).not.toBeInTheDocument();
    expect(mockFetch.mock.calls.map(([path]) => path)).toEqual([cliPath, manifestPath]);
    expect(downloadClick).not.toHaveBeenCalled();
  });

  it.each(['missing manifest', 'missing signature', 'redirected manifest', 'short signature'])('retries after %s independently of CLI', async (mode) => {
    mockFetch.mockImplementation(async (path) => {
      if (path === cliPath) return new Response(null, { status: 404 });
      if (path === manifestPath) {
        if (mode === 'missing manifest') return new Response(null, { status: 404 });
        if (mode === 'redirected manifest') return Response.redirect('https://vendor.invalid/catalog');
        return new Response(manifest());
      }
      if (path === signaturePath && mode === 'short signature') return new Response(new Uint8Array(255));
      return new Response(null, { status: 404 });
    });
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await openSdk();
    expect(await screen.findByText('No verified SDK packages are available from this Hub.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Download SDK package' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Download SDK manifest' })).not.toBeInTheDocument();
    respond();
    await userEvent.click(screen.getByRole('button', { name: 'Retry' }));
    await selectSdk();
    expect(screen.getByRole('button', { name: 'Download SDK package' })).toBeEnabled();
    await userEvent.click(screen.getByRole('button', { name: 'CLI' }));
    expect(await screen.findByText(/No verified CLI packages/)).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Publisher SDK packages' })).not.toBeInTheDocument();
  });

  it.each([packageText + 'x', packageText.slice(1), 'x'.repeat(packageText.length)])('rejects corrupted package bytes and refreshes without stale selection', async (wrongPackage) => {
    respond(manifest(), wrongPackage);
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await openSdk();
    await selectSdk();
    await userEvent.click(screen.getByRole('button', { name: 'Download SDK package' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('failed verification');
    expect(createObjectURL).not.toHaveBeenCalled();
    expect(downloadClick).not.toHaveBeenCalled();

    respond(manifest({ artifacts: [python] }));
    await userEvent.click(screen.getByRole('button', { name: 'Refresh SDK catalog' }));
    expect(await screen.findByRole('combobox', { name: 'Language' })).toHaveValue('');
    expect(screen.getByRole('combobox', { name: 'Version' })).toHaveValue('');
    expect(screen.getByRole('button', { name: 'Download SDK package' })).toBeDisabled();
    expect(screen.queryByRole('option', { name: '.NET' })).not.toBeInTheDocument();
    await selectSdk('python', '2.3.4');
    await userEvent.click(screen.getByRole('button', { name: 'Download SDK package' }));
    await waitFor(() => expect(downloadClick).toHaveBeenCalledExactlyOnceWith('korat_publisher-2.3.4-py3-none-any.whl'));
  });

  it('ignores a late catalog response after switching away', async () => {
    const pending = deferredResponse();
    mockFetch.mockImplementation(async (path) => path === manifestPath ? pending.promise : new Response(null, { status: 404 }));
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await openSdk();
    expect(screen.getByText('Checking this Hub for SDK packages…')).toBeInTheDocument();
    const signal = mockFetch.mock.calls.find(([path]) => path === manifestPath)?.[1]?.signal;
    await userEvent.click(screen.getByRole('button', { name: 'CLI' }));
    expect(signal?.aborted).toBe(true);
    await act(async () => pending.resolve(new Response(manifest())));
    expect(mockFetch.mock.calls.filter(([path]) => path === signaturePath)).toHaveLength(0);
    expect(screen.queryByRole('region', { name: 'Publisher SDK packages' })).not.toBeInTheDocument();
  });

  it.each(['switched', 'unmounted', 'expired'])('never saves a late package after the SDK context is %s', async (mode) => {
    const pending = deferredResponse();
    respond();
    const original = mockFetch.getMockImplementation()!;
    mockFetch.mockImplementation((path, options) => path === packagePath ? pending.promise : original(path, options));
    const view = render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await openSdk();
    await selectSdk();
    await userEvent.click(screen.getByRole('button', { name: 'Download SDK package' }));
    expect(screen.getByRole('button', { name: 'Checking package…' })).toBeDisabled();
    expect(screen.getByRole('combobox', { name: 'Language' })).toBeDisabled();
    expect(screen.getByRole('combobox', { name: 'Version' })).toBeDisabled();
    const signal = mockFetch.mock.calls.find(([path]) => path === packagePath)?.[1]?.signal;
    if (mode === 'switched') await userEvent.click(screen.getByRole('button', { name: 'CLI' }));
    if (mode === 'unmounted') view.unmount();
    if (mode === 'expired') vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 120_000);
    await act(async () => pending.resolve(new Response(packageText)));
    if (mode === 'expired') expect(await screen.findByText('No verified SDK packages are available from this Hub.')).toBeInTheDocument();
    expect(signal?.aborted).toBe(true);
    expect(createObjectURL).not.toHaveBeenCalled();
    expect(downloadClick).not.toHaveBeenCalled();
  });

  it('removes available metadata controls as the catalog expires', async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'] });
    vi.setSystemTime(new Date('2030-01-01T00:00:00Z'));
    respond(manifest({ expiresAt: timestamp(1_000) }));
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    fireEvent.click(screen.getByRole('button', { name: 'Publisher SDK (for developers)' }));
    await act(async () => {});
    expect(screen.getByRole('button', { name: 'Download SDK manifest' })).toBeInTheDocument();
    await act(async () => vi.advanceTimersByTimeAsync(1_000));
    expect(screen.queryByRole('button', { name: 'Download SDK manifest' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Download SDK signature' })).not.toBeInTheDocument();
    expect(screen.getByText('No verified SDK packages are available from this Hub.')).toBeInTheDocument();
  });

  it('keeps the staged CLI catalog usable after an SDK failure', async () => {
    mockFetch.mockImplementation(async (path) => {
      if (path === cliPath) return new Response(JSON.stringify({
        schemaVersion: 1, expiresAt: timestamp(), artifacts: [{ version: 'v1.2.3', platform: 'linux-x64', size: packageText.length, sha256: digest }],
      }));
      if (path === '/downloads/v1/manifest.sig') return new Response(signature);
      if (path === '/downloads/v1/artifacts/v1.2.3/linux-x64') return new Response(packageText);
      return new Response(null, { status: 404 });
    });
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    expect(await screen.findByRole('button', { name: 'Download from this Hub' })).toBeEnabled();
    await openSdk();
    expect(await screen.findByText('No verified SDK packages are available from this Hub.')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'CLI' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Download from this Hub' }));
    await waitFor(() => expect(downloadClick).toHaveBeenCalledExactlyOnceWith('korat-cli-v1.2.3-linux-x64.tar.gz'));
  });

  it('retries a missing package with the same explicit selection', async () => {
    respond();
    const original = mockFetch.getMockImplementation()!;
    mockFetch.mockImplementation((path, options) => path === packagePath
      ? Promise.resolve(new Response(null, { status: 404 }))
      : original(path, options));
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await openSdk();
    await selectSdk();
    await userEvent.click(screen.getByRole('button', { name: 'Download SDK package' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('failed verification');
    expect(downloadClick).not.toHaveBeenCalled();
    respond();
    await userEvent.click(screen.getByRole('button', { name: 'Download SDK package' }));
    await waitFor(() => expect(downloadClick).toHaveBeenCalledExactlyOnceWith('Korat.Publisher.1.2.3.nupkg'));
  });

  it('requires browser digest support before offering package saving', async () => {
    vi.stubGlobal('crypto', {});
    respond();
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await openSdk();
    await selectSdk();
    expect(screen.getByRole('button', { name: 'Download SDK package' })).toBeDisabled();
    expect(screen.getByText(/Open this Hub over HTTPS/)).toBeInTheDocument();
    expect(mockFetch.mock.calls.map(([path]) => path)).toEqual([cliPath, manifestPath, signaturePath]);
  });

  it('refuses metadata saving when the clock has passed expiry before the timer', async () => {
    respond();
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await openSdk();
    const button = await screen.findByRole('button', { name: 'Download SDK manifest' });
    vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 120_000);
    await userEvent.click(button);
    expect(await screen.findByText('No verified SDK packages are available from this Hub.')).toBeInTheDocument();
    expect(downloadClick).not.toHaveBeenCalled();
  });

  it.each([
    ['ru', 'Publisher SDK (для разработчиков)', 'Язык', 'Версия', 'Скачать пакет SDK', 'Скачать манифест SDK', 'Скачать подпись SDK'],
    ['es', 'Publisher SDK (para desarrolladores)', 'Lenguaje', 'Versión', 'Descargar paquete del SDK', 'Descargar manifiesto del SDK', 'Descargar firma del SDK'],
  ] as const)('localizes the SDK workflow in %s', async (locale, toggle, language, version, download, metadata, sig) => {
    setLanguage(locale);
    respond();
    render(<NodeSetupSteps cloudOrigin={syntheticOrigin} />);
    await userEvent.click(screen.getByRole('button', { name: toggle }));
    await userEvent.selectOptions(await screen.findByRole('combobox', { name: language }), 'dotnet');
    await userEvent.selectOptions(screen.getByRole('combobox', { name: version }), '1.2.3');
    expect(screen.getByRole('button', { name: download })).toBeEnabled();
    expect(screen.getByRole('button', { name: metadata })).toBeEnabled();
    expect(screen.getByRole('button', { name: sig })).toBeEnabled();
  });
});
