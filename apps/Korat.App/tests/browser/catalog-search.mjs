// node tests/browser/catalog-search.mjs [/path/to/published/app [screenshot-dir]]
// Requires Chrome. All HTTP responses come from the static build or the fixture.
import assert from 'node:assert/strict';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';

const root = process.argv[2] ?? fileURLToPath(new URL('../../../Korat.Cloud/wwwroot/app/', import.meta.url));
const origin = 'http://127.0.0.1';
const catalogUrl = origin + '/app/catalog';
const expectedBuild = process.env.VITE_COMMIT_SHA;
const differentBuild = expectedBuild && /^[a-f0-9]{40}$/i.test(expectedBuild)
  ? expectedBuild.slice(0, -1) + (expectedBuild.endsWith('1') ? '2' : '1')
  : 'a'.repeat(40);
const accountId = 'aa000000-1111-4111-a111-111111111111';
const shared = [
  { name: 'Guía Delta', spaceName: 'Operación Mistral', mode: 'anonymousHttp' },
  { name: 'Checklist Norte', spaceName: 'Operación Mistral', mode: 'localProfile' },
  { name: 'Guía Sierra', spaceName: 'Training Grove', mode: 'anonymousHttp' },
].map((entry, index) => ({ id: `aa01000${index}-1111-4111-a111-111111111111`, ...entry }));
const fixture = {
  '/api/auth/me': { userId: accountId, displayName: 'Anna', primaryEmail: 'owner@example.test',
    providers: [], pendingEmailChange: null },
  '/api/space': { id: { value: 'sample' }, displayName: 'Маяк', nodes: [], mcpServers: [],
    pendingAccessRequests: [], serverTime: new Date().toISOString(), presenceStaleSeconds: 90 },
  '/api/catalog': { accountId, owned: { spaceId: 'sample', spaceName: 'Маяк',
    services: [{ id: 'sample-server', name: 'Field Notes', mode: 'http', action: 'setup' }] },
    shared: { status: 'ready', services: shared } },
  '/api/organization-sharing': { accountId, organizations: [], ownedSpaces: [], sent: [], received: [] },
  '/api/organization-sharing/service-requests': { accountId, sent: [], received: [] },
  '/api/version': { commit: differentBuild, environment: 'Test', machineId: 'test-node',
    region: 'test', imageRef: null, serverTimeUtc: '2026-01-02T03:04:05Z' },
  '/api/grants': [], '/api/sessions': [], '/api/oauth/consents': [],
};
const languages = {
  ru: ['Поиск сервисов', 'Очистить поиск', 'Результаты поиска по каталогу', /по названию сервиса или Пространства/i],
  en: ['Search services', 'Clear search', 'Catalog results', /by service or Space name/i],
  es: ['Buscar servicios', 'Borrar búsqueda', 'Resultados del catálogo', /por nombre de servicio o de Espacio/i],
};
const names = ['Field Notes', ...shared.map(entry => entry.name)];

// Two requests for the same service and the same app registration. Keep the
// denial first and share the request ID prefix to exercise the exact shortcut.
const requestOrigin = 'https://catalog.example.invalid';
const listingPath = `/api/organization-sharing/services/${shared[0].id}/listing`;
const listing = {
  ...shared[0], accountId, organizationName: 'Release Engineering',
  revision: '33110000-1111-4111-a111-333333333333', approvedAt: '2026-01-01T09:00:00Z',
  requestEndpoint: `${requestOrigin}/mcp`,
};
const replacement = {
  id: '44000000-1111-4111-a111-222222222222', version: '55000000-1111-4111-a111-222222222222',
  status: 'approved', confirmation: 'returnToApp', employeeId: accountId, employeeName: 'Anna',
  ownerId: 'bb000000-1111-4111-b111-111111111111', ownerName: 'Marina',
  clientId: 'synthetic-desktop-client', clientName: 'Demo Desktop', callbackNumber: 17,
  organizationName: listing.organizationName, spaceName: listing.spaceName, publicationId: listing.id,
  revision: listing.revision, name: listing.name, mode: listing.mode, approvedAt: listing.approvedAt,
  resource: listing.requestEndpoint, offlineAccess: false, submittedAt: '2026-01-02T11:00:00Z',
  expiresAt: '2099-01-02T12:05:59Z',
};
const denial = {
  ...replacement, id: '44000000-1111-4111-a111-111111111111', version: '55000000-1111-4111-a111-111111111111',
  status: 'denied', confirmation: null, submittedAt: '2026-01-01T11:00:00Z', expiresAt: '2026-01-01T21:15:29Z',
};
const requestFixture = {
  ...fixture,
  '/api/organization-sharing/service-requests': { accountId, sent: [denial, replacement], received: [], registrationChanged: false },
  [listingPath]: listing,
};
const requestLanguages = {
  en: {
    details: 'Service details', listingStatus: 'Service listing', listingApprovedAt: 'Publication approved at',
    listingDescription: 'The listing itself does not grant access to tools. Permissions depend on your account and app.',
    firstStep: 'To request access, start in a registered app and choose this service.', requestGuide: 'How to request access',
    work: 'Codex CLI (work profile)', firstProfile: /provided by IT/, sameProfile: /same Codex work profile/,
    copyProfile: 'Copy work settings', compareProfile: 'Copy settings for comparison',
    reapply: 'How to request again', afterDenial: /If your reason for needing access has changed/,
    confirmed: 'Confirmation for this service was recorded.',
    attempted: 'Hub recorded a connection attempt for this request.',
    check: 'Check whether the service works in that app. If it does, you don’t need a new request.',
    shared: 'Shared with you', listing: 'Requests for this service', sent: 'Your service requests', view: 'View request',
    denied: 'Denied', approved: 'Approved', withdrawn: 'Withdrawn', revoke: 'Revoke approval',
    received: 'Service access requests', checkLabel: 'Check after withdrawal',
    pendingCheck: 'This permission no longer allows new calls. Hub is still checking earlier activity.',
    completedCheck: 'Hub has completed its check for this request. The app may still have responses it already received.',
    refresh: 'Refresh requests', changed: 'The status of this request has changed.', reviewRequests: 'Review requests for this service',
    copyAddress: 'Copy address', reference: 'Request reference', deadline: 'Deadline',
    publication: 'Publication reference', client: 'Application registration', resume: 'Resume in this app',
    continue: 'How to continue', returnToApp: 'Start the connection again in the same app, then select and confirm this service.',
    review: /full request reference and deadline \(UTC\).*before connecting/,
  },
  ru: {
    details: 'Сведения о сервисе', listingStatus: 'Карточка сервиса', listingApprovedAt: 'Публикация одобрена',
    listingDescription: 'Сама карточка не даёт доступа к инструментам. Права зависят от учётной записи и приложения.',
    firstStep: 'Чтобы запросить доступ, начните подключение в зарегистрированном приложении и выберите этот сервис.', requestGuide: 'Как запросить доступ',
    work: 'Codex CLI (рабочий профиль)', firstProfile: /рабочий профиль от ИТ/, sameProfile: /тот же рабочий профиль Codex/,
    copyProfile: 'Копировать рабочие настройки', compareProfile: 'Копировать настройки для сверки',
    reapply: 'Как подать новую заявку', afterDenial: /Если причина запроса изменилась/,
    confirmed: 'Подтверждение этого сервиса зафиксировано.',
    attempted: 'Hub зафиксировал попытку подключения по этому запросу.',
    check: 'Проверьте, работает ли сервис в этом приложении. Если работает, новая заявка не нужна.',
    shared: 'Поделились с вами', listing: 'Заявки на этот сервис', sent: 'Мои запросы к сервисам', view: 'К заявке',
    denied: 'Отклонено', approved: 'Одобрено', withdrawn: 'Отозвано', revoke: 'Отозвать одобрение',
    received: 'Запросы доступа к сервисам', checkLabel: 'Проверка после отзыва',
    pendingCheck: 'По этому разрешению нельзя начать новые вызовы. Hub ещё проверяет предыдущие действия.',
    completedCheck: 'Hub завершил проверку по этой заявке. Уже полученные ответы могут остаться в приложении.',
    refresh: 'Обновить запросы', changed: 'Статус заявки изменился.', reviewRequests: 'Посмотреть заявки на этот сервис',
    copyAddress: 'Копировать адрес', reference: 'Идентификатор запроса', deadline: 'Срок действия',
    publication: 'Идентификатор публикации', client: 'Регистрация приложения', resume: 'Как продолжить в приложении',
    continue: 'Как продолжить', returnToApp: 'Заново начните подключение в том же приложении, затем выберите и подтвердите этот сервис.',
    review: /полный идентификатор запроса и срок действия \(UTC\).*подтверждения приложения/,
  },
  es: {
    details: 'Detalles del servicio', listingStatus: 'Ficha del servicio', listingApprovedAt: 'Aprobación de la publicación',
    listingDescription: 'La ficha por sí sola no da acceso a las herramientas. Los permisos dependen de tu cuenta y de la aplicación.',
    firstStep: 'Para solicitar acceso, inicia la conexión en una aplicación registrada y elige este servicio.', requestGuide: 'Cómo solicitar acceso',
    work: 'Codex CLI (perfil de trabajo)', firstProfile: /te dio TI/, sameProfile: /mismo perfil de trabajo de Codex/,
    copyProfile: 'Copiar los ajustes de trabajo', compareProfile: 'Copiar los ajustes para comparar',
    reapply: 'Cómo volver a solicitar acceso', afterDenial: /Si ha cambiado el motivo por el que necesitas acceso/,
    confirmed: 'Se registró la confirmación de este servicio.',
    attempted: 'Hub registró un intento de conexión para esta solicitud.',
    check: 'Comprueba si el servicio funciona en esa aplicación. Si funciona, no hace falta otra solicitud.',
    shared: 'Compartidos contigo', listing: 'Solicitudes para este servicio', sent: 'Tus solicitudes de acceso a servicios', view: 'Ver solicitud',
    denied: 'Rechazada', approved: 'Aprobada', withdrawn: 'Retirada', revoke: 'Revocar aprobación',
    received: 'Solicitudes de acceso a servicios', checkLabel: 'Comprobación tras la retirada',
    pendingCheck: 'Este permiso ya no permite nuevas llamadas. Hub sigue comprobando la actividad anterior.',
    completedCheck: 'Hub ha completado la comprobación de esta solicitud. La aplicación puede conservar las respuestas que ya recibió.',
    refresh: 'Actualizar solicitudes', changed: 'El estado de la solicitud ha cambiado.', reviewRequests: 'Ver solicitudes de este servicio',
    copyAddress: 'Copiar dirección', reference: 'Referencia de la solicitud', deadline: 'Fecha límite',
    publication: 'Referencia de la publicación', client: 'Registro de la aplicación', resume: 'Cómo continuar en la aplicación',
    continue: 'Cómo continuar', returnToApp: 'Vuelve a iniciar la conexión desde la misma aplicación. Luego selecciona y confirma este servicio.',
    review: /referencia completa de la solicitud y el plazo \(UTC\).*antes de conectar/,
  },
};

