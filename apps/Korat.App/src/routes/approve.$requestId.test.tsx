import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterProvider } from '@tanstack/react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { http, HttpResponse } from 'msw';
import { server } from '../../tests/setup';
import { ApprovePage } from './approve.$requestId';
import { Overview } from './index';
import { setLanguage } from '@/i18n';
import type { AccessRequestDto, AccessRequestSummaryDto, SpaceDto } from '@/types/api';

const summary: AccessRequestSummaryDto = {
  id: { value: 'request-1' },
  consumerId: { value: 'client-1' },
  consumerDisplayName: 'My Client',
  mcpServerId: { value: 'server-1' },
  mcpServerDisplayName: 'My Server',
  status: 'Pending',
  requestedAt: '2026-12-28T10:00:00Z',
};
const detail: AccessRequestDto = {
  id: 'request-1',
  consumerId: 'client-1',
  agentNodeId: 'node-1',
  agentNodeName: 'My Client',
  mcpServerId: 'server-1',
  mcpServerName: 'My Server',
  publisherNodeId: null,
  publisherNodeName: null,
  requestedAt: summary.requestedAt,
  status: 'Pending',
  definition: { digest: 'visible-digest', transport: 'http_cloud', remoteUrl: 'https://example.test/mcp' },
  reapprovalReason: 'older_hub_approval',
};
const upgradeCopy = 'After the Hub update, previously approved access needs approval again.';
const approval = vi.fn();
let shownDetail: AccessRequestDto;

function setup({ summaries = [summary], listReason = 'older_hub_approval', initial = '/' }: {
  summaries?: AccessRequestSummaryDto[];
  listReason?: string | null;
  initial?: string;
} = {}) {
  const space: SpaceDto = { id: { value: 'space' }, displayName: 'Space', nodes: [], mcpServers: [], pendingAccessRequests: summaries };
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: 'aa000000-1111-4111-a111-111111111111', displayName: 'Anna',
      primaryEmail: 'owner@example.test', providers: [], pendingEmailChange: null,
    })),
    http.get('/api/space', () => HttpResponse.json(space)),
    http.get('/api/access-requests', () => HttpResponse.json(summaries.map(item => ({
      id: item.id, definition: detail.definition, reapprovalReason: item.id.value === summary.id.value ? listReason : null,
    })))),
    http.get('/api/access-requests/request-1', () => HttpResponse.json(shownDetail)),
    http.post('/api/access-requests/request-1/approve', async ({ request }) => {
      approval(await request.json());
      shownDetail = { ...shownDetail, status: 'Approved' };
      return HttpResponse.json({});
    }),
  );
  const root = createRootRoute();
  const overview = createRoute({ getParentRoute: () => root, path: '/', component: Overview });
  const approve = createRoute({ getParentRoute: () => root, path: '/approve/$requestId', component: ApprovePage });
  const grants = createRoute({ getParentRoute: () => root, path: '/grants', component: () => null });
  const router = createRouter({
    routeTree: root.addChildren([overview, approve, grants]),
    history: createMemoryHistory({ initialEntries: [initial] }),
  });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><RouterProvider router={router} /></QueryClientProvider>);
  return { router };
}

beforeEach(() => {
  approval.mockClear();
  shownDetail = { ...detail };
  setLanguage('en');
});
afterEach(() => {
  cleanup();
  setLanguage('auto');
});

