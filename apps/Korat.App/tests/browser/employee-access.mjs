// npm run build && npm run test:employee-access [-- /path/to/published/app [screenshot-dir]]
// Requires Chrome. Every page request is fulfilled from the build or a synthetic fixture.
import assert from 'node:assert/strict';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';

const root = process.argv[2] ?? fileURLToPath(new URL('../../../Korat.Cloud/wwwroot/app/', import.meta.url));
const origin = 'http://127.0.0.1';
const owner = 'aa000000-1111-4111-a111-111111111111';
const member = 'bb000000-2222-4222-b222-222222222222';
const organization = 'cc000000-3333-4333-c333-333333333333';
const otherOrganization = 'dd000000-4444-4444-d444-444444444444';
const accessPath = id => `/api/organization-sharing/organizations/${id}/members/${member}/access`;
const organizationName = 'Northern Workshop';
const memberName = 'Synthetic Employee';
const labels = {
  en: {
    membershipChanged: 'Directory membership changed. Check access again.',
    membership: 'Directory membership', more: 'Load more',
    sharing: 'Team sharing', heading: 'Employee access', org: 'Employee organization',
    employee: 'Employee from invitations', check: 'Check access',
    pause: 'Pause access', resume: 'Resume access',
    paused: 'Local pause set', unpaused: 'No local pause', local: 'Managed locally',
    current: 'Directory current', suspended: 'Access suspended by directory',
    changed: 'Employee access details have changed. Review them before continuing.',
    pauseImpact: 'Access in other organizations and personal work are unaffected.',
    resumeImpact: 'Previous assignments will not be restored.',
  },
  ru: {
    membershipChanged: 'Данные об отделе и группах изменились. Проверьте доступ ещё раз.',
    membership: 'Отдел и группы', more: 'Показать ещё',
    sharing: 'Общий доступ', heading: 'Доступ сотрудника', org: 'Организация сотрудника',
    employee: 'Сотрудник из приглашений', check: 'Проверить доступ',
    pause: 'Приостановить доступ', resume: 'Снять паузу',
    paused: 'Локальная пауза установлена', unpaused: 'Локальная пауза не установлена', local: 'Локальное управление',
    current: 'Каталог актуален', suspended: 'Доступ приостановлен каталогом',
    changed: 'Сведения о доступе сотрудника изменились. Проверьте их перед продолжением.',
    pauseImpact: 'Доступ в других организациях и личная работа сохраняются.',
    resumeImpact: 'Ранее выданный доступ не восстановится.',
  },
  es: {
    membershipChanged: 'La pertenencia al directorio ha cambiado. Comprueba el acceso de nuevo.',
    membership: 'Pertenencia según el directorio', more: 'Cargar más',
    sharing: 'Acceso del equipo', heading: 'Acceso del empleado', org: 'Organización del empleado',
    employee: 'Empleado de las invitaciones', check: 'Comprobar acceso',
    pause: 'Pausar acceso', resume: 'Reanudar acceso',
    paused: 'Pausa local establecida', unpaused: 'Sin pausa local', local: 'Gestión local',
    current: 'Directorio actualizado', suspended: 'Acceso suspendido por el directorio',
    changed: 'Los datos de acceso del empleado cambiaron. Revísalos antes de continuar.',
    pauseImpact: 'Se conserva el acceso a otras organizaciones y el trabajo personal.',
    resumeImpact: 'No se recuperarán las asignaciones anteriores.',
  },
};
const fixture = {
  '/api/auth/me': { userId: owner, displayName: 'Synthetic Manager', primaryEmail: 'manager@example.test', providers: [], pendingEmailChange: null },
  '/api/space': { id: { value: 'sample' }, displayName: 'Studio', nodes: [], pendingAccessRequests: [], mcpServers: [],
    serverTime: new Date().toISOString(), presenceStaleSeconds: 90 },
  '/api/version': { version: 'preview', environment: 'Test' },
  '/api/organization-sharing': {
    accountId: owner,
    organizations: [{ id: organization, name: organizationName }, { id: otherOrganization, name: 'Southern Workshop' }],
    ownedSpaces: [], received: [],
    sent: [organization, otherOrganization].map((id, index) => ({
      id: `ee000000-5555-4555-e555-55555555555${index}`, spaceId: `ff000000-6666-4666-f666-66666666666${index}`,
      spaceName: `Synthetic Space ${index + 1}`, organizationId: id,
      organizationName: index === 0 ? organizationName : 'Southern Workshop', recipientId: member,
      recipientName: memberName, status: 'accepted', expiresAt: null,
    })),
  },
};