async function mockRequests(context, responses, expectedOrigin, requests, failures) {
  await context.route('**/*', async route => {
    const request = route.request(), url = new URL(request.url()), path = url.pathname;
    if (url.origin === expectedOrigin && request.method() === 'GET' && !request.postData()) {
      const key = path + url.search;
      if (Object.hasOwn(responses, key)) {
        const profile = request.headers()['x-korat-codex-profile'];
        if ((path !== listingPath && profile !== undefined)
          || (path === listingPath && responses[key]?.codexWorkProfile && profile !== '1')) {
          failures.push(`Unexpected profile negotiation on ${path}`);
          return route.abort();
        }
        if (path !== listingPath || request.headers()['x-korat-request-guide'] === '1') {
          requests.push(key);
          return route.fulfill({ json: await responses[key], headers: { 'cache-control': 'no-store' } });
        }
      }
      if (url.search) {
        failures.push(`Unexpected query: ${request.url()}`);
        return route.abort();
      }
      if (path === '/app/catalog' || path === '/app/grants') return route.fulfill({ path: join(root, 'index.html') });
      if (/^\/app\/(favicon\.svg|assets\/[\w.-]+)$/.test(path)) return route.fulfill({ path: join(root, path.slice(5)) });
    }
    failures.push(`Unexpected request: ${request.method()} ${request.url()}`);
    await route.abort();
  });
  await context.routeWebSocket('**/*', socket => { failures.push(`Unexpected WebSocket: ${socket.url()}`); socket.close(); });
}

function observePage(page, expectedUrl, failures) {
  page.setDefaultTimeout(6000);
  page.on('pageerror', error => failures.push(error.message));
  page.on('popup', () => failures.push('Unexpected popup'));
  page.on('framenavigated', frame => {
    if (frame === page.mainFrame() && frame.url() !== expectedUrl) failures.push(`Unexpected navigation: ${frame.url()}`);
  });
}

// Compare the actual text lines and SVGs of separate header controls. Control
// boxes alone miss text overflowing a flex item; a wrapped header is valid.
async function headerOverlaps(header) {
  return header.evaluate(element => {
    const controls = 'button, a, label, .takt-header-brand, .takt-space';
    const parts = [];
    const add = (node, rects, name) => {
      if (node.closest('select, option') || !node.checkVisibility({ checkVisibilityCSS: true, checkOpacity: true })) return;
      if (node.getBoundingClientRect().width <= 1) return; // screen-reader-only text
      const owner = node.closest(controls);
      if (!owner) return;
      for (const rect of rects) if (rect.width > 1 && rect.height > 1) parts.push({ owner, rect, name });
    };
    const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
    for (let text = walker.nextNode(); text; text = walker.nextNode()) {
      const value = text.textContent.trim();
      if (!value) continue;
      const range = document.createRange();
      range.setStart(text, text.textContent.indexOf(value));
      range.setEnd(text, text.textContent.indexOf(value) + value.length);
      add(text.parentElement, range.getClientRects(), value);
    }
    for (const icon of element.querySelectorAll('svg')) add(icon, icon.getClientRects(), icon.closest(controls)?.getAttribute('aria-label') ?? 'icon');
    const overlaps = [];
    for (const [index, a] of parts.entries()) for (const b of parts.slice(index + 1)) {
      if (a.owner === b.owner) continue;
      if (Math.min(a.rect.right, b.rect.right) - Math.max(a.rect.left, b.rect.left) > 1 &&
          Math.min(a.rect.bottom, b.rect.bottom) - Math.max(a.rect.top, b.rect.top) > 1)
        overlaps.push(`${a.name} overlaps ${b.name}`);
    }
    return overlaps;
  });
}

async function checkVersionDialog(page, field, requests, locale) {
  assert.ok(!requests.includes('/api/version'), 'An unopened dialog needs no server metadata');
  await field.fill('Guía Delta');
  const trigger = page.locator('.takt-header-version button');
  const triggerNode = await trigger.elementHandle();
  await trigger.press('Enter');
  const dialog = page.getByRole('dialog');
  await dialog.getByText('test-node', { exact: true }).waitFor({ state: 'visible' });
  assert.equal(requests.filter(path => path === '/api/version').length, 1);
  const status = dialog.getByRole('status');
  if (expectedBuild && /^[a-f0-9]{40}$/i.test(expectedBuild)) {
    assert.equal(await dialog.getByRole('link', { name: expectedBuild, exact: true }).count(), 1);
    assert.match(await status.innerText(), {
      en: /different.*save.*refresh/i,
      ru: /разные.*сохраните.*обновлен/i,
      es: /diferentes.*guarda.*actualiz/i,
    }[locale]);
  }
  assert.ok(await status.evaluate(node => node.scrollWidth <= node.clientWidth + 1),
    'The comparison must not overflow its own box at large text sizes');
  const details = dialog.getByRole('region');
  assert.ok(await details.evaluate(node => node.clientHeight > 0 && node.scrollWidth <= node.clientWidth + 1));
  await details.press('End');
  await page.waitForFunction(() => {
    const panel = document.querySelector('[role="dialog"] [role="region"]');
    return panel && panel.scrollHeight - panel.scrollTop <= panel.clientHeight + 1;
  });
  const close = dialog.getByRole('button');
  assert.ok(await close.evaluate(node => {
    const rect = node.getBoundingClientRect();
    return rect.top >= 0 && rect.left >= 0 && rect.bottom <= innerHeight && rect.right <= innerWidth;
  }), 'Close stays in view at the end of the details');
  await close.press('Escape');
  await dialog.waitFor({ state: 'detached' });
  // Radix restores focus asynchronously after the focus scope unmounts.
  await page.waitForFunction(node => document.activeElement === node, triggerNode, { timeout: 6000 });
  await triggerNode.dispose();
  assert.equal(await field.inputValue(), 'Guía Delta');
}

const workSignIn = {
  en: 'Sign in with a work account',
  ru: 'Войти с рабочей учётной записью',
  es: 'Iniciar sesión con una cuenta de trabajo',
};

// Start signed out. Hold the provider response until the personal
// sign-in choices are usable, then follow the work link only to a local stub.
async function exerciseCatalogEntry(browser, locale, width, enabled) {
  const context = await browser.newContext({ locale, viewport: { width, height: 844 },
    reducedMotion: 'reduce', serviceWorkers: 'block' });
  const requests = [], failures = [];
  const space = '/api/space';
  const options = '/api/auth/signin-options';
  const query = '?' + new URLSearchParams({ returnUrl: '/app/catalog' });
  const destination = requestOrigin + '/signin/korat' + query;
  let release;
  const pending = new Promise(resolve => { release = resolve; });
  try {
    await mockRequests(context, { [options]: pending }, requestOrigin, requests, failures);
    const page = await context.newPage();
    page.setDefaultTimeout(6000);
    page.on('pageerror', error => failures.push(error.message));
    page.on('popup', () => failures.push('Unexpected popup'));
    page.on('response', response => {
      if (response.url() === requestOrigin + space && response.status() === 401) requests.push(space);
    });
    await page.route('**/*', route => {
      const request = route.request();
      if (request.method() === 'GET' && !request.postData()) {
        if (request.url() === requestOrigin + space) {
          return route.fulfill({ status: 401, json: {} });
        }
        if (enabled && request.url() === destination && request.isNavigationRequest()) {
          requests.push(destination);
          return route.fulfill({ contentType: 'text/plain', body: 'Work sign-in selected' });
        }
      }
      return route.fallback();
    });

    await Promise.all([page.waitForRequest(requestOrigin + options), page.goto(requestOrigin + '/app/catalog')]);
    const google = page.locator('a[href^="/signin/google"]');
    const email = page.locator('input[type=email]');
    const work = page.locator('a[href^="/signin/korat"]');
    await google.waitFor();
    assert.equal(page.url(), requestOrigin + '/app/signin' + query);
    assert.equal(await page.locator('html').getAttribute('lang'), locale);
    assert.ok(await page.locator('a[href^="/signin/github"]').isVisible());
    assert.ok(await email.isVisible() && await email.isEnabled());
    assert.equal(await work.count(), 0);
    await google.focus();
    assert.ok(await google.evaluate(element => element === document.activeElement));

    const response = page.waitForResponse(requestOrigin + options);
    release({ workSignIn: enabled });
    assert.equal((await response).status(), 200);
    assert.deepEqual(requests, [space, options]);
    const label = page.getByRole('link', { name: workSignIn[locale], exact: true });
    if (enabled) await label.waitFor();
    else await page.waitForLoadState('networkidle');
    assert.equal(await work.count(), enabled ? 1 : 0);
    assert.equal(await label.count(), enabled ? 1 : 0);
    assert.ok(await google.evaluate(element => element === document.activeElement));
    await page.keyboard.press('Tab');
    assert.ok(await (enabled ? work : email).evaluate(element => element === document.activeElement));
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    if (enabled) {
      assert.equal(await work.evaluate(link => link.href), destination);
      await page.keyboard.press('Enter');
      await page.getByText('Work sign-in selected', { exact: true }).waitFor();
      assert.equal(page.url(), destination);
    }
    assert.deepEqual(requests, enabled ? [space, options, destination] : [space, options]);
    assert.deepEqual(failures, []);
  } finally {
    release();
    await context.close();
  }
}

async function exercise(browser, locale, width, scale) {
  const mobile = width < 600;
  const context = await browser.newContext({ locale, viewport: { width, height: 844 }, isMobile: mobile,
    hasTouch: mobile, reducedMotion: 'reduce', serviceWorkers: 'block' });
  const failures = [], requests = [];
  try {
    await mockRequests(context, fixture, origin, requests, failures);
    const page = await context.newPage();
    observePage(page, catalogUrl, failures);
    const [search, clearName, results, description] = languages[locale];
    const field = page.getByRole('searchbox', { name: search, exact: true });
    const clear = page.getByRole('button', { name: clearName, exact: true });
    const region = page.getByRole('region', { name: results, exact: true });
    const intro = page.getByText(description);
    const checkRows = async expected => {
      for (const name of names) {
        const row = region.getByRole('button', { name: new RegExp(`^${name}, `) });
        await row.waitFor({ state: expected.includes(name) ? 'visible' : 'hidden' });
      }
      assert.equal(page.url(), catalogUrl);
    };
    await page.goto(catalogUrl);
    await checkRows(names);
    assert.equal(await page.locator('html').getAttribute('lang'), locale);
    const initialSize = await page.evaluate(value => {
      const initial = parseFloat(getComputedStyle(document.documentElement).fontSize);
      document.documentElement.style.fontSize = `${value}%`;
      return initial;
    }, scale);
    const scaleError = finalSize => `Expected root font scale ${scale}% (initial ${initialSize}px, final ${finalSize}px, actual ${finalSize / initialSize * 100}%)`;
    // Even reduced motion can leave a pending font-size transition on the root.
    try {
      await page.waitForFunction(({ initialSize, scale }) => {
        const size = parseFloat(getComputedStyle(document.documentElement).fontSize);
        return document.fonts.status === 'loaded' && Math.abs(size / initialSize * 100 - scale) < 0.1;
      }, { initialSize, scale }, { timeout: 6000 });
    } catch (error) {
      if (error.name !== 'TimeoutError') throw error;
      const { finalSize, fontStatus } = await page.evaluate(() => ({
        finalSize: parseFloat(getComputedStyle(document.documentElement).fontSize),
        fontStatus: document.fonts.status,
      }));
      throw new Error(`${scaleError(finalSize)}. Font status ${fontStatus} after 6000ms`, { cause: error });
    }
    const finalSize = await page.evaluate(async () => {
      await document.fonts.ready;
      await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      return parseFloat(getComputedStyle(document.documentElement).fontSize);
    });
    assert.ok(Math.abs(finalSize / initialSize * 100 - scale) < 0.1, scaleError(finalSize));
    assert.deepEqual(await headerOverlaps(page.getByRole('banner')), [], 'Header text or icons collide');
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1), 'Page overflows');
    assert.ok(await field.getAttribute('placeholder'), 'Search hint is present');
    const placeholderMargin = await field.evaluate(input => {
      const css = getComputedStyle(input), placeholder = getComputedStyle(input, '::placeholder');
      const canvas = document.createElement('canvas').getContext('2d');
      canvas.font = `${placeholder.fontWeight} ${placeholder.fontSize} ${placeholder.fontFamily}`;
      canvas.letterSpacing = placeholder.letterSpacing;
      // Chrome search inputs can report the content box as clientWidth. Start
      // with the border box to subtract padding and borders exactly once.
      return input.getBoundingClientRect().width - parseFloat(css.borderLeftWidth) - parseFloat(css.borderRightWidth)
        - parseFloat(css.paddingLeft) - parseFloat(css.paddingRight) - canvas.measureText(input.placeholder).width;
    });
    assert.ok(placeholderMargin >= -1, `Clipped placeholder (${placeholderMargin.toFixed(1)}px margin)`);
    await intro.waitFor({ state: 'visible' });
    const helpId = await intro.getAttribute('id');
    const describedBy = (await field.getAttribute('aria-describedby'))?.split(/\s+/);
    assert.ok(helpId && describedBy?.includes(helpId), 'Visible search explanation describes the input');
    if (process.argv[3]) await page.screenshot({ path: join(process.argv[3], `catalog-${locale}-${width}-${scale}.png`) });
    const requestCount = requests.length;
    await field.fill('Guía Delta');
    await checkRows(['Guía Delta']);
    await intro.waitFor({ state: 'visible' });
    await page.waitForTimeout(600);
    await field.fill('Operación Mistral');
    await checkRows(['Guía Delta', 'Checklist Norte']);
    await intro.waitFor({ state: 'visible' });
    await page.waitForTimeout(600);
    await clear.click();
    await checkRows(names);
    assert.equal(await field.inputValue(), '');
    assert.ok(await field.evaluate(input => document.activeElement === input), 'Clear restores input focus');
    // The shell can poll its Space independently. Search must not trigger a catalog read.
    await page.waitForTimeout(600);
    assert.deepEqual(requests.slice(requestCount).filter(path => path !== '/api/space'), []);
    if (width === 320 && scale === 200) await checkVersionDialog(page, field, requests, locale);
    assert.deepEqual(failures, []);
  } finally { await context.close(); }
}

