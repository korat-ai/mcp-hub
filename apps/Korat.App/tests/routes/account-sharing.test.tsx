import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { accountNavMessages } from '@/i18n/accountNav';
import { publicationMessages } from '@/i18n/publication';
import { sharingMessages } from '@/i18n/sharing';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { DirectoryAttemptOutcome, OrganizationDirectoryStatusDto, OrganizationSharingDto, SharingInvitationDto, SharingRemovalEntry, SharingRemovalSummary } from '@/types/api';
import { server } from '../setup';

const owner = 'aa000000-1111-4111-a111-111111111111';
const colleague = 'bb000000-1111-4111-b111-111111111111';
const organization = { id: 'ab000000-1111-4111-a111-111111111111', name: 'Release team' };
const spaceId = 'cc000000-1111-4111-c111-111111111111';
const secondSpaceId = 'cc000000-1111-4111-c111-111111111112';
const bindingId = 'dd000000-1111-4111-d111-111111111111';
const newBindingId = 'dd000000-1111-4111-d111-111111111112';
const spaceName = 'Runbooks';
const path = '/api/organization-sharing';
const removals = `${path}/removals/${bindingId}`;
const closedAt = '2026-12-16T10:05:00Z';
const completedAt = '2026-12-16T10:06:00Z';
const assignmentId = '1a000000-1111-4111-a111-111111111111';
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

function spaceAction(action: string, spaceIdLabel: string, id: string, name = spaceName) {
  return (accessibleName: string) => accessibleName.startsWith(action)
    && accessibleName.includes(name)
    && accessibleName.includes(`${spaceIdLabel}: ${id}`);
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

function ownerOverview(accountId = owner, organizationId = organization.id): OrganizationSharingDto {
  return {
    ...overview(accountId),
    organizations: [{ ...organization, id: organizationId }],
    ownedSpaces: [{ spaceId, name: spaceName, organizationId, bindingId }],
  };
}

const summary: SharingRemovalSummary = {
  assignmentId,
  recipientName: 'Anna',
  closedAt,
  status: 'pending',
  issuanceCount: 65,
  serviceCount: 2,
};

const completedEntry: SharingRemovalEntry = {
  serviceName: 'Metrics directory',
  clientName: 'Desktop app',
  issuedAt: '2026-12-15T08:00:00Z',
  status: 'completed',
  checkedAt: completedAt,
  completedAt,
};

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
  vi.restoreAllMocks();
  act(() => setLanguage('auto'));
});

