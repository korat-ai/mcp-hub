/// <reference types="node" />
import { createHash, webcrypto } from 'node:crypto';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { NodeSetupSteps } from '@/components/domain/NodeSetupSteps';
import { OnboardingEmptyState } from '@/components/domain/OnboardingEmptyState';
import { setLanguage } from '@/i18n';

const manifestPath = '/downloads/v1/manifest.json';
const signaturePath = '/downloads/v1/manifest.sig';
const origin = 'https://hub.customer.test';
const archive = 'known synthetic CLI archive';
const sha256 = createHash('sha256').update(archive).digest('hex');
const artifact = { version: 'v1.2.3', platform: 'linux-arm64', size: archive.length, sha256 };
const secondArtifact = { ...artifact, version: 'v1.2.2-dev.1', platform: 'win-x64' };
const signature = new Uint8Array(256);
const signatureSha256 = createHash('sha256').update(signature).digest('hex');
const mockFetch = vi.fn<typeof fetch>();
const createObjectURL = vi.fn(() => 'blob:https://localhost/synthetic');
const downloadClick = vi.fn<(name: string) => void>();
const signInTemplate = 'korat login --cloud <hub-url> --issuer <sign-in-provider-url>';

function signInStep() {
  return within(screen.getByText('Sign in (device-flow OAuth)').closest('li')!);
}

function timestamp(inMs: number) {
  return new Date(Date.now() + inMs).toISOString().replace(/\.\d{3}Z$/, 'Z');
}