async function activate(page, button, mobile) {
  await button.waitFor({ state: 'visible' });
  if (mobile) {
    const box = await button.boundingBox();
    assert.ok(box && box.height >= 40, 'Touch target must be at least 40px tall');
    await button.tap();
  } else {
    // Follow the actual tab order without focusing the target via Playwright.
    for (let i = 0; i < 100 && !await button.evaluate(el => el === document.activeElement); i++) {
      await page.keyboard.press('Tab');
    }
    assert.ok(await button.evaluate(el => el === document.activeElement), 'Target reachable by Tab');
    await page.keyboard.press('Enter');
  }
}

function fact(details, label) {
  return details.locator('dt').filter({ hasText: new RegExp(`^${label}$`) }).locator('..').locator('dd');
}

async function checkReadableText(field, expected, label, reportCheck) {
  reportCheck?.('localized text');
  assert.equal(await field.innerText(), expected, label);
  reportCheck?.('visibility');
  assert.ok(await field.isVisible(), `${label} must be visible`);
  reportCheck?.('clipping or unreadable text');
  assert.ok(await field.evaluate(element => {
    const styles = getComputedStyle(element);
    if (styles.display !== 'inline' && (element.scrollWidth > element.clientWidth + 1
      || element.scrollHeight > element.clientHeight + 1)) return false;

    // Text ranges retain their original dimensions even when an ancestor clips
    // them. Inspect their paint area against every clipping ancestor, including
    // the actual code/time element, while allowing normal page scrolling.
    const walker = document.createTreeWalker(element, NodeFilter.SHOW_TEXT);
    let lines = 0;
    for (let node = walker.nextNode(); node; node = walker.nextNode()) {
      if (!node.textContent.trim()) continue;
      if (!node.parentElement.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true })) return false;
      const range = document.createRange();
      range.selectNodeContents(node);
      // A line feed in preformatted settings has a zero-width rectangle in
      // Chrome. Check the rendered runs on both sides, including wrapped text.
      const rectangles = node.parentElement.closest('pre')
        ? Array.from(node.textContent.matchAll(/[^\n]+/g)).flatMap(match => {
            range.setStart(node, match.index);
            range.setEnd(node, match.index + match[0].length);
            return Array.from(range.getClientRects());
          })
        : range.getClientRects();
      for (const rect of rectangles) {
        if (rect.width <= 0 || rect.height <= 0 || rect.left < -1 || rect.right > document.documentElement.clientWidth + 1) return false;
        lines++;
        for (let parent = node.parentElement; parent && parent !== document.body && parent !== document.documentElement; parent = parent.parentElement) {
          const css = getComputedStyle(parent);
          const box = parent.getBoundingClientRect();
          const left = box.left + parent.clientLeft, top = box.top + parent.clientTop;
          if (/^(hidden|clip)$/.test(css.overflowX) && (rect.left < left - 1 || rect.right > left + parent.clientWidth + 1)) return false;
          if (/^(hidden|clip)$/.test(css.overflowY) && (rect.top < top - 1 || rect.bottom > top + parent.clientHeight + 1)) return false;
        }
      }
    }
    return lines > 0;
  }), `${label} must be readable without clipping or hover`);
}

async function prepareWorkProfile(context, responses, first) {
  responses[listingPath] = { ...listing, codexWorkProfile: {
    cliVersion: '0.144.5', clientId: replacement.clientId, callbackPort: 45127,
    ...(first ? {} : { requestId: replacement.id, requestVersion: replacement.version }),
  } };
  await context.addInitScript(() => {
    window.copiedProfiles = [];
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText: async value => { window.copiedProfiles.push(value); } },
    });
  });
}

async function exerciseLargeSharedInspector(browser, locale) {
  const labels = requestLanguages[locale];
  const backLabel = { en: 'Back to results', ru: 'Вернуться к результатам', es: 'Volver a los resultados' }[locale];
  const context = await browser.newContext({ locale, viewport: { width: 320, height: 844 }, isMobile: true,
    hasTouch: true, reducedMotion: 'reduce', serviceWorkers: 'block' });
  const failures = [], requests = [];
  try {
    const responses = { ...requestFixture };
    await prepareWorkProfile(context, responses, false);
    await mockRequests(context, responses, requestOrigin, requests, failures);
    const page = await context.newPage();
    const expectedUrl = requestOrigin + '/app/catalog';
    observePage(page, expectedUrl, failures);
    await page.goto(expectedUrl);
    const service = page.getByRole('region', { name: labels.shared, exact: true })
      .getByRole('button', { name: `${listing.name}, ${listing.spaceName}, ${labels.listingStatus}`, exact: true });
    await service.waitFor();
    const initialSize = await page.evaluate(() => {
      const size = parseFloat(getComputedStyle(document.documentElement).fontSize);
      document.documentElement.style.fontSize = '200%';
      return size;
    });
    await page.waitForFunction(size => Math.abs(parseFloat(getComputedStyle(document.documentElement).fontSize) / size - 2) < 0.001,
      initialSize);
    await page.evaluate(async () => { await document.fonts.ready; });
    await activate(page, service, true);
    const inspector = page.getByRole('region', { name: labels.details, exact: true });
    const listingRequests = inspector.getByRole('region', { name: labels.listing, exact: true });
    const back = inspector.getByRole('button', { name: backLabel, exact: true });
    const resume = listingRequests.getByRole('button', { name: labels.resume, exact: true });
    await resume.waitFor();
    const checkFit = async (phase, ...blocks) => {
      await page.evaluate(async () => {
        await document.fonts.ready;
        await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
      });
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
      assert.ok(overflow <= 1, `${phase}: document overflows by ${overflow}px`);
      for (const block of blocks) {
        const overflow = await block.evaluate(element => element.scrollWidth - element.clientWidth);
        assert.ok(overflow <= 1, `${phase}: internal panel overflows by ${overflow}px`);
      }
      await checkReadableText(back, backLabel, `${phase}: return to results`);
      await checkReadableText(resume, labels.resume, `${phase}: resume disclosure`);
    };
    const card = inspector.locator(':scope > div');
    await checkFit('Collapsed', inspector, card, listingRequests);
    const badge = inspector.getByText(labels.listingStatus, { exact: true });
    await checkReadableText(badge, labels.listingStatus, 'Listing status');
    assert.ok(await badge.evaluate(el => el.getBoundingClientRect().right <= el.parentElement.getBoundingClientRect().right + 1),
      'Listing status stays within the service card padding');
    await activate(page, resume, true);
    const guide = page.locator(`[id="${await resume.getAttribute('aria-controls')}"]`);
    const copy = guide.getByRole('button', { name: labels.copyAddress, exact: true });
    await copy.waitFor();
    assert.equal(await resume.getAttribute('aria-expanded'), 'true');
    await checkFit('Expanded', inspector, card, listingRequests, guide, copy.locator('..'));
    await checkReadableText(copy, labels.copyAddress, 'Copy address');
    await checkReadableText(guide.getByText(listing.requestEndpoint, { exact: true }), listing.requestEndpoint, 'Connection address');
    const review = guide.getByText(labels.review);
    await checkReadableText(review, await review.innerText(), 'Resume reference and deadline guidance');
    await checkPreparedProfile(page, guide, requests, locale, 320, 'resume', '-large');
    const profileCopy = guide.getByRole('button', { name: labels.compareProfile, exact: true });
    await checkFit('Work settings', listingRequests, guide, profileCopy.locator('..'));
    // A narrow copy button can fit the panel by putting each letter on its own line.
    for (const control of [resume, copy, profileCopy]) {
      const brokenWord = await control.evaluate(button => {
        const text = document.createTreeWalker(button, NodeFilter.SHOW_TEXT);
        const range = document.createRange();
        for (let node = text.nextNode(); node; node = text.nextNode()) {
          for (const word of node.data.matchAll(/\S+/g)) {
            range.setStart(node, word.index);
            range.setEnd(node, word.index + word[0].length);
            if (new Set(Array.from(range.getClientRects(), rect => rect.top)).size > 1) return word[0];
          }
        }
        return null;
      });
      assert.equal(brokenWord, null, `Button label splits the word "${brokenWord}"`);
    }
    await activate(page, back, true);
    await inspector.waitFor({ state: 'hidden' });
    await service.waitFor({ state: 'visible' });
    assert.equal(page.url(), expectedUrl);
    assert.ok(requests.includes(listingPath));
    assert.deepEqual(failures, []);
  } finally { await context.close(); }
}

