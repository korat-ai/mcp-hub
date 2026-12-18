import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { SharedServicesDto, SharedServiceWork } from '@/types/api';
import { server } from '../setup';

const owner = 'aa000000-1111-4111-a111-111111111111';
const reviewer = 'bb000000-1111-4111-b111-111111111111';
const recipient = 'cc000000-1111-4111-c111-111111111111';
const reviewerAssignmentId = 'bb000001-1111-4111-b111-111111111111';
const recipientAssignmentId = 'cc000001-1111-4111-c111-111111111111';
const bindingId = 'dd000000-1111-4111-d111-111111111111';
const sourceRevision = 'ee000000-1111-4111-e111-111111111111';
const secondSourceRevision = 'ee000001-1111-4111-e111-111111111111';
const profileRevision = 'ee000002-1111-4111-e111-111111111111';
const updatedProfileRevision = 'ee000003-1111-4111-e111-111111111111';
const serviceId = 'ff000000-1111-4111-f111-111111111111';
const path = '/api/organization-sharing/services';
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

const summary = {
  id: serviceId, spaceName: 'Release team', name: 'Release rollback runbook', mode: 'anonymousHttp',
} as const;

function work(overrides: Partial<SharedServiceWork> = {}): SharedServiceWork {
  return {
    ...summary, bindingId, sourceRevision, status: 'assigned',
    publisherId: owner, reviewerId: reviewer, recipientId: recipient,
    canSubmit: false, canDecide: false, canWithdraw: false,
    ...overrides,
  };
}

function overview(accountId: string, overrides: Partial<SharedServicesDto> = {}): SharedServicesDto {
  return { accountId, managed: [], work: [], catalog: [], ...overrides };
}

function renderServices(account: () => string = () => owner, initialEntry = '/app/account/services', client = new QueryClient({
  defaultOptions: { queries: { retry: false } },
})) {
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: account(), displayName: 'Synthetic Account', primaryEmail: 'synthetic@example.test',
      providers: [], pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/api/organization-sharing', () => HttpResponse.json({
      accountId: account(), organizations: [], ownedSpaces: [], sent: [], received: [],
    })),
  );
  const router = createRouter({
    routeTree, basepath: '/app', history: createMemoryHistory({ initialEntries: [initialEntry] }),
  });
  render(
    <ThemeProvider>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  return { client, user: userEvent.setup() };
}

function enableCsrf() {
  document.cookie = '__Host-XSRF-TOKEN=synthetic-catalog-csrf; path=/; Secure';
}

async function recordCommand(request: Request, commands: unknown[]) {
  expect(request.credentials).toBe('same-origin');
  expect(request.headers.get('x-xsrf-token')).toBe('synthetic-catalog-csrf');
  expect(request.headers.get('content-type')).toContain('application/json');
  commands.push(await request.json());
}

afterEach(() => {
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure';
});

