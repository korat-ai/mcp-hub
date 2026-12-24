import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import { routeTree } from '@/routeTree.gen';
import type { OrganizationSharingDto, SharedServicesDto, SharedServiceWork, SharingInvitationDto } from '@/types/api';
import { server } from '../setup';

const owner = 'aa000000-1111-4111-a111-111111111111';
const reviewer = 'bb000000-1111-4111-b111-111111111111';
const recipient = 'cc000000-1111-4111-c111-111111111111';
const serviceId = 'synthetic-service';
const sourceRevision = '443a68b4';
const serviceName = 'Rollback {name} / 東京';
const spaceName = 'Release / فريق';
const spaceId = 'a7000000-1111-4111-a111-111111111116';
const organizationName = 'Ops & Support';
const sharingPath = '/api/organization-sharing';
const servicesPath = `${sharingPath}/services`;
const csrf = 'synthetic-team-languages';
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const summary = { id: serviceId, spaceName, name: serviceName, mode: 'anonymousHttp' } as const;

function sharing(accountId: string, overrides: Partial<OrganizationSharingDto> = {}): OrganizationSharingDto {
  return { accountId, organizations: [], ownedSpaces: [], sent: [], received: [], ...overrides };
}

function services(accountId: string, overrides: Partial<SharedServicesDto> = {}): SharedServicesDto {
  return { accountId, managed: [], work: [], catalog: [], ...overrides };
}

function work(overrides: Partial<SharedServiceWork> = {}): SharedServiceWork {
  return {
    ...summary, bindingId: 'binding', sourceRevision, status: 'pending',
    publisherId: owner, reviewerId: reviewer, recipientId: recipient,
    publisherName: 'Release Engineer', reviewerName: 'Security Reviewer',
    canSubmit: false, canDecide: false, canWithdraw: false,
    ...overrides,
  };
}

function renderTeam(account: () => string, entry: string) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: account(), displayName: 'Synthetic Account', primaryEmail: 'synthetic@example.test',
      providers: [], pendingEmailChange: null,
    })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
  );
  const router = createRouter({ routeTree, basepath: '/app', history: createMemoryHistory({ initialEntries: [entry] }) });
  render(
    <ThemeProvider>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  document.cookie = `__Host-XSRF-TOKEN=${csrf}; path=/; Secure`;
  return { client, router, user: userEvent.setup() };
}

async function record(request: Request) {
  expect(request.credentials).toBe('same-origin');
  expect(request.headers.get('x-xsrf-token')).toBe(csrf);
  return request.json();
}

const localized = [
  {
    locale: 'ru', accountSections: 'Разделы учётной записи', sharing: 'Общий доступ',
    pendingInvite: 'Ожидает ответа', expires: 'Действует до', copyId: 'Скопировать ID учётной записи',
    copied: 'ID учётной записи скопирован.', decline: 'Отклонить', spaceIdLabel: 'ID пространства',
    declineInvitation: 'Отклонить приглашение', declineTitle: `Отклонить приглашение в «${spaceName}»?`, cancel: 'Отмена',
    reviewer: 'Проверяющий', pendingReview: 'Ожидает проверки', approve: 'Одобрить',
    approveTitle: `Одобрить «${serviceName}»?`, approveDescription: /не предоставит доступ к инструментам/,
    approved: 'Сервис одобрен для каталога получателя.', catalog: 'Ваш каталог', mode: 'Анонимный HTTP',
    withdraw: 'Отозвать', withdrawTitle: `Отозвать «${serviceName}»?`,
    withdrawTarget: `Отозвать «${serviceName}». ID публикации ${serviceId}`, withdrawDescription: /запись о сервисе будет удалена из каталога/,
    withdrawn: 'Сервис отозван.', emptyCatalog: 'С вами пока не поделились ни одним одобренным сервисом.',
    continueSso: 'Продолжить через SSO',
  },
  {
    locale: 'es', accountSections: 'Secciones de la cuenta', sharing: 'Acceso del equipo',
    pendingInvite: 'Pendiente', expires: 'Vence el', copyId: 'Copiar ID de la cuenta',
    copied: 'Se copió el ID de la cuenta.', decline: 'Rechazar', spaceIdLabel: 'ID del espacio',
    declineInvitation: 'Rechazar invitación', declineTitle: `¿Rechazar la invitación a «${spaceName}»?`, cancel: 'Cancelar',
    reviewer: 'Revisor', pendingReview: 'Pendiente de revisión', approve: 'Aprobar',
    approveTitle: `¿Aprobar «${serviceName}»?`, approveDescription: /ni autoriza el uso de las herramientas/,
    approved: 'Se aprobó el servicio para el catálogo del destinatario.', catalog: 'Tu catálogo', mode: 'HTTP anónimo',
    withdraw: 'Retirar', withdrawTitle: `¿Retirar «${serviceName}»?`,
    withdrawTarget: `Retirar «${serviceName}». ID de la publicación ${serviceId}`, withdrawDescription: /se quitará la entrada del catálogo/,
    withdrawn: 'Se retiró el servicio.', emptyCatalog: 'No han compartido ningún servicio aprobado contigo.',
    continueSso: 'Continuar con SSO',
  },
] as const;