async function checkDeadline(page, deadline, row, locale, surface) {
  const utcText = await page.evaluate(({ locale, expiresAt }) =>
    new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeStyle: 'medium', timeZone: 'UTC' })
      .format(new Date(expiresAt)) + ' UTC', { locale, expiresAt: row.expiresAt });
  let check = 'datetime';
  try {
    assert.equal(await deadline.getAttribute('datetime'), row.expiresAt, 'UTC deadline datetime');
    await checkReadableText(deadline, utcText, 'UTC deadline', stage => { check = stage; });
  } catch (error) {
    const failedTextLength = check === 'localized text' && typeof error.actual === 'string'
      ? ` (failed read length: ${error.actual.length}, expected: ${utcText.length})`
      : '';
    // Sample only the matching time element after failure. The document may
    // have changed since the failed read; the original assertion still fails.
    let facts = 'unavailable';
    try {
      facts = await deadline.evaluateAll((elements, { expiresAt, utcText }) => {
        if (elements.length !== 1) return { count: elements.length };
        const element = elements[0];
        const styles = getComputedStyle(element);
        const rect = element.getBoundingClientRect();
        return {
          count: elements.length,
          datetimeMatches: element.getAttribute('datetime') === expiresAt,
          renderedTextLength: element.innerText.length,
          renderedTextMatches: element.innerText === utcText,
          visible: element.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }),
          display: styles.display,
          width: rect.width,
          height: rect.height,
          scrollWidth: element.scrollWidth,
          clientWidth: element.clientWidth,
          scrollHeight: element.scrollHeight,
          clientHeight: element.clientHeight,
        };
      }, { expiresAt: row.expiresAt, utcText });
    } catch { /* Keep the original failure even when diagnostics cannot be collected. */ }
    // Locator and assertion errors may include request identifiers or text.
    // Keep the public message limited to the failed check and safe facts.
    throw new Error(`${surface} (${row.status}) UTC deadline: ${check} failed${failedTextLength}; post-failure time facts: ${JSON.stringify(facts)}`);
  }
}

async function checkRequestFacts(page, details, row, locale, labels, surface) {
  const facts = details.locator('dl');
  await facts.waitFor({ state: 'visible' });
  await checkReadableText(fact(facts, labels.reference).locator('code'), row.id, 'Full request reference in the opened details');
  assert.equal(await fact(facts, labels.publication).innerText(), row.publicationId);
  assert.equal(await fact(facts, labels.client).innerText(), `${row.clientName}\n${row.clientId}`);
  await checkDeadline(page, fact(facts, labels.deadline).locator('time'), row, locale, surface);
  assert.ok(await facts.evaluate(el => el.scrollWidth <= el.clientWidth + 1
    && document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1), 'Request detail must fit the viewport');
}

async function checkWorkCommands(details, entry) {
  const commands = details.locator('code').filter({ hasText: 'codex mcp' });
  assert.equal(await commands.count(), 2);
  for (const [index, action] of ['get', 'login'].entries()) {
    await checkReadableText(commands.nth(index),
      `env CODEX_HOME="$HOME/Work Codex" codex mcp ${action} ${entry}`, `Work profile ${action}`);
  }
}

async function checkWorkProfile(page, guide, requests, locale, width, phase) {
  const labels = requestLanguages[locale];
  const mobile = width === 320;
  const details = guide.locator('details');
  const summary = details.locator('summary');
  const before = requests.length;
  assert.equal(await details.count(), 1, 'Offer one optional work profile');
  await checkReadableText(summary, labels.work, 'Work profile heading');
  assert.equal(await details.locator('code:visible').count(), 0);
  await activate(page, summary, mobile);
  const setup = details.locator('p').first();
  const instruction = await setup.innerText();
  assert.match(instruction, phase === 'first' ? labels.firstProfile : labels.sameProfile);
  await checkReadableText(setup, instruction, 'Work profile instruction');
  await checkWorkCommands(details, '"<name>"');
  await checkReadableText(guide.getByText(listing.requestEndpoint, { exact: true }), listing.requestEndpoint, 'Shared address');
  assert.equal(await guide.getByRole('button', { name: labels.copyAddress, exact: true }).count(), 1);
  if (process.argv[3]) await guide.screenshot({ path: join(process.argv[3], `work-profile-${phase}-${locale}-${width}.png`) });
  await activate(page, summary, mobile);
  assert.equal(await details.locator('code:visible').count(), 0);
  assert.deepEqual(requests.slice(before).filter(path => path !== '/api/space'), []);
  if (!mobile) await page.keyboard.press('Shift+Tab');
}

async function checkPreparedProfile(page, guide, requests, locale, width, phase, suffix = '') {
  const labels = requestLanguages[locale];
  const details = guide.locator('details');
  const summary = details.locator('summary');
  const before = requests.length;
  const expected = [
    'mcp_oauth_callback_port = 45127', '', '[mcp_servers.work_catalog]',
    `url = "${listing.requestEndpoint}"`, 'scopes = ["korat:mcp"]', '',
    '[mcp_servers.work_catalog.oauth]', `client_id = "${replacement.clientId}"`, '',
  ].join('\n');
  await checkReadableText(summary, labels.work, 'Prepared work profile heading');
  await activate(page, summary, width === 320);
  const setup = details.locator('p').first();
  assert.match(await setup.innerText(), /0\.144\.5/);
  if (phase === 'first') assert.match(await setup.innerText(), /config\.toml/);
  await checkReadableText(details.locator('pre code'), expected, 'Standalone profile');
  await checkWorkCommands(details, 'work_catalog');
  const label = phase === 'first' ? labels.copyProfile : labels.compareProfile;
  const copy = details.getByRole('button', { name: label, exact: true });
  await checkReadableText(copy, label, 'Copy work settings');
  assert.deepEqual(await page.evaluate(() => window.copiedProfiles), []);
  await activate(page, copy, width === 320);
  assert.deepEqual(await page.evaluate(() => window.copiedProfiles), [expected]);
  assert.equal(await guide.getByRole('button', { name: labels.copyAddress, exact: true }).count(), 1);
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  if (process.argv[3]) await guide.screenshot({ path: join(process.argv[3], `prepared-${phase}-${locale}-${width}${suffix}.png`) });
  assert.deepEqual(requests.slice(before).filter(path => path !== '/api/space'), []);
}

async function exerciseWithdrawalCheck(browser, locale, width, owner) {
  const mobile = width === 320;
  const labels = requestLanguages[locale];
  const actor = owner ? replacement.ownerId : accountId;
  const expectedUrl = requestOrigin + (owner ? '/app/grants' : '/app/catalog');
  const context = await browser.newContext({ locale, viewport: { width, height: 844 }, isMobile: mobile,
    hasTouch: mobile, reducedMotion: 'reduce', serviceWorkers: 'block', timezoneId: 'Europe/Madrid' });
  const failures = [], requests = [];
  try {
    const inboxPath = '/api/organization-sharing/service-requests';
    const prior = { ...denial, status: 'withdrawn', withdrawalCheck: 'pending' };
    const inbox = rows => ({ accountId: actor, sent: owner ? [] : rows, received: owner ? rows : [], registrationChanged: false });
    const responses = { ...requestFixture,
      '/api/auth/me': { ...fixture['/api/auth/me'], userId: actor, displayName: owner ? 'Marina' : 'Anna' },
      '/api/organization-sharing': { ...fixture['/api/organization-sharing'], accountId: actor },
      [inboxPath]: inbox([prior, replacement]),
    };
    await mockRequests(context, responses, requestOrigin, requests, failures);
    const page = await context.newPage();
    observePage(page, expectedUrl, failures);
    await page.goto(expectedUrl);
    const pane = page.getByRole('region', { name: owner ? labels.received : labels.sent, exact: true });
    const details = pane.locator(`details[data-request-id="${prior.id}"]`);
    const later = pane.locator(`details[data-request-id="${replacement.id}"]`);
    const summary = details.locator('summary');
    for (const phase of ['pending', 'completed']) {
      if (phase === 'completed') {
        responses[inboxPath] = inbox([replacement, { ...prior, withdrawalCheck: 'completed' }]);
        await activate(page, pane.getByRole('button', { name: labels.refresh, exact: true }), mobile);
        await details.getByText(labels.completedCheck, { exact: true }).waitFor({ state: 'attached' });
      }
      if (await details.getAttribute('open') === null) await activate(page, summary, mobile);
      assert.ok(await summary.getByText(labels.withdrawn, { exact: true }).isVisible());
      assert.ok(await later.locator('summary').getByText(labels.approved, { exact: true }).isVisible());
      assert.equal(await later.getByText(labels.checkLabel, { exact: true }).count(), 0);
      assert.equal(await details.getByText(labels.checkLabel, { exact: true }).count(), 1, 'Original request must show its own check');
      assert.equal(await details.getByRole('button').count(), 0);
      await checkRequestFacts(page, details, prior, locale, labels, 'withdrawal');
      await checkReadableText(fact(details, labels.checkLabel), phase === 'pending' ? labels.pendingCheck : labels.completedCheck, phase);
      if (process.argv[3]) await details.screenshot({ path: join(process.argv[3],
        `withdrawal-check-${owner ? 'owner' : 'employee'}-${phase}-${locale}-${width}.png`) });
    }
    assert.equal(requests.filter(path => path === inboxPath).length, 2);
    assert.deepEqual(failures, []);
  } finally { await context.close(); }
}

// Two employees with the same display name, app and service. The selection
// must survive reordering during the final read. Only the selected request
// changes and its completion is still pending after the POST.
async function exerciseOwnerRevocation(browser, locale, width) {
  const mobile = width === 320;
  const labels = requestLanguages[locale];
  const actor = replacement.ownerId;
  const expectedUrl = requestOrigin + '/app/grants';
  const context = await browser.newContext({ locale, viewport: { width, height: 844 }, isMobile: mobile,
    hasTouch: mobile, reducedMotion: 'reduce', serviceWorkers: 'block', timezoneId: 'Europe/Madrid' });
  const failures = [], requests = [], posts = [];
  try {
    const path = '/api/organization-sharing/service-requests';
    const original = { ...replacement, offlineAccess: true, confirmation: 'confirmed', canRevokeApproval: true };
    const peer = { ...original, id: denial.id, version: denial.version, employeeId: 'aa000000-1111-4111-a111-222222222222',
      publicationId: 'aa010000-1111-4111-a111-333333333333' };
    const prior = { ...denial, id: '44000000-1111-4111-a111-333333333333', version: '55000000-1111-4111-a111-444444444444',
      status: 'withdrawn', offlineAccess: true, withdrawalCheck: 'completed' };
    const inbox = received => ({ accountId: actor, sent: [], received, registrationChanged: false });
    const responses = { ...requestFixture,
      '/api/auth/me': { ...fixture['/api/auth/me'], userId: actor, displayName: 'Marina' },
      '/api/organization-sharing': { ...fixture['/api/organization-sharing'], accountId: actor },
      [path]: inbox([peer, original, prior]),
    };
    await mockRequests(context, responses, requestOrigin, requests, failures);
    await context.route(requestOrigin + path + '/' + original.id + '/revoke', async route => {
      const req = route.request();
      posts.push([req.method(), req.postDataJSON(), requests.filter(p => p === path).length]);
      const closed = { ...replacement, offlineAccess: true, status: 'withdrawn', confirmation: null,
        version: '55000000-1111-4111-a111-333333333333', withdrawalCheck: 'pending' };
      responses[path] = inbox([prior, peer, closed]);
      await route.fulfill({ status: 204 });
    });
    const page = await context.newPage();
    observePage(page, expectedUrl, failures);
    await page.goto(expectedUrl);
    const pane = page.getByRole('region', { name: labels.received, exact: true });
    const selected = pane.locator(`details[data-request-id="${original.id}"]`);
    const other = pane.locator(`details[data-request-id="${peer.id}"]`);
    const revoke = scope => scope.getByRole('button', { name: labels.revoke, exact: true });
    await activate(page, selected.locator('summary'), mobile);
    await activate(page, revoke(selected), mobile);
    const dialog = page.getByRole('dialog');
    // The dialog is already mounted at opacity zero on the first frame, even with
    // reduced motion. Measure the text after its entrance animation finishes.
    await dialog.evaluate(async element => {
      await Promise.all(element.getAnimations().map(animation => animation.finished));
    });
    await checkRequestFacts(page, dialog, original, locale, labels, 'Owner revocation');
    for (const text of [original.employeeId, 'offline_access']) assert.ok(await dialog.getByText(text, { exact: true }).isVisible());
    assert.equal(await dialog.getByText(peer.employeeId, { exact: true }).count(), 0);
    assert.equal(posts.length, 0);
    assert.ok(await dialog.evaluate(el => el.scrollWidth <= el.clientWidth + 1), 'Dialog fits the viewport');
    if (mobile) {
      const choices = dialog.locator('[data-slot="dialog-footer"] button');
      assert.equal(await choices.count(), 2);
      assert.ok(await choices.evaluateAll(buttons => buttons.every(button => button.getBoundingClientRect().height >= 44)),
        'Both cancel and revoke need a full touch target');
    }
    if (process.argv[3]) await page.screenshot({ path: join(process.argv[3], `owner-approval-${locale}-${width}.png`) });
    responses[path] = inbox([original, prior, peer]);
    await activate(page, revoke(dialog), mobile);
    await selected.locator('summary').getByText(labels.withdrawn, { exact: true }).waitFor();
    assert.ok(await other.locator('summary').getByText(labels.approved, { exact: true }).isVisible());
    const viewRequest = pane.getByRole('button', { name: labels.view, exact: true });
    await activate(page, viewRequest, mobile);
    assert.ok(await selected.locator('summary').evaluate(el => el === document.activeElement && el.parentElement.open),
      'The shortcut focuses the original request, not the other withdrawal for the same service');
    assert.equal(await pane.locator('details[open]').count(), 1);
    assert.deepEqual(posts, [['POST', { accountId: actor, version: original.version }, 2]]);
    assert.equal(requests.filter(p => p === path).length, 3, 'The shortcut must not submit or reload the request');
    assert.equal(await revoke(selected).count(), 0);
    await checkReadableText(fact(selected, labels.checkLabel), labels.pendingCheck, 'Original approval');
    if (process.argv[3]) await selected.screenshot({ path: join(process.argv[3], `owner-pending-${locale}-${width}.png`) });
    assert.deepEqual(failures, []);
  } finally { await context.close(); }
}

