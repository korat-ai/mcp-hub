import { afterAll, expect, it, vi } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { http, HttpResponse } from 'msw';
import { server } from '../../../tests/setup';

const fullCommit = vi.hoisted(() => {
  const sha = '1234567890abcdef1234567890abcdef12345678';
  vi.stubEnv('VITE_COMMIT_SHA', sha);
  return sha;
});
import { VersionInfo } from './VersionInfo';

afterAll(() => vi.unstubAllEnvs());

it('keeps the full commit in the version dialog and the masthead label compact', async () => {
  server.use(http.get('/api/version', () => HttpResponse.json({
    environment: 'Synthetic', commit: 'server', serverTimeUtc: '2026-01-01T00:00:00Z',
  })));
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><VersionInfo /></QueryClientProvider>);
  const trigger = screen.getByRole('button', { name: 'build 12345678' });
  expect(trigger).not.toHaveTextContent(fullCommit);
  await userEvent.setup().click(trigger);
  const dialog = within(await screen.findByRole('dialog', { name: 'Version' }));
  expect(dialog.getByRole('link', { name: fullCommit })).toHaveAttribute('href', `https://github.com/korat-ai/mcp-hub/commit/${fullCommit}`);
});