describe('Account → Team sharing', () => {
  it.each(['en', 'ru', 'es'] as const)('keeps one localized Account heading across its tabs in %s', async locale => {
    setLanguage(locale);
    signedInAs(owner);
    server.use(
      http.get(path, () => HttpResponse.json(overview(owner))),
      http.get(`${path}/services`, () => HttpResponse.json({ accountId: owner, managed: [], work: [], catalog: [] })),
      http.get('/api/auth/sessions', () => HttpResponse.json([])),
      http.get('/api/cli/tokens', () => HttpResponse.json([])),
    );
    const t = accountNavMessages[locale];
    const user = userEvent.setup();
    const { router } = renderRoute('/app/account/profile');
    const expectHeading = () => {
      const heading = screen.getByRole('heading', { level: 1, name: t.account });
      expect(heading).toBeVisible();
      expect(screen.getAllByRole('heading', { level: 1 })).toEqual([heading]);
    };
    await screen.findByText('Synthetic Account');
    expectHeading();
    for (const label of [t.security, t.cliTokens, sharingMessages[locale].title]) {
      await user.click(await screen.findByRole('link', { name: label }));
      await waitFor(() => expect(screen.getByRole('link', { name: label })).toHaveAttribute('aria-current', 'page'));
      expectHeading();
    }
    await act(() => router.navigate({ to: '/account/services' }));
    await screen.findByRole('heading', { name: sharingMessages[locale].services });
    expectHeading();
  });

  it('enables sharing, invites one account, revokes its assignment and turns sharing off', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner.replaceAll('-', '').toUpperCase());
    const state = overview(owner);
    const space = { spaceId, name: spaceName, organizationId: null as string | null, bindingId: null as string | null };
    state.ownedSpaces.push(space);
    const commands: unknown[] = [];
    const invited = invite(1);
    let historyReads = 0;
    let enables = 0;

    server.use(
      http.get(path, ({ request }) => {
        expect(request.cache).toBe('no-store');
        return HttpResponse.json(state);
      }),
      http.get(removals, () => {
        historyReads++;
        return HttpResponse.json({ items: state.sent.length ? [] : [summary] });
      }),
      http.get(`${path}/removals/${newBindingId}`, () => HttpResponse.json({ items: [] })),
      http.post(`${path}/spaces/${spaceId}/enable`, async ({ request }) => {
        await recordCommand(request, commands);
        if (!state.organizations.length) state.organizations.push(organization);
        space.organizationId = organization.id;
        space.bindingId = enables++ === 0 ? bindingId : newBindingId;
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
    const disable = spaceAction('Turn off sharing', 'Space ID', spaceId);
    expect(screen.getByRole('button', { name: disable })).toBeDisabled();

    // A later read can show a recipient who accepted in a different browser session.
    invited.status = 'accepted';
    invited.expiresAt = null;
    await act(() => client.invalidateQueries({ queryKey: ['organization-sharing'] }));
    expect(await screen.findByText('Accepted', { exact: true })).toBeVisible();
    expect(historyReads).toBe(0);
    await user.click(screen.getByRole('button', { name: 'Access removal history' }));
    expect(await screen.findByText('No removals recorded for this Space.')).toBeVisible();
    const revokeName = `Revoke assignment Account ID: ${colleague} Space: ${spaceName} Space ID: ${spaceId}`;
    const revoke = screen.getByRole('button', { name: revokeName });
    await user.click(revoke);
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(revoke).toHaveFocus());
    expect(commands).toHaveLength(2);
    await user.click(screen.getByRole('button', { name: revokeName }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke assignment' }));
    expect(await screen.findByText('No invitations or assignments for this Space.')).toBeVisible();
    expect(await screen.findByRole('button', { name: /Anna/ })).toBeVisible();
    expect(historyReads).toBeGreaterThanOrEqual(2);
    const readsBeforeConfirmation = historyReads;
    await user.click(screen.getByRole('button', { name: disable }));
    const disableDialog = screen.getByRole('dialog', { name: 'Turn off sharing for Runbooks?' });
    expect(disableDialog).toHaveAccessibleDescription(/lose access to.*removal history.*turning sharing back on.*won’t restore.*check it.*before turning off sharing/i);
    act(() => setLanguage('ru'));
    expect(disableDialog).toHaveAccessibleDescription(/история отключений.*станет недоступна.*прежние записи не вернутся.*сверьте его в истории до отключения/i);
    act(() => setLanguage('es'));
    expect(disableDialog).toHaveAccessibleDescription(/perderás acceso al historial.*no se recuperarán.*consúltalo en el historial antes de desactivar/i);
    act(() => setLanguage('en'));
    expect(historyReads).toBe(readsBeforeConfirmation);
    await user.click(within(disableDialog).getByRole('button', { name: 'Turn off sharing' }));
    expect(await screen.findByText('Sharing is off.')).toBeVisible();
    const organizationSelect = screen.getByRole('combobox', { name: 'Organization' });
    expect(within(organizationSelect).getByRole('option', { name: organization.name })).toHaveValue(organization.id);
    await user.selectOptions(organizationSelect, organization.id);
    await user.click(screen.getByRole('button', { name: 'Enable sharing' }));
    expect(await screen.findByText(organization.name)).toBeVisible();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    expect(await screen.findByText('No removals recorded for this Space.')).toBeVisible();
    expect(screen.queryByText('Anna')).toBeNull();
    expect(historyReads).toBe(readsBeforeConfirmation);
    expect(commands).toEqual([
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationName: organization.name },
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationId: organization.id, bindingId, recipientId: colleague },
      { accountId: owner, operationId: expect.stringMatching(uuid) },
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationId: organization.id, bindingId },
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationId: organization.id },
    ]);
  });

  it.each(['en', 'ru', 'es'] as const)('identifies the selected same-name organization before and after enabling sharing in %s', async locale => {
    setLanguage(locale);
    const t = sharingMessages[locale];
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);

    // The IDs have the same prefix and differ only in the final character.
    const secondOrganization = { ...organization, id: 'ab000000-1111-4111-a111-111111111112' };
    const uniqueOrganization = { id: 'ab000000-1111-4111-a111-111111111113', name: 'QA team' };
    const state = overview(owner);
    state.organizations = [organization, secondOrganization, uniqueOrganization];
    state.ownedSpaces = [
      { spaceId, name: spaceName, organizationId: null, bindingId: null },
      { spaceId: secondSpaceId, name: spaceName, organizationId: null, bindingId: null },
    ];
    const commands: unknown[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/spaces/${secondSpaceId}/enable`, async ({ request }) => {
        await recordCommand(request, commands);
        state.ownedSpaces[1] = { spaceId: secondSpaceId, name: spaceName, organizationId: secondOrganization.id, bindingId };
        // A fresh server response can list the organizations in a different order.
        state.organizations = [secondOrganization, uniqueOrganization, organization];
        return new HttpResponse(null, { status: 204 });
      }),
      http.post(`${path}/spaces/${secondSpaceId}/invite`, async ({ request }) => {
        await recordCommand(request, commands);
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { client } = renderRoute();
    const getCard = (id: string) => within(screen.getByText(id, { exact: true }).closest<HTMLElement>('[data-slot="card"]')!);
    await screen.findByText(secondSpaceId, { exact: true });
    const card = getCard(secondSpaceId);
    const select = card.getByRole('combobox', { name: t.organization });
    const idLabel = t.organizationId;
    for (const { id, name } of [uniqueOrganization, organization, secondOrganization]) {
      const option = within(select).getByRole('option', {
        name: label => label.includes(name) && label.includes(id),
      });
      expect(option).toHaveValue(id);
      await user.selectOptions(select, option);
      expect(select).toHaveAccessibleDescription(`${idLabel}: ${id}`);
      expect(card.getByText(id, { exact: true })).toBeVisible();
    }
    expect(commands).toEqual([]);

    await user.click(card.getByRole('button', { name: t.enableSharing }));
    await screen.findByText(t.sharingEnabled);
    await waitFor(() => expect(getCard(secondSpaceId).getByRole('textbox', { name: t.colleagueAccountId })).toBeEnabled());
    const expectSelectedHeader = () => {
      const heading = getCard(secondSpaceId).getByRole('heading', { name: spaceName });
      const header = heading.closest<HTMLElement>('[data-slot="card-header"]')!;
      expect(header).toBeVisible();
      expect(header).toHaveTextContent(organization.name);
      expect(header).toHaveTextContent(`${idLabel}: ${secondOrganization.id}`);
      expect(header).toHaveTextContent(`${publicationMessages[locale].bindingId}: ${bindingId}`);
      expect(header).not.toHaveTextContent(organization.id);
      expect(getCard(spaceId).getByText(t.sharingOff)).toBeVisible();
    };
    expectSelectedHeader();

    state.organizations = [organization, uniqueOrganization, secondOrganization];
    await act(() => client.invalidateQueries({ queryKey: ['organization-sharing'] }));
    await waitFor(expectSelectedHeader);

    state.organizations = [secondOrganization];
    await act(() => client.invalidateQueries({ queryKey: ['organization-sharing'] }));
    // Wait for the other Space's selector to render the single choice.
    await waitFor(() => expect(getCard(spaceId).getByRole('option', { name: secondOrganization.name }))
      .toHaveValue(secondOrganization.id));
    expectSelectedHeader();

    const shared = getCard(secondSpaceId);
    await user.type(shared.getByRole('textbox', { name: t.colleagueAccountId }), colleague);
    await user.click(shared.getByRole('button', { name: t.sendInvitation }));
    expect(await screen.findByText(t.invitationSent)).toBeVisible();
    expect(commands).toEqual([
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationId: secondOrganization.id },
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationId: secondOrganization.id, bindingId, recipientId: colleague },
    ]);
  });

  it('keeps a selection across a reorder but clears a removed organization before submission', async () => {
    signedInAs(owner);
    const other = { ...organization, id: 'ab000000-1111-4111-a111-111111111112' };
    const state = overview(owner);
    state.organizations = [organization, other];
    state.ownedSpaces = [{ spaceId, name: spaceName, organizationId: null, bindingId: null }];
    server.use(http.get(path, () => HttpResponse.json(state)));

    const user = userEvent.setup();
    const { client } = renderRoute();
    const select = await screen.findByRole('combobox', { name: 'Organization' });
    const enable = screen.getByRole('button', { name: 'Enable sharing' });
    // Deliver a new overview without an intermediate loading screen remounting the form.
    const update = (organizations: OrganizationSharingDto['organizations']) => {
      client.setQueryData(['organization-sharing', owner], { ...state, organizations });
    };
    await user.selectOptions(select, other.id);
    update([other, organization]);
    await waitFor(() => expect(within(select).getAllByRole('option')[1]).toHaveValue(other.id));
    expect(select).toHaveValue(other.id);
    expect(enable).toBeEnabled();

    update([organization]);
    await waitFor(() => expect(enable).toBeDisabled());
    expect(select).toHaveValue('');
    expect(select).not.toHaveAccessibleDescription();
    update([organization, other]);
    await waitFor(() => expect(within(select).getAllByRole('option')).toHaveLength(4));
    expect(select).toHaveValue('');
    expect(enable).toBeDisabled();
    await user.selectOptions(select, 'new');
    await user.type(screen.getByRole('textbox', { name: 'Organization name' }), 'Old draft');
    await user.selectOptions(select, other.id);
    update([]);
    expect(await screen.findByRole('textbox', { name: 'Organization name' })).toHaveValue('');
    expect(enable).toBeDisabled();
  });

  it('clears an existing organization selection when creating a new one', async () => {
    setLanguage('en');
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);

    const secondOrganization = { ...organization, id: 'ab000000-1111-4111-a111-111111111112' };
    const newOrganization = { id: 'ab000000-1111-4111-a111-111111111113', name: 'New release team' };
    const state = overview(owner);
    state.organizations = [organization, secondOrganization];
    state.ownedSpaces = [{ spaceId, name: spaceName, organizationId: null, bindingId: null }];
    const commands: unknown[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/spaces/${spaceId}/enable`, async ({ request }) => {
        await recordCommand(request, commands);
        state.organizations.push(newOrganization);
        state.ownedSpaces[0].organizationId = newOrganization.id;
        state.ownedSpaces[0].bindingId = bindingId;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    const select = await screen.findByRole('combobox', { name: 'Organization' });
    await user.selectOptions(select, secondOrganization.id);
    expect(select).toHaveAccessibleDescription(expect.stringContaining(secondOrganization.id));
    await user.selectOptions(select, within(select).getByRole('option', { name: 'Create an organization' }));
    expect(select).not.toHaveAccessibleDescription();
    expect(screen.queryByText(secondOrganization.id, { exact: true })).toBeNull();
    const enable = screen.getByRole('button', { name: 'Enable sharing' });
    expect(enable).toBeDisabled();
    await user.type(screen.getByRole('textbox', { name: 'Organization name' }), ` ${newOrganization.name} `);
    await user.click(enable);
    expect(await screen.findByText('Sharing enabled for this Space.')).toBeVisible();
    expect(await screen.findByText(newOrganization.name, { exact: true })).toBeVisible();
    expect(commands).toEqual([
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationName: newOrganization.name },
    ]);
  });

  it('copies the recipient’s ID, accepts and declines from the recipient account, and blocks expired invites', async () => {
    const user = userEvent.setup();
    const copy = vi.spyOn(navigator.clipboard, 'writeText');
    document.cookie = csrfCookie;
    signedInAs(colleague);
    const state = overview(colleague);
    const accepted = invite(2);
    // A recipient view must ignore the owner-only field even if a server returns it.
    accepted.assignmentCheck = { state: 'reinvite', checkedAt };
    const declined = { ...invite(3), spaceId: secondSpaceId, spaceName: 'QA' };
    const expired = {
      ...invite(4),
      spaceId: 'cc000000-1111-4111-c111-111111111113',
      spaceName: 'Old Space',
      expiresAt: '2020-01-01T00:00:00Z',
    };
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
    expect(within(expiredRow).queryByRole('button')).toBeNull();
    await user.click(screen.getByRole('button', { name: spaceAction('Accept invitation', 'Space ID', spaceId) }));
    const activeAssignment = await screen.findByText('Active assignment');
    expect(activeAssignment).toBeVisible();
    const acceptedRow = activeAssignment.closest('li')!;
    expect(within(acceptedRow).queryByText(/membership|previous Space assignment|new invitation/i)).toBeNull();
    expect(acceptedRow.querySelector('time')).toBeNull();
    await user.click(screen.getByRole('button', { name: spaceAction('Decline', 'Space ID', secondSpaceId, 'QA') }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Decline invitation' }));
    expect(await screen.findByText('Invitation declined.')).toBeVisible();
    expect(screen.queryByText('QA')).toBeNull();
    expect(commands).toEqual([
      { accountId: colleague, operationId: expect.stringMatching(uuid) },
      { accountId: colleague, operationId: expect.stringMatching(uuid) },
    ]);
  });

  it.each([
    ['en', 'Accept invitation', 'Decline', 'Decline invitation', 'Cancel', 'Space ID', 'Active assignment'],
    ['ru', 'Принять приглашение', 'Отклонить', 'Отклонить приглашение', 'Отмена', 'ID пространства', 'Доступ активен'],
    ['es', 'Aceptar invitación', 'Rechazar', 'Rechazar invitación', 'Cancelar', 'ID del espacio', 'Acceso activo'],
  ] as const)('acts on only the selected incoming invitation for two same-named Spaces in %s', async (
    locale, accept, decline, confirmDecline, cancel, spaceIdLabel, activeAssignment,
  ) => {
    act(() => setLanguage(locale));
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(colleague);
    const state = overview(colleague);
    const first = invite(17);
    const second = { ...first, id: invite(18).id, spaceId: secondSpaceId };
    state.received.push(first, second);
    const commands: unknown[] = [];
    const requests: string[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/invitations/:invitationId/:decision`, async ({ params, request }) => {
        await recordCommand(request, commands);
        requests.push(new URL(request.url).pathname);
        const invitation = state.received.find(({ id }) => id === params.invitationId);
        if (invitation && params.decision === 'accept') {
          invitation.status = 'accepted';
          invitation.expiresAt = null;
        } else if (invitation && params.decision === 'decline') {
          state.received = state.received.filter(({ id }) => id !== invitation.id);
        } else {
          return new HttpResponse(null, { status: 404 });
        }
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    for (const id of [spaceId, secondSpaceId]) {
      const acceptButton = await screen.findByRole('button', { name: spaceAction(accept, spaceIdLabel, id) });
      const row = within(acceptButton.closest('li')!);
      expect(row.getByText(id, { exact: true })).toBeVisible();
      expect(row.getByText(spaceName, { exact: true })).toBeVisible();
      expect(row.getByText(organization.name)).toBeVisible();
      expect(row.getByRole('button', { name: spaceAction(decline, spaceIdLabel, id) })).toBeEnabled();
    }

    const declineSecond = screen.getByRole('button', { name: spaceAction(decline, spaceIdLabel, secondSpaceId) });
    await user.click(declineSecond);
    const dialog = screen.getByRole('dialog', { name: new RegExp(spaceName) });
    expect(within(dialog).getByText(secondSpaceId, { exact: true })).toBeVisible();
    expect(dialog).toHaveAccessibleDescription(expect.stringContaining(`${spaceIdLabel}: ${secondSpaceId}`));
    await user.click(within(dialog).getByRole('button', { name: cancel }));
    await waitFor(() => expect(declineSecond).toHaveFocus());
    expect(requests).toEqual([]);

    await user.click(screen.getByRole('button', { name: spaceAction(accept, spaceIdLabel, spaceId) }));
    const active = await screen.findByText(activeAssignment, { exact: true });
    const activeRow = within(active.closest('li')!);
    expect(activeRow.getByText(spaceId, { exact: true })).toBeVisible();
    expect(activeRow.queryByRole('button')).toBeNull();
    expect(requests).toEqual([`${path}/invitations/${first.id}/accept`]);

    await user.click(screen.getByRole('button', { name: spaceAction(decline, spaceIdLabel, secondSpaceId) }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: confirmDecline }));
    await waitFor(() => {
      expect(screen.getByText(activeAssignment, { exact: true })).toBeVisible();
      expect(screen.getByText(spaceId, { exact: true })).toBeVisible();
      expect(screen.queryByText(secondSpaceId, { exact: true })).toBeNull();
    });
    expect(requests).toEqual([
      `${path}/invitations/${first.id}/accept`,
      `${path}/invitations/${second.id}/decline`,
    ]);
    expect(commands).toEqual([
      { accountId: colleague, operationId: expect.stringMatching(uuid) },
      { accountId: colleague, operationId: expect.stringMatching(uuid) },
    ]);
  });

  it.each(['after a clock tick', 'immediately before confirming'])('closes an expired incoming decline %s', async (timing) => {
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
    try {
      const now = new Date('2026-12-17T10:00:00Z');
      const expires = new Date(now.getTime() + 500);
      vi.setSystemTime(now);
      const user = userEvent.setup();
      document.cookie = csrfCookie;
      signedInAs(colleague);
      const state = overview(colleague);
      const pending = { ...invite(19), expiresAt: expires.toISOString() };
      state.received.push(pending);
      server.use(
        http.get(path, () => HttpResponse.json(state)),
        http.post(`${path}/invitations/${pending.id}/decline`, () => new HttpResponse(null, { status: 204 })),
      );

      renderRoute();
      const decline = await screen.findByRole('button', { name: spaceAction('Decline', 'Space ID', spaceId) });
      await user.click(decline);
      const dialog = screen.getByRole('dialog', { name: `Decline the invitation to ${spaceName}?` });
      const fetch = vi.spyOn(globalThis, 'fetch');

      if (timing === 'after a clock tick') {
        act(() => vi.advanceTimersByTime(1_000));
        expect(screen.getByText('Expired', { exact: true })).toBeVisible();
      } else {
        // The wall clock reaches the exact deadline while the row still uses the previous tick.
        vi.setSystemTime(expires);
        expect(screen.getByText('Pending', { exact: true })).toBeVisible();
        expect(dialog).toBeVisible();
        await user.click(within(dialog).getByRole('button', { name: 'Decline invitation' }));
      }

      expect(fetch).not.toHaveBeenCalledWith(expect.anything(), expect.objectContaining({ method: 'POST' }));
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
      expect(screen.getByRole('alert')).toHaveTextContent('This item has changed');
      act(() => vi.advanceTimersByTime(1_000));
      const expired = screen.getByText('Expired', { exact: true });
      expect(within(expired.closest('li')!).queryByRole('button')).not.toBeInTheDocument();
      // Dialog restores focus on the next task, outside the fake clock interval.
      await act(async () => { await new Promise<void>((resolve) => setTimeout(resolve, 0)); });
      await waitFor(() => {
        expect(document.activeElement).not.toBe(document.body);
        expect(document.activeElement).toContainElement(screen.getByRole('alert'));
      });
    } finally {
      vi.useRealTimers();
    }
  });

  it('closes the old decline after a cache replacement without loading and submits only the new invitation', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(colleague);
    let state = overview(colleague);
    const original = invite(20);
    const replacement = { ...original, id: invite(21).id };
    state.received = [original];
    const commands: unknown[] = [];
    const requests: string[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/invitations/:id/decline`, async ({ params, request }) => {
        await recordCommand(request, commands);
        requests.push(String(params.id));
        state = { ...state, received: state.received.filter(({ id }) => id !== params.id) };
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { client } = renderRoute();
    const decline = spaceAction('Decline', 'Space ID', spaceId);
    const originalTrigger = await screen.findByRole('button', { name: decline });
    await user.click(originalTrigger);
    expect(screen.getByRole('dialog', { name: `Decline the invitation to ${spaceName}?` })).toBeVisible();
    const fetch = vi.spyOn(globalThis, 'fetch');

    const queryKey = ['organization-sharing', colleague];
    state = { ...state, received: [replacement] };
    act(() => { client.setQueryData(queryKey, state); });
    await waitFor(() => expect(originalTrigger).not.toBeInTheDocument());
    expect(client.getQueryState(queryKey)?.fetchStatus).toBe('idle');
    expect(screen.queryByText('Loading team sharing…')).not.toBeInTheDocument();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(fetch).not.toHaveBeenCalledWith(expect.anything(), expect.objectContaining({ method: 'POST' }));
    expect(screen.getByRole('alert')).toHaveTextContent('This item has changed');

    await user.click(screen.getByRole('button', { name: decline }));
    const newDialog = screen.getByRole('dialog', { name: `Decline the invitation to ${spaceName}?` });
    await user.click(within(newDialog).getByRole('button', { name: 'Decline invitation' }));
    expect(await screen.findByText('Invitation declined.')).toBeVisible();
    await waitFor(() => expect(screen.queryByRole('button', { name: decline })).not.toBeInTheDocument());
    expect(requests).toEqual([replacement.id]);
    expect(commands).toEqual([{ accountId: colleague, operationId: expect.stringMatching(uuid) }]);
  });

  it('focuses the decline result when a pending refresh finishes', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(colleague);
    const pending = invite(22);
    const state = { ...overview(colleague), received: [pending] };
    let releaseRefresh!: () => void;
    const refreshGate = new Promise<void>((resolve) => { releaseRefresh = resolve; });
    const commands: unknown[] = [];
    server.use(
      http.get(path, async () => {
        if (!state.received.length) await refreshGate;
        return HttpResponse.json(state);
      }),
      http.post(`${path}/invitations/${pending.id}/decline`, async ({ request }) => {
        await recordCommand(request, commands);
        state.received = [];
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    const decline = spaceAction('Decline', 'Space ID', spaceId);
    await user.click(await screen.findByRole('button', { name: decline }));
    const dialog = screen.getByRole('dialog', { name: `Decline the invitation to ${spaceName}?` });
    try {
      await user.click(within(dialog).getByRole('button', { name: 'Decline invitation' }));
      expect(await screen.findByText('Loading team sharing…')).toBeVisible();
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    } finally {
      releaseRefresh();
    }

    const status = await screen.findByText('Invitation declined.');
    expect(status).toHaveRole('status');
    await waitFor(() => {
      expect(document.activeElement).not.toBe(document.body);
      expect(document.activeElement).toContainElement(status);
    });
    expect(screen.queryByRole('button', { name: decline })).not.toBeInTheDocument();
    expect(commands).toEqual([{ accountId: colleague, operationId: expect.stringMatching(uuid) }]);
  });

  it.each([
    ['en', 'Turn off sharing', 'Cancel', 'Space ID', 'Sharing is off.'],
    ['ru', 'Отключить общий доступ', 'Отмена', 'ID пространства', 'Общий доступ отключён.'],
    ['es', 'Desactivar el acceso del equipo', 'Cancelar', 'ID del espacio', 'El acceso del equipo está desactivado.'],
  ] as const)('turns off sharing only for the selected same-named Space in %s', async (
    locale, disable, cancel, spaceIdLabel, sharingOff,
  ) => {
    act(() => setLanguage(locale));
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const state = ownerOverview();
    state.ownedSpaces.push({ spaceId: secondSpaceId, name: spaceName, organizationId: organization.id, bindingId: newBindingId });
    const commands: unknown[] = [];
    const requests: string[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/spaces/:spaceId/disable`, async ({ params, request }) => {
        await recordCommand(request, commands);
        requests.push(new URL(request.url).pathname);
        const selected = state.ownedSpaces.find((space) => space.spaceId === params.spaceId);
        if (!selected) return new HttpResponse(null, { status: 404 });
        selected.organizationId = null;
        selected.bindingId = null;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    const first = await screen.findByRole('button', { name: spaceAction(disable, spaceIdLabel, spaceId) });
    const second = screen.getByRole('button', { name: spaceAction(disable, spaceIdLabel, secondSpaceId) });
    expect(first).toBeEnabled();
    await user.click(second);
    const dialog = screen.getByRole('dialog', { name: new RegExp(spaceName) });
    expect(within(dialog).getByText(secondSpaceId, { exact: true })).toBeVisible();
    expect(dialog).toHaveAccessibleDescription(expect.stringContaining(`${spaceIdLabel}: ${secondSpaceId}`));
    await user.click(within(dialog).getByRole('button', { name: cancel }));
    await waitFor(() => expect(second).toHaveFocus());
    expect(requests).toEqual([]);

    await user.click(second);
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: disable }));
    const off = await screen.findByText(sharingOff, { exact: true });
    const card = within(off.closest<HTMLElement>('[data-slot="card"]')!);
    const detachedIdentifier = card.getByText(secondSpaceId, { exact: true });
    expect(detachedIdentifier).toBeVisible();
    const detachedHeader = detachedIdentifier.closest<HTMLElement>('[data-slot="card-header"]')!;
    expect(detachedHeader).not.toHaveTextContent(sharingMessages[locale].organizationId);
    expect(detachedHeader).not.toHaveTextContent(publicationMessages[locale].bindingId);
    expect(detachedHeader).not.toHaveTextContent(organization.id);
    expect(detachedHeader).not.toHaveTextContent(newBindingId);
    expect(card.queryByRole('button', { name: new RegExp(`^${disable}`) })).toBeNull();
    expect(screen.getByRole('button', { name: spaceAction(disable, spaceIdLabel, spaceId) })).toBeEnabled();
    expect(requests).toEqual([`${path}/spaces/${secondSpaceId}/disable`]);
    expect(commands).toEqual([
      { accountId: owner, operationId: expect.stringMatching(uuid), organizationId: organization.id, bindingId: newBindingId },
    ]);
  });

  it.each([['en', 1], ['ru', 1], ['es', 1], ['en', 2]] as const)('displays matching full identifiers on same-named owned Space cards in %s with %i managed organizations', async (locale, count) => {
    setLanguage(locale);
    const t = sharingMessages[locale];
    const publication = publicationMessages[locale];
    signedInAs(owner);
    const unboundSpaceId = 'cc000000-1111-4111-c111-111111111113';
    const resetSpaceId = 'cc000000-1111-4111-c111-111111111114';
    const resetBindingId = 'dd000000-1111-4111-d111-111111111114';
    const unmanagedSpaceId = 'cc000000-1111-4111-c111-111111111115';
    const unmanagedOrganizationId = 'ab000000-1111-4111-a111-111111111115';
    const unmanagedBindingId = 'dd000000-1111-4111-d111-111111111115';
    const state = ownerOverview();
    if (count === 2) state.organizations.push({ ...organization, id: 'ab000000-1111-4111-a111-111111111112' });
    state.ownedSpaces.push(
      { spaceId: secondSpaceId, name: spaceName, organizationId: organization.id, bindingId: newBindingId },
      { spaceId: unboundSpaceId, name: spaceName, organizationId: null, bindingId: null },
      { spaceId: resetSpaceId, name: spaceName, organizationId: organization.id, bindingId: resetBindingId, needsReset: true },
      { spaceId: unmanagedSpaceId, name: spaceName, organizationId: unmanagedOrganizationId, bindingId: unmanagedBindingId },
    );
    server.use(http.get(path, () => HttpResponse.json(state)));

    renderRoute();
    for (const [id, expectedBinding] of [[spaceId, bindingId], [secondSpaceId, newBindingId]]) {
      const identifier = await screen.findByText(id, { exact: true });
      const header = identifier.closest<HTMLElement>('[data-slot="card-header"]')!;
      expect(identifier).toBeVisible();
      expect(header).toHaveTextContent(`${t.spaceId}: ${id}`);
      expect(header).toHaveTextContent(organization.name);
      expect(within(header).getByText(expectedBinding, { exact: true })).toBeVisible();
      expect(header).toHaveTextContent(`${publication.bindingId}: ${expectedBinding}`);
      expect(within(header).getByText(organization.id, { exact: true })).toBeVisible();
      expect(header).toHaveTextContent(`${t.organizationId}: ${organization.id}`);
    }
    for (const id of [unboundSpaceId, resetSpaceId, unmanagedSpaceId]) {
      const identifier = screen.getByText(id, { exact: true });
      const card = identifier.closest<HTMLElement>('[data-slot="card"]')!;
      const header = identifier.closest<HTMLElement>('[data-slot="card-header"]')!;
      expect(header).not.toHaveTextContent(t.organizationId);
      expect(header).not.toHaveTextContent(organization.id);
      expect(card).not.toHaveTextContent(unmanagedOrganizationId);
      expect(card).not.toHaveTextContent(publication.bindingId);
      expect(within(card).queryByText(resetBindingId, { exact: true })).toBeNull();
      expect(within(card).queryByText(unmanagedBindingId, { exact: true })).toBeNull();
    }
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
    const assignment: SharingInvitationDto = {
      ...invite(5), status: 'accepted', expiresAt: null, recipientName: 'Hidden profile',
      assignmentCheck: { state: 'reinvite', checkedAt },
    };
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
    expect(screen.queryByText('Hidden profile')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Access removal history' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Send invitation' })).toBeNull();
    expect(screen.queryByRole('textbox', { name: 'Colleague’s account ID' })).toBeNull();
    const disable = spaceAction('Turn off sharing', 'Space ID', spaceId);
    expect(screen.getByRole('button', { name: disable })).toBeDisabled();
    const resetRow = screen.getByText('Accepted', { exact: true }).closest('li')!;
    expect(resetRow).toBeVisible();
    expect(within(resetRow).queryByText(/membership|previous Space assignment|new invitation/i)).toBeNull();
    expect(resetRow.querySelector('time')).toBeNull();
    await user.click(screen.getByRole('button', { name: `Revoke assignment Account ID: ${colleague} Space: ${spaceName} Space ID: ${spaceId}` }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke assignment' }));
    await waitFor(() => expect(screen.getByRole('button', { name: disable })).toBeEnabled());
    expect(commands).toEqual([{ accountId: owner, operationId: expect.stringMatching(uuid) }]);
  });

  it('warns that withdrawing an invitation also revokes an assignment accepted in the meantime', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const state = overview(owner);
    const pending = {
      ...invite(9), recipientName: 'Hidden pending profile',
      assignmentCheck: { state: 'reinvite', checkedAt } as const,
    };
    state.organizations.push(organization);
    state.ownedSpaces.push({ spaceId, name: spaceName, organizationId: organization.id, bindingId });
    state.sent.push(pending);
    const commands: unknown[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.get(removals, () => HttpResponse.json({ items: [] })),
      http.post(`${path}/invitations/${pending.id}/revoke`, async ({ request }) => {
        await recordCommand(request, commands);
        expect(pending.status).toBe('accepted');
        state.sent = [];
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    const withdraw = await screen.findByRole('button', { name: `Withdraw invitation Account ID: ${colleague} Space: ${spaceName} Space ID: ${spaceId}` });
    const pendingRow = withdraw.closest('li')!;
    expect(within(pendingRow).queryByText(/membership|previous Space assignment|new invitation/i)).toBeNull();
    expect(Array.from(pendingRow.querySelectorAll('time'), time => time.dateTime)).toEqual([pending.expiresAt]);
    await user.click(withdraw);
    expect(screen.queryByText('Hidden pending profile')).toBeNull();
    const dialog = within(screen.getByRole('dialog'));
    expect(dialog.getByText(/if the colleague accepts before withdrawal completes/i)).toBeVisible();
    expect(screen.getByRole('dialog')).toHaveAccessibleDescription(expect.stringContaining(`Account ID: ${colleague}`));
    pending.status = 'accepted';
    await user.click(dialog.getByRole('button', { name: 'Withdraw invitation' }));
    expect(await screen.findByText('Invitation and any resulting Space assignment revoked.')).toBeVisible();
    expect(commands).toEqual([{ accountId: owner, operationId: expect.stringMatching(uuid) }]);
  });

  it.each([
    ['en', 'Revoke assignment', 'Cancel', 'Account ID', 'Space ID'],
    ['ru', 'Отозвать доступ', 'Отмена', 'ID учётной записи', 'ID пространства'],
    ['es', 'Revocar acceso', 'Cancelar', 'ID de la cuenta', 'ID del espacio'],
  ] as const)('distinguishes two Spaces before removing the same colleague in %s', async (
    locale, action, cancel, accountLabel, spaceIdLabel,
  ) => {
    act(() => setLanguage(locale));
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const state = ownerOverview();
    state.ownedSpaces.push({ spaceId: secondSpaceId, name: spaceName, organizationId: organization.id, bindingId: newBindingId });
    const first: SharingInvitationDto = { ...invite(12), status: 'accepted', expiresAt: null, recipientName: 'Anna' };
    const second = { ...first, id: invite(13).id, spaceId: secondSpaceId };
    state.sent.push(first, second);
    const commands: unknown[] = [];
    const revoked: string[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.get(`${path}/removals/:bindingId`, () => HttpResponse.json({ items: [] })),
      http.post(`${path}/invitations/:invitationId/revoke`, async ({ params, request }) => {
        await recordCommand(request, commands);
        const invitationId = String(params.invitationId);
        revoked.push(invitationId);
        state.sent = state.sent.filter((invitation) => invitation.id !== invitationId);
        return new HttpResponse(null, { status: 204 });
      }),
    );

    renderRoute();
    const accountIdentity = `${accountLabel}: ${colleague}`;
    const spaceIdentity = (id: string) => `${spaceIdLabel}: ${id}`;
    const revokeName = (id: string) => (name: string) => name.startsWith(action)
      && name.includes('Anna') && name.includes(accountIdentity) && name.includes(spaceName)
      && name.includes(spaceIdentity(id));

    for (const [id, otherId] of [[spaceId, secondSpaceId], [secondSpaceId, spaceId]]) {
      const trigger = await screen.findByRole('button', { name: revokeName(id) });
      const card = within(trigger.closest<HTMLElement>('[data-slot="card"]')!);
      expect(card.getByRole('heading', { name: spaceName })).toBeVisible();
      expect(card.getByText(organization.name)).toBeVisible();
      expect(card.getByText(id, { exact: true })).toBeVisible();
      expect(card.getByText(colleague, { exact: true })).toBeVisible();
      expect(card.queryByText(otherId, { exact: true })).toBeNull();

      await user.click(trigger);
      const dialog = screen.getByRole('dialog', { name: new RegExp(spaceName) });
      expect(within(dialog).getByText(id, { exact: true })).toBeVisible();
      expect(within(dialog).getByText(colleague, { exact: true })).toBeVisible();
      expect(dialog).toHaveAccessibleDescription(expect.stringContaining(spaceIdentity(id)));
      expect(dialog).toHaveAccessibleDescription(expect.stringContaining(accountIdentity));
      expect(dialog).not.toHaveAccessibleDescription(expect.stringContaining(otherId));
      await user.click(within(dialog).getByRole('button', { name: cancel }));
      await waitFor(() => expect(trigger).toHaveFocus());
      expect(revoked).toEqual([]);
      expect(commands).toEqual([]);
    }

    await user.click(screen.getByRole('button', { name: revokeName(secondSpaceId) }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: action }));
    await waitFor(() => {
      expect(screen.getByRole('button', { name: revokeName(spaceId) })).toBeEnabled();
      expect(screen.queryByRole('button', { name: revokeName(secondSpaceId) })).toBeNull();
    });
    expect(revoked).toEqual([second.id]);
    expect(commands).toEqual([{ accountId: owner, operationId: expect.stringMatching(uuid) }]);
  });

  it.each([
    ['en', 'Revoke assignment', 'Profile name', 'Account ID', 'Space', 'Space ID', 'Revoke this colleague’s assignment to Runbooks?',
      'Accepted', /Space membership confirmed at last check/i, /previous Space assignment is no longer valid/i, /revoke the previous assignment first, then send a new invitation/i],
    ['ru', 'Отозвать доступ', 'Имя в профиле', 'ID учётной записи', 'Пространство', 'ID пространства', 'Отозвать доступ коллеги к «Runbooks»?',
      'Принято', /участие в Пространстве подтверждено на момент проверки/i, /прежний доступ к Пространству больше не действует/i, /нажмите «Отозвать доступ», затем пригласите коллегу заново/i],
    ['es', 'Revocar acceso', 'Nombre del perfil', 'ID de la cuenta', 'Espacio', 'ID del espacio', '¿Revocar el acceso de tu colega a «Runbooks»?',
      'Aceptada', /participación en el Espacio confirmada en la última comprobación/i, /asignación anterior al Espacio ya no es válida/i, /pulsa «Revocar acceso» y después vuelve a invitar a tu colega/i],
  ] as const)('distinguishes namesakes and confirms the selected historical assignment in %s', async (
    locale, action, profileLabel, accountLabel, spaceLabel, spaceIdLabel, title, accepted, matched, reinvite, nextStep,
  ) => {
    act(() => setLanguage(locale));
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const state = ownerOverview();
    const otherAccount = 'ee000000-1111-4111-e111-111111111111';
    const returningAccount = 'ee000000-1111-4111-e111-111111111112';
    const profile = 'Alex Rivera'.repeat(16);
    const first: SharingInvitationDto = {
      ...invite(12), status: 'accepted', expiresAt: null, recipientName: profile,
      assignmentCheck: { state: 'matched', checkedAt },
    };
    const second: SharingInvitationDto = {
      ...first, id: invite(13).id, recipientId: otherAccount,
    };
    const returning: SharingInvitationDto = {
      ...first, id: invite(14).id, recipientId: returningAccount, recipientName: null,
      assignmentCheck: { state: 'reinvite', checkedAt: finishedAt },
    };
    state.sent.push(first, second, returning);
    const commands: unknown[] = [];
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.get(removals, () => HttpResponse.json({ items: [] })),
      http.post(`${path}/invitations/:invitationId/revoke`, async ({ params, request }) => {
        await recordCommand(request, commands);
        commands.push(params.invitationId);
        return new HttpResponse(null, { status: 409 });
      }),
    );

    renderRoute();
    const buttonName = (id: string, showName = true) =>
      `${action} ${showName ? `${profileLabel}: ${profile} ` : ''}${accountLabel}: ${id} ${spaceLabel}: ${spaceName} ${spaceIdLabel}: ${spaceId}`;
    const firstTrigger = await screen.findByRole('button', { name: buttonName(colleague) });
    const secondTrigger = screen.getByRole('button', { name: buttonName(otherAccount) });
    const returningTrigger = screen.getByRole('button', { name: buttonName(returningAccount, false) });
    for (const trigger of [firstTrigger, secondTrigger]) {
      const row = within(trigger.closest('li')!);
      expect(row.getByText(accepted, { exact: true })).toBeVisible();
      expect(row.getByText(profile, { exact: true })).toBeVisible();
      expect(row.getByText(matched)).toBeVisible();
      expect(row.queryByText(reinvite)).toBeNull();
      expect(row.queryByText(nextStep)).toBeNull();
      expect(trigger.closest('li')!.querySelector('time')).toHaveAttribute('datetime', checkedAt);
      expect(trigger).toHaveAccessibleDescription(matched);
    }
    const returningRow = within(returningTrigger.closest('li')!);
    expect(returningRow.getByText(accepted, { exact: true })).toBeVisible();
    expect(returningRow.queryByText(profile, { exact: true })).toBeNull();
    expect(returningRow.getByText(reinvite)).toBeVisible();
    expect(returningRow.getByText(nextStep)).toBeVisible();
    expect(returningRow.queryByText(matched)).toBeNull();
    expect(returningTrigger.closest('li')!.querySelector('time')).toHaveAttribute('datetime', finishedAt);
    expect(returningTrigger).toHaveAccessibleDescription(nextStep);
    expect(returningRow.getAllByRole('button')).toEqual([returningTrigger]);

    const expected: unknown[] = [];
    for (const [invitation, hasName, replacementId] of [[second, true, invite(16).id], [returning, false, invite(17).id]] as const) {
      const trigger = await waitFor(() => {
        const button = screen.getByRole('button', { name: buttonName(invitation.recipientId, hasName) });
        expect(button).toBeEnabled();
        return button;
      });
      act(() => trigger.focus());
      await user.keyboard('{Enter}');
      const dialog = screen.getByRole('dialog', { name: title });
      expect(dialog).toHaveAccessibleDescription(expect.stringContaining(`${accountLabel}: ${invitation.recipientId}`));
      expect(dialog).toHaveAccessibleDescription(expect.stringContaining(`${spaceIdLabel}: ${spaceId}`));
      if (hasName) expect(dialog).toHaveAccessibleDescription(expect.stringContaining(`${profileLabel}: ${profile}`));
      else expect(dialog).not.toHaveAccessibleDescription(expect.stringContaining(profile));
      expect(dialog).not.toHaveAccessibleDescription(expect.stringContaining(colleague));
      expect(dialog).not.toHaveAccessibleDescription(expect.stringContaining(hasName ? returningAccount : otherAccount));
      await user.keyboard('{Escape}');
      await waitFor(() => expect(trigger).toHaveFocus());
      expect(commands).toEqual(expected);

      await user.keyboard('{Enter}');
      // A replacement for the same account exists on the server before the owner confirms.
      state.sent = state.sent.map(item => item.id === invitation.id ? { ...item, id: replacementId } : item);
      const confirm = within(screen.getByRole('dialog')).getByRole('button', { name: action });
      act(() => confirm.focus());
      await user.keyboard('{Enter}');
      expected.push({ accountId: owner, operationId: expect.stringMatching(uuid) }, invitation.id);
      await waitFor(() => expect(commands).toEqual(expected));
      await waitFor(() => expect(screen.getByRole('button', { name: buttonName(invitation.recipientId, hasName) })).toBeEnabled());
    }
  });

  it('replaces the owner’s membership check on read-only refresh and treats missing or malformed confirmation conservatively', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    const state = ownerOverview();
    state.organizations[0].directory = directoryStatus();
    const profile = 'Previously reported profile';
    const assignment: SharingInvitationDto = { ...invite(15), status: 'accepted', expiresAt: null, recipientName: profile };
    state.sent = [assignment];
    let reads = 0;
    const unexpected: string[] = [];
    server.use(
      http.get(path, ({ request }) => {
        expect(request.cache).toBe('no-store');
        reads++;
        return HttpResponse.json(state);
      }),
      http.all(/\/api\/organization-sharing(?:\/|$)/, ({ request }) => {
        unexpected.push(`${request.method} ${new URL(request.url).pathname}`);
        return new HttpResponse(null, { status: 400 });
      }),
    );

    const accepted = 'Accepted';
    const matched = /Space membership confirmed at last check/i;
    const unconfirmed = /Space membership could not be confirmed/i;
    const reinvite = /previous Space assignment is no longer valid/i;
    const missing = /Space membership has not been confirmed/i;
    const reload = /refresh this page before deciding what to do/i;
    const nextStep = /revoke the previous assignment first, then send a new invitation/i;
    const revokeName = (showName: boolean) =>
      `Revoke assignment ${showName ? `Profile name: ${profile} ` : ''}Account ID: ${colleague} Space: ${spaceName} Space ID: ${spaceId}`;

    const { client } = renderRoute();
    async function expectDialogProfile(action: HTMLElement, showName: boolean) {
      await user.click(action);
      const dialog = screen.getByRole('dialog');
      expect(dialog).toHaveAccessibleDescription(expect.stringContaining(`Account ID: ${colleague}`));
      expect(dialog).toHaveAccessibleDescription(expect.stringContaining(`Space ID: ${spaceId}`));
      if (showName) {
        expect(within(dialog).getByText(profile, { exact: true })).toBeVisible();
        expect(dialog).toHaveAccessibleDescription(expect.stringContaining(`Profile name: ${profile}`));
      } else {
        expect(dialog).not.toHaveTextContent(profile);
        expect(dialog).not.toHaveAccessibleDescription(expect.stringContaining(profile));
      }
      await user.keyboard('{Escape}');
      await waitFor(() => expect(action).toHaveFocus());
    }
    async function expectCheck(message: RegExp, timestamp?: string, instruction?: RegExp, showName = false) {
      const action = await screen.findByRole('button', { name: revokeName(showName) });
      const row = action.closest('li')!;
      const scoped = within(row);
      expect(scoped.getByText(accepted, { exact: true })).toBeVisible();
      expect(scoped.getByText(message)).toBeVisible();
      expect(action).toHaveAccessibleDescription(message);
      if (showName) expect(scoped.getByText(profile, { exact: true })).toBeVisible();
      else expect(row).not.toHaveTextContent(profile);
      for (const other of [matched, unconfirmed, reinvite, missing].filter(text => text !== message)) {
        expect(scoped.queryByText(other)).toBeNull();
      }
      for (const other of [reload, nextStep]) {
        if (other === instruction) expect(scoped.getByText(other)).toBeVisible();
        else expect(scoped.queryByText(other)).toBeNull();
      }
      expect(Array.from(row.querySelectorAll('time'), time => time.dateTime)).toEqual(timestamp ? [timestamp] : []);
      if (timestamp) expect(row.querySelector('time')).toHaveTextContent(
        new Date(timestamp).toLocaleString('en', { timeZone: 'UTC' }) + ' UTC',
      );
      expect(scoped.getAllByRole('button')).toEqual([action]);
      expect(scoped.queryByText('Active assignment')).toBeNull();
      return action;
    }

    async function refresh(check: SharingInvitationDto['assignmentCheck']) {
      assignment.assignmentCheck = check;
      const expectedReads = reads + 1;
      await user.click(screen.getByRole('button', { name: 'Refresh status' }));
      await waitFor(() => expect(reads).toBe(expectedReads));
    }

    // An old response can confirm only the historical invitation acceptance.
    await expectDialogProfile(await expectCheck(missing, undefined, reload, true), true);
    await refresh(null);
    await expectDialogProfile(await expectCheck(missing, undefined, reload, true), true);
    const serializedTime = '2026-12-16T12:00:00.1234567+00:00';
    await refresh({ state: 'matched', checkedAt: serializedTime });
    const matchedAction = await expectCheck(matched, serializedTime, undefined, true);

    // If the overview changes while confirmation is open, it must also discard the old profile.
    await user.click(matchedAction);
    expect(screen.getByRole('dialog')).toHaveTextContent(profile);
    assignment.assignmentCheck = { state: 'unconfirmed', checkedAt: finishedAt };
    await act(() => client.invalidateQueries({ queryKey: ['organization-sharing'] }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(screen.queryByText(profile, { exact: true })).toBeNull();
    await expectDialogProfile(await expectCheck(unconfirmed, finishedAt, reload), false);
    act(() => setLanguage('ru'));
    expect(screen.getByText(/не удалось подтвердить участие в Пространстве/i)).toBeVisible();
    expect(screen.getByText(/обновите эту страницу, прежде чем принимать решение/i)).toBeVisible();
    act(() => setLanguage('es'));
    expect(screen.getByText(/no se pudo confirmar la participación en el Espacio/i)).toBeVisible();
    expect(screen.getByText(/actualiza esta página antes de decidir qué hacer/i)).toBeVisible();
    act(() => setLanguage('en'));

    await refresh({ state: 'reinvite', checkedAt });
    await expectDialogProfile(await expectCheck(reinvite, checkedAt, nextStep), false);
    await refresh(undefined);
    await expectCheck(missing, undefined, reload, true);
    // Unknown states and malformed dates cannot become positive membership evidence.
    await refresh({ state: 'internalUnknownProjectionReason', checkedAt } as unknown as SharingInvitationDto['assignmentCheck']);
    await expectCheck(missing, undefined, reload);
    expect(screen.queryByText(/internalUnknownProjectionReason/)).toBeNull();
    await refresh({ state: 'matched', checkedAt: 'unexpected internal date value' });
    await expectDialogProfile(await expectCheck(missing, undefined, reload), false);
    expect(screen.queryByText(/unexpected internal date value/)).toBeNull();
    // Date.parse rolls invalid calendar days into the next month.
    await refresh({ state: 'reinvite', checkedAt: '2026-02-31T12:00:00Z' });
    await expectCheck(missing, undefined, reload);

    assignment.organizationId = 'ab000000-1111-4111-a111-111111111112';
    for (const check of [{ state: 'matched', checkedAt } as const, undefined]) {
      await refresh(check);
      const unscopedButton = await screen.findByRole('button', { name: revokeName(false) });
      const unscopedRow = unscopedButton.closest('li')!;
      expect(within(unscopedRow).getByText(accepted, { exact: true })).toBeVisible();
      expect(within(unscopedRow).queryByText(/membership|previous Space assignment/i)).toBeNull();
      expect(unscopedRow).not.toHaveTextContent(profile);
      expect(unscopedRow.querySelector('time')).toBeNull();
      expect(unscopedButton).not.toHaveAccessibleDescription();
      await expectDialogProfile(unscopedButton, false);
    }
    expect(unexpected).toEqual([]);
    expect(reads).toBe(11);
  });

  it('dismisses the selected assignment when the signed-in account changes', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    let state = ownerOverview();
    state.sent.push({ ...invite(15), status: 'accepted', expiresAt: null, recipientName: 'Previous account target' });
    const revoke = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path, () => HttpResponse.json(state)), http.post(`${path}/invitations/:id/revoke`, revoke));
    const { client } = renderRoute();

    await user.click(await screen.findByRole('button', { name: /Revoke assignment.*Previous account target/ }));
    expect(screen.getByRole('dialog')).toBeVisible();

    // The next account has a distinct invitation for the same recipient and Space name.
    const nextOwner = 'ff000000-1111-4111-f111-111111111111';
    state = ownerOverview(nextOwner);
    state.sent.push({ ...invite(16), status: 'accepted', expiresAt: null, recipientName: 'Current account target' });
    signedInAs(nextOwner);
    await act(() => client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
    expect(await screen.findByRole('button', { name: /Revoke assignment.*Current account target/ })).toBeVisible();
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.queryByText('Previous account target')).toBeNull();
    expect(revoke).not.toHaveBeenCalled();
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
    const accept = spaceAction('Accept invitation', 'Space ID', spaceId);
    await user.click(await screen.findByRole('button', { name: accept }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Could not confirm the result');
    expect(screen.getByRole('button', { name: 'Refresh status' })).toBeDisabled();
    expect(screen.getByRole('button', { name: accept })).toBeDisabled();
    await user.click(screen.getByRole('button', { name: 'Retry action' }));
    expect(await screen.findByText('You have no invitations or shared Space assignments.')).toBeVisible();
    expect(screen.getByRole('alert')).toHaveTextContent('This item has changed');
    expect(commands).toHaveLength(2);
    expect(commands[0]).toEqual(commands[1]);
  });
});

describe('Access removal history', () => {
  async function showRecentRemoval() {
    signedInAs(owner);
    const user = userEvent.setup();
    const state = ownerOverview();
    state.sent = [{ ...invite(1), id: assignmentId, status: 'accepted' }];
    let writes = 0;
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/invitations/${assignmentId}/revoke`, () => {
        writes++;
        state.sent = [];
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { client } = renderRoute();
    await user.click(await screen.findByRole('button', { name: /Revoke assignment.*Account ID/ }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke assignment' }));
    const show = await screen.findByRole('button', { name: 'Show result' });
    await user.click(show);
    return { user, client, show, writes: () => writes };
  }

  it.each([401, 403, 404, 409])('requires a fresh list after a denied detail read (%s)', async status => {
    let lists = 0;
    let details = 0;
    server.use(
      http.get(removals, () => ++lists === 1 ? HttpResponse.json({ items: [summary] })
        : new HttpResponse(null, { status: 503 })),
      http.get(`${removals}/${assignmentId}`, () => new HttpResponse(null, { status: ++details === 1 ? status : 503 })),
    );
    const { user, show, writes } = await showRecentRemoval();
    if (status < 404) await screen.findByRole('link', { name: 'Continue with SSO' });
    else await screen.findByText('Could not load removal history. Refresh to try again.');
    expect(screen.queryByText('Anna')).toBeNull();
    await user.click(show);
    await screen.findByRole('alert');
    expect(screen.queryByText('Anna')).toBeNull();
    expect(screen.queryByText('Your selection')).toBeNull();
    expect([lists, details, writes()]).toEqual([2, 1, 1]);
  });

  it('keeps a withheld label hidden when another detail read fails', async () => {
    let reads = 0;
    server.use(
      http.get(removals, () => HttpResponse.json({ items: [summary] })),
      http.get(`${removals}/${assignmentId}`, () => ++reads === 1
        ? HttpResponse.json({ summary: { ...summary, recipientName: null }, items: [completedEntry] })
        : new HttpResponse(null, { status: 503 })),
    );
    const { user, show, writes } = await showRecentRemoval();
    await screen.findByText('Metrics directory');
    expect(screen.queryByText('Anna')).toBeNull();
    await user.click(show);
    await screen.findByRole('alert');
    expect(screen.queryByText('Anna')).toBeNull();
    expect(screen.getByRole('button', { name: /Colleague name unavailable.*Status unavailable/ })).toBeVisible();
    expect(writes()).toBe(1);
  });

  it.each([false, true])('keeps focus usable after a late refusal (user moved away %s)', async moved => {
    let finish!: () => void;
    const pending = new Promise<void>(resolve => { finish = resolve; });
    server.use(
      http.get(removals, () => HttpResponse.json({ items: [summary] })),
      http.get(`${removals}/${assignmentId}`, async () => {
        await pending;
        return new HttpResponse(null, { status: 403 });
      }),
    );
    const { user } = await showRecentRemoval();
    const link = screen.getByRole('link', { name: 'Team sharing' });
    try {
      await waitFor(() => expect(screen.getByRole('button', { name: /Anna.*Your selection/ })).toHaveFocus());
      if (moved) {
        await user.tab({ shift: true });
        act(() => link.focus());
      }
    } finally {
      finish();
    }
    await screen.findByRole('link', { name: 'Continue with SSO' });
    expect(moved ? link : screen.getByRole('group', { name: 'Access removal history' })).toHaveFocus();
  });

  it('honors a withheld name when another page reaches the selection, including announcements', async () => {
    const entries = Array.from({ length: 20 }, (_, index) => ({
      ...summary, assignmentId: invite(index + 2).id, recipientName: null,
    }));
    server.use(
      http.get(removals, ({ request }) => HttpResponse.json(new URL(request.url).searchParams.has('after')
        ? { items: [{ ...summary, recipientName: null }] } : { items: entries, next: 'more' })),
      http.get(`${removals}/${assignmentId}`, () => HttpResponse.json({ summary, items: [completedEntry] })),
    );
    const { user, writes } = await showRecentRemoval();
    expect(await screen.findByRole('button', { name: /Anna.*Your selection/ })).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Show more removals' }));
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Show more removals' })).toBeNull());
    const history = screen.getByRole('region', { name: 'Access removal history' });
    expect(history).not.toHaveTextContent('Anna');
    expect(within(history).getByRole('button', { name: /Colleague name unavailable.*Your selection/ })).toBeVisible();
    expect(writes()).toBe(1);
  });

  it('retains off-page navigation and focus when the second page of permissions fails', async () => {
    server.use(
      http.get(removals, () => HttpResponse.json({ items: [{ ...summary, assignmentId: invite(2).id }], next: 'older' })),
      http.get(`${removals}/${assignmentId}`, ({ request }) => new URL(request.url).searchParams.has('after')
        ? new HttpResponse(null, { status: 503 })
        : HttpResponse.json({ summary, items: [completedEntry], next: 'second' })),
    );
    const { user, writes } = await showRecentRemoval();
    const next = await screen.findByRole('button', { name: 'Next page' });
    await user.click(next);
    await screen.findByRole('alert');
    expect(next).toHaveFocus();
    expect(screen.queryByText('Metrics directory')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Previous page' }));
    expect(await screen.findByText('Metrics directory')).toBeVisible();
    expect(writes()).toBe(1);
  });

  it('does not replay focus or selection after closing a result and refreshing the overview', async () => {
    let details = 0;
    let lists = 0;
    server.use(
      http.get(removals, () => {
        lists++;
        return HttpResponse.json({ items: [summary] });
      }),
      http.get(`${removals}/${assignmentId}`, () => {
        details++;
        return HttpResponse.json({ summary, items: [completedEntry] });
      }),
    );
    const { user, client } = await showRecentRemoval();
    await screen.findByText('Metrics directory');
    await user.click(screen.getByRole('button', { name: /Anna.*Your selection/ }));
    const link = screen.getByRole('link', { name: 'Team sharing' });
    act(() => link.focus());
    let resume!: () => void;
    const wait = new Promise<void>(resolve => { resume = resolve; });
    server.use(http.get(path, async () => {
      await wait;
      return HttpResponse.json(ownerOverview());
    }));
    const refresh = client.invalidateQueries({ queryKey: ['organization-sharing'] });
    try {
      await waitFor(() => expect(screen.queryByText('Your selection')).toBeNull());
    } finally {
      await act(async () => { resume(); await refresh; });
    }
    await screen.findByText('Your selection');
    expect(link).toHaveFocus();
    expect(screen.getByRole('button', { name: /Anna.*Your selection/ })).toHaveAttribute('aria-expanded', 'false');
    expect([lists, details]).toEqual([2, 1]);
  });

  it.each([401, 403].flatMap(status => [
    [status, 'list', false],
    [status, 'details', false],
    [status, 'list', true],
    [status, 'details', true],
  ] as const))('offers sign-in for %i from %s, after refresh: %s', async (status, failedRead, afterRefresh) => {
    const user = userEvent.setup();
    signedInAs(owner);
    let allowed = afterRefresh;
    const deny = () => new HttpResponse(null, { status });
    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, () => !allowed && failedRead === 'list' ? deny() : HttpResponse.json({ items: [summary] })),
      http.get(`${removals}/${assignmentId}`, () => !allowed && failedRead === 'details'
        ? deny() : HttpResponse.json({ summary, items: [completedEntry] })),
    );
    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    if (afterRefresh || failedRead === 'details') {
      await user.click(await screen.findByRole('button', { name: /Anna/ }));
    }
    if (afterRefresh) {
      expect(await screen.findByText('Metrics directory')).toBeVisible();
      allowed = false;
      await user.click(screen.getByRole('button', { name: /^Refresh$/ }));
    }

    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toHaveAttribute(
      'href', '/signin/korat?returnUrl=%2Fapp%2Faccount%2Fsharing',
    );
    expect(screen.getByText(/work account again.*removal history/i)).toBeVisible();
    expect(screen.queryByText('Anna')).toBeNull();
    expect(screen.queryByText('Metrics directory')).toBeNull();
    expect(screen.queryByRole('button', { name: /^Refresh$/ })).toBeNull();

    act(() => setLanguage('ru'));
    expect(screen.getByText(/войдите заново.*рабочую учётную запись.*историю отключений/i)).toBeVisible();
    act(() => setLanguage('es'));
    expect(screen.getByText(/vuelve a iniciar sesión.*cuenta de trabajo.*historial de revocaciones/i)).toBeVisible();
  });

  it('retries a temporarily unavailable history list and displays a fresh empty list', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    const list = vi.fn()
      .mockReturnValueOnce(new HttpResponse(null, { status: 503 }))
      .mockImplementation(() => HttpResponse.json({ items: [] }));
    server.use(http.get(path, () => HttpResponse.json(ownerOverview())), http.get(removals, list));
    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Could not load removal history');
    await user.click(screen.getByRole('button', { name: /^Refresh$/ }));
    expect(await screen.findByText('No removals recorded for this Space.')).toBeVisible();
    expect(list).toHaveBeenCalledTimes(2);
  });

  it.each([
    ['en', 'Access removal history', 'Refresh', 'Final result pending', 'No check result yet',
      'Checking earlier requests', 'Waiting for confirmation that the request has finished.', 'Last checked'],
    ['ru', 'История отключений', 'Обновить', 'Ждём итога проверки', 'Результата проверки ещё нет',
      'Проверяем прежние обращения', 'Ждём подтверждения завершения обращения.', 'Последняя проверка'],
    ['es', 'Historial de revocaciones', 'Actualizar', 'Resultado final pendiente', 'Aún no hay resultado de la revisión',
      'Revisando solicitudes anteriores', 'Esperando confirmación de que terminó la solicitud.', 'Última revisión'],
  ] as const)('shows the first recorded observation after a refresh in %s', async (
    language, history, refresh, waiting, noResult, checking, confirmation, lastChecked,
  ) => {
    const user = userEvent.setup();
    signedInAs(owner);
    act(() => setLanguage(language));
    const permission: SharingRemovalEntry = {
      serviceName: 'Runbooks', clientName: 'Editor app', issuedAt: completedEntry.issuedAt,
      status: 'pending', checkedAt: null, reason: null,
    };
    const checkedAt = '2026-12-16T10:05:30Z';
    let observed = false;
    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, () => HttpResponse.json({ items: [summary], next: null })),
      http.get(`${removals}/${assignmentId}`, () => HttpResponse.json({
        summary,
        items: [observed ? { ...permission, checkedAt, reason: 'confirmation' } : permission],
        next: null,
      })),
    );
    renderRoute();
    await user.click(await screen.findByRole('button', { name: history }));
    const row = await screen.findByRole('button', { name: /Anna/ });
    expect(row).toHaveTextContent(waiting);
    expect(row.querySelector('time')).toHaveAttribute('datetime', closedAt);
    await user.click(row);
    const before = (await screen.findByText(noResult)).closest('li')!;
    expect(within(before).queryByText(checking)).toBeNull();
    expect(within(before).queryByText(confirmation)).toBeNull();
    expect(within(before).queryByText(lastChecked)).toBeNull();
    expect(before.querySelectorAll('time')).toHaveLength(1);
    expect(before.querySelector('time')).toHaveAttribute('datetime', permission.issuedAt);

    observed = true;
    await user.click(screen.getByRole('button', { name: refresh }));
    const after = (await screen.findByText(confirmation)).closest('li')!;
    expect(screen.getByRole('button', { name: /Anna/ })).toHaveTextContent(waiting);
    expect(within(after).getByText(checking)).toBeVisible();
    expect(within(after).queryByText(noResult)).toBeNull();
    expect(within(after).getByText(lastChecked).querySelector('time')).toHaveAttribute('datetime', checkedAt);
    expect(after.querySelector(`time[datetime="${permission.issuedAt}"]`)).toBeVisible();
  });

  it('distinguishes repeated removals and dates permission checks independently of closing access', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    const checked = '2026-12-15T09:00:00Z';
    const latest = '2026-12-16T10:05:55Z';
    const earlier = '2026-12-16T10:05:04Z';
    const records = [latest, latest, earlier].map((stamp, index) => ({
      ...summary, assignmentId: invite(index + 1).id, closedAt: stamp, status: 'completed', completedAt: checked,
    }));
    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, () => HttpResponse.json({ items: records, next: null })),
    );
    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    const rows = await screen.findAllByRole('button', { name: /Anna/ });
    expect(rows).toHaveLength(3);
    const closureTimes = rows.map((row) => row.querySelector('time')!.textContent);
    expect(closureTimes[0]).not.toEqual(closureTimes[2]);
    expect(closureTimes[0]).toEqual(closureTimes[1]);
    expect(new Set(rows.map((row) => row.textContent)).size).toBe(3);
    for (const [language, label] of [
      ['en', 'Permission checks completed'], ['ru', 'Проверка разрешений завершена'],
      ['es', 'Verificación de permisos completada'],
    ] as const) {
      act(() => setLanguage(language));
      for (const [index, row] of rows.entries()) {
        expect(row.querySelector('time')).toHaveAttribute('datetime', records[index].closedAt);
        expect(within(row).getByText(label).querySelector('time')).toHaveAttribute('datetime', checked);
        expect(row).not.toHaveTextContent(records[index].assignmentId);
      }
    }
  });

  it('marks only the confirmed removal when two withheld names close at the same time', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const selected = { ...invite(1), status: 'accepted' as const, recipientName: 'Withheld from history' };
    const other = { ...invite(2), status: 'accepted' as const, recipientId: 'bb000000-1111-4111-b111-111111111112' };
    const state = { ...ownerOverview(), sent: [selected, other] };
    const otherOrganizationId = 'ab000000-1111-4111-a111-222222222222';
    state.organizations = [
      { ...organization, id: otherOrganizationId, directory: { checkedAt, lastAttempt: { finishedAt, outcome: 'unavailable' } } },
      { ...organization, directory: directoryStatus() },
    ];
    const record = { ...summary, recipientName: null, assignmentId: selected.id };
    const earlier = { ...record, assignmentId: other.id };
    const moreRecent = { ...record, assignmentId };
    let releaseOverview!: () => void;
    const overviewRead = new Promise<void>((resolve) => { releaseOverview = resolve; });
    const writes: string[] = [];
    const details: string[] = [];
    let historyReads = 0;
    server.use(
      http.get(path, async () => {
        if (writes.length) await overviewRead;
        return HttpResponse.json(state);
      }),
      http.post(`${path}/invitations/:invitationId/revoke`, ({ params }) => {
        writes.push(String(params.invitationId));
        state.sent = state.sent.filter(({ id }) => id !== params.invitationId);
        return new HttpResponse(null, { status: 204 });
      }),
      http.get(removals, () => {
        historyReads++;
        return HttpResponse.json({ items: historyReads === 1 ? [earlier, record] : [moreRecent, record, earlier] });
      }),
      http.get(`${removals}/:assignmentId`, ({ params, request }) => {
        details.push(String(params.assignmentId));
        expect(Object.fromEntries(new URL(request.url).searchParams)).toEqual({
          accountId: owner, organizationId: organization.id, spaceId,
        });
        return HttpResponse.json({ summary: record, items: [completedEntry] });
      }),
    );
    renderRoute();
    await user.click(await screen.findByRole('button', { name: /Revoke assignment.*Withheld from history/ }));
    try {
      await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke assignment' }));
      await waitFor(() => expect(writes).toEqual([selected.id]));
      expect(historyReads).toBe(0);
      expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
    } finally {
      releaseOverview();
    }

    const result = await screen.findByRole('button', { name: 'Show result' });
    await waitFor(() => expect(result.parentElement).toHaveFocus());
    await user.tab();
    expect(result).toHaveFocus();
    await user.keyboard('{Enter}');
    const row = await screen.findByRole('button', { name: /Colleague name unavailable.*Your selection/ });
    expect(await screen.findByText('Metrics directory')).toBeVisible();
    await waitFor(() => expect(row).toHaveFocus());
    expect(row).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getAllByRole('button', { name: /Colleague name unavailable/ })).toHaveLength(2);
    expect(screen.getAllByText('Your selection')).toHaveLength(1);
    expect(row).toHaveTextContent('Final result pending');
    const directory = within(screen.getByRole('region', { name: 'Employee directory status' }));
    expect(directory.getByText(organization.id).closest('li')).toHaveTextContent('Stale at check');
    expect(directory.getByText(otherOrganizationId).closest('li')).toHaveTextContent('Automation approval unavailable');
    expect(row).not.toHaveTextContent(selected.id);
    expect(row).not.toHaveTextContent(colleague);
    expect(screen.queryByText('Withheld from history')).not.toBeInTheDocument();
    expect(details).toEqual([selected.id]);

    await user.click(screen.getByRole('button', { name: 'Refresh' }));
    expect(await screen.findByText('Metrics directory')).toBeVisible();
    expect(screen.getAllByRole('button', { name: /Colleague name unavailable/ })).toHaveLength(3);
    expect(screen.getAllByText('Your selection')).toHaveLength(1);
    expect(details).toEqual([selected.id, selected.id]);
    expect(writes).toEqual([selected.id]);
  });

  it.each(['Retry action', 'Reload details', 'Rejoin', 'Invitation accepted'] as const)(
    'identifies the original removal after an ambiguous write (%s)',
    async (recovery) => {
      const user = userEvent.setup();
      document.cookie = csrfCookie;
      signedInAs(owner);
      const selected = { ...invite(1), status: 'accepted' as const, expiresAt: null, recipientName: 'Anna' };
      const other = { ...selected, id: invite(2).id, recipientId: 'bb000000-1111-4111-b111-111111111112' };
      const pending = recovery === 'Invitation accepted';
      const action = pending ? 'Withdraw invitation' : 'Revoke assignment';
      const state: OrganizationSharingDto = { ...ownerOverview(), sent: [pending ? invite(1) : selected, other] };
      const record = { ...summary, assignmentId: selected.id, recipientName: null };
      const writes: string[] = [];
      const commands: unknown[] = [];
      const details: string[] = [];
      server.use(
        http.get(path, () => HttpResponse.json(state)),
        http.post(`${path}/invitations/:invitationId/revoke`, async ({ params, request }) => {
          const id = String(params.invitationId);
          writes.push(id);
          await recordCommand(request, commands);
          // Lost acknowledgement for an applied removal, or no write before an invitation is accepted.
          if (!pending) state.sent = state.sent.filter(invitation => invitation.id !== id);
          return new HttpResponse(null, { status: writes.length === 1 ? 503 : 204 });
        }),
        http.get(removals, () => HttpResponse.json({ items: [record, { ...record, assignmentId }] })),
        http.get(`${removals}/:assignmentId`, ({ params }) => {
          details.push(String(params.assignmentId));
          return HttpResponse.json({ summary: record, items: [completedEntry] });
        }),
      );

      const selectedAction = (name: string) => name.startsWith('Revoke assignment') && name.includes(selected.recipientId);
      const otherAction = (name: string) => name.startsWith('Revoke assignment') && name.includes(other.recipientId);
      const { client } = renderRoute();
      await user.click(await screen.findByRole('button', {
        name: name => name.startsWith(action) && name.includes(selected.recipientId),
      }));
      await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: action }));

      const retry = await screen.findByRole('button', { name: 'Retry action' });
      const target = document.getElementById(retry.getAttribute('aria-describedby') ?? '');
      expect(target).toBeVisible();
      expect(retry).toHaveAccessibleDescription(expect.stringContaining(action));
      expect(retry).toHaveAccessibleDescription(expect.stringContaining(`Account ID: ${selected.recipientId}`));
      expect(retry).toHaveAccessibleDescription(expect.stringContaining(`Space ID: ${spaceId}`));
      expect(retry).not.toHaveAccessibleDescription(expect.stringContaining(other.recipientId));
      expect(retry).not.toHaveAccessibleDescription(expect.stringContaining('Anna'));
      expect(screen.getByRole('button', { name: otherAction })).toBeDisabled();
      expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
      expect(writes).toEqual([selected.id]);
      expect(commands).toEqual([{ accountId: owner, operationId: expect.stringMatching(uuid) }]);

      if (recovery === 'Rejoin' || pending) {
        // A fresh overview shows a different assignment or a newly accepted invitation.
        state.sent = [other, pending ? selected : { ...selected, id: invite(3).id }];
        await act(async () => { await client.invalidateQueries({ queryKey: ['organization-sharing'] }); });
        expect(await screen.findByRole('alert')).toHaveTextContent('This item has changed');
        expect(screen.getByRole('button', { name: selectedAction })).toBeEnabled();
        expect(screen.queryByRole('button', { name: 'Retry action' })).not.toBeInTheDocument();
        expect(writes).toEqual([selected.id]);
        return;
      }

      await user.click(screen.getByRole('button', { name: recovery }));
      await waitFor(() => {
        expect(screen.getByRole('button', { name: otherAction })).toBeEnabled();
        expect(screen.queryByRole('button', { name: selectedAction })).not.toBeInTheDocument();
        expect(screen.queryByRole('button', { name: 'Retry action' })).not.toBeInTheDocument();
      });
      if (recovery === 'Retry action') {
        await user.click(await screen.findByRole('button', { name: 'Show result' }));
        expect(await screen.findByText('Metrics directory')).toBeVisible();
        expect(screen.getAllByText('Your selection')).toHaveLength(1);
        expect(details).toEqual([selected.id]);
        expect(writes).toEqual([selected.id, selected.id]);
        expect(commands).toEqual([commands[0], commands[0]]);
      } else {
        expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
        expect(details).toEqual([]);
        expect(writes).toEqual([selected.id]);
        expect(commands).toHaveLength(1);
      }
    },
  );

  it('reads an off-page cancellation by exact ID, retries only the read, and deduplicates the next page', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const invitation = invite(1);
    const later = { ...invite(2), status: 'accepted' as const, recipientId: 'bb000000-1111-4111-b111-111111111112' };
    const state = { ...ownerOverview(), sent: [invitation, later] };
    const record = { ...summary, recipientName: null, assignmentId: invitation.id, status: 'cancelled' as const,
      issuanceCount: 0, serviceCount: 0 };
    const earlier = { ...summary, recipientName: null, assignmentId };
    const laterRecord = { ...earlier, assignmentId: later.id };
    const next = 'older-removals';
    const writes: string[] = [];
    const directReads: string[] = [];
    const listReads: Array<string | null> = [];
    const retryIdentities: string[] = [];
    const unexpectedSummary = { ...earlier, recipientName: 'Wrong detail response' };
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/invitations/:invitationId/revoke`, async ({ params, request }) => {
        const id = String(params.invitationId);
        writes.push(id);
        if (id === later.id) {
          const body = await request.json() as { operationId: string };
          retryIdentities.push(body.operationId);
          if (retryIdentities.length === 1) {
            return HttpResponse.html('<html><title>Sign in</title></html>');
          }
        }
        state.sent = state.sent.filter(({ id: live }) => live !== id);
        return new HttpResponse(null, { status: 204 });
      }),
      http.get(removals, ({ request }) => {
        const after = new URL(request.url).searchParams.get('after');
        listReads.push(after);
        return HttpResponse.json(after === next ? { items: [record] } : {
          items: writes.includes(later.id) && !state.sent.length ? [laterRecord, earlier] : [earlier], next,
        });
      }),
      http.get(`${removals}/:assignmentId`, ({ params, request }) => {
        directReads.push(String(params.assignmentId));
        expect(Object.fromEntries(new URL(request.url).searchParams)).toEqual({
          accountId: owner, organizationId: organization.id, spaceId,
        });
        return HttpResponse.json(params.assignmentId === invitation.id
          ? { items: [], summary: directReads.length === 1 ? unexpectedSummary : record }
          : { items: [completedEntry], summary: laterRecord });
      }),
    );
    renderRoute();
    await user.click(await screen.findByRole('button', { name: /Withdraw invitation.*Account ID/ }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    expect(writes).toEqual([]);
    expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: /Withdraw invitation.*Account ID/ }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Withdraw invitation' }));
    await user.click(await screen.findByRole('button', { name: 'Show result' }));
    expect(await screen.findByText('Could not load the permissions for this removal.')).toBeVisible();
    expect(screen.queryByText('Your selection')).not.toBeInTheDocument();
    expect(screen.queryByText('Wrong detail response')).not.toBeInTheDocument();
    expect(listReads).toEqual([null]);
    await user.click(screen.getByRole('button', { name: 'Retry loading permissions' }));
    expect(await screen.findByRole('button', { name: /Invitation cancelled.*Your selection/ })).toBeVisible();
    expect(directReads).toEqual([invitation.id, invitation.id]);
    expect(writes).toEqual([invitation.id]);

    await user.click(screen.getByRole('button', { name: 'Show more removals' }));
    await waitFor(() => expect(listReads).toEqual([null, next]));
    expect(screen.getAllByRole('button', { name: /Colleague name unavailable/ })).toHaveLength(2);
    expect(screen.getAllByRole('button', { name: /Invitation cancelled.*Your selection/ })).toHaveLength(1);
    for (const [locale, action, selection] of [
      ['ru', 'Показать результат', 'Ваш выбор'],
      ['es', 'Ver resultado', 'Tu selección'],
      ['en', 'Show result', 'Your selection'],
    ] as const) {
      act(() => setLanguage(locale));
      expect(screen.getByRole('button', { name: action })).toBeVisible();
      expect(screen.getAllByText(selection)).toHaveLength(1);
    }

    await user.click(screen.getByRole('button', { name: /Revoke assignment.*Account ID/ }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke assignment' }));
    const retryWrite = await screen.findByRole('button', { name: 'Retry action' });
    expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
    expect(screen.queryByText('Your selection')).not.toBeInTheDocument();
    expect(screen.queryByText('Space assignment revoked.')).not.toBeInTheDocument();
    await user.click(retryWrite);
    expect(await screen.findByRole('button', { name: /Final result pending.*Your selection/ })).toBeVisible();
    expect(screen.queryByRole('button', { name: /Invitation cancelled.*Your selection/ })).not.toBeInTheDocument();
    expect(writes).toEqual([invitation.id, later.id, later.id]);
    expect(retryIdentities).toEqual([expect.stringMatching(uuid), retryIdentities[0]]);
  });

  it('does not restore the confirmed selection after a binding change and a late detail read', async () => {
    const user = userEvent.setup();
    document.cookie = csrfCookie;
    signedInAs(owner);
    const invitation = { ...invite(1), status: 'accepted' as const };
    const state = { ...ownerOverview(), sent: [invitation] };
    const record = { ...summary, recipientName: null, assignmentId: invitation.id };
    let releaseDetails!: () => void;
    const pendingDetails = new Promise<void>((resolve) => { releaseDetails = resolve; });
    let detailReadStarted = false;
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.post(`${path}/invitations/${invitation.id}/revoke`, () => {
        state.sent = [];
        return new HttpResponse(null, { status: 204 });
      }),
      http.get(removals, () => HttpResponse.json({ items: [record] })),
      http.get(`${path}/removals/${newBindingId}`, () => HttpResponse.json({ items: [record] })),
      http.get(`${removals}/${invitation.id}`, async () => {
        detailReadStarted = true;
        await pendingDetails;
        return HttpResponse.json({ summary: record, items: [completedEntry] });
      }),
    );
    const { client } = renderRoute();
    await user.click(await screen.findByRole('button', { name: /Revoke assignment.*Account ID/ }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke assignment' }));
    expect(await screen.findByText('Your selection')).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Show result' }));
    try {
      await waitFor(() => expect(detailReadStarted).toBe(true));
      state.ownedSpaces[0].bindingId = newBindingId;
      await act(() => client.invalidateQueries({ queryKey: ['organization-sharing'] }));
      await waitFor(() => expect(screen.getByRole('button', { name: 'Access removal history' }))
        .toHaveAttribute('aria-expanded', 'false'));
      expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
      await user.click(screen.getByRole('button', { name: 'Access removal history' }));
      expect(await screen.findByRole('button', { name: /Colleague name unavailable/ })).toBeVisible();
      expect(screen.queryByText('Your selection')).not.toBeInTheDocument();
    } finally {
      await act(async () => releaseDetails());
    }
    expect(screen.queryByText('Metrics directory')).not.toBeInTheDocument();
    state.ownedSpaces[0].bindingId = bindingId;
    await act(() => client.invalidateQueries({ queryKey: ['organization-sharing'] }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Access removal history' }))
      .toHaveAttribute('aria-expanded', 'false'));
    await user.click(screen.getByRole('button', { name: 'Access removal history' }));
    expect(await screen.findByRole('button', { name: /Colleague name unavailable/ })).toBeVisible();
    expect(screen.queryByText('Your selection')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
  });

  it('uses the server aggregate across pages and keeps the open removal on a language change', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    const recipientName = `Anna ${'VeryLongRecipientName'.repeat(8)}`;
    const record = { ...summary, recipientName };
    const cursor = 'opaque+cursor/?&=';
    const checkedBeforeCompletion = '2026-12-16T10:05:30Z';
    const reads: Array<string | null> = [];
    const detailReads: Array<string | null> = [];
    function readCursor(request: Request) {
      expect(request.method).toBe('GET');
      expect(request.credentials).toBe('same-origin');
      expect(request.cache).toBe('no-store');
      expect(request.redirect).toBe('error');
      const params = new URL(request.url).searchParams;
      expect(params.get('accountId')).toBe(owner);
      expect(params.get('organizationId')).toBe(organization.id);
      expect(params.get('spaceId')).toBe(spaceId);
      return params.get('after');
    }

    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, ({ request }) => {
        const after = readCursor(request);
        reads.push(after);
        return HttpResponse.json(after ? {
          next: cursor,
          items: [record, {
            assignmentId: 'different-cancelled-assignment', status: 'cancelled', closedAt,
            issuanceCount: 0, serviceCount: 0,
          }],
        } : { items: [record], next: cursor });
      }),
      http.get(`${removals}/${assignmentId}`, ({ request }) => {
        const after = readCursor(request);
        detailReads.push(after);
        const waiting: SharingRemovalEntry = {
          serviceName: 'Runbooks', clientName: 'Editor app', issuedAt: completedEntry.issuedAt,
          status: 'pending', reason: 'confirmation',
        };
        const timedOut: SharingRemovalEntry = { ...waiting, serviceName: 'Legacy report', reason: 'timeout' };
        return HttpResponse.json(after ? {
          summary: record, items: [{ ...completedEntry, checkedAt: checkedBeforeCompletion }], next: cursor,
        }
          : { summary: record, items: [waiting, timedOut, completedEntry], next: cursor });
      }),
    );
    renderRoute();
    const history = await screen.findByRole('button', { name: 'Access removal history' });
    expect(reads).toEqual([]);
    expect(history).toHaveAttribute('aria-expanded', 'false');
    history.focus();
    await user.keyboard('{Enter}');
    const row = await screen.findByRole('button', { name: /Anna/ });
    expect(row).toHaveTextContent('Final result pending');
    expect(row).toHaveTextContent('Permissions issued 65');
    expect(row.querySelector('time')).toHaveAttribute('datetime', closedAt);
    expect(detailReads).toEqual([]);
    await user.click(screen.getByRole('button', { name: 'Show more removals' }));
    expect(await screen.findByRole('button', { name: /Invitation cancelled/ })).toHaveTextContent('Colleague name unavailable');
    expect(screen.getAllByRole('button', { name: /Anna/ })).toHaveLength(1);
    expect(screen.queryByRole('button', { name: 'Show more removals' })).toBeNull();
    row.focus();
    await user.keyboard(' ');
    expect(await screen.findByText('Waiting for confirmation that the request has finished.')).toBeVisible();
    expect(screen.getByText('The check took too long. Hub will try again.')).toBeVisible();
    const firstCompleted = screen.getByText('Desktop app').closest('li')!;
    expect(firstCompleted.querySelectorAll(`time[datetime="${completedAt}"]`)).toHaveLength(1);
    expect(within(firstCompleted).queryByText('Last checked')).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Next page' }));
    const completedRow = (await screen.findByText('Desktop app')).closest('li')!;
    expect(screen.queryAllByText('Editor app')).toHaveLength(0);
    expect(row).toHaveTextContent('Final result pending');
    expect(screen.queryByText(assignmentId)).toBeNull();
    expect(within(completedRow).getByText('Last checked').querySelector('time')).toHaveAttribute('datetime', checkedBeforeCompletion);
    expect(screen.getByRole('button', { name: 'Next page' })).toHaveAttribute('aria-disabled', 'true');

    await user.click(screen.getByRole('button', { name: 'Previous page' }));
    expect(await screen.findByText('Waiting for confirmation that the request has finished.')).toBeVisible();

    act(() => setLanguage('ru'));
    expect(screen.getByRole('button', { name: 'История отключений' })).toHaveAttribute('aria-expanded', 'true');
    expect(row).toHaveAttribute('aria-expanded', 'true');
    expect(row).toHaveTextContent('Ждём итога проверки');
    expect(screen.getByText('Ждём подтверждения завершения обращения.')).toBeVisible();
    expect(screen.getByText('Проверка заняла слишком много времени. Hub повторит её.')).toBeVisible();
    expect(row.querySelector('time')).toHaveTextContent(new Intl.DateTimeFormat('ru', {
      dateStyle: 'medium', timeStyle: 'medium',
    }).format(new Date(closedAt)));
    act(() => setLanguage('es'));
    expect(screen.getByRole('button', { name: 'Historial de revocaciones' })).toHaveAttribute('aria-expanded', 'true');
    expect(row).toHaveTextContent('Resultado final pendiente');
    expect(screen.getByText('Esperando confirmación de que terminó la solicitud.')).toBeVisible();
    expect(screen.getByText('La revisión tardó demasiado. Hub volverá a intentarlo.')).toBeVisible();
    expect(reads).toEqual([null, cursor]);
    expect(detailReads).toEqual([null, cursor, null]);
  });

  it.each([
    ['ru', 'История отключений', 'Hub завершил проверку отзыва',
      'Hub проверил прежние разрешения. Уже переданные ответы могут остаться в приложении.'],
    ['en', 'Access removal history', 'Hub finished checking access removal',
      'Hub checked the original permissions. Responses already sent may remain in the app.'],
    ['es', 'Historial de revocaciones', 'El Hub terminó de verificar la revocación',
      'El Hub revisó los permisos originales. Las respuestas ya enviadas pueden seguir en la aplicación.'],
  ] as const)('scopes the result to Hub and explains it once per expanded removal in %s', async (
    language, history, label, notice,
  ) => {
    const user = userEvent.setup();
    signedInAs(owner);
    act(() => setLanguage(language));
    const reported = { ...summary, issuanceCount: 2, status: 'completed', completedAt };
    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, () => HttpResponse.json({ items: [reported] })),
      http.get(`${removals}/${assignmentId}`, () => HttpResponse.json({
        summary: reported, items: [completedEntry, { ...completedEntry, serviceName: 'Runbooks' }],
      })),
    );

    renderRoute();
    await user.click(await screen.findByRole('button', { name: history }));
    const row = await screen.findByRole('button', { name: /Anna/ });
    expect(row).toHaveTextContent(label);
    expect(screen.queryByText(notice)).toBeNull();
    await user.click(row);
    expect(await screen.findByText(notice)).toBeVisible();
    const results = within(screen.getByRole('group', { name: history }));
    for (const service of ['Metrics directory', 'Runbooks']) {
      expect(results.getByText(service).closest('li')).toHaveTextContent(label);
    }
    await user.click(row);
    expect(row).toHaveTextContent(label);
    expect(screen.queryByText(notice)).toBeNull();
  });

  it.each([
    ['missing completion date', { completedAt: null }, [completedEntry]],
    ['missing count', { issuanceCount: undefined }, [completedEntry]],
    ['withheld recipient', { recipientName: null }, [{ ...completedEntry, completedAt: null }]],
    ['different microsecond', { completedAt: '2026-12-16T10:06:00.123001Z' },
      [{ ...completedEntry, completedAt: '2026-12-16T10:06:00.123002+00:00' }]],
    ['no permissions', { issuanceCount: 0, serviceCount: 0 }, []],
    ['empty page', {}, []],
    ['truncated result', { issuanceCount: 2 }, [completedEntry]],
    ['different completion time', { completedAt: '2026-12-16T10:07:00Z' }, [completedEntry]],
    ['missing permission date', {}, [{ ...completedEntry, completedAt: 'unknown' }]],
    ['outstanding receipt', {}, [{ ...completedEntry, reason: 'confirmation' }]],
    ['mixed statuses', { issuanceCount: 2 }, [completedEntry, { ...completedEntry, status: 'pending' }]],
  ] as const)('withholds completion on conflicting detail evidence (%s)', async (_, changes, items) => {
    const user = userEvent.setup();
    signedInAs(owner);
    const reported = { ...summary, serviceCount: 1, issuanceCount: 1, status: 'completed', completedAt, ...changes };
    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, () => HttpResponse.json({ items: [{ ...reported, recipientName: 'Anna' }] })),
      http.get(`${removals}/${assignmentId}`, () => HttpResponse.json({ summary: reported, items })),
    );

    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    const row = await screen.findByRole('button', { name: /Anna/ });
    if (!reported.completedAt || !reported.issuanceCount) expect(row).toHaveTextContent('Status unavailable');
    expect(row).not.toHaveTextContent('NaN');
    await user.click(row);
    expect(await screen.findByRole('alert')).toHaveTextContent('Could not load the permissions');
    expect(row).toHaveTextContent('Status unavailable');
    if (!reported.recipientName) {
      expect(row).toHaveTextContent('Colleague name unavailable');
      await user.click(row);
      expect(screen.queryByText('Anna')).toBeNull();
    }
    expect(screen.queryByText(/Hub finished checking/)).toBeNull();
    expect(screen.queryByText(/Responses already sent/)).toBeNull();
  });

  it.each([null, 'second-page'])('rejects a truncated result or repeated cursor (%s) after paging', async next => {
    const user = userEvent.setup();
    signedInAs(owner);
    const reported = { ...summary, issuanceCount: 22, status: 'completed', completedAt };
    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, () => HttpResponse.json({ items: [summary] })),
      http.get(`${removals}/${assignmentId}`, ({ request }) => HttpResponse.json(
        new URL(request.url).searchParams.has('after')
          ? { summary: reported, items: [completedEntry], next }
          : { summary: reported, items: Array.from({ length: 20 }, () => completedEntry), next: 'second-page' },
      )),
    );

    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    const row = await screen.findByRole('button', { name: /Anna/ });
    await user.click(row);
    await user.click(await screen.findByRole('button', { name: 'Next page' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Could not load the permissions');
    expect(row).toHaveTextContent('Status unavailable');
    expect(screen.queryByText(/Responses already sent/)).toBeNull();
  });

  it('never uses a status notice as an unknown reason for a pending permission', async () => {
    server.use(
      http.get(removals, () => HttpResponse.json({ items: [summary] })),
      http.get(`${removals}/${assignmentId}`, () => HttpResponse.json({
        summary, items: [{ ...completedEntry, status: 'pending', completedAt: null, reason: 'completedNotice' }],
      })),
    );
    await showRecentRemoval();
    expect(await screen.findByText('Metrics directory')).toBeVisible();
    expect(screen.queryByText(/Responses already sent/)).toBeNull();
  });

  it('shows one current page, retries its cursor, and reads the previous page again after completion', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    const cursor = 'second-page';
    const reported = { ...summary, issuanceCount: 2, status: 'completed' as const, completedAt, recipientName: 'Anna Updated' };
    const reads: Array<string | null> = [];
    let releaseSecondPage!: () => void;
    const holdSecondPage = new Promise<void>((resolve) => { releaseSecondPage = resolve; });
    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, () => HttpResponse.json({ items: [summary] })),
      http.get(`${removals}/${assignmentId}`, async ({ request }) => {
        const after = new URL(request.url).searchParams.get('after');
        reads.push(after);
        if (reads.length === 1) return HttpResponse.json({ summary, next: cursor, items: [{
          ...completedEntry, status: 'pending', completedAt: null, serviceName: 'Waiting for earlier version',
        }] });
        if (reads.length === 2) {
          await holdSecondPage;
          return new HttpResponse(null, { status: 503 });
        }
        if (after === cursor) return HttpResponse.json({ summary: reported, items: [completedEntry] });
        return HttpResponse.json({ summary: reported, next: cursor, items: [{
          ...completedEntry, serviceName: 'Earlier permission completed',
        }] });
      }),
    );

    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    const row = await screen.findByRole('button', { name: /Anna/ });
    await user.click(row);
    expect(await screen.findByText('Waiting for earlier version')).toBeVisible();
    const next = screen.getByRole('button', { name: 'Next page' });
    try {
      next.focus();
      await user.keyboard('{Enter}');
      expect(await screen.findByText('Loading permissions…')).toBeVisible();
      expect(screen.queryByText('Waiting for earlier version')).toBeNull();
      expect(next).toHaveFocus();
      expect(next).toHaveAttribute('aria-disabled', 'true');
    } finally {
      await act(async () => releaseSecondPage());
    }
    expect(await screen.findByRole('alert')).toHaveTextContent('Could not load the permissions');
    expect(row).toHaveTextContent('Status unavailable');
    await user.click(screen.getByRole('button', { name: 'Retry loading permissions' }));
    expect(await screen.findByText('Metrics directory')).toBeVisible();
    expect(row).toHaveTextContent('Anna Updated');
    expect(row).toHaveTextContent('Hub finished checking access removal');
    expect(screen.queryByText('Waiting for earlier version')).toBeNull();

    await user.click(screen.getByRole('button', { name: 'Previous page' }));
    expect(await screen.findByText('Earlier permission completed')).toBeVisible();
    expect(screen.queryByText('Metrics directory')).toBeNull();
    expect(screen.queryByText('Waiting for earlier version')).toBeNull();
    expect(reads).toEqual([null, cursor, cursor, null]);
  });

  it('replaces the aggregate with fresh detail results and clears protected rows on an authorization failure', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    const reported = { ...summary, serviceCount: 1, issuanceCount: 1, status: 'completed' as const, completedAt };
    let detailRead = 0;
    let listRead = 0;
    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, () => {
        listRead++;
        return listRead === 1 ? HttpResponse.json({ items: [summary] }) : new HttpResponse(null, { status: 403 });
      }),
      http.get(`${removals}/${assignmentId}`, () => {
        detailRead++;
        if (detailRead === 1 || detailRead === 3) return new HttpResponse(null, { status: 503 });
        if (detailRead === 2) return HttpResponse.json({ summary: reported, items: [completedEntry] });
        return new HttpResponse('old protected value', { status: 403 });
      }),
    );

    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    const row = await screen.findByRole('button', { name: /Anna/ });
    await user.click(row);
    expect(await screen.findByRole('alert')).toHaveTextContent('Could not load the permissions');
    expect(screen.queryByText('Metrics directory')).toBeNull();
    expect(row).toHaveTextContent('Status unavailable');
    await user.click(screen.getByRole('button', { name: 'Retry loading permissions' }));
    expect(await screen.findByText('Metrics directory')).toBeVisible();
    expect(row).toHaveTextContent('Hub finished checking access removal');
    expect(row.querySelectorAll('time')[1]).toHaveAttribute('datetime', completedAt);
    await user.click(row);
    expect(row).toHaveTextContent('Hub finished checking access removal');
    expect(screen.queryByText('Metrics directory')).toBeNull();

    await user.click(row);
    expect(await screen.findByRole('alert')).toHaveTextContent('Could not load the permissions');
    expect(screen.queryByText('Metrics directory')).toBeNull();
    expect(row).toHaveTextContent('Status unavailable');
    expect(row.querySelectorAll('time')).toHaveLength(1);
    await user.click(row);
    expect(row).toHaveTextContent('Status unavailable');

    await user.click(row);
    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
    expect(screen.queryByText('Anna')).toBeNull();
    expect(screen.queryByText('Metrics directory')).toBeNull();
    expect(screen.queryByText('old protected value')).toBeNull();
    expect(screen.queryByText('Hub finished checking access removal')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Refresh' })).toBeNull();
    expect(listRead).toBe(1);
    expect(screen.queryByText('No removals recorded for this Space.')).toBeNull();
  });

  it('does not restore protected rows after a denied history refresh and a late detail page', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    let listRead = 0;
    let pageStarted = false;
    let releasePage!: () => void;
    const nextPage = new Promise<void>((resolve) => { releasePage = resolve; });
    server.use(
      http.get(path, () => HttpResponse.json(ownerOverview())),
      http.get(removals, () => ++listRead === 1
        ? HttpResponse.json({ items: [summary] }) : new HttpResponse(null, { status: 403 })),
      http.get(`${removals}/${assignmentId}`, async ({ request }) => {
        if (new URL(request.url).searchParams.has('after')) {
          pageStarted = true;
          await nextPage;
          return HttpResponse.json({ summary, items: [{ ...completedEntry, serviceName: 'Late old service' }] });
        }
        return HttpResponse.json({ summary, items: [completedEntry], next: 'next-page' });
      }),
    );
    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    await user.click(await screen.findByRole('button', { name: /Anna/ }));
    expect(await screen.findByText('Metrics directory')).toBeVisible();
    try {
      await user.click(screen.getByRole('button', { name: 'Next page' }));
      await waitFor(() => expect(pageStarted).toBe(true));
      await user.click(screen.getByRole('button', { name: 'Refresh' }));
      expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toBeVisible();
      expect(screen.queryByText('Anna')).toBeNull();
      expect(screen.queryByText('Metrics directory')).toBeNull();
    } finally {
      await act(async () => releasePage());
    }
    expect(screen.queryByText('Late old service')).toBeNull();
    expect(screen.queryByText('Anna')).toBeNull();
  });

  it('keeps the selection across refresh and discards a late response after the account and organization change', async () => {
    const user = userEvent.setup();
    let state = ownerOverview();
    signedInAs(owner);
    const report = { ...summary, status: 'incomplete' as const };
    const entry = { ...completedEntry, status: 'incomplete' as const, reason: 'history' as const, completedAt: null };
    let releaseRefresh!: () => void;
    const refreshPending = new Promise<void>((resolve) => { releaseRefresh = resolve; });
    let releaseOldDetails!: () => void;
    const detailsPending = new Promise<void>((resolve) => { releaseOldDetails = resolve; });
    let awaitDetail = false;
    let detailStarted = false;
    let listRead = 0;
    let detailRead = 0;
    server.use(
      http.get(path, () => HttpResponse.json(state)),
      http.get(removals, async ({ request }) => {
        const params = new URL(request.url).searchParams;
        expect(params.get('accountId')).toBe(state.accountId);
        expect(params.get('organizationId')).toBe(state.organizations[0].id);
        expect(params.get('spaceId')).toBe(spaceId);
        listRead++;
        if (listRead === 2) await refreshPending;
        return HttpResponse.json({ items: state.accountId === owner ? [summary] : [{
          ...summary, recipientName: 'New organization’s colleague',
        }] });
      }),
      http.get(`${removals}/${assignmentId}`, async () => {
        detailRead++;
        if (awaitDetail) {
          detailStarted = true;
          await detailsPending;
          return HttpResponse.json({ summary, items: [{ ...entry, serviceName: 'Late old service' }] });
        }
        return HttpResponse.json(detailRead === 1 ? { summary, items: [completedEntry] }
          : { summary: report, items: [entry] });
      }),
    );

    const { client } = renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    await user.click(await screen.findByRole('button', { name: /Anna/ }));
    expect(await screen.findByText('Metrics directory')).toBeVisible();
    expect(screen.queryByText(/Responses already sent/)).toBeNull();
    try {
      await user.click(screen.getByRole('button', { name: 'Refresh' }));
      await waitFor(() => expect(listRead).toBe(2));
      expect(screen.queryByText('Anna')).toBeNull();
    } finally {
      await act(async () => releaseRefresh());
    }
    expect(await screen.findByText('Records are incomplete for this permission.')).toBeVisible();
    const row = screen.getByRole('button', { name: /Anna/ });
    expect(row).toHaveAttribute('aria-expanded', 'true');
    expect(row).toHaveTextContent('Incomplete history');

    awaitDetail = true;
    try {
      await user.click(row);
      await user.click(row);
      await waitFor(() => expect(detailStarted).toBe(true));
      state = ownerOverview(colleague, '2b000000-1111-4111-a111-111111111111');
      signedInAs(colleague);
      await act(() => client.invalidateQueries({ queryKey: queryKeys.auth.me() }));
      expect(await screen.findByText(colleague)).toBeVisible();
      const history = screen.getByRole('button', { name: 'Access removal history' });
      expect(history).toHaveAttribute('aria-expanded', 'false');
      expect(screen.queryByText('Anna')).toBeNull();
      await user.click(history);
      expect(await screen.findByRole('button', { name: /New organization’s colleague/ })).toBeVisible();
    } finally {
      await act(async () => releaseOldDetails());
    }
    expect(screen.queryByText('Late old service')).toBeNull();
    expect(screen.queryByText('Anna')).toBeNull();
  });
});

describe('Refreshing Team sharing after a confirmed action', () => {
  async function startRemoval(
    readOverview: (state: OrganizationSharingDto) => Response | Promise<Response>,
    beforeRevoke?: () => Promise<void>,
  ) {
    const user = userEvent.setup();
    signedInAs(owner);
    document.cookie = csrfCookie;
    const selected = { ...invite(1), status: 'accepted' as const };
    const sibling = { ...invite(2), status: 'accepted' as const, recipientId: 'bb000000-1111-4111-b111-111111111112' };
    const state = { ...ownerOverview(), sent: [selected] };
    const writes: string[] = [];
    const details: string[] = [];
    const record = { ...summary, assignmentId: selected.id };
    server.use(
      http.get(path, () => readOverview(state)),
      http.post(`${path}/invitations/:id/revoke`, async ({ params }) => {
        writes.push(String(params.id));
        await beforeRevoke?.();
        state.sent = [];
        return new HttpResponse(null, { status: 204 });
      }),
      http.get(removals, () => HttpResponse.json({ items: [record, { ...record, assignmentId: sibling.id }] })),
      http.get(`${removals}/:id`, ({ params }) => {
        details.push(String(params.id));
        return HttpResponse.json({ summary: record, items: [completedEntry] });
      }),
    );
    const { client } = renderRoute();
    await user.click(await screen.findByRole('button', { name: /Revoke assignment.*Account ID/ }));
    await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Revoke assignment' }));
    return { user, client, selected, writes, details };
  }

  const successMessage = 'Space assignment revoked.';

  it.each([
    [503, 403],
    [408, 401],
    [429, 404],
    ['network failure', 409],
    [503, 'account change'],
  ] as const)(
    'restores the exact result after %s, then clears it after %s',
    async (temporaryFailure, authorityChange) => {
      let reads = 0;
      let responseStatus = 200;
      let switched = false;
      const { user, client, selected, writes, details } = await startRemoval((state) => {
        if (++reads === 2) {
          return temporaryFailure === 'network failure'
            ? HttpResponse.error()
            : new HttpResponse(null, { status: temporaryFailure });
        }
        if (responseStatus !== 200) return new HttpResponse(null, { status: responseStatus });
        return HttpResponse.json(switched ? ownerOverview(colleague) : state);
      });
      const reload = await screen.findByRole('button', { name: 'Reload team sharing' });
      expect(screen.queryByText(successMessage)).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: /Revoke assignment.*Account ID/ })).not.toBeInTheDocument();
      expect(details).toEqual([]);

      await user.click(reload);
      expect(await screen.findByText(successMessage)).toBeVisible();
      await user.click(await screen.findByRole('button', { name: 'Show result' }));
      expect(await screen.findByRole('button', { name: /Anna.*Your selection/ })).toBeVisible();
      expect(screen.getAllByText('Your selection')).toHaveLength(1);
      expect(writes).toEqual([selected.id]);
      expect(details).toEqual([selected.id]);

      if (authorityChange !== 'account change') {
        responseStatus = authorityChange;
        const accessError = {
          401: 'Sign in to view your team sharing details.',
          403: 'Sign in again with your organization SSO to manage team sharing.',
          404: 'Team sharing is unavailable here.',
          409: 'Could not load team sharing.',
        }[authorityChange];
        await act(async () => { await client.invalidateQueries({ queryKey: ['organization-sharing'] }); });
        expect(await screen.findByText(accessError)).toBeVisible();
        expect(reads).toBe(4);
        expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
        expect(screen.queryByText(successMessage)).not.toBeInTheDocument();
        responseStatus = 200;
        await act(async () => { await client.invalidateQueries({ queryKey: ['organization-sharing'] }); });
      } else {
        switched = true;
        signedInAs(colleague);
        await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
        expect(await screen.findByText(colleague, { selector: 'code' })).toBeVisible();
      }

      expect(await screen.findByRole('button', { name: 'Access removal history' })).toBeVisible();
      expect(screen.queryByRole('button', { name: 'Show result' })).not.toBeInTheDocument();
      expect(screen.queryByText(successMessage)).not.toBeInTheDocument();
      expect(screen.queryByText('Your selection')).not.toBeInTheDocument();
      expect(details).toEqual([selected.id]);
    },
  );

  it('starts a new overview GET after 204 while the pre-204 GET is still unresolved', async () => {
    let releasePost!: () => void;
    let releaseRead!: () => void;
    const post = new Promise<void>((resolve) => { releasePost = resolve; });
    const read = new Promise<void>((resolve) => { releaseRead = resolve; });
    const includesAssignment: boolean[] = [];
    const { client, selected, writes } = await startRemoval(async (state) => {
      const response = HttpResponse.json(state);
      includesAssignment.push(state.sent.length > 0);
      if (includesAssignment.length === 2) await read;
      return response;
    }, () => post);
    let earlierRefresh: Promise<void> | undefined;
    try {
      await waitFor(() => expect(writes).toEqual([selected.id]));
      await act(async () => { earlierRefresh = client.invalidateQueries({ queryKey: ['organization-sharing'] }); });
      await waitFor(() => expect(includesAssignment).toEqual([true, true]));

      await act(async () => { releasePost(); });
      await waitFor(() => expect(includesAssignment).toEqual([true, true, false]));
      expect(await screen.findByText(successMessage)).toBeVisible();
      expect(screen.queryByRole('button', { name: /Revoke assignment.*Account ID/ })).not.toBeInTheDocument();
    } finally {
      await act(async () => { releasePost(); releaseRead(); await earlierRefresh; });
    }
    expect(screen.queryByRole('button', { name: /Revoke assignment.*Account ID/ })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Show result' })).toBeVisible();
    expect(writes).toEqual([selected.id]);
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

  it('drops open removal history when a directory refresh replaces a same-name organization', async () => {
    const user = userEvent.setup();
    signedInAs(owner);
    const nextId = 'ab000000-1111-4111-a111-222222222222';
    const initial = ownerOverview();
    initial.organizations[0].directory = directoryStatus();
    // Keep the same account, Space and binding so only the organization distinguishes these scopes.
    const next = ownerOverview(owner, nextId);
    next.organizations[0].directory = { checkedAt, lastAttempt: { finishedAt, outcome: 'unavailable' } };
    const historyReads: Array<Record<string, string>> = [];
    const unexpected: string[] = [];
    let reads = 0;
    server.use(
      http.get(path, () => HttpResponse.json(++reads === 1 ? initial : next)),
      http.get(removals, ({ request }) => {
        const params = Object.fromEntries(new URL(request.url).searchParams);
        historyReads.push(params);
        return HttpResponse.json({ items: [params.organizationId === nextId ? { ...summary, recipientName: 'Taylor' } : summary] });
      }),
      http.get(`${removals}/${assignmentId}`, ({ request }) => {
        historyReads.push(Object.fromEntries(new URL(request.url).searchParams));
        return HttpResponse.json({ summary, items: [completedEntry] });
      }),
      http.all(/\/api\/organization-sharing(?:\/|$)/, ({ request }) => {
        unexpected.push(`${request.method} ${new URL(request.url).pathname}`);
        return new HttpResponse(null, { status: 400 });
      }),
    );

    renderRoute();
    await user.click(await screen.findByRole('button', { name: 'Access removal history' }));
    await user.click(await screen.findByRole('button', { name: /Anna/ }));
    expect(await screen.findByText('Metrics directory')).toBeVisible();
    expect(screen.getByText('Stale at check')).toBeVisible();
    await user.click(screen.getByRole('button', { name: 'Refresh status' }));
    expect(await screen.findByText('Automation approval unavailable')).toBeVisible();
    const directory = within(screen.getByRole('region', { name: 'Employee directory status' }));
    expect(directory.getByText(nextId)).toBeVisible();
    expect(directory.queryByText(organization.id)).toBeNull();
    expect(directory.queryByText('Stale at check')).toBeNull();
    expect(screen.queryByText('Metrics directory')).toBeNull();
    expect(screen.queryByText('Anna')).toBeNull();
    const history = screen.getByRole('button', { name: 'Access removal history' });
    expect(history).toHaveAttribute('aria-expanded', 'false');
    const originalScope = { accountId: owner, organizationId: organization.id, spaceId };
    expect(historyReads).toEqual([originalScope, originalScope]);
    await user.click(history);
    expect(await screen.findByRole('button', { name: /Taylor/ })).toHaveAttribute('aria-expanded', 'false');
    expect(screen.queryByText('Anna')).toBeNull();
    expect(screen.queryByText('Metrics directory')).toBeNull();
    expect(historyReads).toEqual([originalScope, originalScope, { ...originalScope, organizationId: nextId }]);
    expect(reads).toBe(2);
    expect(unexpected).toEqual([]);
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
      await user.click(await screen.findByRole('button', { name: spaceAction('Accept invitation', 'Space ID', invitation.spaceId) }));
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
