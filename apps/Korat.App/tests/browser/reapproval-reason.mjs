// npm run build && node tests/browser/reapproval-reason.mjs [optional screenshot directory]
// Use the published console, a synthetic owner and intercepted requests only.
import assert from 'node:assert/strict';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';

const dist = fileURLToPath(new URL('../../../Korat.Cloud/wwwroot/app/', import.meta.url));
const origin = 'http://127.0.0.1';
const missing = {"en": "Request not found", "ru": "Заявка не найдена", "es": "Solicitud no encontrada"};
const copy = {
  ru: ['Рассмотреть заявку', 'Разрешить доступ', 'Показать текущую версию', /обновления Hub/],
  en: ['Review request', 'Allow access', 'Show the current version', /Hub update/],
  es: ['Revisar solicitud', 'Permitir acceso', 'Mostrar la versión actual', /actualización de Hub/],
};

async function exercise(browser, locale, width) {
  const mobile = width < 600;
  const page = await browser.newPage({
    locale, viewport: { width, height: mobile ? 700 : 900 }, hasTouch: mobile,
    isMobile: mobile, reducedMotion: 'reduce', serviceWorkers: 'block',
  });
  page.setDefaultTimeout(6000);
  const [reviewLabel, allowLabel, refreshLabel, explanation] = copy[locale];
  const errors = [];
  const decisions = [];
  let resolved = false;
  let otherOwner = false;
  const request = {
    id: { value: 'request-1' }, consumerId: { value: 'sample-agent' }, consumerDisplayName: 'Alma',
    mcpServerId: { value: 'sample-server' }, mcpServerDisplayName: 'Runbooks', publisherNodeName: 'Studio',
    status: 'Pending', requestedAt: new Date().toISOString(), hasDefinitionChange: false,
    reapprovalReason: 'older_hub_approval',
  };
  const first = 'a'.repeat(32);
  const second = 'b'.repeat(32);
  const detailPath = '/api/access-requests/request-1';
  page.on('pageerror', error => errors.push(error.message));
  await page.route('**/*', async route => {
    const url = new URL(route.request().url());
    const path = url.pathname;
    if (url.origin === origin && route.request().method() === 'GET') {
      const definition = { digest: decisions.length ? second : first, transport: 'Stdio', remoteUrl: null };
      const fixture = {
        '/api/auth/me': { userId: 'aa000000-1111-4111-a111-111111111111', displayName: 'Anna',
          primaryEmail: 'owner@example.test', providers: [], pendingEmailChange: null },
        '/api/space': { id: { value: 'sample' }, displayName: 'Studio', nodes: [], mcpServers: [],
          pendingAccessRequests: resolved ? [] : [request], serverTime: new Date().toISOString(), presenceStaleSeconds: 90 },
        '/api/access-requests': resolved ? [] : [{ ...request, definition }],
        [detailPath]: { id: request.id.value, agentClientId: request.consumerId.value,
          agentNodeId: 'agent', agentNodeName: request.consumerDisplayName,
          mcpServerId: request.mcpServerId.value, mcpServerName: request.mcpServerDisplayName,
          publisherNodeId: 'studio', publisherNodeName: request.publisherNodeName,
          requestedAt: request.requestedAt, status: resolved ? 'Approved' : 'Pending',
          reapprovalReason: decisions.length ? null : request.reapprovalReason,
          definition: resolved ? null : definition },
        '/api/sessions': [], '/api/grants': [], '/api/version': { version: 'test', environment: 'Test' },
      };
      if (otherOwner) {
        fixture['/api/auth/me'] = { ...fixture['/api/auth/me'], userId: 'bb000000-2222-4222-b222-222222222222',
          displayName: 'Bob', primaryEmail: 'bob@example.test' };
        fixture['/api/space'] = { ...fixture['/api/space'], id: { value: 'another' },
          displayName: 'Another workspace', pendingAccessRequests: [] };
        fixture['/api/access-requests'] = [];
        if (path === detailPath) return route.fulfill({ status: 404, json: {} });
      }
      if (Object.hasOwn(fixture, path)) return route.fulfill({ json: fixture[path] });
      if (['/app', '/app/', '/app/approve/request-1'].includes(path)) return route.fulfill({ path: join(dist, 'index.html') });
      if (/^\/app\/(favicon\.svg|assets\/[\w.-]+)$/.test(path))
        return route.fulfill({ path: join(dist, path.slice(5)) });
    }
    if (url.origin === origin && route.request().method() === 'POST' && path === detailPath + '/approve') {
      decisions.push(route.request().postDataJSON());
      if (decisions.length === 1) return route.fulfill({ status: 409, json: { code: 'definition_changed' } });
      resolved = true;
      return route.fulfill({ json: { id: 'decision', status: 'Active' } });
    }
    errors.push('Unexpected request ' + path);
    return route.abort();
  });
  const review = page.getByRole('link', { name: reviewLabel, exact: true });
  const approve = page.getByRole('button', { name: allowLabel, exact: true });
  try {
    await page.goto(origin + '/app/');
    await review.waitFor();
    await page.getByText(explanation).waitFor();
    assert.equal(await page.locator('#pending-requests article button').count(), 0);
    assert.equal(await approve.count(), 0);
    assert.equal(await page.locator('html').getAttribute('lang'), locale);
    await review.press('Enter');
    await page.waitForURL(origin + '/app/approve/request-1');
    await approve.waitFor();
    await page.getByText(explanation).waitFor();
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth + 1), true);
    assert.equal(await page.getByText('older_hub_approval').count(), 0);
    if (process.argv[2]) await page.screenshot({ fullPage: true, path: join(process.argv[2], locale + '-' + width + '.png') });
    await page.goBack();
    await review.waitFor();
    await review.click();
    await approve.waitFor();
    // A new sign-in reloads the same URL. A different owner and Space should
    // see a missing request, with no stale explanation or approval action.
    otherOwner = true;
    await page.reload();
    await page.getByText('Another workspace', { exact: true }).first().waitFor();
    await page.getByText(missing[locale], { exact: true }).waitFor();
    assert.equal(await approve.count(), 0);
    assert.equal(await page.getByText(explanation).count(), 0);
    assert.equal(await page.getByText('Alma', { exact: true }).count(), 0);
    otherOwner = false;
    await page.reload();
    await approve.waitFor();
    await page.getByText(explanation).waitFor();
    assert.equal(decisions.length, 0);
    await approve.press('Enter');
    const refresh = page.getByRole('button', { name: refreshLabel, exact: true });
    await refresh.waitFor();
    assert.equal(await approve.isDisabled(), true);
    assert.deepEqual(decisions, [{ definitionDigest: first }]);
    await refresh.click();
    await page.getByText(explanation).waitFor({ state: 'hidden' });
    await approve.click();
    await approve.waitFor({ state: 'hidden' });
    assert.deepEqual(decisions, [{ definitionDigest: first }, { definitionDigest: second }]);
    assert.deepEqual(errors, []);
    console.log('Owner review', locale, width);
  } catch (error) {
    console.error('Check failed', locale, width, errors);
    throw error;
  } finally {
    await page.close();
  }
}

const browser = await chromium.launch({ channel: 'chrome' });
try {
  for (const locale of Object.keys(copy))
    for (const width of [360, 1280]) await exercise(browser, locale, width);
} finally {
  await browser.close();
}