async function exerciseServiceRequests(browser, locale, width, first = false, prepared = false) {
  const mobile = width === 320;
  const labels = requestLanguages[locale];
  const expectedUrl = requestOrigin + '/app/catalog';
  const context = await browser.newContext({ locale, viewport: { width, height: 844 }, isMobile: mobile,
    hasTouch: mobile, reducedMotion: 'reduce', serviceWorkers: 'block', timezoneId: 'Europe/Madrid' });
  const failures = [], requests = [];
  try {
    const responses = { ...requestFixture };
    const inboxPath = '/api/organization-sharing/service-requests';
    if (first) responses[inboxPath] = { ...responses[inboxPath], sent: [] };
    if (prepared) await prepareWorkProfile(context, responses, first);
    await mockRequests(context, responses, requestOrigin, requests, failures);
    const page = await context.newPage();
    observePage(page, expectedUrl, failures);
    await page.goto(expectedUrl);
    const selectService = page.getByRole('region', { name: labels.shared, exact: true })
      .getByRole('button', { name: `${listing.name}, ${listing.spaceName}, ${labels.listingStatus}`, exact: true });
    const caption = `${listing.spaceName} · ${labels.listingStatus}`;
    await checkReadableText(selectService.getByText(caption, { exact: true }), caption, 'Shared result');
    await activate(page, selectService, mobile);

    const listingRequests = page.getByRole('region', { name: labels.listing, exact: true });
    if (first) {
      const request = listingRequests.getByRole('button', { name: labels.requestGuide, exact: true });
      await activate(page, request, mobile);
      const guide = page.locator(`[id="${await request.getAttribute('aria-controls')}"]`);
      if (prepared) {
        await checkPreparedProfile(page, guide, requests, locale, width, 'first');
        assert.deepEqual(failures, []);
        return;
      }
      await checkWorkProfile(page, guide, requests, locale, width, 'first');
      await activate(page, request, mobile);
      assert.ok(await guide.isHidden());
      assert.equal(await listingRequests.getByRole('listitem').count(), 0);
      assert.deepEqual(failures, []);
      return;
    }
    const row = id => listingRequests.getByRole('listitem').filter({ has: page.locator(`code[title="${id}"]`) });
    const prior = row(denial.id), next = row(replacement.id);
    await prior.getByText(labels.denied, { exact: true }).waitFor();
    await next.getByText(labels.approved, { exact: true }).waitFor();
    assert.equal(await listingRequests.getByRole('listitem').count(), 2);
    for (const [item, request] of [[prior, denial], [next, replacement]]) {
      const compact = `${request.id.slice(0, 8)}…${request.id.slice(-8)}`;
      await checkReadableText(item.locator(`code[title="${request.id}"]`), compact, 'Compact request reference in the listing');
      await checkDeadline(page, item.locator('time'), request, locale, 'Initial service listing');
      assert.ok(await item.getByText(request.clientName, { exact: true }).isVisible());
    }
    assert.equal(await prior.getByRole('button', { name: labels.resume, exact: true }).count(), 0);
    assert.ok(await next.getByText(labels.returnToApp, { exact: true }).isVisible());

    // Approval still requires a separate confirmation in the registered app.
    const resume = next.getByRole('button', { name: labels.resume, exact: true });
    await activate(page, resume, mobile);
    const guide = page.locator(`[id="${await resume.getAttribute('aria-controls')}"]`);
    assert.equal(await resume.getAttribute('aria-expanded'), 'true');
    assert.ok(await guide.isVisible(), 'Expanded resume guidance must be visible');
    assert.ok(await guide.getByText(labels.review).isVisible(), 'Request reference and UTC guidance must be visible');
    if (prepared) {
      await checkPreparedProfile(page, guide, requests, locale, width, 'resume');
      assert.deepEqual(failures, []);
      return;
    }
    await checkWorkProfile(page, guide, requests, locale, width, 'resume');
    await activate(page, resume, mobile);
    assert.equal(await resume.getAttribute('aria-expanded'), 'false');
    assert.ok(await guide.isHidden(), 'Collapsed resume guidance must be hidden');

    const queue = page.getByRole('region', { name: labels.sent, exact: true });
    const oldDetails = queue.locator(`details[data-request-id="${denial.id}"]`);
    const newDetails = queue.locator(`details[data-request-id="${replacement.id}"]`);
    assert.equal(await queue.locator('details').count(), 2);
    assert.equal(await queue.locator('details[open]').count(), 0);
    await activate(page, next.getByRole('button', { name: labels.view, exact: true }), mobile);
    await newDetails.locator('dl').waitFor({ state: 'visible' });
    assert.equal(await queue.locator('details[open]').count(), 1, 'Only the approved replacement is opened');
    assert.equal(await oldDetails.getAttribute('open'), null);
    const summary = newDetails.locator('summary');
    assert.ok(await summary.evaluate(el => {
      const rect = el.getBoundingClientRect();
      return document.activeElement === el && rect.top >= 0 && rect.bottom <= innerHeight;
    }), 'Focus and viewport move to the approved request summary');
    assert.ok(await summary.getByText(labels.approved, { exact: true }).isVisible());
    assert.ok(await oldDetails.locator('summary').getByText(labels.denied, { exact: true }).isVisible());
    assert.ok(await newDetails.getByRole('button', { name: labels.continue, exact: true }).isVisible());
    await checkRequestFacts(page, newDetails, replacement, locale, labels, 'Opened request');
    assert.equal(await page.getByRole('dialog').count(), 0);
    assert.equal(await page.getByRole('alertdialog').count(), 0);
    assert.equal(await page.evaluate(() => sessionStorage.getItem('korat:catalog-return')), null);
    if (process.argv[3]) await newDetails.screenshot({ path: join(process.argv[3], `approved-request-${locale}-${width}.png`) });

    // The earlier denial remains inspectable, with its own full ID and deadline.
    const oldSummary = oldDetails.locator('summary');
    if (mobile) {
      await activate(page, oldSummary, true);
    } else {
      // The denied summary immediately precedes the approved summary in the
      // tab order. Avoid wrapping through browser chrome before the recheck.
      await page.keyboard.press('Shift+Tab');
      assert.ok(await oldSummary.evaluate(el => document.activeElement === el), 'Denied summary reachable by Shift+Tab');
      await page.keyboard.press('Enter');
    }
    await checkRequestFacts(page, oldDetails, denial, locale, labels, 'Opened request');
    assert.equal(await oldDetails.getByRole('button', { name: labels.continue, exact: true }).count(), 0);
    assert.ok(requests.includes(listingPath) && requests.includes(inboxPath));

    {
      assert.equal(await queue.locator('details[open]').count(), 2);
      const summaryVisible = () => oldSummary.evaluate(el => {
        const rect = el.getBoundingClientRect();
        return document.activeElement === el && rect.top >= 0 && rect.bottom <= innerHeight
          && el.contains(document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2));
      });
      assert.ok(await summaryVisible(), 'The selected denial is focused and visible before checking');
      const ready = queue.getByRole('button', { name: labels.refresh, exact: true })
        .and(queue.locator('[aria-disabled="false"]'));
      const rendered = () => page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
      async function heldRefresh(whileChecking, visibilityChange = false, beforeInbox) {
        await ready.waitFor();
        // Hold all inbox reads until the former list has actually left the DOM.
        // A synchronous fixture response can otherwise skip the checking render.
        const original = responses[inboxPath];
        let release;
        responses[inboxPath] = new Promise(resolve => { release = resolve; });
        try {
          const reading = page.waitForRequest(request => request.url() === requestOrigin + inboxPath && request.method() === 'GET');
          await Promise.all([reading, (async () => {
            await page.evaluate(visibilityChange => {
              if (visibilityChange) document.dispatchEvent(new Event('visibilitychange', { bubbles: true }));
              const selected = document.activeElement;
              window.dispatchEvent(new Event('focus'));
              // Chrome also announces the same focused element on tab return.
              if (selected?.tagName === 'SUMMARY') selected.dispatchEvent(new FocusEvent('focusin', { bubbles: true }));
            }, visibilityChange);
            await beforeInbox?.();
          })()]);
          await queue.getByRole('status').waitFor();
          assert.equal(await queue.locator('details').count(), 0, 'Requests are hidden while checking');
          // Render the short checking layout before the inbox arrives. Chrome
          // can clamp the previous scroll position because the rows no longer fit.
          if (mobile) {
            await rendered();
            assert.equal(await queue.locator('details').count(), 0, 'Requests remain hidden during the delay');
          }
          await whileChecking?.();
        } finally {
          responses[inboxPath] = original;
          release(original);
        }
        await ready.waitFor();
        await oldSummary.waitFor();
        await summary.waitFor();
        await rendered();
        assert.equal(await queue.locator('details[open]').count(), 2, 'Both choices remain open after revalidation');
      }

      await heldRefresh();
      assert.ok(await oldSummary.evaluate(el => document.activeElement === el), 'Focus stays on the exact denied summary');
      await checkRequestFacts(page, oldDetails, denial, locale, labels, 'Revalidated request');
      await checkRequestFacts(page, newDetails, replacement, locale, labels, 'Revalidated request');
      assert.ok(await summaryVisible(), 'The exact denial remains focused and visible after checking');

      if (mobile) {
        // An automatic check can finish the inbox before the catalog. Hold its
        // fresh response until both original choices are restored, then allow
        // the listing to return and check the final viewport again.
        const catalogPath = '/api/catalog';
        const originalCatalog = responses[catalogPath];
        let releaseCatalog;
        responses[catalogPath] = new Promise(resolve => { releaseCatalog = resolve; });
        try {
          const catalogReading = page.waitForRequest(request => request.url() === requestOrigin + catalogPath
            && request.method() === 'GET');
          await Promise.all([heldRefresh(undefined, true), catalogReading]);
        } finally {
          responses[catalogPath] = originalCatalog;
          releaseCatalog(originalCatalog);
        }
        await prior.getByText(labels.denied, { exact: true }).waitFor();
        await next.getByText(labels.approved, { exact: true }).waitFor();
        await ready.waitFor();
        await rendered();
        assert.equal(await queue.locator('details[open]').count(), 2, 'Both choices are open after the delayed catalog returns');
        assert.ok(await summaryVisible(), 'The selected denial stays visible after the delayed catalog returns');

        // Navigate the short checking page while the focused summary is absent.
        await heldRefresh(async () => {
          assert.ok(await page.evaluate(() => document.activeElement === document.body));
          await page.keyboard.press('Home');
          await page.waitForFunction(() => window.scrollY === 0);
        });
        assert.ok(await page.evaluate(() => document.activeElement === document.body && window.scrollY === 0),
          'Home during checking keeps the reader at the top without stealing focus');

        // A window-focus refresh may check the catalog before starting the
        // inbox read. Navigate away while the selected approval still exists.
        await activate(page, next.getByRole('button', { name: labels.view, exact: true }), true);
        assert.ok(await summary.evaluate(el => {
          const rect = el.getBoundingClientRect();
          return document.activeElement === el && rect.top >= 0 && rect.bottom <= innerHeight;
        }), 'The approved summary is selected before the catalog check');
        const beforeEarlyCheck = requests.length;
        let releaseEarlyCatalog;
        responses[catalogPath] = new Promise(resolve => { releaseEarlyCatalog = resolve; });
        try {
          const catalogReading = page.waitForRequest(request => request.url() === requestOrigin + catalogPath
            && request.method() === 'GET');
          await heldRefresh(undefined, false, async () => {
            await catalogReading;
            await rendered();
            assert.equal(await queue.locator('details[open]').count(), 2, 'Both choices remain available before the inbox read');
            assert.ok(await summary.evaluate(el => {
              const rect = el.getBoundingClientRect();
              return document.activeElement === el && rect.top >= 0 && rect.bottom <= innerHeight;
            }), 'The selected approval remains focused while the catalog response is held');
            assert.ok(!requests.slice(beforeEarlyCheck).includes(inboxPath), 'The inbox read has not started');
            await page.keyboard.press('Home');
            await page.waitForFunction(() => window.scrollY === 0);
            assert.ok(await summary.evaluate(el => document.activeElement === el), 'Home scrolls away before the approval is removed');
            assert.ok(!requests.slice(beforeEarlyCheck).includes(inboxPath), 'Home is pressed before the inbox read');
            responses[catalogPath] = originalCatalog;
            releaseEarlyCatalog(originalCatalog);
          });
        } finally {
          responses[catalogPath] = originalCatalog;
          releaseEarlyCatalog(originalCatalog);
        }
        await prior.getByText(labels.denied, { exact: true }).waitFor();
        await next.getByText(labels.approved, { exact: true }).waitFor();
        await ready.waitFor();
        await rendered();
        assert.equal(await queue.locator('details[open]').count(), 2, 'Home before the inbox read preserves both disclosures');
        assert.ok(await page.evaluate(() => document.activeElement === document.body && window.scrollY === 0),
          'Home before the inbox read keeps the reader at the top without stealing focus');

        // Change the selected summary while an earlier catalog/listing read is
        // held. Both disclosures stay open, and Home keeps its natural focus
        // until the old list is removed. The new summary must not steal it.
        const actions = ['none', 'Home', 'Space', 'Home then Space', 'Home then Enter', 'Home then tab return', 'Home then refocus'];
        for (const pendingPath of [catalogPath, listingPath]) for (const action of actions) {
          await oldSummary.tap();
          await oldSummary.tap();
          assert.ok(await summaryVisible(), 'The denial is focused before the refresh starts');
          const originalPending = responses[pendingPath];
          let releasePending;
          responses[pendingPath] = new Promise(resolve => { releasePending = resolve; });
          const beforeSelection = requests.length;
          try {
            const readingPending = page.waitForRequest(request => request.url() === requestOrigin + pendingPath
              && request.method() === 'GET');
            await heldRefresh(undefined, false, async () => {
              await readingPending;
              await rendered();
              assert.ok(!requests.slice(beforeSelection).includes(inboxPath), 'The inbox read has not started');
              if (action === 'none' || action === 'Home') {
                await summary.tap();
                await summary.tap();
              } else {
                await page.keyboard.press('Tab');
              }
              assert.equal(await queue.locator('details[open]').count(), 2);
              assert.ok(await summary.evaluate(el => {
                const rect = el.getBoundingClientRect();
                return document.activeElement === el && rect.top >= 0 && rect.bottom <= innerHeight && scrollY > 0;
              }), 'The newly chosen approval is focused and visible before the inbox check');
              if (action.startsWith('Home')) {
                await page.keyboard.press('Home');
                await page.waitForFunction(() => window.scrollY === 0);
                assert.ok(await summary.evaluate(el => document.activeElement === el), 'Home does not blur the newly chosen summary');
              }
              const activationKey = action.includes('Space') ? 'Space' : action.includes('Enter') ? 'Enter' : null;
              if (activationKey) {
                const scrollBefore = await page.evaluate(() => window.scrollY);
                await page.keyboard.press(activationKey);
                assert.equal(await newDetails.getAttribute('open'), null, 'Native activation closes the approval');
                await page.keyboard.press(activationKey);
                assert.notEqual(await newDetails.getAttribute('open'), null, 'Native activation reopens the approval');
                assert.ok(await summary.evaluate(el => document.activeElement === el), 'Native activation keeps focus on the approval');
                if (action === 'Space') assert.equal(await page.evaluate(() => window.scrollY), scrollBefore, 'Space activates the summary instead of scrolling');
              }
              if (action === 'Home then tab return') {
                const cdp = await context.newCDPSession(page);
                await cdp.send('Emulation.setFocusEmulationEnabled', { enabled: false });
                await page.evaluate(() => {
                  const selected = document.activeElement;
                  window.returnedToSummary = false;
                  document.addEventListener('focusin', event => {
                    if (event.isTrusted && event.target === selected) window.returnedToSummary = true;
                  }, { once: true });
                });
                const second = await context.newPage();
                try {
                  await second.bringToFront();
                  await page.waitForFunction(() => !document.hasFocus(), undefined, { polling: 50 });
                  await page.bringToFront();
                  await page.waitForFunction(() => window.returnedToSummary, undefined, { polling: 50 });
                  assert.ok(await summary.evaluate(el => document.activeElement === el && window.scrollY === 0),
                    'Returning to the tab leaves Home navigation intact');
                } finally {
                  await second.close();
                  await cdp.detach();
                }
              }
              if (action === 'Home then refocus') {
                await page.keyboard.press('Tab');
                await page.keyboard.press('Shift+Tab');
                assert.ok(await summary.evaluate(el => document.activeElement === el), 'Keyboard navigation selects the summary again');
              }
              assert.ok(!requests.slice(beforeSelection).includes(inboxPath), 'Selection and navigation precede the inbox check');
              responses[pendingPath] = originalPending;
              releasePending(originalPending);
            });
          } finally {
            responses[pendingPath] = originalPending;
            releasePending(originalPending);
          }
          await prior.getByText(labels.denied, { exact: true }).waitFor();
          await next.getByText(labels.approved, { exact: true }).waitFor();
          await ready.waitFor();
          await rendered();
          assert.equal(await queue.locator('details[open]').count(), 2);
          if (action === 'Home' || action === 'Home then tab return') {
            assert.ok(await page.evaluate(() => document.activeElement === document.body && window.scrollY === 0),
              `${action} after a different choice during ${pendingPath} keeps the top and does not refocus the summary`);
          } else {
            assert.ok(await summary.evaluate((el, action) => {
              const rect = el.getBoundingClientRect();
              return document.activeElement === el && (action.startsWith('Home') || (rect.top >= 0 && rect.bottom <= innerHeight));
            }, action), `A different choice during ${pendingPath} (${action}) keeps its exact summary focused`);
          }
        }
      }
    }

    // The app has since recorded a confirmation. Re-enter through the sent
    // queue on a fresh page with the matching service filtered out.
    responses[inboxPath] = { ...responses[inboxPath], sent: [denial, { ...replacement, confirmation: 'confirmed' }] };
    await page.reload();
    const searchBox = page.getByRole('searchbox', { name: languages[locale][0], exact: true });
    await searchBox.fill('Field Notes');
    await selectService.waitFor({ state: 'hidden' });
    await activate(page, summary, mobile);
    const service = { en: 'View service', es: 'Ver servicio', ru: 'К сервису' }[locale];
    assert.equal(await newDetails.getByRole('button', { name: labels.continue, exact: true }).count(), 0);
    const openService = newDetails.getByRole('button', { name: service, exact: true });
    assert.equal(await newDetails.getByText(labels.attempted, { exact: true }).count(), 0);
    assert.ok(await openService.evaluate(el => el.getBoundingClientRect().bottom <=
      el.closest('details').querySelector('dl').getBoundingClientRect().top), 'Service shortcut precedes the request facts');
    const before = requests.length;
    await activate(page, openService, mobile);
    const view = next.getByRole('button', { name: labels.view, exact: true });
    await view.waitFor({ state: 'visible' });
    assert.ok(await view.evaluate(el => {
      const rect = el.getBoundingClientRect();
      return document.activeElement === el && rect.top >= 0 && rect.bottom <= innerHeight
        && el.contains(document.elementFromPoint(rect.left + rect.width / 2, rect.top + rect.height / 2));
    }), 'The exact confirmed request has a focused, unobscured return action');
    const inspector = page.getByRole('region', { name: labels.details, exact: true });
    assert.ok(await next.getByText(labels.confirmed, { exact: true }).isVisible());
    assert.equal(await next.getByText(labels.attempted, { exact: true }).count(), 0);
    assert.ok(await next.getByText(labels.check, { exact: true }).isVisible());
    assert.equal(await inspector.getByText(labels.returnToApp, { exact: true }).count(), 0);
    assert.ok(await inspector.getByText(labels.listingStatus, { exact: true }).isVisible());
    assert.ok(await inspector.getByText(labels.listingDescription, { exact: true }).isVisible());
    const publicationLabel = inspector.getByText(labels.listingApprovedAt, { exact: true });
    assert.ok(await publicationLabel.isVisible());
    const publicationTime = publicationLabel.locator('xpath=following-sibling::*[1][self::dd]/time');
    assert.ok(await publicationTime.isVisible());
    assert.equal(await publicationTime.getAttribute('datetime'), listing.approvedAt);
    assert.equal(await inspector.getByText(labels.firstStep, { exact: true }).count(), 0);
    assert.equal(await inspector.getByText(labels.afterDenial).count(), 0);
    for (const name of [labels.resume, labels.requestGuide, labels.reapply]) {
      assert.equal(await inspector.getByRole('button', { name, exact: true }).count(), 0);
    }
    for (const path of ['/api/auth/me', '/api/catalog', listingPath, inboxPath]) {
      assert.ok(requests.slice(before).includes(path), `Missing fresh read of ${path}`);
    }
    if (process.argv[3]) await next.screenshot({ path: join(process.argv[3], `confirmed-service-${locale}-${width}.png`) });
    await activate(page, view, mobile);
    await newDetails.locator('dl').waitFor({ state: 'visible' });
    assert.ok(await summary.evaluate(el => document.activeElement === el), 'Focus returned to the confirmed request');
    assert.equal(await queue.locator('details[open]').count(), 1);
    await checkRequestFacts(page, newDetails, replacement, locale, labels, 'Returned confirmed request');
    if (mobile) {
      const results = { en: 'Back to results', ru: 'Вернуться к результатам', es: 'Volver a los resultados' }[locale];
      await activate(page, page.getByRole('button', { name: results, exact: true }), true);
    }
    assert.equal(await searchBox.inputValue(), '');
    await selectService.waitFor({ state: 'visible' });

    // Only the evidence changes. A fresh read for the same approval should
    // update both views without changing the selected request.
    responses[inboxPath] = { ...responses[inboxPath], sent: [denial,
      { ...replacement, confirmation: 'confirmed', connectionAttemptRecorded: true }] };
    await activate(page, openService, mobile);
    await view.waitFor({ state: 'visible' });
    assert.equal(await listingRequests.getByRole('listitem').count(), 1);
    assert.ok(await next.getByText(labels.confirmed, { exact: true }).isVisible());
    await checkReadableText(next.getByText(labels.attempted, { exact: true }), labels.attempted, 'Attempt in service history');
    await checkReadableText(newDetails.getByText(labels.attempted, { exact: true }), labels.attempted, 'Attempt in sent requests');
    assert.ok(await next.getByText(labels.check, { exact: true }).isVisible());
    assert.ok(await view.evaluate(el => document.activeElement === el), 'The attempt keeps focus on the same request');

    // Model another tab withdrawing the previously confirmed request. Refresh
    // the actual queue without reloading this document or leaving the shortcut.
    await page.evaluate(() => {
      window.clipboardWrites = [];
      Object.defineProperty(navigator, 'clipboard', { configurable: true, value: {
        writeText: async text => { window.clipboardWrites.push(text); },
      } });
    });
    const withdrawn = { ...replacement, status: 'withdrawn', confirmation: null,
      version: '55000000-1111-4111-a111-333333333333' };
    responses[inboxPath] = { ...responses[inboxPath], sent: [denial, withdrawn] };
    const beforeRefresh = requests.length;
    await activate(page, queue.getByRole('button', { name: labels.refresh, exact: true }), mobile);
    await summary.getByText(labels.withdrawn, { exact: true }).waitFor({ state: 'visible' });
    assert.ok(requests.slice(beforeRefresh).includes(inboxPath), 'The queue obtained the changed status through a fresh read');

    const changed = listingRequests.getByRole('alert').filter({ hasText: labels.changed });
    const reviewRequests = listingRequests.getByRole('button', { name: labels.reviewRequests, exact: true });
    await changed.waitFor({ state: 'visible' });
    assert.equal(await page.getByText(labels.attempted, { exact: true }).count(), 0);
    await checkReadableText(changed, labels.changed, 'Changed request status');
    await reviewRequests.waitFor({ state: 'visible' });
    assert.equal(await listingRequests.getByRole('listitem').count(), 0, 'The shortcut does not retarget to another request');
    assert.equal(await listingRequests.getByRole('button').count(), 1, 'Reviewing the history requires explicit action');
    assert.equal(await listingRequests.getByText(labels.afterDenial).count(), 0);
    for (const label of [labels.confirmed, labels.check, labels.returnToApp, labels.firstStep]) {
      assert.equal(await inspector.getByText(label, { exact: true }).count(), 0);
    }
    for (const name of [labels.resume, labels.requestGuide, labels.reapply, labels.copyAddress]) {
      assert.equal(await inspector.getByRole('button', { name, exact: true }).count(), 0);
    }
    assert.equal(await page.evaluate(() => sessionStorage.getItem('korat:catalog-return')), null);
    if (process.argv[3]) await listingRequests.screenshot({ path: join(process.argv[3], `withdrawn-shortcut-${locale}-${width}.png`) });

    await activate(page, reviewRequests, mobile);
    const listingHeading = listingRequests.getByRole('heading', { name: labels.listing, exact: true });
    await page.waitForFunction(id => document.activeElement?.id === id, await listingHeading.getAttribute('id'));
    await checkReadableText(listingHeading, labels.listing, 'Focused listing heading');
    assert.ok(await listingHeading.evaluate(el => {
      const rect = el.getBoundingClientRect();
      return document.activeElement === el && rect.top >= 0 && rect.bottom <= innerHeight
        && rect.left >= 0 && rect.right <= innerWidth;
    }), 'Focus and viewport move to the listing heading');
    await prior.getByText(labels.denied, { exact: true }).waitFor({ state: 'visible' });
    await next.getByText(labels.withdrawn, { exact: true }).waitFor({ state: 'visible' });
    assert.equal(await listingRequests.getByRole('listitem').count(), 2);
    assert.equal(await changed.count(), 0);
    assert.equal(await reviewRequests.count(), 0);
    assert.ok(await listingRequests.getByText(labels.afterDenial).isVisible());
    for (const [item, request] of [[prior, denial], [next, withdrawn]]) {
      const compact = `${request.id.slice(0, 8)}…${request.id.slice(-8)}`;
      await checkReadableText(item.locator(`code[title="${request.id}"]`), compact, 'Historical request reference');
      await checkDeadline(page, item.locator('time'), request, locale, 'Returned history');
    }
    for (const name of [labels.resume, labels.requestGuide, labels.reapply, labels.copyAddress]) {
      assert.equal(await inspector.getByRole('button', { name, exact: true }).count(), 0);
    }
    for (const label of [labels.confirmed, labels.check, labels.returnToApp, labels.firstStep]) {
      assert.equal(await inspector.getByText(label, { exact: true }).count(), 0);
    }
    assert.deepEqual(await page.evaluate(() => window.clipboardWrites), [], 'No clipboard write or document reload');
    assert.equal(await page.getByRole('dialog').count(), 0);
    assert.equal(await page.getByRole('alertdialog').count(), 0);
    if (process.argv[3]) await listingRequests.screenshot({ path: join(process.argv[3], `withdrawn-history-${locale}-${width}.png`) });
    assert.equal(await page.evaluate(() => sessionStorage.getItem('korat:catalog-return')), null);
    assert.equal(page.url(), expectedUrl);
    assert.deepEqual(failures, []);
  } finally { await context.close(); }
}