describe('approval after a Hub update', () => {
  it.each([true, false])('requires a new decision through the detail page (focused=%s)', async (focused) => {
    const user = userEvent.setup();
    const pending = { ...summary, reapprovalReason: 'older_hub_approval' };
    const { router } = setup({ summaries: focused ? [pending] : [pending, { ...summary, id: { value: 'request-2' }, consumerDisplayName: 'Another Client', reapprovalReason: null }] });
    const card = (await screen.findByText('My Client')).closest('article')!;
    expect(within(card).getByText(upgradeCopy)).toBeInTheDocument();
    expect(within(card).queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(within(card).queryByText(/launch command changed/)).toBeNull();
    await user.click(within(card).getByRole('link', { name: 'Review request' }));
    expect(await screen.findByRole('button', { name: 'Allow access' })).toBeEnabled();
    expect(router.state.location.pathname).toBe('/approve/request-1');
    expect(screen.getByText(upgradeCopy)).toBeInTheDocument();
    const notice = screen.getByText(upgradeCopy);
    const allow = screen.getByRole('button', { name: 'Allow access' });
    expect(notice.compareDocumentPosition(allow) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(approval).not.toHaveBeenCalled();
    await user.click(screen.getByRole('button', { name: 'Allow access' }));
    await waitFor(() => expect(approval).toHaveBeenCalledExactlyOnceWith({ definitionDigest: 'visible-digest' }));
    expect(await screen.findByText('Request was approved')).toBeInTheDocument();
  });

  it('also requires review when the pending list supplies the reason before the overview', async () => {
    setup();
    expect(await screen.findByText(upgradeCopy)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(approval).not.toHaveBeenCalled();
  });

  it.each([
    ['en', upgradeCopy, 'Review request', 'Allow access'],
    ['ru', 'После обновления Hub ранее одобренный доступ нужно согласовать заново.', 'Рассмотреть заявку', 'Разрешить доступ'],
    ['es', 'Tras la actualización de Hub, hay que volver a aprobar el acceso concedido anteriormente.', 'Revisar solicitud', 'Permitir acceso'],
  ] as const)('displays the reason in %s in the overview and details', async (language, copy, review, allow) => {
    setLanguage(language);
    const user = userEvent.setup();
    setup({ summaries: [{ ...summary, reapprovalReason: 'older_hub_approval' }] });
    expect(await screen.findByText(copy)).toBeInTheDocument();
    await user.click(screen.getByRole('link', { name: review }));
    expect(await screen.findByRole('button', { name: allow })).toBeInTheDocument();
    expect(screen.getByText(copy)).toBeInTheDocument();
  });

  it('gives a real command change priority over the Hub update reason', async () => {
    shownDetail = { ...detail, definitionChange: { changedAt: summary.requestedAt, previousCommand: 'echo', currentCommand: 'printf' } };
    const user = userEvent.setup();
    setup({ summaries: [{ ...summary, reapprovalReason: 'older_hub_approval', hasDefinitionChange: true }] });
    expect(await screen.findByText("This server's launch command changed since it was last approved")).toBeInTheDocument();
    expect(screen.queryByText(upgradeCopy)).toBeNull();
    await user.click(screen.getByRole('link', { name: 'Compare commands' }));
    expect(await screen.findByTestId('definition-change-notice')).toBeInTheDocument();
    expect(screen.queryByText(upgradeCopy)).toBeNull();
  });

  it.each([null, 'older_hub_approval'])('requires comparison when the list already knows about a change but the overview shows %s', async reason => {
    setup({ summaries: [{ ...summary, reapprovalReason: reason }] });
    server.use(http.get('/api/access-requests', () => HttpResponse.json([{
      id: summary.id, definition: detail.definition, reapprovalReason: null,
      definitionChange: { changedAt: summary.requestedAt, previousCommand: 'old-command', currentCommand: 'new-command' },
    }])));
    expect(await screen.findByRole('link', { name: 'Compare commands' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(screen.queryByText(upgradeCopy)).toBeNull();
    expect(screen.queryByText(/old-command|new-command/)).toBeNull();
    expect(approval).not.toHaveBeenCalled();
  });

  it('keeps the review on the affected request when another row can be approved', async () => {
    setup({ summaries: [summary, { ...summary, id: { value: 'other' }, consumerDisplayName: 'Other Client' }] });
    const card = (await screen.findByText('My Client')).closest('article')!;
    expect(await within(card).findByText(upgradeCopy)).toBeInTheDocument();
    const other = screen.getByText('Other Client').closest('article')!;
    expect(within(other).getByRole('button', { name: 'Approve' })).toBeEnabled();
    expect(within(other).queryByText(upgradeCopy)).toBeNull();
    expect(within(card).queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(approval).not.toHaveBeenCalled();
  });

  it.each([null, undefined])('keeps ordinary approvals available for %s', async reason => {
    shownDetail = { ...detail, reapprovalReason: reason };
    setup({ summaries: [{ ...summary, reapprovalReason: reason }], listReason: reason ?? null });
    expect(await screen.findByRole('button', { name: 'Approve' })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole('button', { name: 'Approve' })).toBeEnabled());
    expect(screen.queryByText(upgradeCopy)).toBeNull();
  });

  it('keeps an unknown reason private and routes to review', async () => {
    const reason = 'future_reason';
    shownDetail = { ...detail, reapprovalReason: reason };
    const user = userEvent.setup();
    setup({ summaries: [{ ...summary, reapprovalReason: reason }], listReason: reason });
    expect(await screen.findByText('This access needs a new decision.')).toBeInTheDocument();
    expect(screen.queryByText(reason)).toBeNull();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    await user.click(screen.getByRole('link', { name: 'Review request' }));
    expect(await screen.findByRole('button', { name: 'Allow access' })).toBeEnabled();
    expect(screen.getByText('This access needs a new decision.')).toBeInTheDocument();
    expect(screen.queryByText(reason)).toBeNull();
    expect(approval).not.toHaveBeenCalled();
  });

  it('requires review of the current version when approval returns a stale definition', async () => {
    const user = userEvent.setup();
    setup({ initial: '/approve/request-1' });
    server.use(http.post('/api/access-requests/request-1/approve', async ({ request }) => {
      approval(await request.json());
      if (approval.mock.calls.length === 1) {
        shownDetail = { ...detail, definition: { ...detail.definition!, digest: 'new-digest', remoteUrl: 'https://example.test/updated' } };
        return HttpResponse.json({ code: 'definition_changed' }, { status: 409 });
      }
      shownDetail = { ...shownDetail, status: 'Approved' };
      return HttpResponse.json({});
    }));
    await user.click(await screen.findByRole('button', { name: 'Allow access' }));
    expect(await screen.findByText('The server changed while this request was open')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Allow access' })).toBeDisabled();
    expect(screen.getByText('https://example.test/mcp')).toBeInTheDocument();
    expect(screen.getByText(upgradeCopy)).toBeInTheDocument();
    expect(approval).toHaveBeenCalledExactlyOnceWith({ definitionDigest: 'visible-digest' });
    await user.click(screen.getByRole('button', { name: 'Show the current version' }));
    expect(screen.getByText('https://example.test/updated')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Allow access' }));
    await waitFor(() => expect(approval).toHaveBeenNthCalledWith(2, { definitionDigest: 'new-digest' }));
    expect(await screen.findByText('Request was approved')).toBeInTheDocument();
  });

  it('shows the terminal outcome for a canceled request', async () => {
    shownDetail = { ...detail, status: 'Canceled' };
    setup({ initial: '/approve/request-1' });
    expect(await screen.findByText('Request was canceled')).toBeInTheDocument();
    expect(screen.queryByText(upgradeCopy)).toBeNull();
    expect(screen.queryByRole('button', { name: 'Allow access' })).toBeNull();
  });
});
