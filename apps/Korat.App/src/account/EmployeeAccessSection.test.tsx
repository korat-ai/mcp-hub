import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { http, HttpResponse } from 'msw';
import { server } from '../../tests/setup';
import { setLanguage } from '@/i18n';
import { OrganizationSharingContent } from './OrganizationSharingSection';
import type { EmployeeAccessDto, OrganizationSharingDto } from '@/types/api';

const accountId = '00000000-0000-4000-8000-000000000001';
const organizationId = '00000000-0000-4000-8000-000000000002';
const otherOrganization = '00000000-0000-4000-8000-000000000003';
const memberId = '00000000-0000-4000-8000-000000000004';
const otherMember = '00000000-0000-4000-8000-000000000005';
const otherAccount = '00000000-0000-4000-8000-000000000006';
const overview: OrganizationSharingDto = {
  accountId, organizations: [{ id: organizationId, name: 'Acme' }, { id: otherOrganization, name: 'Acme' }],
  ownedSpaces: [], received: [],
  sent: [
    { id: 'one', spaceId: 'space', spaceName: 'Space', organizationId, organizationName: 'Acme', recipientId: memberId, recipientName: 'Ada', status: 'accepted' },
    { id: 'two', spaceId: 'space2', spaceName: 'Space 2', organizationId: otherOrganization, organizationName: 'Acme', recipientId: otherMember, recipientName: 'Ben', status: 'accepted' },
  ],
};
const access: EmployeeAccessDto = {
  accountId, organizationId, memberId, organizationName: 'Acme', memberName: 'Ada',
  directoryState: 'local', paused: false, version: 'opaque/version',
};
const path = (org = organizationId, member = memberId) =>
  `/api/organization-sharing/organizations/${org}/members/${member}/access`;

function mount(data = overview, refresh: () => Promise<unknown> = vi.fn(async () => undefined)) {
  setLanguage('en');
  return { ...render(<OrganizationSharingContent overview={data} visible refresh={refresh} />), refresh };
}
function selectOrganization(id = organizationId) {
  fireEvent.change(screen.getByLabelText('Employee organization'), { target: { value: id } });
}
function chooseInvitation(id = memberId) {
  fireEvent.change(screen.getByLabelText('Employee from invitations'), { target: { value: id } });
}
function enterMember(id = memberId) {
  fireEvent.change(screen.getByLabelText('Employee account ID'), { target: { value: id } });
}
function check() { fireEvent.click(screen.getByRole('button', { name: 'Check access' })); }

function confirm(action = 'Pause access') {
  fireEvent.click(screen.getByRole('button', { name: action }));
  const dialog = screen.getByRole('dialog');
  return { dialog, button: within(dialog).getByRole('button', { name: action }) };
}
function deferred() {
  let resolve!: () => void;
  const promise = new Promise<void>((complete) => { resolve = complete; });
  return { promise, resolve };
}
afterEach(() => {
  setLanguage('auto');
  document.cookie = '__Host-XSRF-TOKEN=; Secure; Path=/; Max-Age=0';
});