const fieldLabels = {
  en: ['Input fields', 'Output fields', 'Now required', 'Added · Required', 'Removed · Previously optional', 'Definition changed'],
  ru: ['Входные поля', 'Поля ответа', 'Стало обязательным', 'Добавлено · Обязательное', 'Удалено · Было необязательным', 'Определение изменилось'],
  es: ['Campos de entrada', 'Campos de salida', 'Ahora obligatorio', 'Añadido · Obligatorio', 'Eliminado · Antes opcional', 'Definición modificada'],
};

function fieldRows(previous, current) {
  const inputFields = { items: [
    { name: 'account', previousRequired: false, currentRequired: true, definitionChanged: false },
    { name: 'costCenter', previousRequired: null, currentRequired: true, definitionChanged: false },
    { name: 'invoiceReconciliationReferenceId', previousRequired: null, currentRequired: false, definitionChanged: false },
  ], omittedCount: 2, otherChanges: true };
  const outputFields = { items: [
    { name: 'receiptUrl', previousRequired: false, currentRequired: null, definitionChanged: false },
    { name: 'status', previousRequired: false, currentRequired: false, definitionChanged: true },
  ], omittedCount: 0, otherChanges: false };
  return [
    { name: 'invoice', status: 'changed', changes: ['inputSchema', 'outputSchema'], previous, current, inputFields, outputFields },
    { name: 'lookup', status: 'changed', changes: ['outputSchema'], previous, current, outputFields: { unavailable: true } },
  ];
}

