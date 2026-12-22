// npm run build && npm run test:dialogs [-- /path/to/published/app [screenshot-dir]]
// Requires Chrome. All HTTP responses come from the static build or the fixture.
import assert from 'node:assert/strict';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright-core';

const root = process.argv[2] ?? fileURLToPath(new URL('../../../Korat.Cloud/wwwroot/app/', import.meta.url));
const origin = 'http://127.0.0.1';
const fixture = {
  '/api/auth/me': { userId: 'aa000000-1111-4111-a111-111111111111', displayName: 'Anna',
    primaryEmail: 'owner@example.test', providers: [], pendingEmailChange: null },
  '/api/space': { id: { value: 'sample' }, displayName: 'Studio', nodes: [],
    pendingAccessRequests: [], serverTime: new Date().toISOString(), presenceStaleSeconds: 90,
    mcpServers: [{ id: { value: 'sample-server' }, displayName: 'Field Notes',
      status: 'Published', transport: 'http_cloud', isAsserted: true }] },
  '/api/version': { version: 'preview', environment: 'Test' },
};

async function exercise(browser, locale, width) {
  const mobile = width < 600;
  const page = await browser.newPage({
    locale, viewport: { width, height: width === 320 ? 568 : 844 }, isMobile: mobile,
    hasTouch: mobile, reducedMotion: 'reduce', serviceWorkers: 'block',
  });
  page.setDefaultTimeout(6000);
  const failures = [];
  page.on('pageerror', error => failures.push(error.message));
  await page.route('**/*', async route => {
    const url = new URL(route.request().url());
    const path = url.pathname;
    if (url.origin === origin && route.request().method() === 'GET') {
      if (path in fixture) return route.fulfill({ json: fixture[path] });
      if (path === '/app/servers') return route.fulfill({ path: join(root, 'index.html') });
      if (/^\/app\/(favicon\.svg|assets\/[\w.-]+)$/.test(path))
        return route.fulfill({ path: join(root, path.slice(5)) });
    }
    failures.push(`Unexpected request to ${path}`);
    await route.abort();
  });
  if (width === 320) await page.addInitScript(() => localStorage.setItem('korat:theme', 'dark'));
  await page.goto(origin + '/app/servers');
  await page.getByText('Field Notes', { exact: true }).first().waitFor();
  assert.equal(await page.locator('html').getAttribute('lang'), locale);
  assert.equal(await page.locator('html').evaluate(e => e.classList.contains('dark')), width === 320);
  const dialog = page.getByRole('dialog');
  const close = dialog.locator('[data-slot="dialog-close"]');

  async function check(name) {
    await page.evaluate(async () => {
      await document.fonts.ready;
      await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    });
    const problems = await dialog.evaluate(box => {
      const bounds = box.getBoundingClientRect();
      const button = box.querySelector('[data-slot="dialog-close"]').getBoundingClientRect();
      const title = document.createRange();
      title.selectNodeContents(box.querySelector('[data-slot="dialog-title"]'));
      const errors = [];
      if (bounds.left < 0 || bounds.right > innerWidth || bounds.top < 0 || bounds.bottom > innerHeight)
        errors.push('dialog outside viewport');
      for (const line of title.getClientRects()) {
        if (line.right > button.left && line.top < button.bottom && line.bottom > button.top)
          errors.push('title overlaps close');
      }
      // An overflowing dialog may leave the document's width unchanged.
      for (const element of [box, ...box.querySelectorAll('button, p, li, code, label, select, input')]) {
        if (element.clientWidth && element.scrollWidth > element.clientWidth + 1)
          errors.push(`${element.tagName} ${element.scrollWidth} > ${element.clientWidth}`);
      }
      // A native select reports no overflow even when Chrome clips the selected label.
      const select = box.querySelector('#mcp-http-auth-mode');
      if (select) {
        const natural = select.cloneNode(true);
        natural.removeAttribute('id');
        Object.assign(natural.style, { width: 'max-content', minWidth: '0', maxWidth: 'none',
          position: 'absolute', visibility: 'hidden' });
        select.after(natural);
        if (natural.offsetWidth > select.offsetWidth)
          errors.push(`option group needs ${natural.offsetWidth}px, has ${select.offsetWidth}px`);
        natural.remove();
      }
      return errors;
    });
    for (const problem of problems) failures.push(name + ' ' + problem);
  }

  for (const route of ['how_to_add', 'new']) {
    const path = '/app/servers/' + route;
    const link = page.locator(`a[href="${path}"]`).first();
    if (mobile) await link.tap();
    else await link.click();
    await page.waitForURL(origin + path);
    await dialog.waitFor();
    await check(route);
    if (process.argv[3]) {
      await page.screenshot({ path: join(process.argv[3], `${route}-${locale}-${width}.png`) });
    }
    if (route === 'how_to_add') {
      const buttons = dialog.locator('li button');
      assert.equal(await buttons.count(), 3);
      for (const button of await buttons.all()) await button.click({ trial: true });
    } else {
      await dialog.locator('#mcp-http-auth-mode').selectOption('header');
      await dialog.locator('#mcp-http-header-name').waitFor();
      await check('header fields');
    }
    if (mobile) await close.tap();
    else await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'hidden' });
    await page.waitForURL(origin + '/app/servers');
  }
  await page.close();
  assert.deepEqual(failures, []);
}

const browser = await chromium.launch({ channel: 'chrome' });
try {
  for (const locale of ['ru', 'en', 'es']) {
    for (const width of [390, 320, 1440]) {
      console.log(`Add server · ${locale} · ${width}px`);
      await exercise(browser, locale, width);
    }
  }
} finally {
  await browser.close();
}