describe('Employee access', () => {
  it('targets the selected company and invitation, checks decision version and refreshes after a single write', async () => {
    let current = access;
    const order: string[] = [];
    const refresh = vi.fn(async () => { order.push('refresh'); });
    document.cookie = '__Host-XSRF-TOKEN=fixture; Secure; Path=/';
    server.use(http.get(path(), ({ request }) => {
      expect(new URL(request.url).searchParams.get('accountId')).toBe(accountId);
      expect(request.cache).toBe('no-store');
      order.push('read');
      return HttpResponse.json(current);
    }), http.post(`${path()}/pause`, async ({ request }) => {
      expect(request.headers.get('X-XSRF-TOKEN')).toBe('fixture');
      expect(await request.json()).toEqual({
        accountId, operationId: expect.stringMatching(/^[a-f0-9-]{36}$/), version: access.version,
      });
      order.push('write');
      current = { ...current, paused: true, version: 'v2' };
      return new HttpResponse(null, { status: 204 });
    }));
    mount(overview, refresh);
    expect(screen.queryByText('No local pause')).toBeNull();
    expect(screen.getByRole('option', { name: `Acme · ${organizationId}` })).toBeVisible();
    expect(screen.getByRole('option', { name: `Acme · ${otherOrganization}` })).toBeVisible();
    selectOrganization();
    expect(screen.queryByRole('option', { name: `Ben · ${otherMember}` })).toBeNull();
    chooseInvitation();
    expect(screen.getByLabelText('Employee account ID')).toHaveValue(memberId);
    check();
    await screen.findByText('No local pause');
    const { dialog, button } = confirm();
    expect(dialog).toHaveTextContent(organizationId);
    expect(dialog).toHaveTextContent(memberId);
    expect(dialog).toHaveTextContent('all Spaces in this organization');
    expect(dialog).toHaveTextContent('personal work');
    expect(dialog).toHaveTextContent('Dependent publications');
    expect(within(dialog).getByText('No local pause')).toBeVisible();
    expect(within(dialog).getByText('Managed locally')).toBeVisible();
    fireEvent.click(button);
    fireEvent.click(button);
    expect(await screen.findByText('Local pause set')).toBeVisible();
    expect(screen.getByText('Employee access updated.')).toBeVisible();
    expect(order).toEqual(['read', 'read', 'write', 'refresh', 'read']);
  });

  it('supports direct lookup without invitations and prevents writes after a stale version', async () => {
    let reads = 0;
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => HttpResponse.json({
      ...access, memberName: null, version: ++reads === 1 ? 'first' : 'second',
    })), http.post(`${path()}/pause`, post));
    mount({ ...overview, sent: [] });
    selectOrganization();
    expect(screen.queryByLabelText('Employee from invitations')).toBeNull();
    enterMember(memberId.replaceAll('-', ''));
    check();
    await screen.findByText('No local pause');
    fireEvent.click(confirm().button);
    expect(await screen.findByRole('alert')).toHaveTextContent('details have changed');
    expect(screen.getByText('No local pause')).toBeVisible();
    expect(post).not.toHaveBeenCalled();
    expect(reads).toBe(2);
  });

  it.each(['stale', 'suspended'] as const)('allows pausing with directory %s and blocks resumption', async (directoryState) => {
    let current = { ...access, directoryState };
    server.use(http.get(path(), () => HttpResponse.json(current)),
      http.post(`${path()}/pause`, () => {
        current = { ...current, paused: true };
        return new HttpResponse(null, { status: 204 });
      }));
    mount();
    selectOrganization();
    chooseInvitation();
    check();
    await screen.findByText('No local pause');
    const directoryLabel = directoryState === 'stale' ? 'Directory out of date · access unconfirmed' : 'Access suspended by directory';
    expect(screen.getByText(directoryLabel)).toBeVisible();
    const { dialog, button } = confirm();
    expect(within(dialog).getByText('No local pause')).toBeVisible();
    expect(within(dialog).getByText(directoryLabel)).toBeVisible();
    fireEvent.click(button);
    await screen.findByText('Local pause set');
    expect(screen.getByText(directoryLabel)).toBeVisible();
    expect(screen.getByRole('button', { name: 'Resume access' })).toBeDisabled();
  });

  it('translates the local pause and the directory restriction separately in the card and confirmation', async () => {
    server.use(http.get(path(), () => HttpResponse.json({ ...access, directoryState: 'suspended' })));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByText('No local pause');
    const labels = [
      { locale: 'ru', pause: 'Локальная пауза не установлена', directory: 'Доступ приостановлен каталогом', action: 'Приостановить доступ' },
      { locale: 'es', pause: 'Sin pausa local', directory: 'Acceso suspendido por el directorio', action: 'Pausar acceso' },
    ] as const;
    for (const { locale, pause, directory, action } of labels) {
      act(() => setLanguage(locale));
      expect(screen.getByText(pause)).toBeVisible();
      expect(screen.getByText(directory)).toBeVisible();
      const { dialog } = confirm(action);
      expect(within(dialog).getByText(pause)).toBeVisible();
      expect(within(dialog).getByText(directory)).toBeVisible();
      expect(dialog).toHaveTextContent(organizationId);
      expect(dialog).toHaveTextContent(memberId);
      fireEvent.click(within(dialog).getByRole('button', { name: locale === 'ru' ? 'Отмена' : 'Cancelar' }));
    }
  });

  it('explains renewed invitations on resume and reconciles an uncertain POST', async () => {
    let reads = 0;
    const post = vi.fn(() => new HttpResponse(null, { status: 503 }));
    server.use(http.get(path(), () => HttpResponse.json({ ...access, paused: ++reads <= 2 })), http.post(`${path()}/resume`, post));
    const { refresh } = mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByText('Local pause set');
    const { dialog, button } = confirm('Resume access');
    expect(dialog).toHaveTextContent('Previous assignments will not be restored');
    expect(dialog).toHaveTextContent('New invitations are required');
    expect(dialog).toHaveTextContent('revoked first');
    expect(within(dialog).getByText('Local pause set')).toBeVisible();
    expect(within(dialog).getByText('Managed locally')).toBeVisible();
    fireEvent.click(button);
    expect(await screen.findByText('No local pause')).toBeVisible();
    expect(screen.getByRole('alert')).toHaveTextContent('result of the update could not be confirmed');
    expect(post).toHaveBeenCalledTimes(1);
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(reads).toBe(3);
  });

  it.each([404, 200])('does not infer a status from unavailable or mismatched response (%s)', async (status) => {
    server.use(http.get(path(), () => HttpResponse.json({ ...access, accountId: otherAccount }, { status })));
    mount();
    selectOrganization();
    enterMember();
    check();
    expect(await screen.findByRole('alert')).toHaveTextContent('Could not check employee access');
    expect(screen.queryByText('No local pause')).toBeNull();
    expect(screen.queryByText('Local pause set')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Pause access' })).toBeNull();
  });

  it.each([401, 403] as const)('provides a sign-in path on initial access check (%s)', async (status) => {
    server.use(http.get(path(), () => new HttpResponse(null, { status })));
    mount();
    selectOrganization();
    enterMember();
    check();
    const link = await screen.findByRole('link', { name: status === 403 ? 'Continue with SSO' : 'Sign in' });
    expect(link).toHaveAttribute('href', status === 403
      ? '/signin/korat?returnUrl=%2Fapp%2Faccount%2Fsharing'
      : '/app/signin?returnUrl=%2Fapp%2Faccount%2Fsharing');
    expect(screen.queryByText('No local pause')).toBeNull();
  });

  it('requires work sign-in when authority expires after confirmation was opened, without a write', async () => {
    let reads = 0;
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => ++reads === 1
      ? HttpResponse.json(access) : new HttpResponse(null, { status: 403 })),
    http.post(`${path()}/pause`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByText('No local pause');
    fireEvent.click(confirm().button);
    expect(await screen.findByRole('link', { name: 'Continue with SSO' })).toHaveAttribute(
      'href', '/signin/korat?returnUrl=%2Fapp%2Faccount%2Fsharing');
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.queryByText('No local pause')).toBeNull();
    expect(reads).toBe(2);
    expect(post).not.toHaveBeenCalled();
  });

  it('ignores a late lookup after switching to a namesake organization, clears state on profile change', async () => {
    const old = deferred();
    const entered = deferred();
    server.use(http.get(path(), async () => {
      entered.resolve();
      await old.promise;
      return HttpResponse.json(access);
    }), http.get(path(otherOrganization, otherMember), () => HttpResponse.json({
      ...access, organizationId: otherOrganization, memberId: otherMember, memberName: 'Ben', paused: true,
    })));
    const { rerender, refresh } = mount();
    selectOrganization();
    chooseInvitation();
    check();
    await entered.promise;
    selectOrganization(otherOrganization);
    chooseInvitation(otherMember);
    check();
    await screen.findByText('Local pause set');
    await act(async () => { old.resolve(); });
    expect(screen.queryByText('Ada', { exact: true })).toBeNull();
    expect(screen.getByText('Ben', { exact: true })).toBeVisible();
    rerender(<OrganizationSharingContent overview={{ ...overview, accountId: otherAccount }} visible refresh={refresh} />);
    expect(screen.queryByText('Local pause set')).toBeNull();
    expect(screen.getByLabelText('Employee account ID')).toHaveValue('');
  });

  it('preserves reconciliation through a sharing reload', async () => {
    let current = access;
    const refresh = vi.fn(async () => {
      view.rerender(<OrganizationSharingContent overview={overview} visible={false} refresh={refresh} />);
      await Promise.resolve();
      view.rerender(<OrganizationSharingContent overview={{ ...overview }} visible refresh={refresh} />);
    });
    server.use(http.get(path(), () => HttpResponse.json(current)),
      http.post(`${path()}/pause`, () => {
        current = { ...current, paused: true, version: 'changed' };
        return new HttpResponse(null, { status: 204 });
      }));
    const view: ReturnType<typeof mount> = mount(overview, refresh);
    selectOrganization();
    enterMember();
    check();
    await screen.findByText('No local pause');
    fireEvent.click(confirm().button);
    expect(await screen.findByText('Local pause set')).toBeVisible();
    expect(screen.getByText('Employee access updated.')).toBeVisible();
  });

  it.each(['profile', 'removed organization', 'hidden overview'] as const)('aborts an outstanding preflight on a context change (%s) before any write', async (change) => {
    const preflight = deferred();
    const entered = deferred();
    let reads = 0;
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), async () => {
      if (++reads > 1) {
        entered.resolve();
        await preflight.promise;
      }
      return HttpResponse.json(access);
    }), http.post(`${path()}/pause`, post));
    const { rerender, refresh } = mount();
    selectOrganization();
    chooseInvitation();
    check();
    await screen.findByText('No local pause');
    fireEvent.click(confirm().button);
    await entered.promise;
    const nextOverview = change === 'profile' ? { ...overview, accountId: otherAccount }
      : change === 'removed organization' ? { ...overview, organizations: overview.organizations.slice(1) }
        : overview;
    rerender(<OrganizationSharingContent overview={nextOverview} visible={change !== 'hidden overview'} refresh={refresh} />);
    await act(async () => { preflight.resolve(); });
    if (change === 'hidden overview') {
      rerender(<OrganizationSharingContent overview={nextOverview} visible refresh={refresh} />);
    }
    expect(screen.getByLabelText('Employee account ID')).toHaveValue(change === 'hidden overview' ? memberId : '');
    expect(post).not.toHaveBeenCalled();
    expect(screen.queryByText('No local pause')).toBeNull();
    expect(screen.queryByText('Local pause set')).toBeNull();
    expect(screen.queryByRole('dialog')).toBeNull();
  });
});