async function checkFieldDetails(page, section, locale, width, scale) {
  const view = section.locator('[data-employee-action-view="fieldChanges"]');
  const rows = view.locator('[data-employee-action-row]');
  await rows.first().waitFor();
  assert.equal(await rows.count(), 2);
  const input = rows.first().locator('[data-employee-action-fields="input"]');
  const output = rows.first().locator('[data-employee-action-fields="output"]');
  const [inputs, outputs, required, added, removed, changed] = fieldLabels[locale];
  for (const [panel, title] of [[input, inputs], [output, outputs]]) {
    const summary = panel.locator('summary');
    await checkReadableText(summary, title, 'Field group');
    await activate(page, summary, false);
    assert.ok(await summary.evaluate(el => el.parentElement.open && el === document.activeElement));
  }
  assert.equal(await page.locator('html').getAttribute('lang'), locale);
  await page.evaluate(async () => { await document.fonts.ready; });
  for (const [group, index, name, label] of [
    [input, 0, 'account', required], [input, 1, 'costCenter', added],
    [output, 0, 'receiptUrl', removed], [output, 1, 'status', changed],
  ]) {
    const item = group.locator('[data-employee-action-field-item]').nth(index);
    await checkReadableText(item.locator('bdi'), name, 'Declared field name');
    await checkReadableText(item.locator('span'), label, 'Field change');
  }
  await checkReadableText(input.locator('bdi').last(), 'invoiceReconciliationReferenceId', 'Maximum field length');
  assert.match(await input.locator('[data-employee-action-fields-omitted]').innerText(), /\b2\b/);
  assert.ok(await input.locator('[data-employee-action-fields-other]').isVisible());
  assert.equal(await output.locator('[data-employee-action-fields-other]').count(), 0);
  if (process.argv[3]) await rows.first().screenshot({ path: join(process.argv[3], `fields-${locale}-${width}-${scale}.png`) });
  const second = rows.last().locator('[data-employee-action-fields]');
  await activate(page, second.locator('summary'), width < 600);
  assert.ok(await second.locator('[data-employee-action-fields-unavailable]').isVisible());
  assert.equal(await second.locator('bdi').count(), 0);
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1),
    'Field changes must not cause horizontal scrolling');
}

