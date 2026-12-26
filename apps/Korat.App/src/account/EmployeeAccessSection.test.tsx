import { act, fireEvent, render, screen, within } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { http, HttpResponse } from 'msw';
import { server } from '../../tests/setup';
import { setLanguage } from '@/i18n';
import { OrganizationSharingContent } from './OrganizationSharingSection';
import type { DirectoryMembershipPage, EmployeeAccessDto, OrganizationSharingDto } from '@/types/api';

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
const impact = { approvedPublications: 3, otherRecipients: 2, pendingReviews: 4 };
const zeroImpact = { approvedPublications: 0, otherRecipients: 0, pendingReviews: 0 };
const impactName = 'Estimated impact on colleagues';
const impactUnavailable = 'Publication impact estimate unavailable.';
const impactChangedWarning = 'The estimate changed. If you confirm, access will be paused even if the estimate changes again.';
function expectImpact(region: HTMLElement, estimate: typeof impact) {
  expect(within(region).getByText('Approved publications at risk').parentElement).toHaveTextContent(String(estimate.approvedPublications));
  expect(within(region).getByText('Other recipients of approved publications').parentElement).toHaveTextContent(String(estimate.otherRecipients));
  expect(within(region).getByText('Pending reviews').parentElement).toHaveTextContent(String(estimate.pendingReviews));
  expect(region).toHaveTextContent('Actual usage is unknown.');
  expect(region).not.toHaveTextContent(impactUnavailable);
}
function membership(offset = 0, departmentCount = 2, groupCount = 33): DirectoryMembershipPage {
  const entries = (prefix: string, count: number) => Array.from({ length: Math.min(32, Math.max(0, count - offset)) }, (_, index) => {
    const number = offset + index;
    return { id: `${prefix === 'department' ? '10000000' : '20000000'}-0000-4000-8000-${number.toString(16).padStart(12, '0')}`, name: number === 1 ? null : `${prefix} name ${number}` };
  });
  return { observedAt: new Date(Date.now() - 60_000).toISOString(), validUntil: new Date(Date.now() + 60_000).toISOString(),
    offset, departmentCount, groupCount, departments: entries('department', departmentCount), groups: entries('group', groupCount) };
}
function directoryAccess(page: DirectoryMembershipPage): EmployeeAccessDto {
  return { ...access, directoryState: 'current', paused: true, directoryMembership: page };
}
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
  act(() => setLanguage('auto'));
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

  it.each([impact, zeroImpact, { ...zeroImpact, pendingReviews: 5 }])('shows the estimated pause impact including a known zero (%j)', async publicationImpact => {
    server.use(http.get(path(), () => HttpResponse.json({ ...access, publicationImpact })));
    mount();
    selectOrganization();
    enterMember();
    check();
    expectImpact(await screen.findByRole('region', { name: impactName }), publicationImpact);
    const { dialog } = confirm();
    expectImpact(within(dialog).getByRole('region', { name: impactName }), publicationImpact);
  });

  it.each([
    undefined,
    null,
    true,
    [],
    { approvedPublications: 3, otherRecipients: 2 },
    { ...impact, approvedPublications: -1 },
    { ...impact, otherRecipients: -1 },
    { ...impact, pendingReviews: -1 },
    { ...impact, approvedPublications: '3' },
    { ...impact, otherRecipients: 1.5 },
    { ...impact, pendingReviews: Number.MAX_SAFE_INTEGER + 1 },
    { ...impact, approvedPublications: 0 },
    { ...impact, otherRecipients: 0 },
    { ...impact, otherRecipients: 4 },
  ].map(publicationImpact => ({ publicationImpact })))('does not display partial or contradictory estimates and keeps pause available (%j)', async ({ publicationImpact }) => {
    server.use(http.get(path(), () => HttpResponse.json({ ...access, publicationImpact })));
    mount();
    selectOrganization();
    enterMember();
    check();
    const region = await screen.findByRole('region', { name: impactName });
    expect(region).toHaveTextContent(impactUnavailable);
    expect(region).not.toHaveTextContent('Approved publications at risk');
    expect(region).not.toHaveTextContent('Other recipients of approved publications');
    expect(region).not.toHaveTextContent('Pending reviews');
    expect(screen.getByRole('button', { name: 'Pause access' })).toBeEnabled();
    const { dialog, button } = confirm();
    expect(within(dialog).getByRole('region', { name: impactName })).toHaveTextContent(impactUnavailable);
    expect(button).toBeEnabled();
  });

  it.each([
    { original: impact, latest: { ...impact, approvedPublications: 4 } },
    { original: impact, latest: { ...impact, otherRecipients: 1 } },
    { original: impact, latest: { ...impact, pendingReviews: 5 } },
    { original: impact, latest: undefined },
    { original: impact, latest: { ...impact, pendingReviews: -1 } },
    { original: undefined, latest: zeroImpact },
  ])('rechecks the pause estimate even when the decision version is unchanged (%j)', async ({ original, latest }) => {
    let current = { ...access, publicationImpact: original };
    const post = vi.fn(() => {
      current = { ...current, paused: true };
      return new HttpResponse(null, { status: 204 });
    });
    server.use(http.get(path(), () => HttpResponse.json(current)), http.post(`${path()}/pause`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByRole('region', { name: impactName });
    const { button } = confirm();
    current = { ...current, publicationImpact: latest };
    fireEvent.click(button);
    expect(await screen.findByRole('alert')).toHaveTextContent('details have changed');
    expect(post).not.toHaveBeenCalled();
    expect(screen.queryByRole('dialog')).toBeNull();
    const region = screen.getByRole('region', { name: impactName });
    expect(region).toHaveTextContent(impactChangedWarning);
    if (!latest || latest.pendingReviews < 0) expect(region).toHaveTextContent(impactUnavailable);
    else expectImpact(region, latest);
    const next = confirm();
    const nextRegion = within(next.dialog).getByRole('region', { name: impactName });
    expect(nextRegion).toHaveTextContent(impactChangedWarning);
    if (!latest || latest.pendingReviews < 0) expect(nextRegion).toHaveTextContent(impactUnavailable);
    else expectImpact(nextRegion, latest);
    fireEvent.click(next.button);
    expect(await screen.findByText('Local pause set')).toBeVisible();
    expect(post).toHaveBeenCalledTimes(1);
    expect(screen.queryByRole('region', { name: impactName })).toBeNull();
  });

  it.each([
    { original: impact, latest: undefined, final: impact },
    { original: undefined, latest: impact, final: undefined },
    { original: impact, latest: zeroImpact, final: { ...impact, pendingReviews: 5 } },
  ])('allows an explicitly reconfirmed pause when the estimate keeps changing (%j)', async ({ original, latest, final }) => {
    let current = { ...access, publicationImpact: original };
    const order: string[] = [];
    const post = vi.fn(async ({ request }: { request: Request }) => {
      order.push('write');
      expect(await request.json()).toMatchObject({ accountId, version: access.version });
      current = { ...current, paused: true };
      return new HttpResponse(null, { status: 204 });
    });
    server.use(http.get(path(), () => {
      order.push('read');
      return HttpResponse.json(current);
    }), http.post(`${path()}/pause`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    expect(await screen.findByRole('region', { name: impactName })).not.toHaveTextContent(impactChangedWarning);
    const first = confirm();
    expect(first.dialog).not.toHaveTextContent(impactChangedWarning);
    current = { ...current, publicationImpact: latest };
    fireEvent.click(first.button);
    expect(await screen.findByRole('alert')).toHaveTextContent('details have changed');
    expect(screen.getByRole('region', { name: impactName })).toHaveTextContent(impactChangedWarning);
    expect(order).toEqual(['read', 'read']);
    const next = confirm();
    expect(next.dialog).toHaveTextContent(impactChangedWarning);
    current = { ...current, publicationImpact: final };
    fireEvent.click(next.button);
    expect(await screen.findByText('Local pause set')).toBeVisible();
    expect(post).toHaveBeenCalledTimes(1);
    expect(order).toEqual(['read', 'read', 'read', 'write', 'read']);
    expect(screen.queryByText(impactChangedWarning)).toBeNull();
  });

  it.each([false, true])('never waives a decision change when both the version and estimate change (previous warning %s)', async warned => {
    let current = { ...access, publicationImpact: impact };
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => HttpResponse.json(current)), http.post(`${path()}/pause`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByRole('region', { name: impactName });
    if (warned) {
      current = { ...current, publicationImpact: zeroImpact };
      fireEvent.click(confirm().button);
      expect(await screen.findByRole('alert')).toHaveTextContent('details have changed');
      expect(screen.getByRole('region', { name: impactName })).toHaveTextContent(impactChangedWarning);
    }
    const decision = confirm();
    current = { ...current, publicationImpact: { ...impact, pendingReviews: 5 }, version: 'new-version' };
    fireEvent.click(decision.button);
    expect(await screen.findByRole('alert')).toHaveTextContent('details have changed');
    expect(post).not.toHaveBeenCalled();
    const region = screen.getByRole('region', { name: impactName });
    expectImpact(region, current.publicationImpact);
    expect(region).not.toHaveTextContent(impactChangedWarning);
    const refreshed = confirm();
    expect(refreshed.dialog).not.toHaveTextContent(impactChangedWarning);
    current = { ...current, publicationImpact: zeroImpact };
    fireEvent.click(refreshed.button);
    expect(await screen.findByRole('alert')).toHaveTextContent('details have changed');
    expect(screen.getByRole('region', { name: impactName })).toHaveTextContent(impactChangedWarning);
    expect(post).not.toHaveBeenCalled();
  });

  it.each([
    { memberName: 'Changed employee' },
    { organizationName: 'Changed organization' },
    { paused: true },
    { directoryState: 'suspended' as const },
  ])('does not waive changes to employee access details after reviewing a changed estimate (%j)', async change => {
    let current: EmployeeAccessDto = { ...access, publicationImpact: impact };
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => HttpResponse.json(current)), http.post(`${path()}/pause`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByRole('region', { name: impactName });
    current = { ...current, publicationImpact: zeroImpact };
    fireEvent.click(confirm().button);
    expect(await screen.findByText(impactChangedWarning)).toBeVisible();
    const next = confirm();
    current = { ...current, ...change, publicationImpact: impact };
    fireEvent.click(next.button);
    expect(await screen.findByRole('alert')).toHaveTextContent('details have changed');
    expect(post).not.toHaveBeenCalled();
    expect(screen.queryByText(impactChangedWarning)).toBeNull();
  });

  it.each(['cancel', 'check', 'hide', 'target', 'wrong response target'] as const)(
    'discards the estimate confirmation warning on %s', async reset => {
      let current: EmployeeAccessDto = { ...access, publicationImpact: impact };
      const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
      server.use(http.get(path(), () => HttpResponse.json(current)), http.post(`${path()}/pause`, post),
        http.get(path(otherOrganization, otherMember), () => HttpResponse.json(current)), http.post(`${path(otherOrganization, otherMember)}/pause`, post));
      const { rerender, refresh } = mount();
      selectOrganization();
      enterMember();
      check();
      await screen.findByRole('region', { name: impactName });
      current = { ...current, publicationImpact: zeroImpact };
      fireEvent.click(confirm().button);
      expect(await screen.findByText(impactChangedWarning)).toBeVisible();
      if (reset === 'cancel') {
        const { dialog } = confirm();
        fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
      } else if (reset === 'check') {
        check();
      } else if (reset === 'hide') {
        rerender(<OrganizationSharingContent overview={overview} visible={false} refresh={refresh} />);
        rerender(<OrganizationSharingContent overview={overview} visible refresh={refresh} />);
        check();
      } else if (reset === 'target') {
        current = { ...current, organizationId: otherOrganization, memberId: otherMember, memberName: 'Ben' };
        selectOrganization(otherOrganization);
        enterMember(otherMember);
        check();
      } else {
        const { button } = confirm();
        current = { ...current, memberId: otherMember };
        fireEvent.click(button);
        expect(await screen.findByRole('alert')).toHaveTextContent('Could not check employee access');
        expect(post).not.toHaveBeenCalled();
        expect(screen.queryByRole('region', { name: impactName })).toBeNull();
        current = { ...current, memberId };
        check();
      }
      const region = await screen.findByRole('region', { name: impactName });
      expect(region).not.toHaveTextContent(impactChangedWarning);
      const next = confirm();
      expect(next.dialog).not.toHaveTextContent(impactChangedWarning);
      current = { ...current, publicationImpact: impact };
      fireEvent.click(next.button);
      expect(await screen.findByRole('alert')).toHaveTextContent('details have changed');
      expect(screen.getByRole('region', { name: impactName })).toHaveTextContent(impactChangedWarning);
      expect(post).not.toHaveBeenCalled();
    });

  it('does not waive a new directory export after the administrator reviewed a changed estimate', async () => {
    const page = membership();
    let current: EmployeeAccessDto = { ...directoryAccess(page), paused: false, publicationImpact: impact };
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => HttpResponse.json(current)), http.post(`${path()}/pause`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByRole('region', { name: impactName });
    current = { ...current, publicationImpact: zeroImpact };
    fireEvent.click(confirm().button);
    expect(await screen.findByText(impactChangedWarning)).toBeVisible();
    const next = confirm();
    expect(next.dialog).toHaveTextContent(impactChangedWarning);
    current = { ...current, publicationImpact: impact, directoryMembership: {
      ...page, departments: page.departments.map(entry => ({ ...entry, name: 'Updated department' })),
    } };
    fireEvent.click(next.button);
    expect(await screen.findByRole('alert')).toHaveTextContent('Directory membership changed');
    expect(post).not.toHaveBeenCalled();
    expect(screen.queryByText(impactChangedWarning)).toBeNull();
    expect(screen.queryByRole('region', { name: impactName })).toBeNull();
  });

  it('discards the estimate confirmation when directory membership expires', async () => {
    const page = membership();
    let current: EmployeeAccessDto = { ...directoryAccess(page), paused: false, publicationImpact: impact };
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => HttpResponse.json(current)), http.post(`${path()}/pause`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByRole('region', { name: impactName });
    current = { ...current, publicationImpact: zeroImpact };
    fireEvent.click(confirm().button);
    expect(await screen.findByText(impactChangedWarning)).toBeVisible();
    const next = confirm();
    expect(next.dialog).toHaveTextContent(impactChangedWarning);
    const clock = vi.spyOn(Date, 'now').mockReturnValue(Date.parse(page.validUntil));
    try {
      fireEvent.focus(window);
      expect(screen.getByRole('alert')).toHaveTextContent('Directory membership has expired');
      expect(screen.queryByText(impactChangedWarning)).toBeNull();
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(post).not.toHaveBeenCalled();
    } finally { clock.mockRestore(); }
  });

  it('translates the changing-estimate warning before and during explicit confirmation', async () => {
    let publicationImpact = impact;
    server.use(http.get(path(), () => HttpResponse.json({ ...access, publicationImpact })));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByRole('region', { name: impactName });
    publicationImpact = zeroImpact;
    fireEvent.click(confirm().button);
    expect(await screen.findByText(impactChangedWarning)).toBeVisible();
    const translations = [
      { locale: 'ru', warning: 'Оценка изменилась. При подтверждении доступ будет приостановлен, даже если оценка снова изменится.' },
      { locale: 'es', warning: 'La estimación cambió. Si confirmas, se pausará el acceso aunque la estimación vuelva a cambiar.' },
    ] as const;
    for (const { locale, warning } of translations) {
      act(() => setLanguage(locale));
      expect(screen.getByText(warning)).toBeVisible();
    }
    act(() => setLanguage('en'));
    const { dialog } = confirm();
    for (const { locale, warning } of translations) {
      act(() => setLanguage(locale));
      expect(within(dialog).getByText(warning)).toBeVisible();
    }
  });

  it('allows pausing immediately when the estimate remains unavailable', async () => {
    let reads = 0;
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => HttpResponse.json({ ...access, paused: ++reads > 2,
      ...(reads === 1 ? { publicationImpact: null } : {}),
    })), http.post(`${path()}/pause`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    expect(await screen.findByText(impactUnavailable)).toBeVisible();
    fireEvent.click(confirm().button);
    expect(await screen.findByText('Local pause set')).toBeVisible();
    expect(post).toHaveBeenCalledTimes(1);
  });

  it('does not show or compare the pause estimate when resuming', async () => {
    let reads = 0;
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => HttpResponse.json({ ...access, paused: ++reads <= 2,
      publicationImpact: reads === 1 ? impact : zeroImpact,
    })), http.post(`${path()}/resume`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByText('Local pause set');
    expect(screen.queryByRole('region', { name: impactName })).toBeNull();
    const { dialog, button } = confirm('Resume access');
    expect(within(dialog).queryByRole('region', { name: impactName })).toBeNull();
    fireEvent.click(button);
    expect(await screen.findByText('No local pause')).toBeVisible();
    expect(post).toHaveBeenCalledTimes(1);
    expectImpact(screen.getByRole('region', { name: impactName }), zeroImpact);
  });

  it('retains the first-page pause estimate during directory pagination and rechecks it before writing', async () => {
    const first = membership();
    const second = { ...membership(32), observedAt: first.observedAt, validUntil: first.validUntil };
    let publicationImpact = impact;
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), ({ request }) => HttpResponse.json(
      new URL(request.url).searchParams.has('directoryOffset')
        ? { ...directoryAccess(second), paused: false }
        : { ...directoryAccess(first), paused: false, publicationImpact },
    )), http.post(`${path()}/pause`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    expectImpact(await screen.findByRole('region', { name: impactName }), impact);
    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
    expect(await screen.findByText('group name 32')).toBeVisible();
    expectImpact(screen.getByRole('region', { name: impactName }), impact);
    publicationImpact = zeroImpact;
    fireEvent.click(confirm().button);
    expect(await screen.findByRole('alert')).toHaveTextContent('details have changed');
    expect(post).not.toHaveBeenCalled();
    expectImpact(screen.getByRole('region', { name: impactName }), zeroImpact);
    expect(screen.queryByText('group name 32')).toBeNull();
    expect(screen.getByRole('button', { name: 'Load more' })).toBeEnabled();
  }, 15_000);

  it('translates the impact and its caveat in the card and pause confirmation', async () => {
    server.use(http.get(path(), () => HttpResponse.json({ ...access, publicationImpact: impact })));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByRole('region', { name: impactName });
    for (const { locale, name, action, cancel, publications, recipients, pending, caveat } of [
      { locale: 'ru', name: 'Оценка влияния на коллег', action: 'Приостановить доступ', cancel: 'Отмена', publications: 'Одобренные публикации', recipients: 'Коллеги с доступом к ним', pending: 'Публикации на проверке', caveat: 'Фактическое использование неизвестно.' },
      { locale: 'es', name: 'Impacto estimado en el equipo', action: 'Pausar acceso', cancel: 'Cancelar', publications: 'Publicaciones aprobadas en riesgo', recipients: 'Otros destinatarios de publicaciones aprobadas', pending: 'Revisiones pendientes', caveat: 'Se desconoce el uso real.' },
    ] as const) {
      act(() => setLanguage(locale));
      const card = screen.getByRole('region', { name });
      for (const text of [publications, recipients, pending, caveat]) expect(card).toHaveTextContent(text);
      const { dialog } = confirm(action);
      const estimate = within(dialog).getByRole('region', { name });
      for (const text of [publications, recipients, pending, caveat]) expect(estimate).toHaveTextContent(text);
      fireEvent.click(within(dialog).getByRole('button', { name: cancel }));
      expect(screen.queryByRole('dialog')).toBeNull();
    }
  });

  it('translates an unavailable estimate without suggesting a zero in the card or confirmation', async () => {
    server.use(http.get(path(), () => HttpResponse.json(access)));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByRole('region', { name: impactName });
    for (const { locale, name, action, cancel, unavailable } of [
      { locale: 'ru', name: 'Оценка влияния на коллег', action: 'Приостановить доступ', cancel: 'Отмена', unavailable: 'Оценка влияния на публикации недоступна.' },
      { locale: 'es', name: 'Impacto estimado en el equipo', action: 'Pausar acceso', cancel: 'Cancelar', unavailable: 'Estimación del impacto en publicaciones no disponible.' },
    ] as const) {
      act(() => setLanguage(locale));
      const card = screen.getByRole('region', { name });
      expect(card).toHaveTextContent(unavailable);
      expect(card).not.toHaveTextContent('0');
      const { dialog, button } = confirm(action);
      const estimate = within(dialog).getByRole('region', { name });
      expect(estimate).toHaveTextContent(unavailable);
      expect(estimate).not.toHaveTextContent('0');
      expect(button).toBeEnabled();
      fireEvent.click(within(dialog).getByRole('button', { name: cancel }));
    }
  });

  it('discards the prior estimate after cancellation and changing the selected employee, or hiding the section', async () => {
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => HttpResponse.json({ ...access, publicationImpact: impact })),
      http.get(path(otherOrganization, otherMember), () => HttpResponse.json({ ...access,
        organizationId: otherOrganization, memberId: otherMember, memberName: 'Ben', publicationImpact: zeroImpact,
      })), http.post(`${path()}/pause`, post));
    const { rerender, refresh } = mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByRole('region', { name: impactName });
    const { dialog } = confirm();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(post).not.toHaveBeenCalled();
    selectOrganization(otherOrganization);
    chooseInvitation(otherMember);
    expect(screen.queryByRole('region', { name: impactName })).toBeNull();
    check();
    expectImpact(await screen.findByRole('region', { name: impactName }), zeroImpact);
    confirm();
    rerender(<OrganizationSharingContent overview={overview} visible={false} refresh={refresh} />);
    rerender(<OrganizationSharingContent overview={overview} visible refresh={refresh} />);
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.queryByRole('region', { name: impactName })).toBeNull();
    expect(post).not.toHaveBeenCalled();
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
      return HttpResponse.json({ ...access, publicationImpact: impact });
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
    expect(screen.queryByRole('region', { name: impactName })).toBeNull();
  });

  it('shows the current directory path and direct groups, even when locally paused, loading each page on demand', async () => {
    const first = membership();
    const second = { ...membership(32), observedAt: first.observedAt, validUntil: first.validUntil };
    const offsets: (string | null)[] = [];
    server.use(http.get(path(), ({ request }) => {
      const query = new URL(request.url).searchParams;
      expect(query.get('accountId')).toBe(accountId);
      expect(request.cache).toBe('no-store');
      offsets.push(query.get('directoryOffset'));
      return HttpResponse.json(directoryAccess(query.has('directoryOffset') ? second : first));
    }));
    mount();
    selectOrganization();
    enterMember();
    check();
    const card = await screen.findByRole('region', { name: 'Directory membership' });
    expect(card).toHaveTextContent('Department path');
    expect(card).toHaveTextContent('Direct groups');
    expect(card.querySelector('time')).toHaveAttribute('datetime', first.observedAt);
    expect(within(card).getAllByRole('list')[0]).toHaveTextContent('department name 0');
    expect(within(card).getAllByRole('list')[0]).toHaveTextContent(first.departments[1].id);
    expect(card).not.toHaveTextContent('department name 1');
    expect(card).toHaveTextContent('Name unavailable');
    expect(card).not.toHaveTextContent(first.departments[0].id);
    fireEvent.click(within(card).getByRole('checkbox', { name: 'Show IDs' }));
    expect(card).toHaveTextContent(first.departments[0].id);
    expect(card).toHaveTextContent(first.groups[0].id);
    expect(card).toHaveTextContent('Showing 32 of 33');
    const groupScroll = within(card).getByRole('region', { name: 'Direct groups' });
    expect(groupScroll).toHaveAttribute('tabindex', '0');
    expect(groupScroll).toHaveClass('max-h-56', 'overflow-y-auto');
    expect(within(card).queryByText('group name 32')).toBeNull();
    expect(offsets).toEqual([null]);
    fireEvent.click(within(card).getByRole('button', { name: 'Load more' }));
    expect(await within(card).findByText('group name 32')).toBeVisible();
    expect(within(card).getByText('group name 0')).toBeVisible();
    expect(card).toHaveTextContent('Showing 33 of 33');
    expect(within(card).queryByRole('button', { name: 'Load more' })).toBeNull();
    expect(offsets).toEqual([null, '32']);
    const { dialog } = confirm('Resume access');
    expect(dialog).not.toHaveTextContent('group name 32');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));
    expect(screen.queryByRole('region', { name: 'Directory membership' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Check access' })).toBeEnabled();
  });

  it.each([false, true])('keeps repeated legacy reads view-only until a full review arrives (paused %s)', async paused => {
    const action = paused ? 'Resume access' : 'Pause access';
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    let provideMembership = false;
    server.use(http.get(path(), () => HttpResponse.json({
      ...access, paused, directoryState: 'current',
      ...(provideMembership ? { directoryMembership: membership(0, 0, 0) } : {}),
    })), http.post(`${path()}/${paused ? 'resume' : 'pause'}`, post));
    mount();
    selectOrganization();
    enterMember();
    for (let attempt = 0; attempt < 2; attempt++) {
      check();
      const decision = await screen.findByRole('button', { name: action });
      expect(decision).toBeDisabled();
      fireEvent.click(decision);
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(post).not.toHaveBeenCalled();
    }
    provideMembership = true;
    check();
    await screen.findByText('No direct groups');
    expect(screen.getByRole('button', { name: action })).toBeEnabled();
    expect(post).not.toHaveBeenCalled();
  });

  it('distinguishes an older current response from confirmed empty lists, and translates the new labels', async () => {
    let current: EmployeeAccessDto = { ...access, directoryState: 'current' };
    server.use(http.get(path(), () => HttpResponse.json(current)));
    mount();
    selectOrganization();
    enterMember();
    check();
    expect(await screen.findByText('The server did not return department and group details. Check access again before making changes.')).toBeVisible();
    expect(screen.getByRole('button', { name: 'Pause access' })).toBeDisabled();
    expect(screen.queryByText('No departments')).toBeNull();
    current = directoryAccess(membership(0, 0, 0));
    check();
    expect(await screen.findByText('No departments')).toBeVisible();
    expect(screen.getByText('No direct groups')).toBeVisible();
    act(() => setLanguage('ru'));
    expect(screen.getByText('Нет подразделений')).toBeVisible();
    expect(screen.getByText('Нет прямых групп')).toBeVisible();
    act(() => setLanguage('es'));
    expect(screen.getByText('Sin departamentos')).toBeVisible();
    expect(screen.getByText('Sin grupos directos')).toBeVisible();
  });

  it.each(['version', 'scope', 'offset', 'count', 'overlap', 'missing', 401, 403, 503] as const)(
    'discards every directory entry and the decision when the later page fails (%s)', async (failure) => {
      const first = membership();
      const second = { ...membership(32), observedAt: first.observedAt, validUntil: first.validUntil };
      server.use(http.get(path(), ({ request }) => {
        if (!new URL(request.url).searchParams.has('directoryOffset')) return HttpResponse.json(directoryAccess(first));
        if (typeof failure === 'number') return new HttpResponse(null, { status: failure });
        const changed = directoryAccess(second);
        switch (failure) {
          case 'version': changed.version = 'changed'; break;
          case 'scope': changed.memberId = otherMember; break;
          case 'offset': second.offset = 0; break;
          case 'count': second.departmentCount = 3; break;
          case 'overlap': second.groups[0].id = first.groups[0].id; break;
          case 'missing': delete changed.directoryMembership; break;
        }
        return HttpResponse.json(changed);
      }));
      mount();
      selectOrganization();
      enterMember();
      check();
      await screen.findByText('department name 0');
      fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
      if (failure === 401 || failure === 403) await screen.findByRole('link', { name: failure === 401 ? 'Sign in' : 'Continue with SSO' });
      else await screen.findByRole('alert');
      expect(screen.queryByText('department name 0')).toBeNull();
      expect(screen.queryByText('group name 32')).toBeNull();
      expect(screen.queryByRole('button', { name: 'Resume access' })).toBeNull();
    });

  it.each(['stale', 'suspended', 'local', 'expired', 'invalid time', 'invalid name', 'invalid id', 'noncanonical id', 'short page'] as const)(
    'does not render invalid or non-current directory payloads (%s)', async (kind) => {
      const page = membership();
      const data = directoryAccess(page);
      if (kind === 'stale' || kind === 'suspended' || kind === 'local') data.directoryState = kind;
      if (kind === 'expired') page.validUntil = new Date(Date.now() - 1_000).toISOString();
      if (kind === 'invalid time') page.observedAt = '2000-02-31T00:00:00Z';
      if (kind === 'invalid name') page.departments[0].name = '';
      if (kind === 'invalid id') page.departments[0].id = 'department';
      if (kind === 'noncanonical id') page.departments[0].id = page.departments[0].id.replaceAll('-', '');
      if (kind === 'short page') page.groups.pop();
      server.use(http.get(path(), () => HttpResponse.json(data)));
      mount();
      selectOrganization();
      enterMember();
      check();
      expect(await screen.findByRole('alert')).toHaveTextContent('Could not check employee access');
      expect(screen.queryByText('department name 0')).toBeNull();
    });

  it.each(['new export', 'older server'] as const)('requires a fresh check after a second-page review encounters a %s', async (change) => {
    const first = membership();
    const second = { ...membership(32), observedAt: first.observedAt, validUntil: first.validUntil };
    let review = directoryAccess(first);
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), ({ request }) => HttpResponse.json(
      new URL(request.url).searchParams.has('directoryOffset') ? directoryAccess(second) : review,
    )), http.post(`${path()}/resume`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    fireEvent.click(await screen.findByRole('button', { name: 'Load more' }));
    await screen.findByText('group name 32');
    const { button } = confirm('Resume access');
    review = change === 'new export' ? { ...review, version: 'changed' }
      : { ...access, paused: true, directoryState: 'current' };
    fireEvent.click(button);
    expect(await screen.findByRole('alert')).toHaveTextContent('Directory membership changed');
    expect(screen.queryByText('group name 32')).toBeNull();
    expect(screen.queryByText('department name 0')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Resume access' })).toBeNull();
    expect(screen.getByRole('button', { name: 'Check access' })).toBeEnabled();
    expect(post).not.toHaveBeenCalled();
  });

  it('clears an open confirmation when directory validity expires without writing', async () => {
    const page = membership();
    const deadline = Date.parse(page.validUntil);
    const post = vi.fn(() => new HttpResponse(null, { status: 204 }));
    server.use(http.get(path(), () => HttpResponse.json(directoryAccess(page))), http.post(`${path()}/resume`, post));
    mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByText('department name 0');
    confirm('Resume access');
    const clock = vi.spyOn(Date, 'now').mockReturnValue(deadline);
    try {
      fireEvent.focus(window);
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(screen.queryByText('department name 0')).toBeNull();
      expect(screen.getByRole('alert')).toHaveTextContent('Directory membership has expired');
      expect(post).not.toHaveBeenCalled();
    } finally { clock.mockRestore(); }
  });

  it('aborts directory pagination when the selected member or account tab changes', async () => {
    const first = membership();
    const second = { ...membership(32), observedAt: first.observedAt, validUntil: first.validUntil };
    const later = deferred();
    const entered = deferred();
    server.use(http.get(path(), async ({ request }) => {
      if (!new URL(request.url).searchParams.has('directoryOffset')) return HttpResponse.json(directoryAccess(first));
      entered.resolve();
      await later.promise;
      return HttpResponse.json(directoryAccess(second));
    }));
    const { rerender, refresh } = mount();
    selectOrganization();
    enterMember();
    check();
    await screen.findByText('department name 0');
    fireEvent.click(screen.getByRole('button', { name: 'Load more' }));
    await entered.promise;
    rerender(<OrganizationSharingContent overview={overview} visible={false} refresh={refresh} />);
    await act(async () => { later.resolve(); });
    rerender(<OrganizationSharingContent overview={overview} visible refresh={refresh} />);
    expect(screen.queryByText('department name 0')).toBeNull();
    expect(screen.queryByText('group name 32')).toBeNull();
    expect(screen.getByRole('button', { name: 'Check access' })).toBeEnabled();
  });

});