function deferred() {
  let resolve;
  const promise = new Promise(done => { resolve = done; });
  return { promise, resolve };
}

async function exercise(browser, locale, width) {
  const mobile = width === 320;
  const t = labels[locale];
  const page = await browser.newPage({ locale, viewport: { width, height: mobile ? 568 : 900 },
    isMobile: mobile, hasTouch: mobile, reducedMotion: 'reduce', serviceWorkers: 'block' });
  page.setDefaultTimeout(6000);
  const failures = [];
  const reads = [];
  const writes = [];
  const state = new Map(fixture['/api/organization-sharing'].organizations.map(({ id, name }) => [id, {
    accountId: owner, organizationId: id, organizationName: name, memberId: member, memberName,
    version: 'A'.repeat(64), paused: false, directoryState: mobile && id === organization ? 'suspended' : 'local',
  }]));
  const observedAt = new Date(Date.now() - 60_000).toISOString();
  const validUntil = new Date(Date.now() + 3_600_000).toISOString();
  const departments = ['Product', 'Quality'].map((name, i) => ({ name, id: `12000000-aaaa-4000-a000-00000000000${i}` }));
  const groups = Array.from({ length: 33 }, (_, i) => ({
    id: `34000000-bbbb-4000-b000-${String(i + 1).padStart(12, '0')}`,
    name: i === 1 ? null : i === 28 ? 'W'.repeat(80)
      : ['Product research', null, 'Launch reviews', 'Customer support', 'Documentation', 'Operations'][i] ?? `Team ${i + 1}`,
  }));
  let showDirectory = false;
  const operationIds = new Set();
  let nextRead;
  let nextAfterWrite;
  const gates = [];
  const gate = () => {
    const waiting = { started: deferred(), release: deferred() };
    gates.push(waiting);
    return waiting;
  };
  page.on('pageerror', error => failures.push(error.message));
  await page.route('**/*', async route => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname;
    try {
      if (url.origin === origin && request.method() === 'GET') {
        if (path in fixture) return await route.fulfill({ json: fixture[path] });
        if (path === '/app/account/profile' || path === '/app/account/sharing') return await route.fulfill({ path: join(root, 'index.html') });
        if (/^\/app\/(favicon\.svg|assets\/[\w.-]+)$/.test(path)) return await route.fulfill({ path: join(root, path.slice(5)) });
        for (const [id, current] of state) {
          if (path !== accessPath(id)) continue;
          assert.equal(url.searchParams.get('accountId'), owner);
          const offset = Number(url.searchParams.get('directoryOffset') ?? 0);
          assert.ok(offset === 0 || (offset === 32 && showDirectory && id === organization));
          reads.push({ id, version: current.version, offset });
          const waiting = nextRead;
          nextRead = undefined;
          if (waiting) {
            waiting.started.resolve();
            await waiting.release.promise;
          }
          if (showDirectory && id === organization) {
            assert.equal(current.directoryState, 'current');
            const directoryMembership = {
              observedAt, validUntil, offset, departmentCount: departments.length, groupCount: groups.length,
              departments: departments.slice(offset, offset + 32), groups: groups.slice(offset, offset + 32),
            };
            return await route.fulfill({ json: { ...current, directoryMembership } });
          }
          return await route.fulfill({ json: current });
        }
      }
      if (url.origin === origin && request.method() === 'POST') {
        for (const action of ['pause', 'resume']) {
          if (path !== `${accessPath(organization)}/${action}`) continue;
          const current = state.get(organization);
          const body = request.postDataJSON();
          assert.equal(body.accountId, owner);
          assert.equal(body.version, current.version);
          assert.match(body.operationId, /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i);
          assert.ok(!operationIds.has(body.operationId), 'Operation ID was reused');
          assert.equal(reads.at(-1)?.id, organization);
          assert.equal(reads.at(-1)?.version, current.version);
          operationIds.add(body.operationId);
          writes.push(action);
          current.paused = action === 'pause';
          current.version = (current.paused ? 'C' : 'D').repeat(64);
          nextRead = nextAfterWrite;
          nextAfterWrite = undefined;
          return await route.fulfill({ status: 204 });
        }
      }
      failures.push(`Unexpected ${request.method()} ${path}`);
    } catch (error) {
      failures.push(error.message);
    }
    await route.abort();
  });
  const press = locator => mobile ? locator.tap() : locator.click();
  const button = name => page.getByRole('button', { name, exact: true });
  const status = name => page.getByText(name, { exact: true });
  const dialog = page.getByRole('dialog');
  async function checkWidth() {
    await page.evaluate(() => document.fonts.ready);
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), 'Document overflows horizontally');
    if (await dialog.isVisible()) {
      const box = await dialog.boundingBox();
      assert.ok(box.x >= -1 && box.x + box.width <= width + 1, 'Dialog overflows horizontally');
    }
  }
  async function waitGate(waiting) {
    // Fail promptly if the expected server read never happens.
    let timer;
    try {
      await Promise.race([waiting.started.promise, new Promise((_, reject) => {
        timer = setTimeout(() => reject(new Error('Expected server read did not arrive')), 6000);
      })]);
    } finally { clearTimeout(timer); }
  }
  async function assertNoStatus() {
    // Hold the response open across frames to catch intermediate stale/optimistic state.
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    assert.equal(await status(t.unpaused).isVisible(), false);
    assert.equal(await status(t.paused).isVisible(), false);
  }
  async function confirmAction(name, source) {
    await press(button(name));
    await dialog.waitFor();
    const content = await dialog.innerText();
    for (const identity of [organizationName, organization, memberName, member]) assert.ok(content.includes(identity), `Missing confirmation identity ${identity}`);
    assert.ok(!content.includes('Southern Workshop'), 'Confirmation refers to another organization');
    assert.ok(content.includes(name === t.pause ? t.unpaused : t.paused), 'Missing local pause status');
    assert.ok(content.includes(source), 'Missing source status');
    assert.ok(content.includes(name === t.pause ? t.pauseImpact : t.resumeImpact), 'Confirmation omits the consequence of this action');
    await checkWidth();
    if (process.argv[3] && !showDirectory) await page.screenshot({ path: join(process.argv[3], `employee-${name === t.pause ? 'pause' : 'resume'}-${locale}-${width}.png`) });
    await press(dialog.getByRole('button', { name, exact: true }));
  }
  try {
    await page.goto(origin + '/app/account/profile');
    const sharingLink = page.getByRole('link', { name: t.sharing, exact: true });
    await press(sharingLink);
    await page.waitForURL(origin + '/app/account/sharing');
    await page.getByRole('heading', { name: t.heading, exact: true }).waitFor();
    assert.equal(await page.locator('html').getAttribute('lang'), locale);
    await page.getByLabel(t.org, { exact: true }).selectOption(organization);
    await page.getByLabel(t.employee, { exact: true }).selectOption(member);
    const initial = gate();
    nextRead = initial;
    await press(button(t.check));
    await waitGate(initial);
    await assertNoStatus();
    initial.release.resolve();
    await status(t.unpaused).waitFor();
    await status(mobile ? t.suspended : t.local).waitFor();

    // A changed version between check and confirmation must require a fresh decision.
    const priorReads = reads.length;
    state.get(organization).version = 'B'.repeat(64);
    if (mobile) state.get(organization).directoryState = 'current';
    await confirmAction(t.pause, mobile ? t.suspended : t.local);
    await dialog.waitFor({ state: 'hidden' });
    await page.getByText(t.changed, { exact: true }).waitFor();
    assert.ok(reads.length > priorReads, 'Confirmation skipped a version check');
    assert.deepEqual(writes, [], 'Stale confirmation must not write');
    if (mobile) {
      // A legacy status without a versioned directory review stays read-only.
      assert.ok(await button(t.pause).isDisabled());
      state.get(organization).directoryMembership = {
        observedAt, validUntil, offset: 0, departmentCount: 0, groupCount: 0, departments: [], groups: [],
      };
    }
    await press(button(t.check));
    await status(t.unpaused).waitFor();

    // A write acknowledgement is not an authoritative view of the updated status.
    for (const [action, result] of [[t.pause, t.paused], [t.resume, t.unpaused]]) {
      const before = reads.length;
      const verification = gate();
      nextAfterWrite = verification;
      await confirmAction(action, mobile ? t.current : t.local);
      await waitGate(verification);
      assert.ok(reads.length >= before + 2, 'Expected pre-write and post-write reads');
      await assertNoStatus();
      verification.release.resolve();
      await status(result).waitFor();
      await checkWidth();
      if (action === t.pause) {
        await page.getByLabel(t.org, { exact: true }).selectOption(otherOrganization);
        await page.getByLabel(t.employee, { exact: true }).selectOption(member);
        await press(button(t.check));
        await status(t.unpaused).waitFor();
        assert.equal(reads.at(-1).id, otherOrganization);
        await page.getByLabel(t.org, { exact: true }).selectOption(organization);
        await page.getByLabel(t.employee, { exact: true }).selectOption(member);
        await press(button(t.check));
        await status(t.paused).waitFor();
      }
    }
    assert.deepEqual(writes, ['pause', 'resume']);
    assert.equal(state.get(otherOrganization).version, 'A'.repeat(64));
    assert.equal(state.get(otherOrganization).paused, false);
    await page.getByLabel(t.org, { exact: true }).selectOption(otherOrganization);
    await page.getByLabel(t.employee, { exact: true }).selectOption(member);
    await press(button(t.check));
    await status(t.unpaused).waitFor();
    assert.equal(reads.at(-1).id, otherOrganization);
    // Review the same account in two organizations, including a second page.
    showDirectory = true;
    Object.assign(state.get(organization), { directoryState: 'current', version: 'E'.repeat(64) });
    await page.getByLabel(t.org, { exact: true }).selectOption(organization);
    await page.getByLabel(t.employee, { exact: true }).selectOption(member);
    await press(button(t.check));
    const membership = page.getByRole('region', { name: t.membership, exact: true });
    await membership.waitFor();
    assert.deepEqual(await membership.locator('ol bdi').allTextContents(), ['Product', 'Quality']);
    assert.deepEqual(await membership.locator('time').evaluateAll(nodes => nodes.map(n => n.dateTime)), [observedAt, validUntil]);
    const rows = membership.locator('ul li');
    assert.equal(await rows.count(), 32);
    assert.ok((await rows.nth(1).innerText()).includes(groups[1].id));
    await checkWidth();
    for (const list of await membership.getByRole('region').all()) {
      assert.ok(await list.evaluate(node => node.scrollWidth <= node.clientWidth + 1), 'Membership list overflows');
    }
    if (process.argv[3]) {
      await membership.evaluate(node => node.scrollIntoView({ block: 'start' }));
      await page.screenshot({ path: join(process.argv[3], `directory-${locale}-${width}.png`) });
    }
    const showIds = membership.getByRole('checkbox');
    assert.equal(await membership.getByText(groups[0].id, { exact: true }).count(), 0);
    await press(showIds);
    await membership.getByText(groups[0].id, { exact: true }).waitFor();
    await checkWidth();
    await press(button(t.more));
    await membership.getByText('Team 33', { exact: true }).waitFor();
    assert.equal(reads.at(-1).offset, 32);
    assert.equal(await rows.count(), 33);
    assert.equal(await button(t.more).count(), 0);

    // A group beyond page one changes. The first page and timestamps stay
    // identical, so only the server's version can fence the old decision.
    groups[32].name = 'Support';
    state.get(organization).version = 'F'.repeat(64);
    await confirmAction(t.pause, t.current);
    await status(t.membershipChanged).waitFor();
    assert.equal(await membership.count(), 0);
    assert.equal(await button(t.pause).count(), 0);
    assert.deepEqual(writes, ['pause', 'resume']);
    await press(button(t.check));
    await press(button(t.more));
    await membership.getByText('Support', { exact: true }).waitFor();
    await confirmAction(t.pause, t.current);
    await status(t.paused).waitFor();
    await membership.waitFor();
    assert.deepEqual(writes, ['pause', 'resume', 'pause']);
    await page.getByLabel(t.org, { exact: true }).selectOption(otherOrganization);
    assert.equal(await membership.count(), 0);
    await page.getByLabel(t.employee, { exact: true }).selectOption(member);
    await press(button(t.check));
    await status(t.local).waitFor();
    assert.equal(await page.getByText('Quality', { exact: true }).count(), 0);
    assert.deepEqual(writes, ['pause', 'resume', 'pause']);
    assert.deepEqual(failures, []);
  } finally {
    for (const waiting of gates) waiting.release.resolve();
    await page.close();
  }
}

const browser = await chromium.launch({ channel: 'chrome' });
try {
  for (const locale of ['ru', 'en', 'es']) {
    for (const width of [320, 1440]) {
      console.log(`Employee access · ${locale} · ${width}px`);
      await exercise(browser, locale, width);
    }
  }
} finally { await browser.close(); }