function mockCatalog(payload: Record<string, unknown> = {}, archiveResponse = archive, binding?: string) {
  mockFetch.mockImplementation(async (path) => {
    if (path === manifestPath) {
      return Response.json({ schemaVersion: 1, expiresAt: timestamp(60_000), artifacts: [artifact], ...payload }, {
        headers: binding === undefined ? {} : { 'Korat-CLI-Signature-SHA256': binding },
      });
    }
    if (path === signaturePath) return new Response(signature);
    if (path === '/downloads/v1/artifacts/v1.2.3/linux-arm64' || path === '/downloads/v1/artifacts/v1.2.2-dev.1/win-x64') {
      return new Response(archiveResponse);
    }
    throw new Error('Unexpected request');
  });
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
  act(() => setLanguage('auto'));
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe('runtime setup downloads', () => {
  it('downloads the selected Hub archive from Overview and exposes the exact manifest and signature', async () => {
    mockCatalog({ artifacts: [artifact, secondArtifact] });
    render(<OnboardingEmptyState cloudOrigin={origin} />);
    const select = await screen.findByRole('combobox', { name: 'CLI version and platform' });
    expect(screen.getByRole('option', { name: 'v1.2.3 · Linux (ARM64)' })).toBeInTheDocument();
    expect(screen.getByRole('option', { name: 'v1.2.2-dev.1 · Windows (x64)' })).toBeInTheDocument();
    expect(screen.queryByRole('option', { name: /macOS/ })).not.toBeInTheDocument();
    expect(signInStep().getByText(origin)).toBeInTheDocument();
    expect(signInStep().getByText(signInTemplate)).toBeInTheDocument();
    expect(signInStep().queryByRole('button', { name: 'Copy command' })).not.toBeInTheDocument();
    const download = screen.getByRole('button', { name: 'Download from this Hub' });
    expect(download).toBeDisabled();
    expect(screen.queryByRole('button', { name: 'Download transfer ZIP' })).not.toBeInTheDocument();
    await userEvent.selectOptions(select, 'korat-cli-v1.2.2-dev.1-win-x64.zip');
    expect(screen.getByText('Korat.Cli.exe', { exact: true })).toBeInTheDocument();
    expect(screen.getByText('korat.exe', { exact: true })).toBeInTheDocument();
    await userEvent.selectOptions(select, 'korat-cli-v1.2.3-linux-arm64.tar.gz');
    expect(screen.getByText('Korat.Cli', { exact: true })).toBeInTheDocument();
    expect(screen.getByText('PATH', { exact: true })).toBeInTheDocument();
    expect(screen.getByText(sha256)).toBeInTheDocument();
    expect(screen.getByText('SHA-256', { exact: true })).toBeInTheDocument();
    await userEvent.click(download);
    await waitFor(() => expect(downloadClick).toHaveBeenCalledWith('korat-cli-v1.2.3-linux-arm64.tar.gz'));
    await userEvent.click(screen.getByRole('button', { name: 'Download manifest' }));
    await userEvent.click(screen.getByRole('button', { name: 'Download signature' }));
    expect(downloadClick.mock.calls).toEqual([
      ['korat-cli-v1.2.3-linux-arm64.tar.gz'],
      ['manifest.json'],
      ['manifest.sig'],
    ]);
    expect(mockFetch.mock.calls.map(([path]) => path)).toEqual([
      manifestPath, signaturePath, '/downloads/v1/artifacts/v1.2.3/linux-arm64',
    ]);
    for (const [, options] of mockFetch.mock.calls) {
      expect(options).toMatchObject({ mode: 'same-origin', redirect: 'error', cache: 'no-store', credentials: 'omit' });
    }
  });

  it('downloads an offline transfer ZIP for the selected version and keeps individual downloads', async () => {
    mockCatalog({ artifacts: [artifact, secondArtifact] }, archive, signatureSha256);
    render(<NodeSetupSteps cloudOrigin={origin} />);
    const select = await screen.findByRole('combobox', { name: 'CLI version and platform' });
    const transfer = screen.getByRole('button', { name: 'Download transfer ZIP' });
    const details = screen.getByText('Offline installation steps', { selector: 'summary' }).closest('details')!;
    expect(transfer).toBeDisabled();
    expect(transfer).toHaveAccessibleDescription(/install_cli\.py, verify\.py and stage\.py.*trusted release public key.*Python 3.11\+ and OpenSSL/);
    await userEvent.selectOptions(select, 'korat-cli-v1.2.2-dev.1-win-x64.zip');
    expect(transfer).toBeEnabled();
    expect(details).not.toHaveAttribute('open');
    expect(details.querySelector('code')).not.toBeVisible();
    expect(screen.getByText(/For manual installation from the separate archive/)).toBeVisible();
    await userEvent.click(transfer);
    await waitFor(() => expect(downloadClick).toHaveBeenCalledExactlyOnceWith('korat-cli-v1.2.2-dev.1-win-x64-transfer.zip'));
    await userEvent.click(screen.getByRole('button', { name: 'Download from this Hub' }));
    await waitFor(() => expect(downloadClick).toHaveBeenCalledWith('korat-cli-v1.2.2-dev.1-win-x64.zip'));
    await userEvent.click(screen.getByRole('button', { name: 'Download manifest' }));
    await userEvent.click(screen.getByRole('button', { name: 'Download signature' }));
    expect(downloadClick.mock.calls).toEqual([
      ['korat-cli-v1.2.2-dev.1-win-x64-transfer.zip'], ['korat-cli-v1.2.2-dev.1-win-x64.zip'], ['manifest.json'], ['manifest.sig'],
    ]);
    expect(mockFetch.mock.calls.map(([path]) => path)).toEqual([
      manifestPath, signaturePath, '/downloads/v1/artifacts/v1.2.2-dev.1/win-x64', '/downloads/v1/artifacts/v1.2.2-dev.1/win-x64',
    ]);
  });

  it('expands offline steps on demand and copies the exact command after a selection changes', async () => {
    mockCatalog({ artifacts: [artifact, secondArtifact] }, archive, signatureSha256);
    const user = userEvent.setup();
    const writeText = vi.spyOn(navigator.clipboard, 'writeText').mockResolvedValue(undefined);
    render(<NodeSetupSteps cloudOrigin={origin} />);
    const summary = await screen.findByText('Offline installation steps', { selector: 'summary' });
    const details = summary.closest('details')!;
    const select = screen.getByRole('combobox', { name: 'CLI version and platform' });
    expect(details).not.toHaveAttribute('open');
    expect(within(details).queryByRole('button', { name: 'Copy command' })).not.toBeInTheDocument();
    await user.click(summary);
    expect(details).toHaveAttribute('open');
    expect(within(details).queryByRole('button', { name: 'Copy command' })).not.toBeInTheDocument();
    await user.selectOptions(select, 'korat-cli-v1.2.3-linux-arm64.tar.gz');
    expect(screen.getByText(sha256).closest('dl')?.querySelector('dt'))
      .toHaveTextContent('korat-cli-v1.2.3-linux-arm64.tar.gz');
    const linuxCommand = 'python3 -IB install_cli.py --bundle korat-cli-v1.2.3-linux-arm64-transfer.zip --public-key release-public-key.pem --version v1.2.3 --platform linux-arm64 --output ./korat-cli-v1.2.3-linux-arm64';
    expect(details.querySelector('code')).toHaveTextContent(linuxCommand);
    await user.click(within(details).getByRole('button', { name: 'Copy command' }));
    expect(writeText).toHaveBeenLastCalledWith(linuxCommand);

    await user.selectOptions(select, 'korat-cli-v1.2.2-dev.1-win-x64.zip');
    expect(screen.getByText(sha256).closest('dl')?.querySelector('dt'))
      .toHaveTextContent('korat-cli-v1.2.2-dev.1-win-x64.zip');
    const windowsCommand = 'python3 -IB install_cli.py --bundle korat-cli-v1.2.2-dev.1-win-x64-transfer.zip --public-key release-public-key.pem --version v1.2.2-dev.1 --platform win-x64 --output ./korat-cli-v1.2.2-dev.1-win-x64';
    expect(details.querySelector('code')).toHaveTextContent(windowsCommand);
    await user.click(within(details).getByRole('button', { name: 'Copy command' }));
    expect(writeText).toHaveBeenLastCalledWith(windowsCommand);

    await user.click(summary);
    expect(details).not.toHaveAttribute('open');
    expect(details.querySelector('code')).not.toBeVisible();
    expect(screen.getByRole('button', { name: 'Download transfer ZIP' })).toBeEnabled();
    await user.click(summary);
    expect(details).toHaveAttribute('open');
    expect(details.querySelector('code')).toBeVisible();
    expect(details.querySelector('code')).toHaveTextContent(windowsCommand);
    expect(writeText).toHaveBeenCalledTimes(2);
    expect(mockFetch).toHaveBeenCalledTimes(2);
    expect(downloadClick).not.toHaveBeenCalled();
  });

  it.each(['incomplete', signatureSha256.toUpperCase()])('keeps separate downloads when the binding header is invalid (%s)', async header => {
    mockCatalog({}, archive, header);
    render(<NodeSetupSteps cloudOrigin={origin} />);
    expect(await screen.findByRole('button', { name: 'Download from this Hub' })).toBeEnabled();
    expect(screen.queryByRole('button', { name: 'Download transfer ZIP' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Download manifest' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Download signature' })).toBeEnabled();
  });

  it('disables the ZIP and the archive without browser integrity support', async () => {
    vi.stubGlobal('crypto', undefined);
    mockCatalog({}, archive, signatureSha256);
    render(<NodeSetupSteps cloudOrigin={origin} />);
    expect(await screen.findByRole('button', { name: 'Download transfer ZIP' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Download from this Hub' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Download manifest' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Download signature' })).toBeEnabled();
    expect(mockFetch).toHaveBeenCalledTimes(2);
  });

  it('refuses a mismatched signature before requesting the chosen archive', async () => {
    mockCatalog({}, archive, 'f'.repeat(64));
    render(<NodeSetupSteps cloudOrigin={origin} />);
    await userEvent.click(await screen.findByRole('button', { name: 'Download transfer ZIP' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('failed verification');
    expect(downloadClick).not.toHaveBeenCalled();
    expect(mockFetch).toHaveBeenCalledTimes(2);
    expect(screen.getByRole('button', { name: 'Download from this Hub' })).toBeEnabled();
  });

  it('aborts an in-flight transfer when the user closes setup', async () => {
    const artifactPath = '/downloads/v1/artifacts/v1.2.3/linux-arm64';
    let finishArtifact!: (response: Response) => void;
    const artifactResponse = new Promise<Response>(resolve => { finishArtifact = resolve; });
    mockCatalog({}, archive, signatureSha256);
    const respond = mockFetch.getMockImplementation()!;
    mockFetch.mockImplementation((path, init) => path === artifactPath ? artifactResponse : respond(path, init));
    const { unmount } = render(<NodeSetupSteps cloudOrigin={origin} />);
    await userEvent.click(await screen.findByRole('button', { name: 'Download transfer ZIP' }));
    await waitFor(() => expect(mockFetch).toHaveBeenCalledTimes(3));
    expect(screen.getByRole('button', { name: 'Preparing transfer ZIP…' })).toBeDisabled();
    const signal = mockFetch.mock.calls[2][1]?.signal;
    unmount();
    expect(signal?.aborted).toBe(true);
    await act(async () => { finishArtifact(new Response(archive)); });
    expect(downloadClick).not.toHaveBeenCalled();
  });

  it.each([
    ['ru', 'Скачать ZIP для переноса', 'Как установить без сети', /доверенный открытый ключ выпуска.*Python 3.11\+ и OpenSSL/],
    ['es', 'Descargar ZIP de transferencia', 'Instalación sin conexión', /clave pública de confianza.*Python 3.11\+ y OpenSSL/],
  ] as const)('localizes the offline transfer in %s', async (locale, label, steps, description) => {
    setLanguage(locale);
    mockCatalog({}, archive, signatureSha256);
    render(<NodeSetupSteps cloudOrigin={origin} />);
    const transfer = await screen.findByRole('button', { name: label });
    expect(transfer).toBeEnabled();
    expect(transfer).toHaveAccessibleDescription(description);
    expect(screen.getByText(steps, { selector: 'summary' }).closest('details')).not.toHaveAttribute('open');
  });

  it('does not offer an external installer when a self-hosted catalog is absent', async () => {
    mockFetch.mockResolvedValue(new Response(null, { status: 404 }));
    render(<NodeSetupSteps cloudOrigin={origin} />);
    expect(await screen.findByText(/No verified CLI packages/)).toBeInTheDocument();
    expect(screen.queryByText(/get\.korat\.ai|brew install/)).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Download from this Hub' })).not.toBeInTheDocument();
    expect(mockFetch).toHaveBeenCalledTimes(1);
  });

  it.each(['https://my.korat.ai', 'https://my.korat.dev'])('preserves the existing hosted installation flow for %s', async (host) => {
    mockFetch.mockResolvedValue(new Response(null, { status: 404 }));
    render(<NodeSetupSteps cloudOrigin={host} />);
    expect(screen.getByText('curl -fsSL https://get.korat.ai/install.sh | sh')).toBeInTheDocument();
    expect(screen.getByText('brew install korat-ai/tap/korat')).toBeInTheDocument();
    const hostedCommand = host === 'https://my.korat.ai' ? 'korat login' : `korat login --cloud ${host}`;
    expect(signInStep().getByText((_, el) => el?.textContent === hostedCommand, { selector: 'code' })).toBeVisible();
    expect(signInStep().getByRole('button', { name: 'Copy command' })).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Windows' }));
    expect(screen.getByText('irm https://get.korat.ai/install.ps1 | iex')).toBeInTheDocument();
    expect(mockFetch).toHaveBeenCalledTimes(1);
  });

  it('requires an administrator-provided issuer and ignores variants from the query and catalog', async () => {
    const previousLocation = window.location.href;
    window.history.replaceState(null, '', '/?issuer=https://query.invalid&cloud=https://query-hub.invalid');
    try {
      mockCatalog({ issuer: 'https://manifest.invalid' });
      render(<NodeSetupSteps cloudOrigin="https://my.korat.ai.customer.test" />);
      expect(await screen.findByText(/No verified CLI packages/)).toBeInTheDocument();
      expect(signInStep().getByText(/Ask your Hub administrator for the sign-in provider URL/)).toBeInTheDocument();
      expect(signInStep().getByText(signInTemplate)).toBeInTheDocument();
      expect(signInStep().queryByRole('button', { name: 'Copy command' })).not.toBeInTheDocument();
      expect(signInStep().queryByText(/query.invalid|manifest.invalid|id\.korat\.dev/)).not.toBeInTheDocument();
      expect(screen.queryByText(/get\.korat\.ai/)).not.toBeInTheDocument();
    } finally {
      window.history.replaceState(null, '', previousLocation);
    }
  });

  it.each([
    ['expired catalog', () => ({ expiresAt: timestamp(-60_000) })],
    ['untrusted URL metadata', () => ({ artifacts: [{ ...artifact, url: 'https://vendor.invalid/archive' }] })],
    ['unsupported platform', () => ({ artifacts: [{ ...artifact, platform: 'win-arm64' }] })],
    ['unexpected version', () => ({ artifacts: [{ ...artifact, version: '../v1.2.3' }] })],
    ['duplicate selection', () => ({ artifacts: [artifact, artifact] })],
  ] as const)('rejects %s without making another request', async (_, payload) => {
    mockCatalog(payload());
    render(<NodeSetupSteps cloudOrigin={origin} />);
    expect(await screen.findByText(/No verified CLI packages/)).toBeInTheDocument();
    expect(mockFetch.mock.calls.map(([path]) => path)).toEqual([manifestPath]);
  });

  it('rejects a redirect response without offering any catalog links', async () => {
    mockFetch.mockResolvedValue(Response.redirect('https://vendor.invalid/archive'));
    render(<NodeSetupSteps cloudOrigin={origin} />);
    expect(await screen.findByText(/No verified CLI packages/)).toBeInTheDocument();
    expect(mockFetch.mock.calls.map(([path]) => path)).toEqual([manifestPath]);
  });

  it('removes the options when the displayed catalog expires', async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setTimeout', 'clearTimeout'] });
    vi.setSystemTime(new Date('2030-01-01T00:00:00Z'));
    mockCatalog({ expiresAt: timestamp(1_000) }, archive, signatureSha256);
    render(<NodeSetupSteps cloudOrigin={origin} />);
    await act(async () => {});
    expect(screen.getByRole('button', { name: 'Download from this Hub' })).toBeEnabled();
    expect(screen.getByRole('button', { name: 'Download transfer ZIP' })).toBeEnabled();
    await act(async () => { await vi.advanceTimersByTimeAsync(1_000); });
    expect(screen.queryByRole('button', { name: 'Download from this Hub' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Download transfer ZIP' })).not.toBeInTheDocument();
    expect(screen.getByText(/No verified CLI packages/)).toBeInTheDocument();
  });

  it.each(['mismatched exact-length archive', 'oversized archive response beyond the signed size'])(
    'never saves a %s', async (description) => {
      const corrupt = description.startsWith('oversized') ? `${archive} ` : 'x'.repeat(archive.length);
      mockCatalog({}, corrupt);
      render(<NodeSetupSteps cloudOrigin={origin} />);
      const download = await screen.findByRole('button', { name: 'Download from this Hub' });
      await userEvent.click(download);
      expect(await screen.findByRole('alert')).toHaveTextContent('failed verification');
      expect(createObjectURL).not.toHaveBeenCalled();
      expect(downloadClick).not.toHaveBeenCalled();
    },
  );
});