const localizedWithdrawal = [
  {
    locale: 'en', unavailable: 'Unavailable service', publicationId: 'Publication ID', space: 'Space',
    recipient: 'Recipient', sourceVersion: 'Source version', profileVersion: 'Profile version',
    withdraw: 'Withdraw', cancel: 'Cancel', title: (name: string) => `Withdraw ${name}?`,
    target: (name: string, id: string) => `Withdraw ${name}. Publication ID ${id}`,
  },
  {
    locale: 'ru', unavailable: 'Сервис недоступен', publicationId: 'ID публикации', space: 'Пространство',
    recipient: 'Получатель', sourceVersion: 'Версия источника', profileVersion: 'Версия профиля',
    withdraw: 'Отозвать', cancel: 'Отмена', title: (name: string) => `Отозвать «${name}»?`,
    target: (name: string, id: string) => `Отозвать «${name}». ID публикации ${id}`,
  },
  {
    locale: 'es', unavailable: 'Servicio no disponible', publicationId: 'ID de la publicación', space: 'Espacio',
    recipient: 'Destinatario', sourceVersion: 'Versión del origen', profileVersion: 'Versión del perfil',
    withdraw: 'Retirar', cancel: 'Cancelar', title: (name: string) => `¿Retirar «${name}»?`,
    target: (name: string, id: string) => `Retirar «${name}». ID de la publicación ${id}`,
  },
] as const;

afterEach(() => {
  document.cookie = '__Host-XSRF-TOKEN=; Max-Age=0; path=/; Secure';
  act(() => setLanguage('auto'));
  vi.restoreAllMocks();
});

async function pauseRefresh(client: QueryClient, queryKey: readonly unknown[]) {
  act(() => onlineManager.setOnline(false));
  act(() => { void client.refetchQueries({ queryKey }); });
  await waitFor(() => expect(client.getQueryState(queryKey)?.fetchStatus).toBe('paused'));
}

