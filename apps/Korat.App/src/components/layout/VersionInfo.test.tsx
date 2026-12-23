import { afterAll, beforeEach, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { http, HttpResponse } from 'msw';
import { setLanguage } from '@/i18n';
import { shell } from '@/i18n/shell';
import { server } from '../../../tests/setup';

const { fullCommit, buildTime } = vi.hoisted(() => {
  const sha = '1234567890abcdef1234567890abcdef12345678';
  const time = '2026-01-02T03:04:05Z';
  vi.stubEnv('VITE_COMMIT_SHA', sha);
  vi.stubEnv('VITE_BUILD_TIME', time);
  return { fullCommit: sha, buildTime: time };
});
import { VersionInfo } from './VersionInfo';

const samePrefixCommit = `${fullCommit.slice(0, -1)}9`;
const t = shell.en;

function versionResponse(commit?: string | null) {
  return HttpResponse.json({
    commit,
    environment: 'Synthetic Hub',
    region: 'synthetic-region',
    machineId: 'synthetic-instance',
    imageRef: 'registry.example.test/hub:synthetic-release',
    serverTimeUtc: '2026-01-03T00:00:00Z',
  });
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(done => { resolve = done; });
  return { promise, resolve };
}

function renderVersion(Component = VersionInfo) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><Component /></QueryClientProvider>);
  return userEvent.setup();
}

async function openVersion(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole('button', { name: 'build 12345678' }));
  return screen.findByRole('dialog', { name: 'Version' });
}

function expectNoServerDetails(dialog: HTMLElement) {
  for (const value of ['Synthetic Hub', 'synthetic-region', 'synthetic-instance', 'synthetic-release', samePrefixCommit]) {
    expect(dialog).not.toHaveTextContent(value);
  }
  expect(dialog).not.toHaveTextContent(new Date('2026-01-03T00:00:00Z').toLocaleString('en'));
}

beforeEach(() => setLanguage('en'));
afterAll(() => vi.unstubAllEnvs());

it('keeps the full commit and the build date in the dialog and the masthead label compact', async () => {
  server.use(http.get('/api/version', () => versionResponse('unknown')));
  const user = renderVersion();
  const trigger = screen.getByRole('button', { name: 'build 12345678' });
  expect(trigger).not.toHaveTextContent(fullCommit);
  const dialog = within(await openVersion(user));
  expect(dialog.getByRole('link', { name: fullCommit })).toHaveAttribute('href', `https://github.com/korat-ai/mcp-hub/commit/${fullCommit}`);
  expect(dialog.getByText(new Date(buildTime).toLocaleString('en'))).toBeVisible();
  expect(await dialog.findByText('Synthetic Hub')).toBeVisible();
});

it('only checks the server while opening details, rechecks without cache, and recovers after a failed check', async () => {
  const requests: Request[] = [];
  const pendingFailure = deferred<Response>();
  server.use(http.get('/api/version', ({ request }) => {
    requests.push(request);
    switch (requests.length) {
      case 1: return versionResponse(samePrefixCommit);
      case 2: return pendingFailure.promise;
      default: return versionResponse(fullCommit);
    }
  }));
  const user = renderVersion();
  await user.tab();
  const trigger = screen.getByRole('button', { name: 'build 12345678' });
  expect(trigger).toHaveFocus();
  expect(requests).toHaveLength(0);
  await user.keyboard('{Enter}');
  let dialog = await screen.findByRole('dialog', { name: 'Version' });
  // Comparing the eight-character masthead label would miss this difference.
  expect(await within(dialog).findByText(t.versionMismatch)).toBeVisible();
  expect(within(dialog).getByRole('status')).toHaveTextContent(/save your (?:work|changes) before.*refreshing/i);
  expect(dialog).toHaveTextContent(samePrefixCommit);
  expect(dialog).toHaveTextContent('Synthetic Hub');
  expect(requests.map(request => request.cache)).toEqual(['no-store']);

  await user.keyboard('{Escape}');
  expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  expect(trigger).toHaveFocus();
  expect(requests).toHaveLength(1);
  dialog = await openVersion(user);
  await waitFor(() => expect(requests).toHaveLength(2));
  expect(within(dialog).getByRole('status')).toHaveTextContent(t.versionChecking);
  expect(dialog).not.toHaveTextContent(t.versionMismatch);
  expectNoServerDetails(dialog);
  await act(async () => pendingFailure.resolve(new HttpResponse(null, { status: 503 })));
  expect(await within(dialog).findByText(t.versionUnknown)).toBeVisible();
  expect(dialog).not.toHaveTextContent(t.versionMismatch);
  expect(dialog).not.toHaveTextContent(t.versionMatch);
  expectNoServerDetails(dialog);
  expect(requests.map(request => request.cache)).toEqual(['no-store', 'no-store']);

  await user.click(within(dialog).getByRole('button', { name: 'Close' }));
  dialog = await openVersion(user);
  expect(await within(dialog).findByText(t.versionMatch)).toBeVisible();
  expect(dialog).toHaveTextContent('Synthetic Hub');
  expect(dialog).not.toHaveTextContent(t.versionUnknown);
  expect(requests.map(request => request.cache)).toEqual(['no-store', 'no-store', 'no-store']);
});

