import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { DirectoryAttemptOutcome, OrganizationDirectoryStatusDto, OrganizationSharingDto, SharingInvitationDto } from '@/types/api';
import { server } from '../setup';

const owner = 'aa000000-1111-4111-a111-111111111111';
const colleague = 'bb000000-1111-4111-b111-111111111111';
const organization = { id: 'ab000000-1111-4111-a111-111111111111', name: 'Release team' };
const spaceId = 'cc000000-1111-4111-c111-111111111111';
const bindingId = 'dd000000-1111-4111-d111-111111111111';
const spaceName = 'Runbooks';
const path = '/api/organization-sharing';
const csrfCookie = '__Host-XSRF-TOKEN=synthetic-sharing-csrf; path=/; Secure';
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const checkedAt = '2026-12-18T10:00:00Z';
const observedAt = '2026-12-16T12:00:00Z';
const validUntil = '2026-12-17T12:00:00Z';
const finishedAt = '2026-12-18T09:59:00Z';

function directoryStatus(outcome: DirectoryAttemptOutcome = 'noChanges'): OrganizationDirectoryStatusDto {
  return {
    checkedAt,
    snapshot: { observedAt, validUntil, state: 'stale' },
    lastAttempt: { finishedAt, outcome },
  };
}

function invite(index: number): SharingInvitationDto {
  return {
    id: `${String(index).padStart(8, '0')}-1111-4111-a111-111111111111`,
    spaceId,
    spaceName,
    organizationId: organization.id,
    organizationName: organization.name,
    recipientId: colleague,
    status: 'pending',
    expiresAt: new Date(Date.now() + 7 * 24 * 60 * 60 * 1_000).toISOString(),
  };
}

function overview(accountId: string): OrganizationSharingDto {
  return { accountId, organizations: [], ownedSpaces: [], sent: [], received: [] };
}

function signedInAs(accountId: string) {
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: accountId,
      displayName: 'Synthetic Account',
      primaryEmail: 'synthetic@example.test',
      providers: [],
      pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
  );
}