describe('localized team sharing routes', () => {
  it.each(localizedWithdrawal)('identifies each publication before withdrawing it in $locale', async (labels) => {
    setLanguage(labels.locale);
    const withdrawnRequests: Array<{ id: string; body: unknown }> = [];
    const sameRecipientName = 'Release Operator';
    const previous = work({
      id: 'a7000000-1111-4111-a111-111111111111',
      recipientId: 'c7000000-1111-4111-c111-111111111111',
      mode: 'localProfile', sourceRevision: 'e7000000-1111-4111-e111-111111111111',
      profileRevision: 'e7000000-1111-4111-e111-111111111112',
      name: 'Unavailable service', status: 'stale', canWithdraw: true,
    });
    const selected = {
      ...previous, id: 'a7000000-1111-4111-a111-111111111112',
      recipientId: 'c7000000-1111-4111-c111-111111111112',
      profileRevision: 'e7000000-1111-4111-e111-111111111113',
    };
    const current = work({
      id: 'a7000000-1111-4111-a111-111111111113',
      recipientId: selected.recipientId, recipientName: sameRecipientName, status: 'approved', canWithdraw: true,
    });
    const otherCurrent = {
      ...current, id: 'a7000000-1111-4111-a111-111111111114', recipientId: previous.recipientId,
    };
    const unchanged = work({
      ...previous, id: 'a7000000-1111-4111-a111-111111111115',
      retainedSourceName: 'Runbooks from the original review',
    });
    let rows = [previous, selected, current, otherCurrent, unchanged];
    let account = owner;
    server.use(
      http.get(sharingPath, () => HttpResponse.json(sharing(account))),
      http.get(servicesPath, () => HttpResponse.json(services(account, { work: account === owner ? rows : [] }))),
      http.post(`${servicesPath}/:id/withdraw`, async ({ params, request }) => {
        const id = String(params.id);
        withdrawnRequests.push({ id, body: await record(request) });
        rows = rows.filter((row) => row.id !== id);
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const { client, user } = renderTeam(() => account, '/app/account/services');
    const firstTrigger = await screen.findByRole('button', { name: labels.target(labels.unavailable, previous.id) });
    const secondTrigger = screen.getByRole('button', { name: labels.target(labels.unavailable, selected.id) });
    for (const row of rows) {
      const name = row.status === 'stale' ? row.retainedSourceName ?? labels.unavailable : row.name;
      const trigger = screen.getByRole('button', { name: labels.target(name, row.id) });
      const card = within(trigger.closest('li')!);
      expect(card.getByRole('heading', { name })).toBeVisible();
      expect(card.getByText(labels.space)).toBeVisible();
      expect(card.getByText(new RegExp(row.spaceName))).toBeVisible();
      expect(card.getByText(labels.recipient)).toBeVisible();
      expect(card.getByText(row.recipientId)).toBeVisible();
      expect(card.getByText(labels.publicationId)).toBeVisible();
      expect(card.getByText(row.id)).toBeVisible();
      expect(card.getByText(labels.sourceVersion)).toBeVisible();
      expect(card.getByText(row.sourceRevision)).toBeVisible();
      if (row.profileRevision) {
        expect(card.getByText(labels.profileVersion)).toBeVisible();
        expect(card.getByText(row.profileRevision)).toBeVisible();
      }
      if (row.recipientName) {
        expect(card.getByText(row.recipientName)).toBeVisible();
      } else {
        expect(card.queryByText(sameRecipientName)).not.toBeInTheDocument();
      }
    }

    // A pointer activation need not focus the trigger before opening the dialog.
    act(() => firstTrigger.click());
    const firstDialog = screen.getByRole('dialog', { name: labels.title(labels.unavailable) });
    expect(firstDialog).toHaveAccessibleDescription(new RegExp(`${labels.publicationId} ${previous.id}`));
    expect(within(firstDialog).getByText(previous.recipientId)).toBeVisible();
    const cancel = within(firstDialog).getByRole('button', { name: labels.cancel });
    await user.tab();
    expect(cancel).toHaveFocus();
    await user.tab();
    expect(within(firstDialog).getByRole('button', { name: labels.withdraw })).toHaveFocus();
    await user.click(cancel);
    expect(firstTrigger).toHaveFocus();
    expect(withdrawnRequests).toHaveLength(0);

    const retained = unchanged.retainedSourceName!;
    await user.click(screen.getByRole('button', { name: labels.target(retained, unchanged.id) }));
    const retainedDialog = screen.getByRole('dialog', { name: labels.title(retained) });
    expect(retainedDialog).toHaveAccessibleDescription(new RegExp(unchanged.id));
    expect(within(retainedDialog).getByText(unchanged.sourceRevision)).toBeVisible();
    expect(within(retainedDialog).queryByText(sameRecipientName)).not.toBeInTheDocument();
    await user.keyboard('{Escape}');

    const currentTrigger = screen.getByRole('button', { name: labels.target(current.name, current.id) });
    await user.click(currentTrigger);
    const currentDialog = screen.getByRole('dialog', { name: labels.title(current.name) });
    expect(currentDialog).toHaveAccessibleDescription(new RegExp(`${labels.publicationId} ${current.id}`));
    expect(within(currentDialog).getByText(current.recipientId)).toBeVisible();
    expect(within(currentDialog).getByText(sameRecipientName)).toBeVisible();
    expect(within(currentDialog).queryByText(otherCurrent.recipientId)).not.toBeInTheDocument();
    await user.keyboard('{Escape}');
    expect(withdrawnRequests).toHaveLength(0);

    await user.click(secondTrigger);
    const secondDialog = screen.getByRole('dialog', { name: labels.title(labels.unavailable) });
    expect(secondDialog).toHaveAccessibleDescription(new RegExp(`${labels.publicationId} ${selected.id}`));
    const details = within(secondDialog);
    expect(details.getByText(labels.space)).toBeVisible();
    expect(details.getByText(selected.spaceName)).toBeVisible();
    expect(details.getByText(labels.recipient)).toBeVisible();
    expect(details.getByText(selected.recipientId)).toBeVisible();
    expect(details.getByText(labels.sourceVersion)).toBeVisible();
    expect(details.getByText(selected.sourceRevision)).toBeVisible();
    expect(details.getByText(labels.profileVersion)).toBeVisible();
    expect(details.getByText(selected.profileRevision!)).toBeVisible();
    expect(details.queryByText(previous.profileRevision!)).not.toBeInTheDocument();
    expect(details.queryByText(previous.recipientId)).not.toBeInTheDocument();
    expect(details.queryByText(current.name)).not.toBeInTheDocument();
    expect(details.queryByText(sameRecipientName)).not.toBeInTheDocument();
    await user.click(details.getByRole('button', { name: labels.withdraw }));
    await waitFor(() => expect(withdrawnRequests).toEqual([
      { id: selected.id, body: { accountId: owner, operationId: expect.stringMatching(uuid) } },
    ]));
    const remainingTrigger = await screen.findByRole('button', { name: labels.target(labels.unavailable, previous.id) });
    expect(screen.queryByRole('button', { name: labels.target(labels.unavailable, selected.id) })).not.toBeInTheDocument();

    await user.click(remainingTrigger);
    expect(screen.getByRole('dialog', { name: labels.title(labels.unavailable) })).toBeVisible();
    account = recipient;
    await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
    await waitFor(() => expect(client.getQueryState(['organization-sharing-services', recipient])?.status).toBe('success'));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: labels.target(labels.unavailable, previous.id) })).not.toBeInTheDocument();
    expect(withdrawnRequests).toHaveLength(1);
  });

  it.each(localized)('updates an open invitation dialog, date, and existing copy feedback in $locale', async (labels) => {
    setLanguage('en');
    const expiresAt = '2099-03-29T19:42:21.000Z';
    const invite: SharingInvitationDto = {
      id: 'synthetic-invite', spaceId, spaceName,
      organizationId: 'organization', organizationName, recipientId: recipient,
      status: 'pending', expiresAt,
    };
    const commands: unknown[] = [];
    server.use(
      http.get(sharingPath, () => HttpResponse.json(sharing(recipient, { received: [invite] }))),
      http.post(`${sharingPath}/invitations/${invite.id}/decline`, async ({ request }) => {
        commands.push(await record(request));
        return new HttpResponse('Sensitive synthetic server text', { status: 403 });
      }),
    );
    const { router, user } = renderTeam(() => recipient, '/app/account/sharing?context=team');
    const copy = vi.spyOn(navigator.clipboard, 'writeText');
    await user.click(await screen.findByRole('button', { name: 'Copy account ID' }));
    expect(copy).toHaveBeenCalledExactlyOnceWith(recipient);
    expect(screen.getByText('Account ID copied.')).toBeVisible();
    await user.click(screen.getByRole('button', { name: `Decline ${spaceName} Space ID: ${spaceId}` }));
    const englishDialog = screen.getByRole('dialog', { name: `Decline the invitation to ${spaceName}?` });
    expect(englishDialog).toBeVisible();
    expect(englishDialog).toHaveAccessibleDescription(expect.stringContaining(`Space ID: ${spaceId}`));

    act(() => setLanguage(labels.locale));
    const changedDialog = screen.getByRole('dialog', { name: labels.declineTitle });
    const localizedSpaceId = `${labels.spaceIdLabel}: ${spaceId}`;
    const localizedDecline = `${labels.decline} ${spaceName} ${localizedSpaceId}`;
    expect(changedDialog).toBe(englishDialog);
    expect(changedDialog).toHaveAccessibleDescription(expect.stringContaining(localizedSpaceId));
    expect(within(changedDialog).getByText(spaceId, { exact: true })).toBeVisible();
    expect(within(changedDialog).getByRole('button', { name: labels.cancel })).toBeVisible();
    expect(commands).toHaveLength(0);
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.getByRole('button', { name: localizedDecline })).toHaveFocus();
    expect(screen.getByRole('button', { name: labels.copyId })).toBeVisible();
    expect(screen.getByText(labels.copied)).toBeVisible();
    expect(screen.getByText(labels.pendingInvite)).toBeVisible();
    const date = screen.getByText(labels.expires).querySelector('time');
    expect(date).toHaveAttribute('datetime', expiresAt);
    expect(date).toHaveTextContent(new Date(expiresAt).toLocaleString(labels.locale));
    expect(screen.getByText(organizationName)).toBeVisible();
    const tabs = within(screen.getByRole('navigation', { name: labels.accountSections }));
    expect(tabs.getByRole('link', { name: labels.sharing })).toHaveAttribute('aria-current', 'page');
    expect(router.state.location.pathname).toBe('/account/sharing');
    expect(router.state.location.searchStr).toBe('?context=team');

    await user.click(screen.getByRole('button', { name: localizedDecline }));
    const dialog = within(screen.getByRole('dialog', { name: labels.declineTitle }));
    await user.click(dialog.getByRole('button', { name: labels.declineInvitation }));
    expect(await screen.findByRole('link', { name: labels.continueSso })).toHaveAttribute('href', '/signin/korat?returnUrl=%2Fapp%2Faccount%2Fsharing');
    expect(screen.queryByText('Sensitive synthetic server text')).not.toBeInTheDocument();
    expect(commands).toEqual([{ accountId: recipient, operationId: expect.stringMatching(uuid) }]);
  });

  it.each(localized)('keeps approval, catalog visibility, and withdrawal distinct in $locale', async (labels) => {
    setLanguage(labels.locale);
    let account = reviewer;
    let status: SharedServiceWork['status'] | undefined = 'pending';
    const commands: Array<{ action: string; body: unknown }> = [];
    server.use(
      http.get(sharingPath, () => HttpResponse.json(sharing(account))),
      http.get(servicesPath, () => {
        if (account === recipient) return HttpResponse.json(services(account, { catalog: status === 'approved' ? [summary] : [] }));
        if (account === reviewer) {
          return HttpResponse.json(services(account, { work: status === 'pending' ? [work({ canDecide: true })] : [] }));
        }
        return HttpResponse.json(services(account, { work: status ? [work({ status, canWithdraw: true })] : [] }));
      }),
      http.post(`${servicesPath}/${serviceId}/approve`, async ({ request }) => {
        commands.push({ action: 'approve', body: await record(request) });
        status = 'approved';
        return new HttpResponse(null, { status: 204 });
      }),
      http.post(`${servicesPath}/${serviceId}/withdraw`, async ({ request }) => {
        commands.push({ action: 'withdraw', body: await record(request) });
        status = undefined;
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { client, user } = renderTeam(() => account, '/app/account/services');
    async function changeAccount(next: string) {
      account = next;
      await act(async () => { await client.invalidateQueries({ queryKey: queryKeys.auth.me() }); });
      await waitFor(() => expect(client.getQueryState(['organization-sharing-services', next])?.status).toBe('success'));
    }

    expect(await screen.findByText(labels.pendingReview)).toBeVisible();
    expect(screen.getByText(labels.reviewer)).toBeVisible();
    expect(screen.queryByRole('button', { name: labels.withdrawTarget })).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: labels.approve }));
    const approve = within(screen.getByRole('dialog', { name: labels.approveTitle }));
    expect(approve.getByText(labels.approveDescription)).toBeVisible();
    expect(approve.getByText(sourceRevision)).toBeVisible();
    expect(approve.getByText(recipient)).toBeVisible();
    await user.click(approve.getByRole('button', { name: labels.approve }));
    expect(await screen.findByText(labels.approved)).toBeVisible();

    await changeAccount(recipient);
    expect(await screen.findByRole('heading', { name: serviceName })).toBeVisible();
    const catalog = within(screen.getByRole('region', { name: labels.catalog }));
    expect(catalog.getByRole('heading', { name: serviceName })).toBeVisible();
    expect(catalog.getByText(spaceName)).toBeVisible();
    expect(catalog.getByText(labels.mode)).toBeVisible();
    expect(catalog.queryByRole('link')).not.toBeInTheDocument();
    expect(catalog.queryByRole('button')).not.toBeInTheDocument();
    expect(catalog.queryByText(sourceRevision)).not.toBeInTheDocument();

    await changeAccount(owner);
    await user.click(await screen.findByRole('button', { name: labels.withdrawTarget }));
    const withdraw = within(screen.getByRole('dialog', { name: labels.withdrawTitle }));
    expect(withdraw.getByText(labels.withdrawDescription)).toBeVisible();
    expect(withdraw.getByText(sourceRevision)).toBeVisible();
    await user.click(withdraw.getByRole('button', { name: labels.withdraw }));
    expect(await screen.findByText(labels.withdrawn)).toBeVisible();

    await changeAccount(recipient);
    await waitFor(() => expect(screen.getByText(labels.emptyCatalog)).toBeVisible());
    expect(screen.queryByText(serviceName)).not.toBeInTheDocument();
    expect(commands).toEqual([
      { action: 'approve', body: { accountId: reviewer, operationId: expect.stringMatching(uuid) } },
      { action: 'withdraw', body: { accountId: owner, operationId: expect.stringMatching(uuid) } },
    ]);
  });

  it('retains the pinned local service version and role choices when the assignment form changes language', async () => {
    setLanguage('ru');
    const serverId = 'tool/server';
    const profileRevision = '3a0d01e5';
    const commands: unknown[] = [];
    const data = services(owner, {
      managed: [{
        bindingId: 'binding', spaceName,
        members: [
          { assignmentId: 'reviewer-assignment', accountId: reviewer },
          { assignmentId: 'recipient-assignment', accountId: recipient, displayName: 'Example Name' },
        ],
        sources: [{ serverId, sourceRevision, profileRevision, name: serviceName, mode: 'localProfile' }],
      }],
    });
    server.use(
      http.get(sharingPath, () => HttpResponse.json(sharing(owner))),
      http.get(servicesPath, () => HttpResponse.json(data)),
      http.post(`${servicesPath}/assign`, async ({ request }) => {
        commands.push(await record(request));
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { user } = renderTeam(() => owner, '/app/account/services');
    await user.click(await screen.findByRole('button', { name: 'Назначить роли' }));
    const serviceSelect = screen.getByRole('combobox', { name: 'Сервис' });
    const source = within(serviceSelect).getByRole('option', { name: `${serviceName} · Профиль локального запуска` });
    await user.selectOptions(serviceSelect, source);
    const publisher = screen.getByRole('combobox', { name: 'Публикатор' });
    await user.selectOptions(publisher, within(publisher).getByRole('option', { name: 'Вы (владелец Пространства)' }));
    await user.selectOptions(screen.getByRole('combobox', { name: 'Проверяющий' }), 'reviewer-assignment');
    await user.selectOptions(screen.getByRole('combobox', { name: 'Получатель' }), 'recipient-assignment');

    act(() => setLanguage('es'));
    const currentService = screen.getByRole('combobox', { name: 'Servicio' });
    const selectedOption = within(currentService).getByRole('option', {
      name: `${serviceName} · Perfil de ejecución local`, selected: true,
    });
    expect(selectedOption).toBe(source);
    expect(screen.getByRole('combobox', { name: 'Publicador' })).toBe(publisher);
    expect(publisher).toHaveValue('owner');
    expect(screen.getByRole('combobox', { name: 'Revisor' })).toHaveValue('reviewer-assignment');
    const recipientSelect = screen.getByRole('combobox', { name: 'Destinatario' });
    expect(recipientSelect).toHaveValue('recipient-assignment');
    expect(recipientSelect).toHaveAccessibleDescription(`ID de la cuenta ${recipient}`);
    await user.click(screen.getByRole('button', { name: 'Asignar roles' }));
    const dialog = within(screen.getByRole('dialog', { name: `¿Asignar roles para «${serviceName}»?` }));
    expect(dialog.getByText(sourceRevision)).toBeVisible();
    expect(dialog.getByText(profileRevision)).toBeVisible();
    await user.click(dialog.getByRole('button', { name: 'Asignar roles' }));
    expect(await screen.findByText('Se asignaron los roles del servicio.')).toBeVisible();
    expect(commands).toEqual([{
      accountId: owner, operationId: expect.stringMatching(uuid), bindingId: 'binding', serverId,
      sourceRevision, profileRevision, publisherAssignmentId: null,
      reviewerAssignmentId: 'reviewer-assignment', recipientAssignmentId: 'recipient-assignment',
    }]);
  });

  it.each(['account', 'invitations'])('hides an invitation and its open confirmation when the %s check is paused', async (source) => {
    setLanguage('en');
    const invite: SharingInvitationDto = {
      id: 'invitation', spaceId, spaceName, organizationId: 'organization', organizationName,
      recipientId: recipient, status: 'pending', expiresAt: '2099-03-29T19:42:21.000Z',
    };
    server.use(http.get(sharingPath, () => HttpResponse.json(sharing(recipient, { received: [invite] }))));
    const { client, user } = renderTeam(() => recipient, '/app/account/sharing');
    await user.click(await screen.findByRole('button', { name: `Decline ${spaceName} Space ID: ${spaceId}` }));
    expect(screen.getByRole('dialog')).toBeVisible();
    const accountKey = queryKeys.auth.me();
    const sharingKey = ['organization-sharing', recipient] as const;
    const [pausedKey, otherKey] = source === 'account' ? [accountKey, sharingKey] : [sharingKey, accountKey];
    const previousRead = client.getQueryState(pausedKey)?.dataUpdateCount;

    try {
      await pauseRefresh(client, pausedKey);
      act(() => setLanguage('es'));
      expect(screen.queryByText(spaceName)).not.toBeInTheDocument();
      expect(screen.queryByText(spaceId)).not.toBeInTheDocument();
      expect(screen.queryByText(recipient)).not.toBeInTheDocument();
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: /^(Aceptar invitación|Rechazar)\b/ })).not.toBeInTheDocument();
      if (source === 'account') expect(screen.queryByText('Synthetic Account')).not.toBeInTheDocument();
      await user.click(screen.getByRole('button', { name: 'Reintentar' }));
      expect(client.getQueryState(pausedKey)?.fetchStatus).toBe('paused');
      expect(client.getQueryState(otherKey)?.fetchStatus).toBe('idle');
    } finally {
      act(() => onlineManager.setOnline(true));
    }

    expect(await screen.findByRole('button', { name: `Rechazar ${spaceName} ID del espacio: ${spaceId}` })).toBeVisible();
    expect(client.getQueryState(pausedKey)?.dataUpdateCount).toBeGreaterThan(previousRead ?? 0);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it.each(['account', 'services'])('hides a service and its open approval when the %s check is paused', async (source) => {
    setLanguage('en');
    const spaceOwner = { accountId: owner, displayName: 'Accountable owner' };
    server.use(
      http.get(sharingPath, () => HttpResponse.json(sharing(reviewer))),
      http.get(servicesPath, () => HttpResponse.json(services(reviewer, { work: [{ ...work({ canDecide: true }), spaceOwner }] }))),
    );
    const { client, user } = renderTeam(() => reviewer, '/app/account/services');
    await user.click(await screen.findByRole('button', { name: 'Approve' }));
    expect(within(screen.getByRole('dialog')).getByText(spaceOwner.displayName)).toBeVisible();
    const accountKey = queryKeys.auth.me();
    const servicesKey = ['organization-sharing-services', reviewer] as const;
    const [pausedKey, otherKey] = source === 'account' ? [accountKey, servicesKey] : [servicesKey, accountKey];
    const previousRead = client.getQueryState(pausedKey)?.dataUpdateCount;

    try {
      await pauseRefresh(client, pausedKey);
      act(() => setLanguage('ru'));
      expect(screen.queryByText(serviceName)).not.toBeInTheDocument();
      expect(screen.queryByText(sourceRevision)).not.toBeInTheDocument();
      expect(screen.queryByText(spaceOwner.displayName)).not.toBeInTheDocument();
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: 'Одобрить' })).not.toBeInTheDocument();
      if (source === 'account') expect(screen.queryByText('Synthetic Account')).not.toBeInTheDocument();
      await user.click(screen.getByRole('button', { name: 'Повторить' }));
      expect(client.getQueryState(pausedKey)?.fetchStatus).toBe('paused');
      expect(client.getQueryState(otherKey)?.fetchStatus).toBe('idle');
    } finally {
      act(() => onlineManager.setOnline(true));
    }

    expect(await screen.findByRole('button', { name: 'Одобрить' })).toBeVisible();
    expect(client.getQueryState(pausedKey)?.dataUpdateCount).toBeGreaterThan(previousRead ?? 0);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });

  it('preserves a completed invitation action through a paused result refresh', async () => {
    setLanguage('es');
    const invite: SharingInvitationDto = {
      id: 'invitation', spaceId, spaceName, organizationId: 'organization', organizationName,
      recipientId: recipient, status: 'pending', expiresAt: '2099-03-29T19:42:21.000Z',
    };
    let finishAction!: () => void;
    const waiting = new Promise<void>((resolve) => { finishAction = resolve; });
    const commands: unknown[] = [];
    let received = [invite];
    server.use(
      http.get(sharingPath, () => HttpResponse.json(sharing(recipient, { received }))),
      http.post(`${sharingPath}/invitations/${invite.id}/accept`, async ({ request }) => {
        commands.push(await record(request));
        await waiting;
        received = [];
        return new HttpResponse(null, { status: 204 });
      }),
    );
    const { client, user } = renderTeam(() => recipient, '/app/account/sharing');
    const accept = await screen.findByRole('button', { name: `Aceptar invitación ${spaceName} ID del espacio: ${spaceId}` });
    await user.click(accept);
    expect(accept).toBeDisabled();
    try {
      await waitFor(() => expect(commands).toHaveLength(1));
      act(() => onlineManager.setOnline(false));
      finishAction();
      await waitFor(() => expect(client.getQueryState(['organization-sharing', recipient])?.fetchStatus).toBe('paused'));
      const retry = await screen.findByRole('button', { name: 'Reintentar' });
      expect(screen.queryByText(spaceName)).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: /^(Aceptar invitación|Rechazar)\b/ })).not.toBeInTheDocument();
      await user.click(retry);
    } finally {
      finishAction();
      act(() => onlineManager.setOnline(true));
    }

    expect(await screen.findByText('Invitación aceptada.')).toBeVisible();
    expect(screen.queryByRole('button', { name: /^Aceptar invitación\b/ })).not.toBeInTheDocument();
    expect(commands).toEqual([{ accountId: recipient, operationId: expect.stringMatching(uuid) }]);
  });

  it('requires a fresh account read after an account refresh fails', async () => {
    setLanguage('es');
    server.use(
      http.get(sharingPath, () => HttpResponse.json(sharing(reviewer))),
      http.get(servicesPath, () => HttpResponse.json(services(reviewer, { work: [work({ canDecide: true })] }))),
    );
    const { client, user } = renderTeam(() => reviewer, '/app/account/services');
    await user.click(await screen.findByRole('button', { name: 'Aprobar' }));
    expect(screen.getByRole('dialog')).toBeVisible();
    server.use(http.get('/api/auth/me', () => new HttpResponse('Private synthetic detail', { status: 503 })));

    await act(async () => { await client.refetchQueries({ queryKey: queryKeys.auth.me() }); });
    const retry = await screen.findByRole('button', { name: 'Actualizar servicios' });
    expect(screen.queryByText('Synthetic Account')).not.toBeInTheDocument();
    expect(screen.queryByText('Private synthetic detail')).not.toBeInTheDocument();
    expect(screen.queryByText(serviceName)).not.toBeInTheDocument();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Aprobar' })).not.toBeInTheDocument();

    server.use(http.get('/api/auth/me', () => HttpResponse.json({
      userId: reviewer, displayName: 'Verified Account', primaryEmail: 'verified@example.test',
      providers: [], pendingEmailChange: null,
    })));
    await user.click(retry);
    expect(await screen.findByRole('button', { name: 'Aprobar' })).toBeVisible();
    expect(screen.getByText('Verified Account')).toBeVisible();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });
});