// Exercise the unfiltered owner review through its normal page and both saved
// versions. All three hint values are present alongside a long service title.
async function exerciseActionMetadata(browser, width, scale, separateTitles, fieldLocale) {
  const context = await browser.newContext({ locale: fieldLocale ?? 'es', viewport: { width, height: 844 },
    isMobile: width < 600, hasTouch: width < 600, reducedMotion: 'reduce', serviceWorkers: 'block' });
  const failures = [], requests = [];
  try {
    const now = Date.now();
    const grant = {
      activationId: '11000000-1111-4111-a111-111111111111', grantId: 'a'.repeat(32),
      employeeId: replacement.employeeId, employeeName: 'Employee example', clientId: replacement.clientId,
      clientName: replacement.clientName, serviceName: 'Release notes', serverId: 'release-notes',
      organizationId: 'example-organization', organizationName: 'Release Engineering', spaceId: 'example-space',
      spaceName: 'Operación Mistral', publicationId: listing.id, executionBinding: 'example-binding',
      mode: 'anonymousHttp', issuedAt: new Date(now - 120000).toISOString(), expiresAt: new Date(now + 600000).toISOString(),
    };
    const check = { accountId, checkedAt: new Date(now).toISOString(), recheckAt: new Date(now + 300000).toISOString() };
    const detail = { ...check, grant, actionList: { status: 'verified', lastCompletedAt: check.checkedAt } };
    const previous = { title: 'T'.repeat(150), readOnlyHint: true, destructiveHint: false, idempotentHint: null, openWorldHint: null };
    const current = { ...previous, title: 'U'.repeat(150), readOnlyHint: false, destructiveHint: true };
    if (separateTitles) {
      previous.annotationTitle = 'A'.repeat(160);
      current.annotationTitle = 'B'.repeat(160);
    }
    const path = '/api/organization-sharing/employee-grants';
    const listUrl = `${path}?accountId=${accountId}`;
    const detailUrl = `${path}/${grant.activationId}?accountId=${accountId}&grantId=${grant.grantId}`;
    const actionsUrl = `${path}/${grant.activationId}/actions?accountId=${accountId}&grantId=${grant.grantId}`;
    const views = [], fieldRequests = [];
    context.on('request', request => {
      if (request.url() === origin + actionsUrl) views.push(request.headers()['x-korat-action-view']);
      if (request.headers()['x-korat-action-fields'] !== undefined)
        fieldRequests.push([request.url(), request.headers()['x-korat-action-fields']]);
    });
    const rows = fieldLocale ? fieldRows(previous, current)
      : [{ name: 'read-release-notes', status: 'changed', changes: ['titles', 'annotations'], previous, current }];
    await mockRequests(context, {
      ...fixture, '/api/auth/me': { ...fixture['/api/auth/me'], employeeGrantReviewEnabled: true },
      [listUrl]: { ...check, grants: [grant], next: null }, [detailUrl]: detail,
      [actionsUrl]: { ...detail, comparison: { offset: 0, totalCount: rows.length, hasBaseline: true, next: null,
        ...(separateTitles ? { projection: fieldLocale ? 'fieldChanges' : 'separateTitles', callScope: 'service', hintPolicy: 'asReported' } : {}),
        rows } },
    }, origin, requests, failures);
    const page = await context.newPage();
    const grantsUrl = `${origin}/app/grants`;
    observePage(page, grantsUrl, failures);
    await page.goto(grantsUrl);
    const initialSize = await page.evaluate(scale => {
      const initialSize = parseFloat(getComputedStyle(document.documentElement).fontSize);
      document.documentElement.style.fontSize = `${scale}%`;
      return initialSize;
    }, scale);
    const section = page.locator('[data-employee-grants]');
    await activate(page, section.locator('[data-employee-grant-open]'), width < 600);
    await activate(page, section.locator('[data-employee-action-open]'), width < 600);
    await page.waitForFunction(({ initialSize, scale }) => {
      const size = parseFloat(getComputedStyle(document.documentElement).fontSize);
      return document.fonts.status === 'loaded' && Math.abs(size / initialSize * 100 - scale) < 0.1;
    }, { initialSize, scale });
    if (fieldLocale) {
      await checkFieldDetails(page, section, fieldLocale, width, scale);
      assert.deepEqual(views, ['2']);
      assert.deepEqual(fieldRequests, [[origin + actionsUrl, '1']]);
      assert.deepEqual(failures, []);
      return;
    }
    const row = section.locator('[data-action-status="changed"]');
    const summary = row.locator('summary');
    await activate(page, summary, false);
    assert.equal(await page.locator('html').getAttribute('lang'), 'es');
    assert.ok(await summary.evaluate(element => element.parentElement.open && document.activeElement === element));
    await page.evaluate(async () => { await document.fonts.ready; });
    // An older server can ignore the opt-in. The UI must use the actual response shape.
    assert.deepEqual(views, ['2']);
    assert.deepEqual(fieldRequests, [[origin + actionsUrl, '1']]);
    await section.getByText('El permiso abarca todo el servicio. No hay decisiones registradas por acción. El servicio aporta las descripciones. Esta vista no confirma las llamadas.', { exact: true }).waitFor();
    const searchLabel = separateTitles ? 'Buscar por nombre o cualquiera de los títulos de la acción' : 'Buscar por nombre o título de la acción';
    assert.ok(await section.getByRole('textbox', { name: searchLabel, exact: true }).isVisible());
    await checkReadableText(section.getByRole('button', { name: 'Borrar búsqueda', exact: true }), 'Borrar búsqueda', 'Clear action search');
    await checkReadableText(section.locator('summary').filter({ hasText: 'Identificadores' }), 'Identificadores', 'Grant identifiers');
    const policy = 'El catálogo conserva los valores «Sí» y «No» del servicio. Omite los indicadores ausentes o no válidos.';
    const policyText = section.getByText(policy, { exact: true });
    if (separateTitles) await checkReadableText(policyText, policy, 'Catalog policy');
    else assert.equal(await policyText.count(), 0);
    const titleLabels = separateTitles ? ['Título (title)', 'Título de anotación (annotations.title)'] : ['Etiqueta visible'];
    const labels = [...titleLabels, 'Solo lectura', 'Puede sobrescribir o borrar datos', 'Sin efectos adicionales con los mismos datos', 'Recursos externos'];
    for (const [heading, version, values] of [
      ['Versión guardada anterior', previous, ['Sí', 'No', 'Desconocido', 'Desconocido']],
      ['Lista actual', current, ['No', 'Sí', 'Desconocido', 'Desconocido']],
    ]) {
      const source = row.getByRole('heading', { name: heading, exact: true }).locator('..');
      const terms = source.locator('dt');
      assert.deepEqual(await terms.allTextContents(), labels);
      const fields = source.locator('dd');
      assert.equal(await fields.count(), labels.length);
      const titles = separateTitles ? [version.title, version.annotationTitle] : [version.title];
      for (const [index, value] of [...titles, ...values].entries()) {
        const field = fields.nth(index);
        await checkReadableText(terms.nth(index), labels[index], `${heading}: label ${labels[index]}`);
        await checkReadableText(field, value, `${heading}: ${labels[index]}`);
        assert.equal(await field.evaluate(element => element.previousElementSibling?.tagName), 'DT');
        const { lines, fits, belowLabel } = await field.evaluate(element => {
          const range = document.createRange();
          range.selectNodeContents(element);
          const lines = new Set(Array.from(range.getClientRects()).filter(rect => rect.width > 0).map(rect => rect.top)).size;
          // Measure the value with wrapping disabled to tell apart a cramped
          // column and a value genuinely wider than the entire row.
          const measure = element.cloneNode(true);
          Object.assign(measure.style, { position: 'absolute', width: 'max-content', maxWidth: 'none', whiteSpace: 'nowrap', visibility: 'hidden' });
          element.parentElement.append(measure);
          const fits = measure.getBoundingClientRect().width <= element.parentElement.clientWidth + 1;
          measure.remove();
          const belowLabel = element.getBoundingClientRect().top >= element.previousElementSibling.getBoundingClientRect().bottom - 1;
          return { lines, fits, belowLabel };
        });
        if (index < titleLabels.length) assert.ok(lines > 1, `${heading}: long titles must wrap`);
        else if (fits) assert.equal(lines, 1, `${heading}: ${value} should stay on one line`);
        else assert.ok(belowLabel, `${heading}: ${value} needs a full row at this text size`);
      }
    }
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth + 1),
      'The permission page has no horizontal overflow');
    assert.ok(requests.includes(listUrl) && requests.includes(detailUrl) && requests.includes(actionsUrl));
    assert.deepEqual(failures, []);
  } finally { await context.close(); }
}

const browser = await chromium.launch({ channel: 'chrome', args: ['--disable-background-networking', '--host-resolver-rules=MAP * ~NOTFOUND'] });
const failed = [];
try {
  for (const locale of Object.keys(languages)) for (const width of [320, 1280]) {
    for (const enabled of [false, true]) {
      const title = `Catalog entry · ${locale} · ${width}px · work sign-in ${enabled ? 'on' : 'off'}`;
      console.log(title);
      try { await exerciseCatalogEntry(browser, locale, width, enabled); }
      catch (error) { failed.push(`${title}: ${error.message}`); }
    }
  }
  for (const locale of Object.keys(requestLanguages)) {
    const title = `Shared service details · ${locale} · 320px · 200% root font`;
    console.log(title);
    try { await exerciseLargeSharedInspector(browser, locale); }
    catch (error) { failed.push(`${title}: ${error.message}`); }
  }
  for (const locale of Object.keys(fieldLabels)) for (const [width, scale] of [[320, 200], [390, 100], [1280, 100]]) {
    const title = `Action fields · ${locale} · ${width}px · ${scale}% root font`;
    console.log(title);
    try { await exerciseActionMetadata(browser, width, scale, true, locale); }
    catch (error) { failed.push(`${title}: ${error.message}`); }
  }
  for (const view of ['legacy', 'separateTitles']) {
    for (const [width, scale] of [[320, 100], [320, 200], [390, 100], [1280, 100]]) {
      const title = `Action metadata · es · ${width}px · ${scale}% root font · ${view}`;
      console.log(title);
      try { await exerciseActionMetadata(browser, width, scale, view === 'separateTitles'); }
      catch (error) { failed.push(`${title}: ${error.message}`); }
    }
  }
  for (const locale of Object.keys(languages)) for (const [width, scale] of [[320, 100], [320, 125], [320, 200], [390, 200], [1280, 100]]) {
    console.log(`Catalog search · ${locale} · ${width}px · ${scale}% root font`);
    try { await exercise(browser, locale, width, scale); }
    catch (error) { failed.push(`${locale} ${width}px ${scale}%: ${error.message}`); }
  }
  for (const locale of Object.keys(requestLanguages)) for (const width of [320, 1280]) {
    for (const phase of ['first', 'resume']) {
      const title = `Prepared work profile · ${phase} · ${locale} · ${width}px`;
      console.log(title);
      try { await exerciseServiceRequests(browser, locale, width, phase === 'first', true); }
      catch (error) { failed.push(`${title}: ${error.message}`); }
    }
    console.log(`First work profile · ${locale} · ${width}px`);
    try { await exerciseServiceRequests(browser, locale, width, true); }
    catch (error) { failed.push(`First work profile ${locale} ${width}px: ${error.message}`); }
    console.log(`Approved replacement · ${locale} · ${width}px`);
    try { await exerciseServiceRequests(browser, locale, width); }
    catch (error) { failed.push(`Approved replacement ${locale} ${width}px: ${error.message}`); }
    console.log(`Owner revocation · ${locale} · ${width}px`);
    try { await exerciseOwnerRevocation(browser, locale, width); }
    catch (error) { failed.push(`Owner revocation ${locale} ${width}px: ${error.message}`); }
    for (const owner of [false, true]) {
      const title = `Withdrawal check · ${locale} · ${width}px · ${owner ? 'owner' : 'employee'}`;
      console.log(title);
      try { await exerciseWithdrawalCheck(browser, locale, width, owner); }
      catch (error) { failed.push(`${title}: ${error.message}`); }
    }
  }
} finally { await browser.close(); }
assert.deepEqual(failed, []);
