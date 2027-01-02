import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { api } from '@/lib/api';
import { queryKeys } from '@/lib/queryKeys';
import { setLanguage } from '@/i18n';
import { routeTree } from '@/routeTree.gen';
import type { SharedServicesDto, SharedServiceWork } from '@/types/api';
import { server } from '../setup';

const owner = 'aa000000-1111-4111-a111-111111111111';
const delegatedPublisher = 'aa000001-1111-4111-a111-111111111111';
const alternateOwner = 'aa000002-1111-4111-a111-111111111111';
const reviewer = 'bb000000-1111-4111-b111-111111111111';
const recipient = 'cc000000-1111-4111-c111-111111111111';
const reviewerAssignmentId = 'bb000001-1111-4111-b111-111111111111';
const recipientAssignmentId = 'cc000001-1111-4111-c111-111111111111';
const bindingId = 'dd000000-1111-4111-d111-111111111111';
const otherBindingId = 'dd000001-1111-4111-d111-111111111111';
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
  const { unmount } = render(
    <ThemeProvider>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  return { client, unmount, user: userEvent.setup() };
}

function assignName(id: string) {
  return `Assign roles Space binding ID: ${id}`;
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
  act(() => setLanguage('auto'));
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure';
});

describe('Account → Team sharing → Services', () => {
  it('shows the approved server for both recipients only on the matching owner cards', async () => {
    const source = { serverId: 'synthetic/reviewed', sourceRevision, name: summary.name, mode: summary.mode };
    const colleague = 'cc000002-1111-4111-c111-111111111111';
    const members = [
      { assignmentId: reviewerAssignmentId, accountId: reviewer },
      { assignmentId: recipientAssignmentId, accountId: recipient },
      { assignmentId: 'cc000003-1111-4111-c111-111111111111', accountId: colleague },
    ];
    const space = { bindingId, spaceName: summary.spaceName, members, sources: [source] };
    const first = work({ status: 'approved', canWithdraw: true });
    const second = { ...first, id: 'ff000002-1111-4111-f111-111111111111', recipientId: colleague };
    const state = overview(owner, {
      managed: [
        { ...space, bindingId: otherBindingId, sources: [{ ...source, serverId: 'synthetic/other-space' }] },
        { ...space, sources: [{ ...source, serverId: 'synthetic/other-version', sourceRevision: secondSourceRevision }, source] },
      ],
      work: [first, second],
    });
    server.use(http.get(path, () => HttpResponse.json(state)));
    const { user } = renderServices();
    for (const row of [first, second]) {
      const card = within((await screen.findByText(row.id)).closest<HTMLElement>('[data-slot="card"]')!);
      expect(card.getByText(row.recipientId)).toBeVisible();
      expect(card.getByText('Server ID').nextElementSibling).toHaveTextContent(source.serverId);
    }
    expect(screen.queryByText(/synthetic\/other/)).toBeNull();
    await user.click(screen.getByRole('button', { name: `Withdraw ${summary.name}. Publication ID ${first.id}` }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText(first.id)).toBeVisible();
    expect(dialog.queryByText(source.serverId)).toBeNull();
  });

  it('hides the approved server while refreshing and when only the reviewer role remains', async () => {
    const source = { serverId: 'synthetic/reviewed', sourceRevision, name: summary.name, mode: summary.mode };
    const state = overview(owner, {
      managed: [{ bindingId, spaceName: summary.spaceName, members: [], sources: [source] }],
      work: [work({ status: 'approved', canWithdraw: true })],
    });
    let account = owner;
    let hold = false;
    let release!: () => void;
    const pending = new Promise<void>(resolve => { release = resolve; });
    server.use(http.get(path, async () => {
      if (hold) await pending;
      return HttpResponse.json(account === owner ? state : overview(reviewer, {
        work: [work({ status: 'approved', canWithdraw: true, name: 'Reviewed service' })],
      }));
    }));
    const { client, user } = renderServices(() => account);
    expect(await screen.findByText(source.serverId)).toBeVisible();
    hold = true;
    try {
      await user.click(screen.getByRole('button', { name: 'Refresh services' }));
      await waitFor(() => expect(screen.queryByText(source.serverId)).toBeNull());
    } finally {
      release();
    }
    expect(await screen.findByText(source.serverId)).toBeVisible();
    let finishAccountRead!: () => void;
    const accountRead = new Promise<void>(resolve => { finishAccountRead = resolve; });
    server.use(http.get('/api/auth/me', async () => {
      await accountRead;
      return HttpResponse.json({
        userId: reviewer, displayName: 'Reviewer', primaryEmail: 'reviewer@example.test',
        providers: [], pendingEmailChange: null,
      });
    }));
    const refresh = client.invalidateQueries({ queryKey: queryKeys.auth.me() });
    try {
      await waitFor(() => expect(screen.queryByText(source.serverId)).toBeNull());
    } finally {
      account = reviewer;
      finishAccountRead();
      await act(async () => { await refresh; });
    }
    expect(await screen.findByText('Reviewed service')).toBeVisible();
    expect(screen.getByText(serviceId)).toBeVisible();
    expect(screen.queryByText('Server ID')).toBeNull();
    expect(screen.queryByText(source.serverId)).toBeNull();
  });

  it('hides the approved server on work cards during a withdrawal and its unresolved retry', async () => {
    enableCsrf();
    const source = { serverId: 'synthetic/reviewed', sourceRevision, name: summary.name, mode: summary.mode };
    const first = work({ status: 'approved', canWithdraw: true });
    const second = { ...first, id: 'ff000002-1111-4111-f111-111111111111', recipientId: 'cc000002-1111-4111-c111-111111111111' };
    const state = overview(owner, {
      managed: [{ bindingId, spaceName: summary.spaceName, members: [], sources: [source] }],
      work: [first, second],
    });
    let release!: () => void;
    const withdrawal = new Promise<void>(resolve => { release = resolve; });
    const commands: unknown[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/${first.id}/withdraw`, async ({ request }) => {
        await recordCommand(request, commands);
        if (commands.length === 1) {
          await withdrawal;
          return new HttpResponse(null, { status: 503 });
        }
        state.work = [second];
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { user } = renderServices();
    const workflow = () => within(screen.getByRole('region', { name: 'Review workflow' }));
    const expectBothHidden = () => {
      const cards = workflow();
      expect(cards.getByText(first.id)).toBeVisible();
      expect(cards.getByText(second.id)).toBeVisible();
      expect(cards.queryAllByText(source.serverId)).toHaveLength(0);
      expect(cards.queryAllByText('Server ID')).toHaveLength(0);
    };
    await screen.findByText(second.id);
    expect(workflow().getAllByText(source.serverId)).toHaveLength(2);
    await user.click(screen.getByRole('button', { name: `Withdraw ${summary.name}. Publication ID ${first.id}` }));
    try {
      await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Withdraw' }));
      expect(await screen.findByText('Updating services…')).toBeVisible();
      expectBothHidden();
    } finally {
      release();
      await screen.findByRole('button', { name: 'Retry action' });
    }

    const retry = screen.getByRole('button', { name: 'Retry action' });
    expectBothHidden();
    await user.click(retry);
    await waitFor(() => {
      const cards = workflow();
      expect(cards.queryByText(first.id)).toBeNull();
      expect(cards.getByText(second.id)).toBeVisible();
      expect(cards.getByText(source.serverId)).toBeVisible();
    });
    expect(commands).toHaveLength(2);
    expect(commands[1]).toEqual(commands[0]);
  });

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

  it('displays binding identifiers and assigns roles only in the selected same-named managed Space', async () => {
    setLanguage('en');
    enableCsrf();
    const commands: unknown[] = [];
    const otherReviewerAssignmentId = 'bb000002-1111-4111-b111-111111111111';
    const otherRecipientAssignmentId = 'cc000002-1111-4111-c111-111111111111';
    const state = overview(owner, {
      managed: [{
        bindingId, spaceName: summary.spaceName,
        members: [
          { assignmentId: reviewerAssignmentId, accountId: reviewer },
          { assignmentId: recipientAssignmentId, accountId: recipient },
        ],
        sources: [{ serverId: 'synthetic/first', sourceRevision, name: 'Runbooks', mode: summary.mode }],
      }, {
        bindingId: otherBindingId, spaceName: summary.spaceName,
        members: [
          { assignmentId: otherReviewerAssignmentId, accountId: reviewer },
          { assignmentId: otherRecipientAssignmentId, accountId: recipient },
        ],
        sources: [{ serverId: 'synthetic/second', sourceRevision: secondSourceRevision, name: 'Runbooks', mode: summary.mode }],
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
    for (const id of [bindingId, otherBindingId]) {
      const identifier = await screen.findByText(id, { exact: true });
      const card = identifier.closest<HTMLElement>('[data-slot="card"]')!;
      expect(identifier).toBeVisible();
      expect(card).toHaveTextContent(`Space binding ID: ${id}`);
      expect(within(card).getByRole('button', { name: assignName(id) })).toBeEnabled();
    }
    await user.click(screen.getByRole('button', { name: assignName(otherBindingId) }));
    await user.selectOptions(screen.getByLabelText('Service'), screen.getByRole('option', { name: 'Runbooks · Anonymous HTTP' }));
    const form = within(screen.getByRole('form', { name: `Space binding ID: ${otherBindingId}` }));
    expect(form.getByText(otherBindingId)).toBeVisible();
    expect(form.getByText(secondSourceRevision)).toBeVisible();
    expect(form.queryByText(bindingId)).toBeNull();
    await user.selectOptions(screen.getByLabelText('Publisher'), 'owner');
    await user.selectOptions(screen.getByLabelText('Reviewer'), otherReviewerAssignmentId);
    await user.selectOptions(screen.getByLabelText('Recipient'), otherRecipientAssignmentId);

    const assign = screen.getByRole('button', { name: assignName(otherBindingId) });
    await user.click(assign);
    const dialog = await screen.findByRole('dialog', { name: 'Assign roles for Runbooks?' });
    expect(within(dialog).getByText(otherBindingId, { exact: true })).toBeVisible();
    expect(within(dialog).getByText(secondSourceRevision, { exact: true })).toBeVisible();
    await user.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(commands).toEqual([]);

    await user.click(assign);
    const decision = within(await screen.findByRole('dialog', { name: 'Assign roles for Runbooks?' }));
    await user.click(decision.getByRole('button', { name: 'Assign roles' }));
    expect(await screen.findByText('Service roles assigned.')).toBeVisible();
    expect(commands).toEqual([{
      accountId: owner, operationId: expect.stringMatching(uuid), bindingId: otherBindingId,
      serverId: 'synthetic/second', sourceRevision: secondSourceRevision, publisherAssignmentId: null,
      reviewerAssignmentId: otherReviewerAssignmentId, recipientAssignmentId: otherRecipientAssignmentId,
    }]);
  });

  it.each(['recipient assignment', 'source revision'])('discards an ambiguous assignment retry when only the %s changes', async change => {
    enableCsrf();
    const commands: unknown[] = [];
    const state = overview(owner, {
      managed: [{
        bindingId, spaceName: summary.spaceName,
        members: [
          { assignmentId: reviewerAssignmentId, accountId: reviewer },
          { assignmentId: recipientAssignmentId, accountId: recipient, displayName: 'Taylor Example' },
        ],
        sources: [{ serverId: 'synthetic/server', sourceRevision, name: summary.name, mode: summary.mode }],
      }],
    });
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/assign`, async ({ request }) => {
        await recordCommand(request, commands);
        return new HttpResponse(null, { status: 503 });
      }),
    );

    const { user } = renderServices();
    await user.click(await screen.findByRole('button', { name: 'Assign roles' }));
    await user.selectOptions(screen.getByLabelText('Service'), screen.getByRole('option', { name: `${summary.name} · Anonymous HTTP` }));
    await user.selectOptions(screen.getByLabelText('Publisher'), 'owner');
    await user.selectOptions(screen.getByLabelText('Reviewer'), reviewerAssignmentId);
    await user.selectOptions(screen.getByLabelText('Recipient'), recipientAssignmentId);
    await user.click(screen.getByRole('button', { name: 'Assign roles' }));
    const dialog = within(await screen.findByRole('dialog', { name: `Assign roles for ${summary.name}?` }));
    await user.click(dialog.getByRole('button', { name: 'Assign roles' }));
    const retry = await screen.findByRole('button', { name: 'Retry action' });
    expect(retry).toBeEnabled();
    const target = within(retry.parentElement!);
    expect(target.getByText('Taylor Example')).toBeVisible();
    expect(target.getByText(sourceRevision)).toBeVisible();

    if (change === 'recipient assignment') {
      state.managed[0].members[1].assignmentId = 'cc000002-1111-4111-c111-111111111111';
    } else {
      state.managed[0].sources[0].sourceRevision = secondSourceRevision;
    }
    await user.click(screen.getByRole('button', { name: 'Refresh services' }));
    expect(await screen.findByText(/the original target is unavailable/)).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
    expect(screen.queryByRole('heading', { name: /Original request/ })).toBeNull();
    expect(commands).toEqual([{
      accountId: owner, operationId: expect.stringMatching(uuid), bindingId, serverId: 'synthetic/server',
      sourceRevision, publisherAssignmentId: null, reviewerAssignmentId, recipientAssignmentId,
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
      for (const detail of [serviceId, bindingId, 'Source version', sourceRevision, owner, reviewer, recipient, 'Anonymous HTTP']) {
        expect(dialog.getByText(detail)).toBeVisible();
      }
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
    expect(dialog.getByText(summary.spaceName)).toBeVisible();
    expect(dialog.getByText(localReattestationId)).toBeVisible();
    expect(dialog.getByText(bindingId)).toBeVisible();
    expect(dialog.getByText(owner)).toBeVisible();
    expect(dialog.getByText(reviewer)).toBeVisible();
    expect(dialog.getByText('Local execution profile')).toBeVisible();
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
    expect(dialog.getByText(bindingId)).toBeVisible();
    expect(dialog.getByText(owner)).toBeVisible();
    expect(dialog.getByText(reviewer)).toBeVisible();
    expect(dialog.getByText(recipient)).toBeVisible();
    expect(dialog.queryByText(local.serverId)).toBeNull();
    await user.click(dialog.getByRole('button', { name: 'Assign roles' }));
    expect(await screen.findByText('Service roles assigned.')).toBeVisible();
    expect(commands).toEqual([{
      accountId: owner, operationId: expect.stringMatching(uuid), bindingId, serverId: local.serverId,
      sourceRevision, profileRevision: updatedProfileRevision, publisherAssignmentId: null,
      reviewerAssignmentId, recipientAssignmentId,
    }]);
  });

  it('distinguishes same-name local sources by both revisions without displaying server references', async () => {
    const local = { name: 'Same name', mode: 'localProfile', sourceRevision } as const;
    server.use(http.get(path, () => HttpResponse.json(overview(owner, {
      managed: [{ bindingId, spaceName: summary.spaceName,
        members: [{ assignmentId: reviewerAssignmentId, accountId: reviewer }, { assignmentId: recipientAssignmentId, accountId: recipient }],
        sources: [
          { ...local, serverId: 'synthetic/one', profileRevision },
          { ...local, serverId: 'synthetic/two', profileRevision: updatedProfileRevision },
        ],
      }],
    }))));
    const { user } = renderServices();
    await user.click(await screen.findByRole('button', { name: 'Assign roles' }));
    const select = screen.getByLabelText('Service');
    const label = `${local.name} · Local execution profile · ${sourceRevision}`;
    expect(within(select).getByRole('option', { name: `${label} · ${profileRevision}` })).toBeVisible();
    await user.selectOptions(select, within(select).getByRole('option', { name: `${label} · ${updatedProfileRevision}` }));
    await user.selectOptions(screen.getByLabelText('Publisher'), 'owner');
    await user.selectOptions(screen.getByLabelText('Reviewer'), reviewerAssignmentId);
    await user.selectOptions(screen.getByLabelText('Recipient'), recipientAssignmentId);
    await user.click(screen.getByRole('button', { name: 'Assign roles' }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText(updatedProfileRevision)).toBeVisible();
    expect(dialog.queryByText(profileRevision)).toBeNull();
    expect(dialog.queryByText('synthetic/two')).toBeNull();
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
    const dialog = within(await screen.findByRole('dialog'));
    for (const detail of [serviceId, bindingId, sourceRevision, owner, reviewer, recipient, 'Anonymous HTTP']) {
      expect(dialog.getByText(detail)).toBeVisible();
    }
    await user.click(dialog.getByRole('button', { name: 'Reject' }));
    expect(await screen.findByText('Could not confirm the result. Retry action to check or complete the original request.')).toBeVisible();
    expect(screen.getByRole('button', { name: 'Approve' })).toBeDisabled();
    const retryHeading = screen.getByRole('heading', { name: `Original request: Reject — ${summary.name}` });
    const retryArea = within(retryHeading.parentElement!);
    for (const detail of [serviceId, bindingId, sourceRevision, owner, reviewer, recipient, 'Anonymous HTTP']) {
      expect(retryArea.getByText(detail)).toBeVisible();
    }
    expect(commands).toHaveLength(1);
    await user.click(retryArea.getByRole('button', { name: 'Retry action' }));
    await waitFor(() => expect(commands).toHaveLength(2));
    expect(await screen.findByRole('button', { name: 'Retry action' })).toBeEnabled();
    expect(screen.queryByText('Service rejected.')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Retry action' }));
    expect(await screen.findByText('You have no services to publish, review or manage.')).toBeVisible();
    expect(screen.getByRole('alert')).toHaveTextContent('This service or its roles have changed');
    expect(commands).toHaveLength(3);
    expect(commands[0]).toEqual({ accountId: reviewer, operationId: expect.stringMatching(uuid) });
    expect(commands[1]).toEqual(commands[0]);
    expect(commands[2]).toEqual(commands[0]);
  });

  it('identifies stale, same-version publications and withdraws precisely the selected record', async () => {
    enableCsrf();
    const staleId = 'ff000004-1111-4111-f111-111111111111';
    const commands: unknown[] = [];
    const state = overview(owner, { work: [
      work({ status: 'stale', name: 'Unavailable service', canWithdraw: true, mode: 'localProfile', profileRevision }),
      work({ id: staleId, status: 'stale', name: 'Unavailable service', canWithdraw: true, mode: 'localProfile', profileRevision }),
    ] });
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/${staleId}/withdraw`, async ({ request }) => {
        await recordCommand(request, commands);
        state.work.pop();
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { user } = renderServices();
    const workflow = within(await screen.findByRole('region', { name: 'Review workflow' }));
    const cards = workflow.getAllByRole('listitem');
    expect(within(cards[0]).getByText(serviceId)).toBeVisible();
    const second = within(cards[1]);
    expect(second.getByText(staleId)).toBeVisible();
    expect(second.getByText(/Withdraw this assignment before requesting a new review/)).toBeVisible();
    await user.click(second.getByRole('button', { name: `Withdraw Unavailable service. Publication ID ${staleId}` }));
    const dialog = within(await screen.findByRole('dialog'));
    for (const detail of [staleId, bindingId, sourceRevision, profileRevision, owner, reviewer, recipient, 'Local execution profile']) {
      expect(dialog.getByText(detail)).toBeVisible();
    }
    expect(dialog.queryByText(serviceId)).toBeNull();
    await user.click(dialog.getByRole('button', { name: 'Withdraw' }));
    expect(await screen.findByText('Service withdrawn.')).toBeVisible();
    expect(commands).toHaveLength(1);
    expect(screen.queryByText(staleId)).toBeNull();
    expect(screen.getByText(serviceId)).toBeVisible();
  });

  it('rechecks a stale publication’s retained name and roles before retrying a withdrawal', async () => {
    enableCsrf();
    const commands: unknown[] = [];
    const stale = work({ status: 'stale', canWithdraw: true, retainedSourceName: 'Original runbook' });
    server.use(
      http.get(path, () => HttpResponse.json(overview(owner, { work: [stale] }))),
      http.post(`${path}/${serviceId}/withdraw`, async ({ request }) => {
        await recordCommand(request, commands);
        stale.retainedSourceName = null;
        return new HttpResponse(null, { status: 503 });
      }),
    );
    const { user } = renderServices();
    await user.click(await screen.findByRole('button', { name: `Withdraw Original runbook. Publication ID ${serviceId}` }));
    const dialog = within(await screen.findByRole('dialog', { name: 'Withdraw Original runbook?' }));
    await user.click(dialog.getByRole('button', { name: 'Withdraw' }));
    const retry = await screen.findByRole('heading', { name: 'Original request: Withdraw — Unavailable service' });
    for (const detail of [serviceId, bindingId, sourceRevision, owner, reviewer, recipient]) {
      expect(within(retry.parentElement!).getByText(detail)).toBeVisible();
    }
    expect(screen.queryByText(/Original runbook/)).toBeNull();
    expect(screen.queryByText(new RegExp(summary.name))).toBeNull();
    stale.recipientId = 'cc000099-1111-4111-c111-111111111111';
    await user.click(screen.getByRole('button', { name: 'Refresh services' }));
    expect(await screen.findByText(/the original target is unavailable/)).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
    expect(commands).toHaveLength(1);
  });

  it('conceals retry details during refetch and removes retry if that role disappears', async () => {
    enableCsrf();
    let refreshing = false;
    let resolveRefresh!: () => void;
    const pending = new Promise<void>((resolve) => { resolveRefresh = resolve; });
    const replacement = work({ id: 'ff000004-1111-4111-f111-111111111111', status: 'pending', canDecide: true, name: 'New service' });
    const old = work({ mode: 'localProfile', profileRevision, status: 'pending', canDecide: true, reviewChanges: ['source'], publisherName: 'Previous publisher' });
    let requestCount = 0;
    let postCount = 0;
    server.use(
      http.get(path, async () => {
        if (++requestCount <= 2) return HttpResponse.json(overview(reviewer, { work: [old] }));
        refreshing = true;
        await pending;
        return HttpResponse.json(overview(reviewer, { work: [replacement] }));
      }),
      http.post(`${path}/${serviceId}/approve`, () => {
        postCount++;
        return new HttpResponse(null, { status: 503 });
      }),
    );
    const { user } = renderServices(() => reviewer);
    await user.click(await screen.findByRole('button', { name: 'Approve' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Approve' }));
    expect(await screen.findByRole('button', { name: 'Retry action' })).toBeEnabled();
    await user.click(screen.getByRole('button', { name: 'Refresh services' }));
    try {
      await waitFor(() => expect(refreshing).toBe(true));
      expect(screen.queryByText(serviceId)).toBeNull();
      expect(screen.queryByText(profileRevision)).toBeNull();
      expect(screen.queryByText('Previous publisher')).toBeNull();
      expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
    } finally {
      resolveRefresh();
    }
    expect(await screen.findByText('The result is unconfirmed and the original target is unavailable. Check the current services before taking another action.')).toBeVisible();
    expect(screen.queryByText(serviceId)).toBeNull();
    expect(screen.queryByText('Previous publisher')).toBeNull();
    expect(screen.getByRole('button', { name: 'Approve' })).toBeEnabled();
    expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
    expect(postCount).toBe(1);
  });

  it('clears retry when the account changes even when the new account has other work', async () => {
    enableCsrf();
    let account = reviewer;
    const oldWork = { ...work({ status: 'pending', canDecide: true, mode: 'localProfile', profileRevision, publisherId: delegatedPublisher }),
      spaceOwner: { accountId: owner, displayName: 'Prior account owner' },
    };
    const otherWork = work({ id: 'ff000004-1111-4111-f111-111111111111', canSubmit: true, name: 'Other service' });
    server.use(
      http.get(path, () => HttpResponse.json(overview(account, { work: account === reviewer ? [oldWork] : [otherWork] }))),
      http.post(`${path}/${serviceId}/approve`, () => HttpResponse.error()),
    );
    const { client, user } = renderServices(() => account);
    await user.click(await screen.findByRole('button', { name: 'Approve' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Approve' }));
    expect(await screen.findByRole('button', { name: 'Retry action' })).toBeEnabled();
    expect(screen.getAllByText('Prior account owner')).toHaveLength(2);
    account = owner;
    await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
    expect(await screen.findByRole('heading', { name: 'Other service' })).toBeVisible();
    expect(screen.queryByText(serviceId)).toBeNull();
    expect(screen.queryByText(profileRevision)).toBeNull();
    expect(screen.queryByText('Prior account owner')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Submit for review' })).toBeEnabled();
  });

  it.each([
    { action: 'approve', label: 'Approve', status: 'approved', feedback: 'Service approved for the recipient’s catalog.' },
    { action: 'reject', label: 'Reject', status: 'rejected', feedback: 'Service rejected.' },
  ] as const)('reuses a completed $action receipt without retaining the owner after a lost response', async ({ action, label, status, feedback }) => {
    enableCsrf();
    const commands: unknown[] = [];
    let releaseReply!: () => void;
    const waitingForReply = new Promise<void>((resolve) => { releaseReply = resolve; });
    const spaceOwner = { accountId: owner, displayName: 'Original owner' };
    const state = overview(reviewer, { work: [
      { ...work({ status: 'pending', canDecide: true, publisherId: delegatedPublisher }), spaceOwner },
    ] });
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/${serviceId}/${action}`, async ({ request }) => {
        await recordCommand(request, commands);
        if (commands.length === 1) {
          state.work = [{ ...work({ status, publisherId: delegatedPublisher }), spaceOwner }];
          await waitingForReply;
          return new HttpResponse(null, { status: 503 });
        }
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { user } = renderServices(() => reviewer);
    await user.click(await screen.findByRole('button', { name: label }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText('Original owner')).toBeVisible();
    try {
      await user.click(dialog.getByRole('button', { name: label }));
      await waitFor(() => expect(commands).toHaveLength(1));
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(screen.queryByText('Original owner')).toBeNull();
    } finally {
      releaseReply();
    }
    const retry = await screen.findByRole('button', { name: 'Retry action' });
    expect(screen.queryByText('Original owner')).toBeNull();
    expect(screen.queryByText('Space owner')).toBeNull();
    expect(commands).toHaveLength(1);
    await user.click(retry);
    expect(await screen.findByText(feedback)).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
    expect(commands).toHaveLength(2);
    expect(commands[0]).toEqual({ accountId: reviewer, operationId: expect.stringMatching(uuid) });
    expect(commands[1]).toEqual(commands[0]);
  });

  it.each([
    { locale: 'en', label: 'Space owner', decision: 'Approve' },
    { locale: 'ru', label: 'Владелец пространства', decision: 'Одобрить' },
    { locale: 'es', label: 'Propietario del espacio', decision: 'Aprobar' },
  ] as const)('identifies only the owner of each actionable review in $locale', async ({ locale, label, decision }) => {
    setLanguage(locale);
    const namedOwner = { accountId: owner, displayName: 'Taylor Example' };
    const emptyOwner = { accountId: alternateOwner, displayName: '  ' };
    const delegated = { ...work({ status: 'pending', canDecide: true, publisherId: delegatedPublisher, publisherName: 'Taylor Example' }), spaceOwner: namedOwner };
    const selfPublished = {
      ...work({ status: 'pending', canDecide: true, name: 'Another runbook', spaceName: 'Another Space', bindingId: otherBindingId, publisherId: alternateOwner }),
      spaceOwner: emptyOwner,
    };
    const candidates = [
      delegated,
      selfPublished,
      { ...delegated, name: 'No authority', canDecide: false },
      { ...delegated, name: 'Stale runbook', status: 'stale' as const, retainedSourceName: 'Stale runbook' },
      { ...delegated, name: 'Other reviewer', reviewerId: recipient },
      { ...delegated, name: 'Reviewer is publisher', publisherId: reviewer },
      { ...delegated, name: 'Reviewer is owner', spaceOwner: { ...namedOwner, accountId: reviewer } },
      { ...delegated, name: 'Old response', spaceOwner: undefined },
    ].map((entry, index) => ({ ...entry, id: `${index}-${serviceId}` }));
    server.use(http.get(path, () => HttpResponse.json(overview(reviewer, { work: candidates }))));

    const { user } = renderServices(() => reviewer);
    const card = (name: string) => within(screen.getByRole('heading', { name }).closest('[data-slot="card"]') as HTMLElement);
    const ownerRow = (view: ReturnType<typeof within>) => within(view.getByText(label).parentElement!);

    expect(await screen.findAllByText(label)).toHaveLength(2);
    const delegatedCard = card(summary.name);
    expect(ownerRow(delegatedCard).getByText(namedOwner.displayName)).toBeVisible();
    expect(ownerRow(delegatedCard).getByText(owner)).toBeVisible();
    expect(delegatedCard.getAllByText(namedOwner.displayName)).toHaveLength(2);
    expect(delegatedCard.getByText(delegatedPublisher)).toBeVisible();
    const ownCard = card('Another runbook');
    expect(ownerRow(ownCard).getByText(alternateOwner)).toBeVisible();
    expect(ownCard.getAllByText(alternateOwner)).toHaveLength(2);
    for (const entry of candidates.slice(2)) expect(card(entry.name).queryByText(label)).toBeNull();

    await user.click(ownCard.getByRole('button', { name: decision }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(ownerRow(dialog).getByText(alternateOwner)).toBeVisible();
    expect(dialog.queryByText(owner)).toBeNull();
    expect(dialog.getByText(candidates[1].id)).toBeVisible();
  });

  it('uses the current owner after an uncertain decision and clears an open dialog on role loss', async () => {
    enableCsrf();
    const commands: unknown[] = [];
    const pending = work({ status: 'pending', canDecide: true, publisherId: delegatedPublisher });
    const state = overview(reviewer, { work: [
      { ...pending, spaceOwner: { accountId: owner, displayName: 'Previous owner' } },
    ] });
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/${serviceId}/approve`, async ({ request }) => {
        await recordCommand(request, commands);
        state.work = [{ ...pending, spaceOwner: { accountId: owner, displayName: 'Current owner' } }];
        return new HttpResponse(null, { status: 503 });
      }),
    );
    const { client, user } = renderServices(() => reviewer);
    const servicesKey = ['organization-sharing-services', reviewer];
    await user.click(await screen.findByRole('button', { name: 'Approve' }));
    let dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText('Previous owner')).toBeVisible();
    await user.click(dialog.getByRole('button', { name: 'Approve' }));

    const retry = await screen.findByRole('button', { name: 'Retry action' });
    expect(within(retry.parentElement!).getByText('Current owner')).toBeVisible();
    expect(screen.queryByText('Previous owner')).toBeNull();
    expect(commands).toEqual([{ accountId: reviewer, operationId: expect.stringMatching(uuid) }]);

    const removed = { ...pending, canDecide: false, spaceOwner: { accountId: owner, displayName: 'Old owner on revoked row' } };
    state.work = [removed];
    await act(async () => { await client.refetchQueries({ queryKey: servicesKey }); });
    expect(await screen.findByText(/the original target is unavailable/)).toBeVisible();
    expect(screen.queryByText('Current owner')).toBeNull();
    expect(screen.queryByText('Old owner on revoked row')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
    state.work = [{ ...pending, spaceOwner: { accountId: owner, displayName: 'Reauthorized owner' } }];
    await act(async () => { await client.refetchQueries({ queryKey: servicesKey }); });
    await user.click(await screen.findByRole('button', { name: 'Approve' }));
    dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText('Reauthorized owner')).toBeVisible();

    state.work = [removed];
    await act(async () => { await client.refetchQueries({ queryKey: servicesKey }); });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(screen.queryByText('Reauthorized owner')).toBeNull();
    expect(screen.queryByText('Old owner on revoked row')).toBeNull();
    expect(commands).toHaveLength(1);
  });

  describe('restoring the Services page', () => {
    const ownerName = 'Owner before restoration';
    const prior = overview(reviewer, { work: [work({
      status: 'pending', canDecide: true, publisherId: delegatedPublisher,
      spaceOwner: { accountId: owner, displayName: ownerName },
    })] });

    function renderReview(cached?: SharedServicesDto) {
      const client = new QueryClient({
        defaultOptions: { queries: { retry: 1, staleTime: 4000, refetchOnWindowFocus: true } },
      });
      if (cached) client.setQueryData(['organization-sharing-services', reviewer], cached);
      return renderServices(() => reviewer, '/app/account/services', client);
    }

    function tabVisibility() {
      const visibility = vi.spyOn(document, 'visibilityState', 'get');
      return {
        change(state: DocumentVisibilityState) {
          visibility.mockReturnValue(state);
          act(() => document.dispatchEvent(new Event('visibilitychange', { bubbles: true })));
        },
        restore: () => visibility.mockRestore(),
      };
    }

    function expectDecisionHidden() {
      expect(screen.queryAllByText(ownerName)).toHaveLength(0);
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(screen.queryByRole('button', { name: 'Approve' })).toBeNull();
      expect(screen.queryByRole('button', { name: 'Reject' })).toBeNull();
    }

    function restorePage() {
      act(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })));
    }

    function gate() {
      let release!: () => void;
      const waiting = new Promise<void>(resolve => { release = resolve; });
      return { waiting, release };
    }

    it.each([
      ['approve', 204, 'finished'], ['reject', 204, 'finished'],
      ['approve', 409, 'conflict'], ['reject', 404, 'conflict'],
      ['approve', 503, 'pending'], ['reject', 503, 'pending'],
      ['approve', 503, 'receipt'], ['reject', 503, 'receipt'],
    ] as const)('guards $0 across navigation until a fresh GET after $1 ($2)', async (action, status, outcome) => {
      enableCsrf();
      const label = action === 'approve' ? 'Approve' : 'Reject';
      const completed = action === 'approve' ? 'approved' : 'rejected';
      const key = ['organization-sharing-services', reviewer];
      const post = gate();
      const check = gate();
      const commands: unknown[] = [];
      const current = { ...prior.work[0], spaceOwner: { accountId: owner, displayName: 'Current owner' } };
      const after = overview(reviewer, { work: outcome === 'conflict' ? [] : [
        outcome === 'pending' ? current : { ...current, status: completed, canDecide: false },
      ] });
      let reads = 0;
      server.use(
        http.get(path, async () => {
          if (++reads <= 2) return HttpResponse.json(prior);
          await check.waiting;
          return HttpResponse.json(after);
        }),
        http.post(`${path}/${serviceId}/${action}`, async ({ request }) => {
          await recordCommand(request, commands);
          await post.waiting;
          return new HttpResponse(null, { status: commands.length === 1 ? status : 204 });
        }),
      );
      const { client, user } = renderReview();
      async function roundTrip() {
        await user.click(screen.getByRole('link', { name: 'Back to Team sharing' }));
        await waitFor(() => expect(client.getQueryState(key)).toBeUndefined());
        await user.click(await screen.findByRole('link', { name: 'Services' }));
      }
      try {
        await user.click(await screen.findByRole('button', { name: label }));
        await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: label }));
        await waitFor(() => expect(commands).toHaveLength(1));
        await roundTrip();
        await waitFor(() => expect(client.getQueryState(key)?.fetchStatus).toBe('idle'));
        expect(reads).toBe(2);
        expect(await screen.findByText('Waiting for the server to confirm your decision…')).toBeVisible();
        expectDecisionHidden();

        await act(async () => post.release());
        await waitFor(() => expect(reads).toBe(3));
        expectDecisionHidden();
        expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
        await act(async () => check.release());
        if (status === 503) {
          expect(await screen.findByRole('button', { name: 'Retry action' })).toBeEnabled();
          await roundTrip();
          const retry = await screen.findByRole('button', { name: 'Retry action' });
          if (outcome === 'pending') {
            expect(within(retry.parentElement!).getByText('Current owner')).toBeVisible();
            expect(screen.getByRole('button', { name: 'Approve' })).toBeDisabled();
            expect(screen.getByRole('button', { name: 'Reject' })).toBeDisabled();
          } else {
            expect(screen.queryByText('Current owner')).toBeNull();
            expectDecisionHidden();
          }
          expect(commands).toEqual([{ accountId: reviewer, operationId: expect.stringMatching(uuid) }]);
          await user.click(retry);
          await waitFor(() => expect(commands).toHaveLength(2));
          expect(commands[1]).toEqual(commands[0]);
          await waitFor(() => expect(reads).toBe(5));
        } else {
          expect(await screen.findByText(outcome === 'conflict'
            ? 'You have no services to publish, review or manage.' : action === 'approve' ? 'Approved' : 'Rejected')).toBeVisible();
          expectDecisionHidden();
          expect(commands).toHaveLength(1);
        }
        expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
      } finally {
        post.release();
        check.release();
      }
    });

    it.each([
      ['binding', { bindingId: otherBindingId }],
      ['source', { sourceRevision: secondSourceRevision }],
      ['profile', { profileRevision: updatedProfileRevision }],
      ['mode', { mode: 'anonymousHttp' }],
      ['publisher', { publisherId: alternateOwner }],
      ['recipient', { recipientId: alternateOwner }],
      ['reviewer', { reviewerId: alternateOwner }],
      ['authority', { canDecide: false }],
      ['opposite verdict', { status: 'rejected', canDecide: false }],
    ] as const)('forgets an interrupted approval when the %s changes on the next visit', async (_, change) => {
      enableCsrf();
      const commands: unknown[] = [];
      const original = work({ ...prior.work[0], mode: 'localProfile', profileRevision });
      let row = original;
      server.use(
        http.get(path, () => HttpResponse.json(overview(reviewer, { work: [row] }))),
        http.post(`${path}/${serviceId}/approve`, async ({ request }) => {
          await recordCommand(request, commands);
          return HttpResponse.error();
        }),
      );
      const { user } = renderReview();
      await user.click(await screen.findByRole('button', { name: 'Approve' }));
      await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Approve' }));
      expect(await screen.findByRole('button', { name: 'Retry action' })).toBeEnabled();
      await user.click(screen.getByRole('link', { name: 'Back to Team sharing' }));
      row = { ...original, ...change };
      await user.click(await screen.findByRole('link', { name: 'Services' }));
      expect(await screen.findByText(/the original target is unavailable/)).toBeVisible();
      row = original;
      await user.click(screen.getByRole('button', { name: 'Refresh services' }));
      expect(await screen.findByRole('button', { name: 'Approve' })).toBeEnabled();
      expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
      expect(commands).toHaveLength(1);
    });

    it.each([401, 403])('drops recovery if the return GET refuses access with %i', async status => {
      enableCsrf();
      const commands: unknown[] = [];
      let denied = false;
      server.use(
        http.get(path, () => denied ? new HttpResponse(null, { status }) : HttpResponse.json(prior)),
        http.post(`${path}/${serviceId}/reject`, async ({ request }) => {
          await recordCommand(request, commands);
          return HttpResponse.error();
        }),
      );
      const { user } = renderReview();
      await user.click(await screen.findByRole('button', { name: 'Reject' }));
      await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Reject' }));
      expect(await screen.findByRole('button', { name: 'Retry action' })).toBeEnabled();
      for (const refuse of [true, false]) {
        await user.click(screen.getByRole('link', { name: 'Back to Team sharing' }));
        denied = refuse;
        await user.click(await screen.findByRole('link', { name: 'Services' }));
        if (refuse) {
          expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
          expectDecisionHidden();
        } else {
          expect(await screen.findByRole('button', { name: 'Approve' })).toBeEnabled();
        }
        expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
      }
      expect(commands).toHaveLength(1);
    });

    it('rechecks an uncertain reply received away, then allows other work after dismissal', async () => {
      enableCsrf();
      const commands: unknown[] = [];
      const post = gate();
      const refresh = gate();
      const update = vi.spyOn(api.organizationSharing.services, 'update');
      const key = ['organization-sharing-services', reviewer];
      let reads = 0;
      server.use(
        http.get(path, async () => {
          if (++reads === 2) return new HttpResponse(null, { status: 503 });
          if (reads === 4) {
            await refresh.waiting;
            return HttpResponse.json(overview(reviewer, { work: [work({ id: 'other', publisherId: reviewer, canSubmit: true })] }));
          }
          return HttpResponse.json(prior);
        }),
        http.post(`${path}/${serviceId}/reject`, async ({ request }) => {
          await recordCommand(request, commands);
          await post.waiting;
          return HttpResponse.error();
        }),
      );
      const { client, user } = renderReview();
      try {
        await user.click(await screen.findByRole('button', { name: 'Reject' }));
        await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Reject' }));
        await waitFor(() => expect(commands).toHaveLength(1));
        await user.click(screen.getByRole('link', { name: 'Back to Team sharing' }));
        await waitFor(() => expect(client.getQueryState(key)).toBeUndefined());
        await act(async () => {
          post.release();
          await expect(update.mock.results[0].value).rejects.toThrow();
        });
        expect(reads).toBe(1);
        const remembered = JSON.stringify(client.getQueryData(['publication-decision', reviewer]));
        expect(remembered).toContain('operationId');
        for (const detail of [ownerName, owner, summary.name, summary.spaceName]) expect(remembered).not.toContain(detail);

        await user.click(await screen.findByRole('link', { name: 'Services' }));
        expect(await screen.findByText(/Refresh services to verify the original target/)).toBeVisible();
        expectDecisionHidden();
        expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
        await user.click(screen.getByRole('button', { name: 'Refresh services' }));
        await user.click(await screen.findByRole('button', { name: 'Dismiss retry' }));
        await waitFor(() => expect(reads).toBe(4));
        expectDecisionHidden();
        await act(async () => refresh.release());
        expect(await screen.findByRole('button', { name: 'Submit for review' })).toBeEnabled();
        expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
        expect(commands).toHaveLength(1);
      } finally {
        post.release();
        refresh.release();
        update.mockRestore();
      }
    });

    it.each(['signed out', 'same account', 'different account'])('ignores a late write after clearing the cache (%s)', async mode => {
      enableCsrf();
      const commands: unknown[] = [];
      const old = gate();
      const current = gate();
      const update = vi.spyOn(api.organizationSharing.services, 'update');
      let account = reviewer;
      let reads = 0;
      server.use(
        http.get(path, () => {
          reads++;
          return HttpResponse.json(overview(account, { work: [{ ...prior.work[0], reviewerId: account }] }));
        }),
        http.post(`${path}/${serviceId}/:action`, async ({ request }) => {
          await recordCommand(request, commands);
          await (commands.length === 1 ? old : current).waiting;
          return new HttpResponse(null, { status: 503 });
        }),
      );
      const { client, user, unmount } = renderReview();
      async function decide(label: string, count: number) {
        await user.click(await screen.findByRole('button', { name: label }));
        await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: label }));
        await waitFor(() => expect(commands).toHaveLength(count));
      }
      try {
        await decide('Approve', 1);
        unmount();
        client.clear();
        if (mode !== 'signed out') {
          if (mode === 'different account') account = alternateOwner;
          renderServices(() => account, undefined, client);
          await decide('Reject', 2);
        }
        await act(async () => {
          old.release();
          await expect(update.mock.results[0].value).rejects.toThrow();
        });
        if (mode !== 'same account') expect(client.getQueryState(['publication-decision', reviewer])).toBeUndefined();
        if (mode === 'signed out') return;
        expect(reads).toBe(2);
        expectDecisionHidden();
        await act(async () => current.release());
        expect(await screen.findByRole('heading', { name: `Original request: Reject — ${summary.name}` })).toBeVisible();
        await user.click(screen.getByRole('button', { name: 'Retry action' }));
        await waitFor(() => expect(commands).toHaveLength(3));
        expect(commands[2]).toEqual(commands[1]);
        expect(commands[2]).not.toEqual(commands[0]);
      } finally {
        old.release();
        current.release();
        update.mockRestore();
      }
    });

    it.each([
      ['approve', 403, 'GET before denial'],
      ['reject', 403, 'GET after denial'],
      ['approve', 401, 'GET after denial'],
      ['reject', 401, 'GET before denial'],
      ['approve', 401, 'stays open'],
      ['reject', 403, 'stays open'],
      ['approve', 403, 'renewed session'],
      ['reject', 401, 'stays away'],
      ['approve', 403, 'different account'],
    ] as const)('checks Services after a late $0 $1 with $2', async (action, status, mode) => {
      enableCsrf();
      const label = action === 'approve' ? 'Approve' : 'Reject';
      const renewedOwner = 'Current owner in a verified session';
      const reentered = mode === 'GET before denial' || mode === 'GET after denial' || mode === 'renewed session';
      const heldRead = mode === 'GET after denial';
      const otherAccount = mode === 'different account';
      const renewed = mode === 'renewed session';
      const key = ['organization-sharing-services', reviewer];
      let account = reviewer;
      let denied = false;
      let oldSignal: AbortSignal | undefined;
      let releasePost!: () => void;
      let releaseRead!: () => void;
      const post = new Promise<void>(resolve => { releasePost = resolve; });
      const staleRead = new Promise<void>(resolve => { releaseRead = resolve; });
      const reads: string[] = [];
      const commands: unknown[] = [];
      server.use(
        http.get(path, async ({ request }) => {
          reads.push(account);
          const reply = denied && !renewed && account === reviewer
            ? new HttpResponse('Private session detail', { status })
            : HttpResponse.json(account === reviewer && !denied ? prior : overview(account, { work: [work({
              status: 'pending', canDecide: true, publisherId: delegatedPublisher, reviewerId: account,
              spaceOwner: { accountId: owner, displayName: renewedOwner },
            })] }));
          if (reads.length === 2 && heldRead) {
            oldSignal = request.signal;
            await staleRead;
          }
          return reply;
        }),
        http.post(`${path}/${serviceId}/${action}`, async ({ request }) => {
          await recordCommand(request, commands);
          await post;
          denied = true;
          return new HttpResponse(null, { status });
        }),
      );
      const { client, user } = renderServices(() => account);
      try {
        await user.click(await screen.findByRole('button', { name: label }));
        await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: label }));
        await waitFor(() => expect(commands).toHaveLength(1));
        if (reentered || mode === 'stays away' || otherAccount) {
          await user.click(screen.getByRole('link', { name: 'Back to Team sharing' }));
          await waitFor(() => expect(client.getQueryState(key)).toBeUndefined());
        }
        if (otherAccount) {
          account = alternateOwner;
          await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
        }
        if (reentered || otherAccount) {
          await user.click(await screen.findByRole('link', { name: 'Services' }));
          await waitFor(() => expect(reads).toHaveLength(2));
          if (otherAccount) expect(await screen.findByText(renewedOwner)).toBeVisible();
          else if (!heldRead) {
            await waitFor(() => expect(client.getQueryState(key)?.fetchStatus).toBe('idle'));
            expect(await screen.findByText('Waiting for the server to confirm your decision…')).toBeVisible();
            expectDecisionHidden();
          }
        }

        await act(async () => releasePost());
        await waitFor(() => expect(denied).toBe(true));
        if (mode === 'stays away') {
          expect(reads).toEqual([reviewer]);
          expect(client.getQueryState(key)).toBeUndefined();
          await user.click(screen.getByRole('link', { name: 'Services' }));
        }
        if (renewed || otherAccount) {
          expect(await screen.findByText(renewedOwner)).toBeVisible();
          expect(screen.getByRole('button', { name: label })).toBeEnabled();
          expect(screen.queryByRole('link', { name: 'Continue with SSO' })).toBeNull();
          expect(screen.queryByText(ownerName)).toBeNull();
        } else {
          expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
          if (heldRead) expect(oldSignal?.aborted).toBe(true);
          await act(async () => releaseRead());
          expectDecisionHidden();
        }
        expect(screen.queryByText('Private session detail')).toBeNull();
        expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
        expect(commands).toEqual([{ accountId: reviewer, operationId: expect.stringMatching(uuid) }]);
        expect(reads).toEqual(otherAccount ? [reviewer, alternateOwner] : Array(
          reentered ? 3 : mode === 'stays away' ? 2 : 1,
        ).fill(reviewer));
      } finally {
        releasePost();
        releaseRead();
      }
    });

    it('accepts a fresh response on a page opened with a cached summary', async () => {
      let reads = 0;
      server.use(http.get(path, () => HttpResponse.json(++reads === 1 ? prior : overview(reviewer))));
      renderReview(prior);
      expect(await screen.findByText(ownerName)).toBeVisible();

      restorePage();

      expect(await screen.findByText('You have no services to publish, review or manage.')).toBeVisible();
      expectDecisionHidden();
      expect(reads).toBe(2);
    });

    it.each([
      { action: 'approve', status: 204, beforePost: false },
      { action: 'reject', status: 204, beforePost: true },
      { action: 'approve', status: 204, beforePost: false, navigate: true },
      { action: 'approve', status: 400, beforePost: false },
      { action: 'approve', status: 401, beforePost: false },
      { action: 'reject', status: 403, beforePost: false },
      { action: 'reject', status: 404, beforePost: false },
      { action: 'approve', status: 409, beforePost: false },
      { action: 'approve', status: 503, beforePost: false, keepsReceipt: false },
      { action: 'reject', status: 503, beforePost: false, keepsReceipt: true },
      { action: 'approve', status: 503, beforePost: false, keepsReceipt: true, navigate: true },
      { action: 'reject', status: 503, beforePost: false, keepsReceipt: true, navigate: true },
      { action: 'approve', status: 503, beforePost: true, keepsReceipt: true, offline: true },
    ] as const)('rechecks after $action returns $status (old GET settled first: $beforePost)', async (scenario) => {
      enableCsrf();
      const { action, status, beforePost } = scenario;
      const keepsReceipt = 'keepsReceipt' in scenario && scenario.keepsReceipt;
      const offline = 'offline' in scenario && scenario.offline;
      const navigate = 'navigate' in scenario && scenario.navigate;
      const signInRequired = status === 401 || status === 403;
      const label = action === 'approve' ? 'Approve' : 'Reject';
      const completed = action === 'approve' ? 'approved' : 'rejected';
      const confirmed = action === 'approve' ? 'Service approved for the recipient’s catalog.' : 'Service rejected.';
      const servicesKey = ['organization-sharing-services', reviewer];
      let reads = 0;
      let oldSignal: AbortSignal | undefined;
      let finishPost!: () => void;
      let finishOldRead!: () => void;
      const post = new Promise<void>(resolve => { finishPost = resolve; });
      const oldRead = new Promise<void>(resolve => { finishOldRead = resolve; });
      const commands: unknown[] = [];
      const after = overview(reviewer, { work: status === 204 || keepsReceipt
        ? [work({ status: completed, publisherId: delegatedPublisher })]
        : [] });
      server.use(
        http.get(path, async ({ request }) => {
          const read = ++reads;
          if (read === 2) {
            oldSignal = request.signal;
            await oldRead;
          }
          return HttpResponse.json(read <= 2 ? prior : after);
        }),
        http.post(`${path}/${serviceId}/${action}`, async ({ request }) => {
          await recordCommand(request, commands);
          if (commands.length !== 1) return new HttpResponse(null, { status: 204 });
          await post;
          return new HttpResponse(null, { status });
        }),
      );

      const { client, user } = renderReview();
      const tab = tabVisibility();
      try {
        await user.click(await screen.findByRole('button', { name: label }));
        await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: label }));
        await waitFor(() => expect(commands).toHaveLength(1));
        if (navigate) {
          await user.click(screen.getByRole('link', { name: 'Back to Team sharing' }));
          await user.click(await screen.findByRole('link', { name: 'Services' }));
        } else if (action === 'approve') {
          tab.change('hidden');
          tab.change('visible');
        } else {
          restorePage();
        }
        await waitFor(() => expect(reads).toBe(2));
        expectDecisionHidden();
        if (beforePost) {
          await act(async () => finishOldRead());
          await waitFor(() => expect(client.getQueryState(servicesKey)?.fetchStatus).toBe('idle'));
          expect(screen.queryAllByText(ownerName)).toHaveLength(0);
        }
        if (offline) act(() => onlineManager.setOnline(false));
        await act(async () => finishPost());
        if (offline) {
          await waitFor(() => expect(client.getQueryState(servicesKey)?.fetchStatus).toBe('paused'));
          expectDecisionHidden();
          expect(reads).toBe(2);
          act(() => onlineManager.setOnline(true));
        }

        if (signInRequired) {
          expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
          expect(reads).toBe(2);
        } else {
          await waitFor(() => expect(reads).toBe(3));
          if (!beforePost) expect(oldSignal?.aborted).toBe(true);
        }
        await act(async () => finishOldRead());
        if (keepsReceipt) {
          const retry = await screen.findByRole('button', { name: 'Retry action' });
          expectDecisionHidden();
          expect(commands).toHaveLength(1);
          await user.click(retry);
          expect(await screen.findByText(confirmed)).toBeVisible();
          expect(commands).toHaveLength(2);
          expect(commands[1]).toEqual(commands[0]);
        } else {
          if (navigate) expect(await screen.findByText('Approved')).toBeVisible();
          else if (status === 204) expect(await screen.findByText(confirmed)).toBeVisible();
          else if (status === 400) expect(await screen.findByText(/Check the service and assigned roles/)).toBeVisible();
          else if (status === 404 || status === 409) expect(await screen.findByText(/This service or its roles have changed/)).toBeVisible();
          else if (status === 503) expect(await screen.findByText(/the original target is unavailable/)).toBeVisible();
          expectDecisionHidden();
          expect(commands).toHaveLength(1);
        }
        expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
        expect(commands[0]).toEqual({ accountId: reviewer, operationId: expect.stringMatching(uuid) });
      } finally {
        tab.restore();
        if (offline) act(() => onlineManager.setOnline(true));
        finishPost();
        finishOldRead();
      }
    });

    it.each([
      ['initial load', 'visibilitychange'],
      ['manual refresh', 'visibilitychange'],
      ['initial load', 'pageshow'],
      ['manual refresh', 'pageshow'],
    ])('replaces a slow %s on %s', async (phase, event) => {
      let reads = 0;
      let preRestoreSignal: AbortSignal | undefined;
      let releasePrior!: () => void;
      let releaseCurrent!: () => void;
      const earlier = new Promise<void>(resolve => { releasePrior = resolve; });
      const current = new Promise<void>(resolve => { releaseCurrent = resolve; });
      const oldRead = phase === 'initial load' ? 1 : 2;
      server.use(http.get(path, async ({ request }) => {
        const read = ++reads;
        if (read === oldRead) {
          preRestoreSignal = request.signal;
          await earlier;
        }
        if (read <= oldRead) return HttpResponse.json(prior);
        await current;
        return HttpResponse.json(overview(reviewer));
      }));

      const { user } = renderReview();
      const tab = tabVisibility();
      try {
        if (phase === 'manual refresh') {
          expect(await screen.findByText(ownerName)).toBeVisible();
          await user.click(screen.getByRole('button', { name: 'Refresh services' }));
        }
        await waitFor(() => expect(reads).toBe(oldRead));
        if (event === 'visibilitychange') {
          tab.change('hidden');
          tab.change('visible');
        } else {
          restorePage();
        }

        await waitFor(() => expect(reads).toBe(oldRead + 1));
        expect(preRestoreSignal?.aborted).toBe(true);
        await act(async () => releasePrior());
        expectDecisionHidden();
        await act(async () => releaseCurrent());
        expect(await screen.findByText('You have no services to publish, review or manage.')).toBeVisible();
        expectDecisionHidden();
      } finally {
        tab.restore();
        releasePrior();
        releaseCurrent();
      }
    });

    it('clears the decision dialog and rereads on a persisted page restore alone', async () => {
      let reads = 0;
      let releaseCurrent!: () => void;
      const current = new Promise<void>(resolve => { releaseCurrent = resolve; });
      server.use(http.get(path, async () => {
        if (++reads === 1) return HttpResponse.json(prior);
        await current;
        return HttpResponse.json(overview(reviewer));
      }));

      const { user } = renderReview();
      await user.click(await screen.findByRole('button', { name: 'Approve' }));
      expect(within(await screen.findByRole('dialog')).getByText(ownerName)).toBeVisible();
      try {
        restorePage();
        await waitFor(() => expect(reads).toBe(2));
        expectDecisionHidden();
        await act(async () => releaseCurrent());
        expect(await screen.findByText('You have no services to publish, review or manage.')).toBeVisible();
        expectDecisionHidden();
      } finally {
        releaseCurrent();
      }
    });

    it('keeps an offline restoration hidden until the replacement GET succeeds', async () => {
      let reads = 0;
      server.use(http.get(path, () => HttpResponse.json(++reads === 1 ? prior : overview(reviewer))));
      const { client, user } = renderReview();
      await user.click(await screen.findByRole('button', { name: 'Approve' }));
      expect(within(await screen.findByRole('dialog')).getByText(ownerName)).toBeVisible();

      try {
        act(() => onlineManager.setOnline(false));
        restorePage();
        await waitFor(() => expect(client.getQueryState(['organization-sharing-services', reviewer])?.fetchStatus).toBe('paused'));
        expectDecisionHidden();
        expect(reads).toBe(1);
      } finally {
        act(() => onlineManager.setOnline(true));
      }

      expect(await screen.findByText('You have no services to publish, review or manage.')).toBeVisible();
      expectDecisionHidden();
      expect(reads).toBe(2);
    });

    it.each([
      { action: 'approve', label: 'Approve', completed: 'approved', keepsReceipt: false },
      { action: 'reject', label: 'Reject', completed: 'rejected', keepsReceipt: false },
      { action: 'approve', label: 'Approve', completed: 'approved', keepsReceipt: true },
      { action: 'reject', label: 'Reject', completed: 'rejected', keepsReceipt: true },
    ] as const)('checks authority for a lost $action reply after return (receipt visible: $keepsReceipt)', async ({ action, label, completed, keepsReceipt }) => {
      enableCsrf();
      let reads = 0;
      let releasePrior!: () => void;
      const earlier = new Promise<void>(resolve => { releasePrior = resolve; });
      const commands: unknown[] = [];
      const after = overview(reviewer, { work: keepsReceipt
        ? [work({ status: completed, publisherId: delegatedPublisher })]
        : [] });
      server.use(
        http.get(path, async () => {
          const read = ++reads;
          if (read === 2) await earlier;
          return HttpResponse.json(read <= 2 ? prior : after);
        }),
        http.post(`${path}/${serviceId}/${action}`, async ({ request }) => {
          await recordCommand(request, commands);
          return new HttpResponse(null, { status: commands.length === 1 ? 503 : 204 });
        }),
      );

      const { user } = renderReview();
      const tab = tabVisibility();
      try {
        await user.click(await screen.findByRole('button', { name: label }));
        await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: label }));
        await waitFor(() => expect(reads).toBe(2));
        tab.change('hidden');
        tab.change('visible');
        await waitFor(() => expect(reads).toBe(3));
        await act(async () => releasePrior());
        if (keepsReceipt) {
          const retry = await screen.findByRole('button', { name: 'Retry action' });
          expectDecisionHidden();
          expect(commands).toHaveLength(1);
          await user.click(retry);
          const confirmed = action === 'approve' ? 'Service approved for the recipient’s catalog.' : 'Service rejected.';
          expect(await screen.findByText(confirmed)).toBeVisible();
          expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
          expect(commands).toHaveLength(2);
          expect(commands[1]).toEqual(commands[0]);
        } else {
          expect(await screen.findByText(/the original target is unavailable/)).toBeVisible();
          expectDecisionHidden();
          expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
          expect(commands).toHaveLength(1);
        }
        expect(commands[0]).toEqual({ accountId: reviewer, operationId: expect.stringMatching(uuid) });
      } finally {
        tab.restore();
        releasePrior();
      }
    });
  });

  it.each([
    { locale: 'en', heading: 'Changes since earlier review', list: ['Source revision', 'Service definition', 'Execution mode', 'Local profile'], empty: 'No tracked changes since the earlier review. A decision is still required.', missing: 'No reliable comparison is available.', label: 'Approve', reference: 'Publication ID' },
    { locale: 'ru', heading: 'Изменения с предыдущей проверки', list: ['Версия источника', 'Конфигурация сервиса', 'Режим выполнения', 'Локальный профиль'], empty: 'Отслеживаемые параметры не изменились с предыдущей проверки. Решение всё равно необходимо.', missing: 'Нет достоверного сравнения.', label: 'Одобрить', reference: 'ID публикации' },
    { locale: 'es', heading: 'Cambios desde la revisión anterior', list: ['Revisión del origen', 'Definición del servicio', 'Modo de ejecución', 'Perfil local'], empty: 'No hay cambios registrados desde la revisión anterior. Aún es necesario decidir.', missing: 'No hay una comparación fiable disponible.', label: 'Aprobar', reference: 'ID de la publicación' },
  ] as const)('renders only eligible comparison categories and localized decision content in $locale', async ({ locale, heading, list, empty, missing, label, reference }) => {
    setLanguage(locale);
    const candidates = [
      work({ reviewChanges: ['localProfile', 'executionMode', 'definition', 'source', 'source'] }),
      work({ reviewChanges: [] }),
      work({ reviewChanges: null }),
      work({}),
      work({ reviewChanges: ['source', 'unknown category'] }),
      work({ reviewChanges: ['source'], status: 'rejected', canDecide: false }),
      work({ reviewChanges: ['definition'], canDecide: false }),
      work({ reviewChanges: ['source'], reviewerId: owner }),
    ].map((entry, index) => ({ ...entry, id: `${index}-${serviceId}`, status: entry.status === 'assigned' ? 'pending' as const : entry.status,
      canDecide: index < 5 || index === 7 }));
    server.use(http.get(path, () => HttpResponse.json(overview(reviewer, { work: candidates }))));
    const { user } = renderServices(() => reviewer);
    expect(await screen.findAllByRole('heading', { name: heading })).toHaveLength(5);
    const cards = screen.getAllByRole('heading', { name: summary.name }).map((item) => within(item.closest('[data-slot="card"]') as HTMLElement));
    expect(cards[0].getAllByRole('listitem').map((item) => item.textContent)).toEqual(list);
    expect(cards[1].getByText(empty)).toBeVisible();
    expect(cards[1].getByRole('button', { name: label })).toBeEnabled();
    for (const card of cards.slice(2, 5)) expect(card.getByText(missing)).toBeVisible();
    for (const card of cards.slice(5)) expect(card.queryByRole('heading', { name: heading })).toBeNull();
    expect(screen.queryByText('unknown category')).toBeNull();
    await user.click(cards[0].getByRole('button', { name: label }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText(reference)).toBeVisible();
    expect(dialog.getByText(candidates[0].id)).toBeVisible();
    expect(dialog.getByRole('button', { name: label })).toBeEnabled();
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

describe('Owner prepares a fresh publication review', () => {
  const serverId = 'synthetic/original';
  const unrelatedId = 'ff000005-1111-4111-f111-111111111111';
  const reinvitedId = 'bb000009-1111-4111-b111-111111111111';
  const delegatedAssignmentId = 'aa000009-1111-4111-a111-111111111111';
  const originalSource = { serverId, name: summary.name, mode: 'localProfile' as const, sourceRevision, profileRevision };

  function recoveryFixture({ missingReviewer = false, ownerPublisher = true, missingPublisher = false } = {}) {
    const row = work({
      status: 'stale', retainedSourceName: summary.name, name: 'Unavailable service',
      mode: originalSource.mode, profileRevision, canWithdraw: true,
      publisherId: ownerPublisher ? owner : delegatedPublisher,
      recovery: {
        serverId, ownerAsPublisher: ownerPublisher,
        publisherAssignmentId: ownerPublisher || missingPublisher ? null : delegatedAssignmentId,
        reviewerAssignmentId: missingReviewer ? null : reviewerAssignmentId,
        recipientAssignmentId,
      },
    });
    const state = overview(owner, {
      managed: [{
        bindingId, spaceName: summary.spaceName,
        sources: [{ ...originalSource, serverId: 'synthetic/same-name' }, originalSource],
        members: [
          { accountId: delegatedPublisher, assignmentId: missingPublisher ? 'aa000010-1111-4111-a111-111111111111' : delegatedAssignmentId },
          { accountId: reviewer, assignmentId: missingReviewer ? reinvitedId : reviewerAssignmentId },
          { accountId: recipient, assignmentId: recipientAssignmentId },
        ],
      }, {
        bindingId: otherBindingId, spaceName: 'Another team',
        sources: [originalSource], members: [],
      }],
      work: [row, work({ id: unrelatedId, bindingId: otherBindingId, status: 'approved', canWithdraw: true })],
    });
    const commands: Array<{ action: string; body: unknown }> = [];
    let beforeRead = async () => {};
    let onWithdraw = () => {
      state.work = state.work.filter(item => item.id !== serviceId);
      return new HttpResponse(null, { status: 204 });
    };
    enableCsrf();
    server.use(
      http.get(path, async () => { await beforeRead(); return HttpResponse.json(state); }),
      http.post(`${path}/:publicationId/withdraw`, async ({ request, params }) => {
        const bodies: unknown[] = [];
        await recordCommand(request, bodies);
        commands.push({ action: `withdraw/${params.publicationId}`, body: bodies[0] });
        return onWithdraw();
      }),
      http.post(`${path}/assign`, async ({ request }) => {
        const bodies: unknown[] = [];
        await recordCommand(request, bodies);
        commands.push({ action: 'assign', body: bodies[0] });
        return new HttpResponse(null, { status: 204 });
      }),
    );
    return { row, state, commands,
      setWithdraw: (next: typeof onWithdraw) => { onWithdraw = next; },
      setRead: (next: typeof beforeRead) => { beforeRead = next; },
    };
  }

  async function prepare(user: ReturnType<typeof userEvent.setup>) {
    await user.click(await screen.findByRole('button', { name: /Prepare new review/ }));
    return within(await screen.findByRole('dialog'));
  }

  it.each([
    ['en', 'Prepare new review', 'Withdraw and prepare'],
    ['ru', 'Подготовить повторную проверку', 'Отозвать и подготовить'],
    ['es', 'Preparar nueva revisión', 'Retirar y preparar'],
  ] as const)('shows the owner action and explicit withdrawal decision in %s', async (locale, action, confirm) => {
    act(() => setLanguage(locale));
    const { commands } = recoveryFixture({ missingReviewer: true });
    const { user } = renderServices();
    await user.click(await screen.findByRole('button', { name: new RegExp(action) }));
    const dialog = within(await screen.findByRole('dialog'));
    expect(dialog.getByText(serviceId)).toBeVisible();
    expect(dialog.getByRole('button', { name: confirm })).toBeEnabled();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(commands).toEqual([]);
  });

  it.each([true, false])('prefills only verified source and people (owner as publisher: %s) after acknowledgement and a fresh read', async ownerPublisher => {
    const { state, commands, setRead } = recoveryFixture({ ownerPublisher });
    const { user } = renderServices();
    const canceled = await prepare(user);
    expect(canceled.getByText(serviceId)).toBeVisible();
    await user.keyboard('{Escape}');
    expect(commands).toEqual([]);
    expect(screen.queryByLabelText('Service')).toBeNull();

    const dialog = await prepare(user);
    expect(dialog.getByText(profileRevision)).toBeVisible();
    let readingAfterWrite = false;
    let releaseRead!: () => void;
    const readGate = new Promise<void>(resolve => { releaseRead = resolve; });
    setRead(async () => {
      if (commands.length === 1) {
        readingAfterWrite = true;
        await readGate;
      }
    });
    try {
      await user.click(dialog.getByRole('button', { name: 'Withdraw and prepare' }));
      await waitFor(() => expect(readingAfterWrite).toBe(true));
      expect(screen.queryByLabelText('Service')).toBeNull();
      expect(commands).toHaveLength(1);
    } finally {
      releaseRead();
    }
    const service = await screen.findByLabelText('Service');
    expect(service).toHaveValue(JSON.stringify([serverId, originalSource.mode, sourceRevision, profileRevision]));
    expect(service).toBeDisabled();
    expect(within(service).getAllByRole('option')).toHaveLength(2);
    expect(service).not.toHaveTextContent(/synthetic\//);
    expect(screen.getByLabelText('Publisher')).toHaveValue(ownerPublisher ? 'owner' : delegatedAssignmentId);
    expect(screen.getByLabelText('Reviewer')).toHaveValue(reviewerAssignmentId);
    expect(screen.getByLabelText('Recipient')).toHaveValue(recipientAssignmentId);
    expect(screen.getByText(unrelatedId)).toBeVisible();
    expect(state.work.some(item => item.id === unrelatedId)).toBe(true);
    const withdrawn = { accountId: owner, operationId: expect.stringMatching(uuid) };
    expect(commands).toEqual([{ action: `withdraw/${serviceId}`, body: withdrawn }]);
    await user.click(screen.getByRole('button', { name: assignName(bindingId) }));
    const assign = within(await screen.findByRole('dialog'));
    expect(assign.queryByText(serverId)).toBeNull();
    expect(assign.queryByText('synthetic/same-name')).toBeNull();
    expect(commands).toHaveLength(1);
    await user.click(assign.getByRole('button', { name: 'Assign roles' }));
    await waitFor(() => expect(commands).toHaveLength(2));
    expect(commands[1]).toEqual({ action: 'assign', body: {
      accountId: owner, operationId: expect.stringMatching(uuid), bindingId, serverId,
      sourceRevision, profileRevision, publisherAssignmentId: ownerPublisher ? null : delegatedAssignmentId,
      reviewerAssignmentId, recipientAssignmentId,
    } });
    expect((commands[1].body as { operationId: string }).operationId).not.toEqual(
      (commands[0].body as { operationId: string }).operationId,
    );
  });

  it('makes the missing reviewer explicit and leaves a reinvited member unselected', async () => {
    const { commands } = recoveryFixture({ missingReviewer: true });
    const { user } = renderServices();
    const dialog = await prepare(user);
    expect(dialog.getByText(/Missing roles/)).toBeVisible();
    expect(within(dialog.getByRole('list')).getByText('Reviewer')).toBeVisible();
    await user.click(dialog.getByRole('button', { name: 'Withdraw and prepare' }));
    expect(await screen.findByLabelText('Service')).not.toHaveValue('');
    expect(screen.getByLabelText('Publisher')).toHaveValue('owner');
    const reviewerSelect = screen.getByLabelText('Reviewer');
    expect(reviewerSelect).toHaveValue('');
    expect(within(reviewerSelect).getByRole('option', { name: reviewer })).toHaveValue(reinvitedId);
    expect(screen.getByLabelText('Recipient')).toHaveValue(recipientAssignmentId);
    expect(screen.getByRole('button', { name: assignName(bindingId) })).toBeDisabled();
    expect(commands).toHaveLength(1);
  });

  it('leaves a departed delegated publisher empty instead of making the owner publisher', async () => {
    const { commands } = recoveryFixture({ ownerPublisher: false, missingPublisher: true });
    const { user } = renderServices();
    const dialog = await prepare(user);
    expect(dialog.getByText(/Missing roles/)).toBeVisible();
    expect(within(dialog.getByRole('list')).getByText('Publisher')).toBeVisible();
    await user.click(dialog.getByRole('button', { name: 'Withdraw and prepare' }));
    expect(await screen.findByLabelText('Service')).not.toHaveValue('');
    expect(screen.getByLabelText('Publisher')).toHaveValue('');
    expect(screen.getByLabelText('Reviewer')).toHaveValue(reviewerAssignmentId);
    expect(screen.getByLabelText('Recipient')).toHaveValue(recipientAssignmentId);
    expect(screen.getByRole('button', { name: assignName(bindingId) })).toBeDisabled();
    expect(commands).toHaveLength(1);
  });

  it.each([`Cancel preparation Space binding ID: ${bindingId}`, 'Refresh services'])('discards verified prefill when the owner clicks %s', async action => {
    const { commands } = recoveryFixture({ missingReviewer: true });
    const { user } = renderServices();
    await user.click((await prepare(user)).getByRole('button', { name: 'Withdraw and prepare' }));
    expect(await screen.findByLabelText('Service')).not.toHaveValue('');
    await user.click(screen.getByRole('button', { name: action }));
    expect(screen.queryByLabelText('Service')).toBeNull();
    const assign = await screen.findByRole('button', { name: assignName(bindingId) });
    await waitFor(() => expect(assign).toBeEnabled());
    await user.click(assign);
    for (const role of ['Service', 'Publisher', 'Reviewer', 'Recipient']) {
      expect(screen.getByLabelText(role)).toHaveValue('');
    }
    expect(commands).toHaveLength(1);
  });

  it('regular withdrawal still leaves assignment choices empty', async () => {
    const { commands } = recoveryFixture();
    const { user } = renderServices();
    await screen.findByRole('button', { name: /Prepare new review/ });
    await user.click(screen.getByRole('button', { name: `Withdraw ${summary.name}. Publication ID ${serviceId}` }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Withdraw' }));
    expect(await screen.findByText('Service withdrawn.')).toBeVisible();
    await user.click(screen.getByRole('button', { name: assignName(bindingId) }));
    for (const role of ['Service', 'Publisher', 'Reviewer', 'Recipient']) {
      expect(screen.getByLabelText(role)).toHaveValue('');
    }
    expect(commands).toHaveLength(1);
  });

  it('does not expose owner preparation to a withdrawing participant', async () => {
    const { state, commands } = recoveryFixture();
    state.accountId = reviewer;
    state.managed = [];
    const { user } = renderServices(() => reviewer);
    const withdraw = await screen.findByRole('button', { name: `Withdraw ${summary.name}. Publication ID ${serviceId}` });
    expect(screen.queryByRole('button', { name: /Prepare new review/ })).toBeNull();
    await user.click(withdraw);
    expect(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Withdraw' })).toBeVisible();
    expect(commands).toEqual([]);
  });

  it.each([
    ['changed source', (state: SharedServicesDto) => { state.managed[0].sources = [{ ...originalSource, sourceRevision: secondSourceRevision }]; }],
    ['changed execution profile', (state: SharedServicesDto) => { state.managed[0].sources = [{ ...originalSource, profileRevision: updatedProfileRevision }]; }],
    ['changed exact source ID', (state: SharedServicesDto) => { state.managed[0].sources = [{ ...originalSource, serverId: 'synthetic/replacement' }]; }],
    ['duplicate source identity', (state: SharedServicesDto) => { state.managed[0].sources.push({ ...originalSource }); }],
    ['duplicate binding', (state: SharedServicesDto) => { state.managed.push({ ...state.managed[0] }); }],
    ['duplicate reviewer assignment', (state: SharedServicesDto) => {
      state.managed[0].members.push({ accountId: alternateOwner, assignmentId: reviewerAssignmentId });
    }],
    ['reviewer account replacement', (state: SharedServicesDto) => {
      state.managed[0].members.find(member => member.assignmentId === reviewerAssignmentId)!.accountId = alternateOwner;
    }],
    ['lost management', (state: SharedServicesDto) => { state.managed.shift(); }],
    ['another account', (state: SharedServicesDto) => { state.accountId = alternateOwner; }],
  ] as const)('clears preparation on a fresh read after withdrawal with %s', async (scenario, change) => {
    const { state, commands, setWithdraw } = recoveryFixture();
    setWithdraw(() => {
      state.work = state.work.filter(item => item.id !== serviceId);
      change(state);
      return new HttpResponse(null, { status: 204 });
    });
    const { user } = renderServices();
    await user.click((await prepare(user)).getByRole('button', { name: 'Withdraw and prepare' }));
    await waitFor(() => expect(commands).toHaveLength(1));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    if (scenario === 'another account') {
      expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
    } else {
      await waitFor(() => expect(screen.getByRole('button', { name: 'Refresh services' })).toBeEnabled());
    }
    expect(screen.queryByLabelText('Service')).toBeNull();
    expect(commands).toHaveLength(1);
  });

  it('keeps a masked name hidden through withdrawal, role selection and assignment', async () => {
    const { row, state, commands } = recoveryFixture();
    row.retainedSourceName = null;
    state.managed[0].sources = [{ ...originalSource, name: serverId }];
    const { user } = renderServices();
    const dialog = await prepare(user);
    expect(dialog.getByRole('heading', { name: 'Withdraw Original service?' })).toBeVisible();
    expect(dialog.queryByText(serverId)).toBeNull();
    await user.click(dialog.getByRole('button', { name: 'Withdraw and prepare' }));
    const select = await screen.findByLabelText('Service');
    expect(select).toHaveTextContent('Original service');
    expect(select).not.toHaveTextContent(serverId);
    await user.click(screen.getByRole('button', { name: assignName(bindingId) }));
    const assign = within(await screen.findByRole('dialog'));
    expect(assign.getByRole('heading', { name: 'Assign roles for Original service?' })).toBeVisible();
    expect(assign.queryByText(serverId)).toBeNull();
    expect(commands).toHaveLength(1);
  });

  it.each([false, true])('needs a third teammate to keep a delegated publisher (loss during confirmation: %s)', async late => {
    const { state, commands } = recoveryFixture({ missingReviewer: true, ownerPublisher: false });
    function removeReviewer() {
      state.managed[0].members = state.managed[0].members.filter(person => person.accountId !== reviewer);
    }
    if (!late) removeReviewer();
    const { user } = renderServices();
    if (late) {
      const dialog = await prepare(user);
      removeReviewer();
      await user.click(dialog.getByRole('button', { name: 'Withdraw and prepare' }));
    }
    expect(await screen.findByText(/To keep this publisher/)).toBeVisible();
    expect(screen.getByRole('button', { name: /Prepare new review/ })).toBeDisabled();
    expect(screen.getByRole('button', { name: `Withdraw ${summary.name}. Publication ID ${serviceId}` })).toBeEnabled();
    expect(commands).toEqual([]);
  });

  it('never selects an alternative when too few eligible colleagues remain', async () => {
    const { state, commands } = recoveryFixture({ missingReviewer: true });
    state.managed[0].members = state.managed[0].members.filter(person => person.accountId === recipient);
    renderServices();
    expect(await screen.findByRole('button', { name: /Prepare new review/ })).toBeDisabled();
    expect(screen.getAllByText(/Invite at least two teammates/).length).toBeGreaterThan(0);
    expect(screen.getByRole('button', { name: `Withdraw ${summary.name}. Publication ID ${serviceId}` })).toBeEnabled();
    expect(screen.queryByLabelText('Service')).toBeNull();
    expect(commands).toEqual([]);
  });

  it.each(['concurrent withdrawal', 'lost authority'] as const)('does not withdraw or prepare after a fresh read detects %s', async change => {
    const { state, row, commands } = recoveryFixture();
    const { user } = renderServices();
    const dialog = await prepare(user);
    if (change === 'concurrent withdrawal') state.work = state.work.filter(item => item.id !== serviceId);
    else row.canWithdraw = false;
    await user.click(dialog.getByRole('button', { name: 'Withdraw and prepare' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(screen.getByRole('button', { name: 'Refresh services' })).toBeEnabled());
    expect(screen.queryByLabelText('Service')).toBeNull();
    expect(commands).toEqual([]);
  });

  it('discards a pending preparation when the signed-in account changes during withdrawal', async () => {
    const { state, commands } = recoveryFixture();
    let account = owner;
    let releaseWrite!: () => void;
    const writeGate = new Promise<void>(resolve => { releaseWrite = resolve; });
    server.use(http.post(`${path}/${serviceId}/withdraw`, async ({ request }) => {
      const bodies: unknown[] = [];
      await recordCommand(request, bodies);
      commands.push({ action: `withdraw/${serviceId}`, body: bodies[0] });
      await writeGate;
      return new HttpResponse(null, { status: 204 });
    }));
    const { client, user } = renderServices(() => account);
    try {
      await user.click((await prepare(user)).getByRole('button', { name: 'Withdraw and prepare' }));
      await waitFor(() => expect(commands).toHaveLength(1));
      account = alternateOwner;
      state.accountId = account;
      state.work = [];
      state.managed = [];
      await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
      expect(await screen.findByText('You have no services to publish, review or manage.')).toBeVisible();
    } finally {
      releaseWrite();
    }
    await waitFor(() => expect(screen.getByRole('button', { name: 'Refresh services' })).toBeEnabled());
    expect(screen.queryByLabelText('Service')).toBeNull();
    expect(commands).toHaveLength(1);
  });

  it('reports the confirmed withdrawal separately if the following read fails', async () => {
    const { commands, state } = recoveryFixture({ missingReviewer: true });
    let postWriteReads = 0;
    server.use(http.get(path, () => {
      if (commands.length === 1 && ++postWriteReads === 1) return new HttpResponse(null, { status: 503 });
      return HttpResponse.json(state);
    }));
    const { user } = renderServices();
    await user.click((await prepare(user)).getByRole('button', { name: 'Withdraw and prepare' }));
    expect(await screen.findByText(/Withdrawal confirmed\. The form could not be prepared/)).toBeVisible();
    expect(postWriteReads).toBeGreaterThanOrEqual(2);
    expect(screen.queryByRole('button', { name: 'Retry action' })).toBeNull();
    expect(screen.queryByLabelText('Service')).toBeNull();
    expect(screen.queryByText(serviceId)).toBeNull();
    expect(commands).toHaveLength(1);
  });

  it('requires the old row to be absent on the read after an acknowledged withdrawal', async () => {
    const { commands, setWithdraw } = recoveryFixture();
    setWithdraw(() => new HttpResponse(null, { status: 204 }));
    const { user } = renderServices();
    await user.click((await prepare(user)).getByRole('button', { name: 'Withdraw and prepare' }));
    await waitFor(() => expect(commands).toHaveLength(1));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Refresh services' })).toBeEnabled());
    expect(screen.getByText(serviceId)).toBeVisible();
    expect(screen.getByText(/Withdrawal confirmed/)).toBeVisible();
    expect(screen.queryByLabelText('Service')).toBeNull();
    expect(commands).toHaveLength(1);
  });

  it.each([503, 200])('does not infer acknowledgement from status %s merely because the old row disappeared', async status => {
    const { state, commands, setWithdraw } = recoveryFixture();
    setWithdraw(() => {
      state.work = state.work.filter(item => item.id !== serviceId);
      return new HttpResponse(null, { status });
    });
    const { user } = renderServices();
    await user.click((await prepare(user)).getByRole('button', { name: 'Withdraw and prepare' }));
    await waitFor(() => expect(commands).toHaveLength(1));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Refresh services' })).toBeEnabled());
    expect(screen.queryByText(serviceId)).toBeNull();
    expect(screen.queryByText(/Withdrawal confirmed/)).toBeNull();
    expect(screen.queryByLabelText('Service')).toBeNull();
    expect(commands).toHaveLength(1);
  });

  it('requires an acknowledgement and retries only the exact withdrawal operation', async () => {
    const { state, commands, setWithdraw } = recoveryFixture();
    setWithdraw(() => new HttpResponse(null, { status: 503 }));
    const { user } = renderServices();
    await user.click((await prepare(user)).getByRole('button', { name: 'Withdraw and prepare' }));
    const retry = await screen.findByRole('button', { name: /Retry action/ });
    expect(screen.queryByLabelText('Service')).toBeNull();
    expect(commands).toHaveLength(1);
    setWithdraw(() => {
      state.work = state.work.filter(item => item.id !== serviceId);
      return new HttpResponse(null, { status: 204 });
    });
    await user.click(retry);
    await waitFor(() => expect(commands).toHaveLength(2));
    expect(commands[1]).toEqual(commands[0]);
    await waitFor(() => expect(screen.getByRole('button', { name: 'Refresh services' })).toBeEnabled());
    expect(commands).toHaveLength(2);
    expect(screen.queryByLabelText('Service')).toBeNull();
  });
});