describe('Account → Team sharing → Services', () => {
  it('opens Services and assigns a pinned version to three explicitly chosen people', async () => {
    enableCsrf();
    const commands: unknown[] = [];
    const state = overview(owner, {
      managed: [{
        bindingId, spaceName: summary.spaceName,
        members: [
          { assignmentId: reviewerAssignmentId, accountId: reviewer, displayName: null },
          { assignmentId: recipientAssignmentId, accountId: recipient, displayName: 'Taylor Example' },
        ],
        sources: [{ serverId: 'synthetic/server', sourceRevision, profileRevision: null, name: summary.name, mode: summary.mode }],
      }],
    });
    server.use(
      http.get(path, ({ request }) => {
        expect(request.cache).toBe('no-store');
        return HttpResponse.json(state);
      }),
      http.post(`${path}/assign`, async ({ request }) => {
        await recordCommand(request, commands);
        state.work = [work({ canSubmit: true, canWithdraw: true })];
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { user } = renderServices(() => owner, '/app/account/sharing');
    await user.click(await screen.findByRole('link', { name: 'Services' }));
    expect(await screen.findByText('No approved services have been shared with you.')).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Assign roles' }));
    const assign = screen.getByRole('button', { name: 'Assign roles' });
    const publisherSelect = screen.getByLabelText('Publisher');
    const reviewerSelect = screen.getByLabelText('Reviewer');
    const recipientSelect = screen.getByLabelText('Recipient');
    expect(publisherSelect).toHaveValue('');
    expect(reviewerSelect).toHaveValue('');
    expect(recipientSelect).toHaveValue('');
    expect(assign).toBeDisabled();
    await user.selectOptions(screen.getByLabelText('Service'), within(screen.getByLabelText('Service')).getByRole('option', {
      name: `${summary.name} · Anonymous HTTP`,
    }));
    await user.selectOptions(publisherSelect, within(publisherSelect).getByRole('option', { name: 'You (Space owner)' }));
    await user.selectOptions(reviewerSelect, reviewerAssignmentId);
    expect(within(recipientSelect).getByRole('option', { name: reviewer })).toBeDisabled();
    const namedRecipient = within(recipientSelect).getByRole('option', { name: `Taylor Example · ${recipient}` });
    await user.selectOptions(recipientSelect, namedRecipient);
    expect(recipientSelect).toHaveAccessibleDescription(`Account ID ${recipient}`);
    await user.click(assign);
    const confirmTitle = `Assign roles for ${summary.name}?`;
    expect(await screen.findByRole('dialog', { name: confirmTitle })).toBeVisible();
    await user.keyboard('{Escape}');
    expect(commands).toHaveLength(0);
    expect(assign).toHaveFocus();

    await user.click(assign);
    const dialog = await screen.findByRole('dialog', { name: confirmTitle });
    await user.click(within(dialog).getByRole('button', { name: 'Assign roles' }));
    expect(await screen.findByText('Roles assigned')).toBeVisible();
    expect(screen.getByRole('button', { name: 'Submit for review' })).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    expect(commands).toEqual([{
      accountId: owner, operationId: expect.stringMatching(uuid), bindingId,
      serverId: 'synthetic/server', sourceRevision, publisherAssignmentId: null,
      reviewerAssignmentId, recipientAssignmentId,
    }]);
  });

  it('shows available workflow actions to their assigned roles and refreshes the recipient catalog after withdrawal', async () => {
    enableCsrf();
    const commands: unknown[] = [];
    let account = owner;
    let state: SharedServiceWork['status'] | undefined = 'assigned';
    server.use(
      http.get(path, () => {
        if (account === reviewer) {
          return HttpResponse.json(overview(account, { work: state === 'pending' ? [work({ status: state, canDecide: true })] : [] }));
        }
        if (account === recipient) {
          return HttpResponse.json(overview(account, { catalog: state === 'approved' ? [summary] : [] }));
        }
        return HttpResponse.json(overview(account, {
          work: state ? [work({ status: state, canSubmit: state === 'assigned', canWithdraw: true })] : [],
        }));
      }),
      ...(['submit', 'approve', 'withdraw'] as const).map((action) => http.post(`${path}/${serviceId}/${action}`, async ({ request }) => {
        await recordCommand(request, commands);
        state = { submit: 'pending', approve: 'approved', withdraw: undefined }[action] as typeof state;
        return new HttpResponse(null, { status: 204 });
      })),
    );
    const { client, user } = renderServices(() => account);
    async function changeAccount(next: string) {
      account = next;
      await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
    }
    async function confirm(label: string) {
      const trigger = label === 'Withdraw' ? `Withdraw ${summary.name}. Publication ID ${serviceId}` : label;
      await user.click(await screen.findByRole('button', { name: trigger }));
      const dialog = within(await screen.findByRole('dialog'));
      expect(dialog.getByText('Source version')).toBeVisible();
      expect(dialog.getByText(sourceRevision)).toBeVisible();
      await user.click(dialog.getByRole('button', { name: label }));
    }

    expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
    await confirm('Submit for review');
    expect(await screen.findByText('Pending review')).toBeVisible();

    await changeAccount(recipient);
    expect(await screen.findByText('You have no services to publish, review or manage.')).toBeVisible();
    expect(screen.queryByText(summary.name)).toBeNull();

    await changeAccount(reviewer);
    expect(await screen.findByRole('button', { name: 'Reject' })).toBeVisible();
    expect(screen.queryByRole('button', { name: /^Withdraw/ })).toBeNull();
    await confirm('Approve');
    expect(await screen.findByText('Service approved for the recipient’s catalog.')).toBeVisible();

    await changeAccount(recipient);
    expect(await screen.findByRole('heading', { name: summary.name })).toBeVisible();
    const catalog = within(screen.getByRole('region', { name: 'Your catalog' }));
    expect(catalog.getByRole('heading', { name: summary.name })).toBeVisible();
    expect(catalog.queryByRole('button')).toBeNull();
    expect(catalog.queryByRole('link')).toBeNull();
    expect(catalog.queryByText(reviewer)).toBeNull();
    expect(catalog.queryByText(sourceRevision)).toBeNull();
    expect(catalog.queryByText('Profile version')).toBeNull();

    await changeAccount(owner);
    await confirm('Withdraw');
    expect(await screen.findByText('Service withdrawn.')).toBeVisible();

    await changeAccount(recipient);
    await waitFor(() => expect(screen.getByText('No approved services have been shared with you.')).toBeVisible());
    expect(screen.queryByText(summary.name)).toBeNull();
    expect(commands).toEqual([owner, reviewer, owner].map((id) => ({ accountId: id, operationId: expect.stringMatching(uuid) })));
  });

  it('distinguishes same-name reviews and local re-attestations with the full versions', async () => {
    const otherServiceId = 'ff000001-1111-4111-f111-111111111111';
    const localReattestationId = 'ff000002-1111-4111-f111-111111111111';
    server.use(http.get(path, () => HttpResponse.json(overview(reviewer, {
      work: [
        work({ mode: 'localProfile', profileRevision, canDecide: true, status: 'pending',
          publisherName: 'Taylor Example', reviewerName: 'Taylor Example', recipientName: null }),
        work({ id: otherServiceId, sourceRevision: secondSourceRevision, canDecide: true, status: 'pending' }),
        work({ id: localReattestationId, mode: 'localProfile', profileRevision: updatedProfileRevision, canDecide: true, status: 'pending' }),
      ],
    }))));

    const { user } = renderServices(() => reviewer);
    const workflow = within(await screen.findByRole('region', { name: 'Review workflow' }));
    const cards = workflow.getAllByRole('listitem');
    expect(cards).toHaveLength(3);
    const first = within(cards[0]);
    expect(first.getByText('Taylor Example')).toBeVisible();
    expect(first.getByText('Taylor Example (you)')).toBeVisible();
    expect(first.getByText(owner)).toBeVisible();
    expect(first.getByText(reviewer)).toBeVisible();
    expect(first.getByText(recipient)).toBeVisible();
    expect(first.getByText(sourceRevision)).toBeVisible();
    expect(first.getByText(profileRevision)).toBeVisible();
    expect(within(cards[1]).getByText(secondSourceRevision)).toBeVisible();
    expect(within(cards[1]).queryByText('Profile version')).toBeNull();
    const reattested = within(cards[2]);
    expect(reattested.getByText(sourceRevision)).toBeVisible();
    expect(reattested.getByText(updatedProfileRevision)).toBeVisible();

    await user.click(reattested.getByRole('button', { name: 'Approve' }));
    const dialog = within(await screen.findByRole('dialog', { name: `Approve ${summary.name}?` }));
    expect(dialog.getByText(sourceRevision)).toBeVisible();
    expect(dialog.getByText(updatedProfileRevision)).toBeVisible();
    expect(dialog.queryByText(profileRevision)).toBeNull();
    expect(dialog.queryByText(secondSourceRevision)).toBeNull();
    expect(dialog.getByText(/does not verify the code or authorize tool use/)).toBeVisible();
    expect(dialog.getByText(recipient)).toBeVisible();
    expect(dialog.getByText(summary.spaceName + ' · Recipient')).toBeVisible();
  });

  it('requires a current local profile revision and posts it with the source and assigned roles', async () => {
    enableCsrf();
    const commands: unknown[] = [];
    const local = { serverId: 'synthetic/local', sourceRevision, name: 'Local rollback', mode: 'localProfile' } as const;
    const state = overview(owner, {
      managed: [{
        bindingId, spaceName: summary.spaceName,
        members: [{ assignmentId: reviewerAssignmentId, accountId: reviewer }, { assignmentId: recipientAssignmentId, accountId: recipient }],
        sources: [{ ...local, profileRevision }, { ...local, serverId: 'synthetic/unbound', name: 'Unbound profile' }],
      }],
    });
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/assign`, async ({ request }) => {
        await recordCommand(request, commands);
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { user } = renderServices();
    async function openForm() {
      await user.click(await screen.findByRole('button', { name: 'Assign roles' }));
      const select = screen.getByLabelText('Service');
      expect(within(select).queryByRole('option', { name: /Unbound profile/ })).toBeNull();
      return select;
    }
    const optionName = `${local.name} · Local execution profile`;
    const oldSelect = await openForm();
    await user.selectOptions(oldSelect, within(oldSelect).getByRole('option', { name: optionName }));
    expect(screen.getByText(profileRevision)).toBeVisible();

    state.managed[0].sources[0].profileRevision = updatedProfileRevision;
    await user.click(screen.getByRole('button', { name: 'Refresh services' }));
    const newSelect = await openForm();
    expect(newSelect).toHaveValue('');
    await user.selectOptions(newSelect, within(newSelect).getByRole('option', { name: optionName }));
    expect(screen.queryByText(profileRevision)).toBeNull();
    expect(screen.getByText(updatedProfileRevision)).toBeVisible();
    await user.selectOptions(screen.getByLabelText('Publisher'), 'owner');
    await user.selectOptions(screen.getByLabelText('Reviewer'), reviewerAssignmentId);
    await user.selectOptions(screen.getByLabelText('Recipient'), recipientAssignmentId);
    await user.click(screen.getByRole('button', { name: 'Assign roles' }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText(updatedProfileRevision)).toBeVisible();
    await user.click(dialog.getByRole('button', { name: 'Assign roles' }));
    expect(await screen.findByText('Service roles assigned.')).toBeVisible();
    expect(commands).toEqual([{
      accountId: owner, operationId: expect.stringMatching(uuid), bindingId, serverId: local.serverId,
      sourceRevision, profileRevision: updatedProfileRevision, publisherAssignmentId: null,
      reviewerAssignmentId, recipientAssignmentId,
    }]);
  });

  it('uses the original operation ID for ambiguous writes and refreshes after a conflict', async () => {
    enableCsrf();
    const commands: unknown[] = [];
    const state = overview(reviewer, { work: [work({ status: 'pending', canDecide: true })] });
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/${serviceId}/reject`, async ({ request }) => {
        await recordCommand(request, commands);
        if (commands.length === 1) return new HttpResponse(null, { status: 503 });
        if (commands.length === 2) return HttpResponse.json({ unexpected: 'Successful-looking result' });
        state.work = [];
        return new HttpResponse(null, { status: 409 });
      }),
    );
    const { user } = renderServices(() => reviewer);
    await user.click(await screen.findByRole('button', { name: 'Reject' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Reject' }));
    expect(await screen.findByText('Could not confirm the result. Retry action to check or complete the original request.')).toBeVisible();
    expect(screen.getByRole('button', { name: 'Approve' })).toBeDisabled();
    const retry = screen.getByRole('button', { name: 'Retry action' });
    await user.click(retry);
    await waitFor(() => expect(commands).toHaveLength(2));
    await waitFor(() => expect(retry).toBeEnabled());
    expect(screen.queryByText('Service rejected.')).toBeNull();
    await user.click(retry);
    expect(await screen.findByText('You have no services to publish, review or manage.')).toBeVisible();
    expect(screen.getByRole('alert')).toHaveTextContent('This service or its roles have changed');
    expect(commands).toHaveLength(3);
    expect(commands[0]).toEqual({ accountId: reviewer, operationId: expect.stringMatching(uuid) });
    expect(commands[1]).toEqual(commands[0]);
    expect(commands[2]).toEqual(commands[0]);
  });

  it('hides the previous catalog during a manual refresh', async () => {
    let refreshRequested = false;
    let finishRefresh!: () => void;
    const pending = new Promise<void>((resolve) => { finishRefresh = resolve; });
    let requests = 0;
    server.use(http.get(path, async () => {
      if (++requests === 1) return HttpResponse.json(overview(recipient, { catalog: [summary] }));
      refreshRequested = true;
      await pending;
      return HttpResponse.json(overview(recipient));
    }));
    const { user } = renderServices(() => recipient);
    expect(await screen.findByRole('heading', { name: summary.name })).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Refresh services' }));
    try {
      await waitFor(() => expect(refreshRequested).toBe(true));
      expect(screen.queryByText(summary.name)).toBeNull();
    } finally {
      finishRefresh();
    }
    expect(await screen.findByText('No approved services have been shared with you.')).toBeVisible();
  });

  it('hides cached summary until refresh and rejects a response for a different account', async () => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['organization-sharing-services', owner], overview(owner, { catalog: [summary] }));
    let requested = false;
    let respond!: () => void;
    const pending = new Promise<void>((resolve) => { respond = resolve; });
    server.use(http.get(path, async () => {
      requested = true;
      await pending;
      return HttpResponse.json(overview(recipient, { catalog: [{ ...summary, name: 'Another account’s service' }] }));
    }));
    renderServices(() => owner, '/app/account/services', client);
    try {
      await waitFor(() => expect(requested).toBe(true));
      expect(screen.queryByText(summary.name)).toBeNull();
    } finally {
      respond();
    }
    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toHaveAttribute('href', '/signin/korat?returnUrl=%2Fapp%2Faccount%2Fservices');
    expect(screen.queryByText('Another account’s service')).toBeNull();
    expect(screen.queryByText(summary.name)).toBeNull();
  });

  it('requires fresh SSO and clears the old account view when a command returns 403', async () => {
    enableCsrf();
    server.use(
      http.get(path, () => HttpResponse.json(overview(owner, { work: [work({ canSubmit: true })] }))),
      http.post(`${path}/${serviceId}/submit`, () => new HttpResponse('Private error detail', { status: 403 })),
    );
    const { user } = renderServices();
    await user.click(await screen.findByRole('button', { name: 'Submit for review' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Submit for review' }));
    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
    expect(screen.queryByText(summary.name)).toBeNull();
    expect(screen.queryByText('Private error detail')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
  });
});
