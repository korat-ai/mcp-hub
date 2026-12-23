/// <reference types="node" />
import { createHash, webcrypto } from 'node:crypto';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { NodeSetupSteps } from '@/components/domain/NodeSetupSteps';
import { OnboardingEmptyState } from '@/components/domain/OnboardingEmptyState';

const manifestPath = '/downloads/v1/manifest.json';
const signaturePath = '/downloads/v1/manifest.sig';
const origin = 'https://hub.customer.test';
const archive = 'known synthetic CLI archive';
const sha256 = createHash('sha256').update(archive).digest('hex');
const artifact = { version: 'v1.2.3', platform: 'linux-arm64', size: archive.length, sha256 };
const secondArtifact = { ...artifact, version: 'v1.2.2-dev.1', platform: 'win-x64' };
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

function mockCatalog(payload: Record<string, unknown> = {}, archiveResponse = archive) {
  mockFetch.mockImplementation(async (path) => {
    if (path === manifestPath) {
      return Response.json({ schemaVersion: 1, expiresAt: timestamp(60_000), artifacts: [artifact], ...payload });
    }
    if (path === signaturePath) return new Response(new Uint8Array(256));
    if (path === '/downloads/v1/artifacts/v1.2.3/linux-arm64') return new Response(archiveResponse);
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
    mockCatalog({ expiresAt: timestamp(1_000) });
    render(<NodeSetupSteps cloudOrigin={origin} />);
    await act(async () => {});
    expect(screen.getByRole('button', { name: 'Download from this Hub' })).toBeEnabled();
    await act(async () => { await vi.advanceTimersByTimeAsync(1_000); });
    expect(screen.queryByRole('button', { name: 'Download from this Hub' })).not.toBeInTheDocument();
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