function renderRoute(initialEntry = '/app/account/sharing', client = new QueryClient({
  defaultOptions: { queries: { retry: false } },
})) {
  const router = createRouter({
    routeTree,
    basepath: '/app',
    history: createMemoryHistory({ initialEntries: [initialEntry] }),
  });
  render(
    <ThemeProvider>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  return { client, router };
}

async function recordCommand(request: Request, commands: unknown[]) {
  expect(request.url).not.toContain('?');
  expect(request.credentials).toBe('same-origin');
  expect(request.headers.get('x-xsrf-token')).toBe('synthetic-sharing-csrf');
  expect(request.headers.get('content-type')).toContain('application/json');
  commands.push(await request.json());
}

afterEach(() => {
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure';
  act(() => setLanguage('auto'));
  vi.restoreAllMocks();
});

describe('Account → Team sharing', () => {
  it('enables sharing, invites one account, revokes its assignment and turns sharing off', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner.replaceAll('-', '').toUpperCase());
    const state = overview(owner);
    const space = { spaceId, name: spaceName, organizationId: null as string | null, bindingId: null as string | null };
    state.ownedSpaces.push(space);
    const commands: unknown[] = [];
    const invited = invite(1);

    server.use(
      http.get(path, ({ request }) => {
        expect(request.cache).toBe('no-store');
        return HttpResponse.json(state);
      }),
      http.post(`${path}/spaces/${spaceId}/enable`, async ({ request }) => {
        await recordCommand(request, commands);
        if (!state.organizations.length) state.organizations.push(organization);
        space.organizationId = organization.id;
        space.bindingId = bindingId;
        return new HttpResponse(null, { status: 204 });
      }),
      http.post(`${path}/spaces/${spaceId}/invite`, async ({ request }) => {
        await recordCommand(request, commands);
        state.sent.push(invited);
        return new HttpResponse(null, { status: 204 });
      }),
      http.post(`${path}/invitations/${invited.id}/revoke`, async ({ request }) => {
        await recordCommand(request, commands);
        state.sent = [];
        return new HttpResponse(null, { status: 204 });
      }),
      http.post(`${path}/spaces/${spaceId}/disable`, async ({ request }) => {
        await recordCommand(request, commands);
        space.organizationId = null;
        space.bindingId = null;
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { client, router } = renderRoute('/app/account/profile');
    await user.click(await screen.findByRole('link', { name: 'Team sharing' }));
    expect(router.state.location.pathname).toBe('/account/sharing');
    await user.type(await screen.findByRole('textbox', { name: 'Organization name' }), organization.name);
    await user.click(screen.getByRole('button', { name: 'Enable sharing' }));
    const recipient = await screen.findByRole('textbox', { name: 'Colleague’s account ID' });
    await user.type(recipient, 'colleague@example.test');
    await user.click(screen.getByRole('button', { name: 'Send invitation' }));
    expect(screen.getByRole('alert')).toHaveTextContent('Enter the account ID');
    expect(commands).toHaveLength(1);

    await user.clear(recipient);
    await user.type(recipient, ` ${colleague.replaceAll('-', '').toUpperCase()} `);
    await user.click(screen.getByRole('button', { name: 'Send invitation' }));
    expect(await screen.findByText('Pending', { exact: true })).toBeVisible();
    const expiration = screen.getByText('Expires').querySelector('time');
    expect(expiration).toHaveAttribute('datetime', invited.expiresAt);
    expect(screen.getByRole('button', { name: 'Turn off sharing' })).toBeDisabled();

    // A later read can show a recipient who accepted in a different browser session.
    invited.status = 'accepted';
    invited.expiresAt = null;
    await act(() => client.invalidateQueries({ queryKey: ['organization-sharing'] }));
    expect(await screen.findByText('Accepted', { exact: true })).toBeVisible();
    const revoke = screen.getByRole('button', { name: 'Revoke assignment' });
    await user.click(revoke);
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(revoke).toHaveFocus());
    expect(commands).toHaveLength(2);
    await user.click(screen.getByRole('button', { name: 'Revoke assignment' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke assignment' }));
    expect(await screen.findByText('No invitations or assignments for this Space.')).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Turn off sharing' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Turn off sharing' }));
    expect(await screen.findByText('Sharing is off.')).toBeVisible();
    await user.selectOptions(screen.getByRole('combobox', { name: 'Organization' }), organization.id);
    await user.click(screen.getByRole('button', { name: 'Enable sharing' }));
    expect(await screen.findByText(organization.name)).toBeVisible();
    expect(commands).toEqual([
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationName: organization.name },
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationId: organization.id, bindingId, recipientId: colleague },
      { accountId: owner, operationId: expect.stringMatching(uuid) },
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationId: organization.id, bindingId },
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationId: organization.id },
    ]);
  });

  it('copies the recipient’s ID, accepts and declines from the recipient account, and blocks expired invites', async () => {
    const user = userEvent.setup();
    const copy = vi.spyOn(navigator.clipboard, 'writeText');
    document.cookie = csrfCookie;
    signedInAs(colleague);
    const state = overview(colleague);
    const accepted = invite(2);
    const declined = { ...invite(3), spaceName: 'QA' };
    const expired = { ...invite(4), spaceName: 'Old Space', expiresAt: '2020-01-01T00:00:00Z' };
    state.received.push(accepted, declined, expired);
    const commands: unknown[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/invitations/${accepted.id}/accept`, async ({ request }) => {
        await recordCommand(request, commands);
        accepted.status = 'accepted';
        accepted.expiresAt = null;
        return new HttpResponse(null, { status: 204 });
      }),
      http.post(`${path}/invitations/${declined.id}/decline`, async ({ request }) => {
        await recordCommand(request, commands);
        state.received = [accepted, expired];
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Copy account ID' }));
    expect(copy).toHaveBeenCalledWith(colleague);
    expect(await screen.findByText('Account ID copied.')).toBeVisible();
    const expiredRow = screen.getByText('Old Space').closest('li')!;
    expect(within(expiredRow).getByText('Expired', { exact: true })).toBeVisible();
    expect(within(expiredRow).queryByRole('button', { name: 'Accept invitation' })).toBeNull();
    await user.click(within(screen.getByText(spaceName).closest('li')!).getByRole('button', { name: 'Accept invitation' }));
    expect(await screen.findByText('Active assignment')).toBeVisible();
    await user.click(within(screen.getByText('QA').closest('li')!).getByRole('button', { name: 'Decline' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Decline invitation' }));
    expect(await screen.findByText('Invitation declined.')).toBeVisible();
    expect(screen.queryByText('QA')).toBeNull();
    expect(commands).toEqual([
      { accountId: colleague, operationId: expect.stringMatching(uuid) },
      { accountId: colleague, operationId: expect.stringMatching(uuid) },
    ]);
  });

  it('hides the tab when sharing is disabled and explains a direct visit', async () => {
    signedInAs(owner);
    server.use(http.get(path, () => new HttpResponse(null, { status: 404 })));
    renderRoute();
    expect(await screen.findByText('Team sharing is unavailable here.')).toBeVisible();
    expect(screen.queryByRole('link', { name: 'Team sharing' })).toBeNull();
    expect(screen.getByRole('link', { name: 'CLI Tokens' })).toBeVisible();
  });

  it('offers cleanup without inviting again when an owned binding requires a reset', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const state = overview(owner);
    const assignment: SharingInvitationDto = { ...invite(5), status: 'accepted', expiresAt: null };
    state.ownedSpaces.push({ spaceId, name: spaceName, organizationId: organization.id, bindingId, needsReset: true });
    state.sent.push(assignment);
    const commands: unknown[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/invitations/${assignment.id}/revoke`, async ({ request }) => {
        await recordCommand(request, commands);
        state.sent = [];
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    expect(await screen.findByText('Sharing suspended')).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Send invitation' })).toBeNull();
    expect(screen.queryByRole('textbox', { name: 'Colleague’s account ID' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Turn off sharing' })).toBeDisabled();
    expect(screen.getByText('Accepted', { exact: true })).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Revoke assignment' }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke assignment' }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Turn off sharing' })).toBeEnabled());
    expect(commands).toEqual([{ accountId: owner, operationId: expect.stringMatching(uuid) }]);
  });

  it('warns that withdrawing an invitation also revokes an assignment accepted in the meantime', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const state = overview(owner);
    const pending = invite(9);
    state.organizations.push(organization);
    state.ownedSpaces.push({ spaceId, name: spaceName, organizationId: organization.id, bindingId });
    state.sent.push(pending);
    const commands: unknown[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/invitations/${pending.id}/revoke`, async ({ request }) => {
        await recordCommand(request, commands);
        expect(pending.status).toBe('accepted');
        state.sent = [];
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Withdraw invitation' }));
    const dialog = within(screen.getByRole('dialog'));
    expect(dialog.getByText(/if the colleague accepts before withdrawal completes/i)).toBeVisible();
    pending.status = 'accepted';
    await user.click(dialog.getByRole('button', { name: 'Withdraw invitation' }));
    expect(await screen.findByText('Invitation and any resulting Space assignment revoked.')).toBeVisible();
    expect(commands).toEqual([{ accountId: owner, operationId: expect.stringMatching(uuid) }]);
  });

  it('keeps the entry discoverable during SSO reauthentication', async () => {
    signedInAs(owner);
    server.use(http.get(path, () => new HttpResponse(null, { status: 403 })));
    renderRoute();
    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toHaveAttribute(
      'href', '/signin/korat?returnUrl=%2Fapp%2Faccount%2Fsharing',
    );
    expect(screen.getByRole('link', { name: 'Team sharing' })).toBeVisible();
    expect(screen.queryByText(owner)).toBeNull();
  });

  it('rejects overview data from another account without rendering it', async () => {
    signedInAs(owner);
    server.use(http.get(path, () => HttpResponse.json({
      ...overview(colleague),
      received: [invite(6)],
      organizations: [{ ...organization, directory: directoryStatus() }],
    })));
    renderRoute();
    expect(await screen.findByText('Sign in to view your team sharing details.')).toBeVisible();
    expect(screen.queryByText(colleague)).toBeNull();
    expect(screen.queryByText(spaceName)).toBeNull();
    expect(screen.queryByRole('region', { name: 'Employee directory status' })).toBeNull();
    expect(screen.queryByRole('link', { name: 'Team sharing' })).toBeNull();
  });

  it('waits for the current browser session before displaying a cached overview', async () => {
    signedInAs(owner);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['organization-sharing', owner], {
      ...overview(owner),
      received: [{ ...invite(7), spaceName: 'Previous session’s Space' }],
    });
    let requested = false;
    let completeRequest!: () => void;
    const pending = new Promise<void>((resolve) => { completeRequest = resolve; });
    server.use(http.get(path, async () => {
      requested = true;
      await pending;
      return new HttpResponse(null, { status: 401 });
    }));

    renderRoute('/app/account/sharing', client);
    try {
      await waitFor(() => expect(requested).toBe(true));
      expect(screen.getByText('Loading team sharing…')).toBeVisible();
      expect(screen.queryByText('Previous session’s Space')).toBeNull();
    } finally {
      completeRequest();
    }
    expect(await screen.findByText('Sign in to view your team sharing details.')).toBeVisible();
  });

  it('reuses one operation ID after an ambiguous write failure and refreshes after a conflict', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(colleague);
    const state = overview(colleague);
    const pending = invite(8);
    state.organizations.push({ id: owner, name: 'Other company', directory: directoryStatus() });
    state.received.push(pending);
    const commands: unknown[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/invitations/${pending.id}/accept`, async ({ request }) => {
        await recordCommand(request, commands);
        if (commands.length === 1) return new HttpResponse(null, { status: 503 });
        state.received = [];
        return new HttpResponse(null, { status: 409 });
      }),
    );
    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Accept invitation' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Could not confirm the result');
    expect(screen.getByRole('button', { name: 'Refresh status' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Accept invitation' })).toBeDisabled();
    await user.click(screen.getByRole('button', { name: 'Retry action' }));
    expect(await screen.findByText('You have no invitations or shared Space assignments.')).toBeVisible();
    expect(screen.getByRole('alert')).toHaveTextContent('This item has changed');
    expect(commands).toHaveLength(2);
    expect(commands[0]).toEqual(commands[1]);
  });
});

describe('Account → Employee directory status', () => {
  it('distinguishes equal organization names and reports source, check and attempt times independently', async () => {
    signedInAs(owner);
    const secondId = 'ab000000-1111-4111-a111-222222222222';
    const currentUntil = '2026-12-19T12:00:00Z';
    const state = overview(owner);
    state.organizations = [
      { ...organization, directory: directoryStatus() },
      { id: secondId, name: organization.name, directory: {
        checkedAt,
        snapshot: { observedAt, validUntil: currentUntil, state: 'current' },
      } },
      { id: 'ab000000-1111-4111-a111-333333333333', name: 'Local only', directory: null },
      { id: 'ab000000-1111-4111-a111-444444444444', name: 'Older server shape' },
    ];
    let reads = 0;
    server.use(http.get(path, ({ request }) => {
      reads++;
      expect(request.cache).toBe('no-store');
      return HttpResponse.json(state);
    }));

    renderRoute();
    const section = within(await screen.findByRole('region', { name: 'Employee directory status' }));
    expect(section.getAllByRole('heading', { name: organization.name })).toHaveLength(2);
    expect(section.getAllByRole('listitem')).toHaveLength(2);
    expect(section.queryByText('Local only')).toBeNull();
    expect(section.queryByText('Older server shape')).toBeNull();
    expect(section.getByText(/only the last finished attempt on this server/i)).toHaveTextContent('cleared on restart');

    const first = section.getByText(organization.id).closest('li')!;
    expect(within(first).getByText('Stale at check')).toBeVisible();
    expect(within(first).getByText('Stale at check').closest('p')?.querySelector('svg[aria-hidden="true"]')).not.toBeNull();
    expect(within(first).getByText('No export was offered')).toBeVisible();
    expect(within(first).getByText('No export was offered').closest('p')?.querySelector('svg')).toBeNull();
    expect(within(first).getByText('Ask your directory operator for a fresh verified export.')).toBeVisible();
    expect(Array.from(first.querySelectorAll('time'), element => element.getAttribute('datetime'))).toEqual([
      checkedAt, observedAt, validUntil, finishedAt,
    ]);
    const second = section.getByText(secondId).closest('li')!;
    expect(within(second).getByText('Current at check')).toBeVisible();
    expect(within(second).getByText('Current at check').closest('p')?.querySelector('svg')).toBeNull();
    expect(within(second).getByText('No finished attempt recorded.')).toBeVisible();
    expect(Array.from(second.querySelectorAll('time'), element => element.getAttribute('datetime'))).toEqual([
      checkedAt, observedAt, currentUntil,
    ]);
    expect(section.getAllByRole('button')).toEqual([section.getByRole('button', { name: 'Refresh status' })]);
    expect(reads).toBe(1);
  });

  it('renders each bounded outcome and keeps an unconfirmed snapshot separate from the attempt', async () => {
    signedInAs(owner);
    const examples = [
      ['unavailable', 'Automation approval unavailable', 'Ask your operator to check the automation approval.'],
      ['notIncluded', 'Automation was not included in approval', 'Ask your operator to check the automation approval.'],
      ['notYetActive', 'Approval was not yet active', 'Ask your operator to check the automation approval.'],
      ['expired', 'Approval expired', 'Ask your operator to check the automation approval.'],
      ['revoked', 'Approval revoked', 'Ask your operator to check the automation approval.'],
      ['noChanges', 'No export was offered', 'Ask your directory operator for a fresh verified export.'],
      ['completed', 'Attempt completed', 'Check the source data observation time.'],
      ['invalidExport', 'Approved export rejected', 'Ask your operator to check the approved export.'],
      ['sourceUnavailable', 'Export source unavailable', 'Ask your operator to check the export source.'],
      ['writeUnconfirmed', 'Write unconfirmed', 'Ask your operator to reconcile the same operation before restarting automation.'],
    ] as const satisfies ReadonlyArray<readonly [DirectoryAttemptOutcome, string, string]>;
    const state = overview(owner);
    state.organizations = examples.map(([outcome], index) => ({
      id: `ab000000-1111-4111-a111-${String(index).padStart(12, '0')}`,
      name: `Test org ${index}`,
      directory: {
        checkedAt,
        snapshot: index === 6 ? {
          observedAt: '2026-12-18T11:00:00Z', validUntil: '2026-12-19T11:00:00Z', state: 'unconfirmed',
        } : null,
        lastAttempt: { finishedAt, outcome },
      },
    }));
    server.use(http.get(path, () => HttpResponse.json(state)));

    renderRoute();
    const section = within(await screen.findByRole('region', { name: 'Employee directory status' }));
    for (const [index, [, label, action]] of examples.entries()) {
      const item = within(section.getByRole('heading', { name: `Test org ${index}` }).closest('li')!);
      expect(item.getByText(label)).toBeVisible();
      const icon = item.getByText(label).closest('p')?.querySelector('svg[aria-hidden="true"]');
      if (index === 5 || index === 6) expect(icon).toBeNull();
      else expect(icon).not.toBeNull();
      expect(item.getByText(action)).toBeVisible();
      expect(item.getByText(index === 6 ? 'Freshness unconfirmed' : 'No snapshot recorded.')).toBeVisible();
      if (index !== 6) expect(item.queryByText('Check the source data observation time.')).toBeNull();
    }
    expect(section.getByText('Ask your operator to check the source timestamp and server clock.')).toBeVisible();
  });

  it('recommends a new read if an attempt completed before its snapshot was visible', async () => {
    signedInAs(owner);
    server.use(http.get(path, () => HttpResponse.json({
      ...overview(owner), organizations: [{
        ...organization, directory: { checkedAt, lastAttempt: { finishedAt, outcome: 'completed' } },
      }],
    })));
    renderRoute();
    const section = within(await screen.findByRole('region', { name: 'Employee directory status' }));
    expect(section.getByText('No snapshot recorded.')).toBeVisible();
    expect(section.getByText('Refresh or ask your operator to check the attempt.')).toBeVisible();
    expect(section.queryByText('Check the source data observation time.')).toBeNull();
  });

  it('does not render a directory section for organizations without reported status', async () => {
    signedInAs(owner);
    server.use(http.get(path, () => HttpResponse.json({
      ...overview(owner), organizations: [organization, { ...organization, id: colleague, directory: null }],
    })));

    renderRoute();
    expect(await screen.findByText(owner)).toBeVisible();
    expect(screen.queryByRole('region', { name: 'Employee directory status' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Refresh status' })).toBeNull();
  });

  it('refreshes the same overview and removes the previous status while role loss is being checked', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    let reads = 0;
    let complete!: () => void;
    const pending = new Promise<void>(resolve => { complete = resolve; });
    server.use(http.get(path, async () => {
      reads++;
      if (reads === 1) return HttpResponse.json({
        ...overview(owner), organizations: [{ ...organization, directory: directoryStatus() }],
      });
      await pending;
      return HttpResponse.json(overview(owner));
    }));

    renderRoute();
    try {
      await user.click(await screen.findByRole('button', { name: 'Refresh status' }));
      await waitFor(() => expect(reads).toBe(2));
      expect(screen.getByText('Loading team sharing…')).toBeVisible();
      expect(screen.queryByText(organization.name)).toBeNull();
      expect(screen.queryByText(organization.id)).toBeNull();
      expect(screen.queryByText('Stale at check')).toBeNull();
    } finally {
      complete();
    }
    expect(await screen.findByText(owner)).toBeVisible();
    expect(screen.queryByRole('region', { name: 'Employee directory status' })).toBeNull();
    expect(reads).toBe(2);
  });

  it('hides the previous status after a failed refresh and displays only the successful retry result', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    let reads = 0;
    server.use(http.get(path, () => {
      reads++;
      if (reads === 2) return new HttpResponse(null, { status: 503 });
      return HttpResponse.json({
        ...overview(owner), organizations: [{ ...organization, directory: directoryStatus(reads === 1 ? 'noChanges' : 'completed') }],
      });
    }));

    renderRoute();
    expect(await screen.findByText('No export was offered')).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Refresh status' }));
    expect(await screen.findByText('Could not load team sharing.')).toBeVisible();
    expect(screen.queryByRole('region', { name: 'Employee directory status' })).toBeNull();
    expect(screen.queryByText(organization.id)).toBeNull();
    expect(screen.queryByText('No export was offered')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Reload team sharing' }));
    expect(await screen.findByText('Attempt completed')).toBeVisible();
    expect(screen.queryByText('No export was offered')).toBeNull();
    expect(reads).toBe(3);
  });

  it('disables directory refresh until a sharing mutation and its post-write read finish', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const state = overview(owner);
    state.organizations.push({ ...organization, directory: directoryStatus() });
    const invitation = invite(10);
    state.received.push(invitation);
    let reads = 0;
    let writing = false;
    let complete!: () => void;
    const pending = new Promise<void>(resolve => { complete = resolve; });
    server.use(
      http.get(path, () => {
        reads++;
        return HttpResponse.json(state);
      }),
      http.post(`${path}/invitations/${invitation.id}/accept`, async () => {
        writing = true;
        await pending;
        invitation.status = 'accepted';
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    try {
      await user.click(await screen.findByRole('button', { name: 'Accept invitation' }));
      await waitFor(() => expect(writing).toBe(true));
      const refresh = screen.getByRole('button', { name: 'Refresh status' });
      expect(refresh).toBeDisabled();
      await user.click(refresh);
      expect(reads).toBe(1);
    } finally {
      complete();
    }
    expect(await screen.findByText('Invitation accepted.')).toBeVisible();
    expect(screen.getByRole('button', { name: 'Refresh status' })).toBeEnabled();
    expect(reads).toBe(2);
  });

  it('does not render the former account’s status as the new account overview is read', async () => {
    signedInAs(owner);
    let currentAccount = owner;
    let requestedNewAccount = false;
    let complete!: () => void;
    const pending = new Promise<void>(resolve => { complete = resolve; });
    server.use(http.get(path, async () => {
      if (currentAccount === owner) return HttpResponse.json({
        ...overview(owner), organizations: [{ ...organization, directory: directoryStatus() }],
      });
      requestedNewAccount = true;
      await pending;
      return HttpResponse.json(overview(colleague));
    }));

    const { client } = renderRoute();
    await screen.findByRole('region', { name: 'Employee directory status' });
    currentAccount = colleague;
    signedInAs(colleague);
    try {
      await act(() => client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
      await waitFor(() => expect(requestedNewAccount).toBe(true));
      expect(screen.queryByText(organization.name)).toBeNull();
      expect(screen.queryByText(organization.id)).toBeNull();
      expect(screen.queryByRole('region', { name: 'Employee directory status' })).toBeNull();
    } finally {
      complete();
    }
    expect(await screen.findByText(colleague)).toBeVisible();
    expect(screen.queryByRole('region', { name: 'Employee directory status' })).toBeNull();
  });

  it('renders a generic message for unknown status values or malformed timestamps without raw details', async () => {
    signedInAs(owner);
    server.use(http.get(path, () => HttpResponse.json({
      ...overview(owner), organizations: [{ ...organization, directory: {
        checkedAt: 'unexpected internal error',
        snapshot: { observedAt, validUntil, state: 'unknownState' },
        lastAttempt: { finishedAt, outcome: 'unknownOutcomeCode' },
      } }],
    })));

    renderRoute();
    const section = within(await screen.findByRole('region', { name: 'Employee directory status' }));
    expect(section.getByText('Freshness unconfirmed')).toBeVisible();
    expect(section.getByText('Outcome unknown')).toBeVisible();
    expect(section.getByText('Unknown')).toBeVisible();
    expect(screen.queryByText('unknownState')).toBeNull();
    expect(screen.queryByText('unknownOutcomeCode')).toBeNull();
    expect(screen.queryByText('unexpected internal error')).toBeNull();
  });

  it('localizes status, actionable messages and timestamps in Russian and Spanish', async () => {
    setLanguage('ru');
    signedInAs(owner);
    server.use(http.get(path, () => HttpResponse.json({
      ...overview(owner), organizations: [{ ...organization, directory: directoryStatus('writeUnconfirmed') }],
    })));

    renderRoute();
    const russian = within(await screen.findByRole('region', { name: 'Состояние каталога сотрудников' }));
    expect(russian.getByRole('button', { name: 'Обновить состояние' })).toBeVisible();
    expect(russian.getByText('Устарел на момент проверки')).toBeVisible();
    expect(russian.getByText('Запись не подтверждена')).toBeVisible();
    expect(russian.getByText(/сверить результат той же операции/)).toBeVisible();
    expect(russian.queryByText(/свежую проверенную выгрузку/)).toBeNull();
    const russianTimes = Array.from(russian.getByText(organization.id).closest('li')!.querySelectorAll('time'), time => time.textContent);

    act(() => setLanguage('es'));
    const spanish = within(screen.getByRole('region', { name: 'Estado del directorio de empleados' }));
    expect(spanish.getByRole('button', { name: 'Actualizar estado' })).toBeVisible();
    expect(spanish.getByText('Caducada al comprobar')).toBeVisible();
    expect(spanish.getByText('Escritura sin confirmar')).toBeVisible();
    expect(spanish.getByText(/concilie la misma operación/)).toBeVisible();
    const spanishTimes = Array.from(spanish.getByText(organization.id).closest('li')!.querySelectorAll('time'), time => time.textContent);
    expect(spanishTimes).not.toEqual(russianTimes);
  });
});