it.each([
  { label: 'a short SHA', commit: fullCommit.slice(0, 8) },
  { label: 'missing SHA', commit: undefined },
  { label: 'null SHA', commit: null },
  { label: 'an empty SHA', commit: '' },
  { label: 'dev', commit: 'dev' },
  { label: 'unknown', commit: 'unknown' },
  { label: 'the null object ID', commit: '0'.repeat(40) },
  { label: 'a non-hex 40-character identifier', commit: 'z'.repeat(40) },
  { label: 'a full-looking SHA with a trailing newline', commit: `${fullCommit}\n` },
])('reports an inconclusive comparison for $label', async ({ commit }) => {
  server.use(http.get('/api/version', () => versionResponse(commit)));
  const dialog = await openVersion(renderVersion());
  expect(await within(dialog).findByText(t.versionUnknown)).toBeVisible();
  expect(dialog).not.toHaveTextContent(t.versionMatch);
  expect(dialog).not.toHaveTextContent(t.versionMismatch);
});

it.each([
  { label: 'a missing response body', response: () => new HttpResponse(null, { status: 204 }) },
  { label: 'a null response body', response: () => HttpResponse.json(null) },
])('reports an inconclusive comparison for $label', async ({ response }) => {
  server.use(http.get('/api/version', response));
  const dialog = await openVersion(renderVersion());
  expect(await within(dialog).findByText(t.versionUnknown)).toBeVisible();
  expect(dialog).not.toHaveTextContent(t.versionMatch);
  expect(dialog).not.toHaveTextContent(t.versionMismatch);
  expectNoServerDetails(dialog);
});

it.each(['dev', '0'.repeat(40)])('cannot compare a console built with a placeholder %s', async revision => {
  vi.resetModules();
  vi.stubEnv('VITE_COMMIT_SHA', revision);
  try {
    const { VersionInfo: DevVersionInfo } = await import('./VersionInfo');
    server.use(http.get('/api/version', () => versionResponse(revision === 'dev' ? fullCommit : revision)));
    const user = renderVersion(DevVersionInfo);
    await user.click(screen.getByRole('button', { name: 'build ' + revision.slice(0, 8) }));
    const dialog = await screen.findByRole('dialog', { name: 'Version' });
    expect(await within(dialog).findByText(t.versionUnknown)).toBeVisible();
    expect(dialog).not.toHaveTextContent(t.versionMatch);
    expect(dialog).not.toHaveTextContent(t.versionMismatch);
  } finally {
    vi.stubEnv('VITE_COMMIT_SHA', fullCommit);
  }
});

it('checks immediately even if offline and never queues a later check for reconnect', async () => {
  const requests: Request[] = [];
  server.use(http.get('/api/version', ({ request }) => {
    requests.push(request);
    return requests.length === 1 ? HttpResponse.error() : versionResponse(fullCommit);
  }));
  const user = renderVersion();
  const wasOnline = onlineManager.isOnline();
  try {
    act(() => onlineManager.setOnline(false));
    const dialog = await openVersion(user);
    expect(await within(dialog).findByText(t.versionUnknown)).toBeVisible();
    expect(requests).toHaveLength(1);
    await act(async () => onlineManager.setOnline(true));
    await user.tab();
    expect(requests).toHaveLength(1);
    expect(within(dialog).getByRole('status')).toHaveTextContent(t.versionUnknown);
    await user.keyboard('{Escape}');
    expect(await within(await openVersion(user)).findByText(t.versionMatch)).toBeVisible();
    expect(requests).toHaveLength(2);
  } finally {
    act(() => onlineManager.setOnline(wasOnline));
  }
});

it('discards a check interrupted by closing the dialog and displays the result of the next opening', async () => {
  const requests: Request[] = [];
  const oldResponse = deferred<Response>();
  const oldResponseResolved = deferred<void>();
  server.use(http.get('/api/version', async ({ request }) => {
    requests.push(request);
    if (requests.length === 1) {
      const response = await oldResponse.promise;
      oldResponseResolved.resolve();
      return response;
    }
    return versionResponse(fullCommit);
  }));
  const user = renderVersion();
  let dialog = await openVersion(user);
  await waitFor(() => expect(requests).toHaveLength(1));
  expect(within(dialog).getByRole('status')).toHaveTextContent(t.versionChecking);
  await user.click(within(dialog).getByRole('button', { name: 'Close' }));
  expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  expect(requests[0].signal.aborted).toBe(true);

  dialog = await openVersion(user);
  expect(await within(dialog).findByText(t.versionMatch)).toBeVisible();
  expect(requests.map(request => request.cache)).toEqual(['no-store', 'no-store']);
  await act(async () => {
    oldResponse.resolve(versionResponse(samePrefixCommit));
    await oldResponseResolved.promise;
  });
  expect(within(dialog).getByRole('status')).toHaveTextContent(t.versionMatch);
  expect(dialog).not.toHaveTextContent(samePrefixCommit);
  expect(dialog).not.toHaveTextContent(t.versionMismatch);
});
