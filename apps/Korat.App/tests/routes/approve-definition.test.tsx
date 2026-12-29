import { act, screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import type { AccessRequestSummaryDto, ServerDefinitionDto } from '@/types/api';
import { renderApp, space } from '../render-app';
import { server } from '../setup';

const REVIEWED: ServerDefinitionDto = {
  digest: 'digest-reviewed', transport: 'http_cloud', remoteUrl: 'https://notes.example.test/mcp',
};
const REPLACED: ServerDefinitionDto = {
  digest: 'digest-replaced', transport: 'http_cloud', remoteUrl: 'https://other.example.test/mcp',
};
const requestedAt = new Date().toISOString();
const summary: AccessRequestSummaryDto = {
  id: { value: 'r1' }, consumerId: { value: 'planner' }, consumerDisplayName: 'Planner',
  mcpServerId: { value: 'notes' }, mcpServerDisplayName: 'Synthetic notes', publisherNodeName: null,
  status: 'Pending', requestedAt,
};

/** What the server holds now. `undefined` is an older server that does not send a definition. */
let definition: ServerDefinitionDto | undefined;
let approvals: { digest: string | null; granted: boolean }[];
let listReadable: boolean;

beforeEach(() => {
  act(() => setLanguage('en'));
  definition = REVIEWED;
  approvals = [];
  listReadable = true;
  const granted = () => approvals.some((attempt) => attempt.granted);
  server.use(
    http.get('/api/space', () => HttpResponse.json(space({ pendingAccessRequests: granted() ? [] : [summary] }))),
    http.get('/api/access-requests', () => listReadable
      ? HttpResponse.json(granted() ? [] : [{ ...summary, definition }])
      : new HttpResponse(null, { status: 503 })),
    http.get('/api/access-requests/r1', () => HttpResponse.json({
      id: 'r1', status: granted() ? 'Approved' : 'Pending', agentClientId: 'planner', agentNodeId: 'node-1',
      agentNodeName: 'Planner', mcpServerId: 'notes', mcpServerName: 'Synthetic notes', publisherNodeId: null,
      publisherNodeName: null, requestedAt, definition: granted() ? null : definition,
    })),
    http.post('/api/access-requests/r1/approve', async ({ request }) => {
      const body = await request.text();
      const digest = body ? (JSON.parse(body) as { definitionDigest: string }).definitionDigest : null;
      const allowed = digest === null || digest === definition?.digest;
      approvals.push({ digest, granted: allowed });
      return allowed
        ? HttpResponse.json({ id: 'g1', status: 'Active' })
        : HttpResponse.json({ code: 'definition_changed', detail: 'The server definition changed.' },
          { status: 409, headers: { 'Content-Type': 'application/problem+json' } });
    }),
  );
});
afterEach(() => act(() => setLanguage('auto')));

type App = ReturnType<typeof renderApp>;
const poll = ({ client }: App) => act(async () => {
  await client.refetchQueries({ queryKey: queryKeys.accessRequests.all });
});

describe.each([
  { screenName: 'the request page', path: '/app/approve/r1', allow: 'Allow access', done: 'Request was approved' },
  { screenName: 'the Overview', path: '/app/', allow: 'Approve', done: 'No pending access requests' },
])('approving on $screenName', ({ path, allow, done }) => {
  async function open() {
    const app = renderApp(path);
    const button = () => screen.getByRole('button', { name: allow });
    await screen.findByRole('button', { name: allow });
    await waitFor(() => expect(button()).toBeEnabled());
    return { ...app, button };
  }

  it('shows where an HTTP server is reached and names that version in the approval', async () => {
    const { user, button } = await open();
    expect(screen.getByText(REVIEWED.remoteUrl!)).toBeVisible();
    await user.click(button());
    expect(await screen.findByText(done)).toBeVisible();
    expect(approvals).toEqual([{ digest: 'digest-reviewed', granted: true }]);
  });

  it('asks for a new decision when a poll brings another version', async () => {
    const app = await open();
    definition = REPLACED;
    await poll(app);

    const notice = within(await screen.findByRole('alert'));
    expect(notice.getByText('The server changed while this request was open')).toBeVisible();
    expect(app.button()).toBeDisabled();
    expect(screen.getByText(REVIEWED.remoteUrl!)).toBeVisible();
    expect(screen.queryByText(REPLACED.remoteUrl!)).toBeNull();
    expect(approvals).toEqual([]);

    await app.user.click(notice.getByRole('button', { name: 'Show the current version' }));
    expect(screen.queryByRole('alert')).toBeNull();
    expect(screen.getByText(REPLACED.remoteUrl!)).toBeVisible();
    expect(screen.queryByText(REVIEWED.remoteUrl!)).toBeNull();
    await app.user.click(app.button());
    expect(await screen.findByText(done)).toBeVisible();
    expect(approvals).toEqual([{ digest: 'digest-replaced', granted: true }]);
  });

  it('says that nothing was granted when the server changed before the approval arrived', async () => {
    const app = await open();
    definition = REPLACED;
    await app.user.click(app.button());

    const notice = within(await screen.findByRole('alert'));
    expect(notice.getByText(/Access was not granted/)).toBeVisible();
    expect(app.button()).toBeDisabled();
    expect(screen.queryByText(/approval failed/)).toBeNull();
    await app.user.click(notice.getByRole('button', { name: 'Show the current version' }));
    expect(screen.getByText(REPLACED.remoteUrl!)).toBeVisible();
    await app.user.click(app.button());
    expect(await screen.findByText(done)).toBeVisible();
    expect(approvals).toEqual([
      { digest: 'digest-reviewed', granted: false },
      { digest: 'digest-replaced', granted: true },
    ]);
  });

  it('approves without a version against a server that does not send one', async () => {
    definition = undefined;
    const { user, button } = await open();
    await user.click(button());
    expect(await screen.findByText(done)).toBeVisible();
    expect(approvals).toEqual([{ digest: null, granted: true }]);
  });
});

it('says that access was not granted when the current version needs a comparison', async () => {
  const app = renderApp('/app/');
  await waitFor(() => expect(screen.getByRole('button', { name: 'Approve' })).toBeEnabled());
  definition = REPLACED;
  server.use(http.get('/api/space', () => HttpResponse.json(space({
    pendingAccessRequests: [{ ...summary, hasDefinitionChange: true }],
  }))));
  await app.user.click(screen.getByRole('button', { name: 'Approve' }));
  expect(await screen.findByRole('link', { name: 'Compare commands' })).toHaveAttribute('href', '/app/approve/r1');
  expect(screen.getByRole('alert')).toHaveTextContent(/Access was not granted/);
  expect(approvals).toEqual([{ digest: 'digest-reviewed', granted: false }]);
});

it('does not approve from the Overview while the server version cannot be read', async () => {
  listReadable = false;
  const app = renderApp('/app/');
  expect(await screen.findByText('Could not load request')).toBeVisible();
  expect(screen.getByRole('button', { name: 'Approve' })).toBeDisabled();
  expect(screen.getByRole('button', { name: 'Deny' })).toBeEnabled();

  listReadable = true;
  await poll(app);
  await waitFor(() => expect(screen.getByRole('button', { name: 'Approve' })).toBeEnabled());
  expect(screen.queryByText('Could not load request')).toBeNull();
});

it.each([
  ['ru', 'Сервер изменился, пока заявка была открыта', 'Показать текущую версию'],
  ['es', 'El servidor cambió mientras la solicitud estaba abierta', 'Mostrar la versión actual'],
] as const)('explains the change in %s', async (locale, title, action) => {
  act(() => setLanguage(locale));
  const app = renderApp('/app/approve/r1');
  await screen.findByText(REVIEWED.remoteUrl!);
  definition = REPLACED;
  await poll(app);
  const notice = within(await screen.findByRole('alert'));
  expect(notice.getByText(title)).toBeVisible();
  expect(notice.getByRole('button', { name: action })).toBeVisible();
});
