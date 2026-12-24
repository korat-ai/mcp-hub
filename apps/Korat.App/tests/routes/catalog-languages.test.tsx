import { onlineManager, QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryHistory, createRouter, RouterProvider } from '@tanstack/react-router';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { ThemeProvider } from '@/components/layout/ThemeProvider';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';
import { routeTree } from '@/routeTree.gen';
import type { CatalogDto } from '@/types/api';
import { expectAccessReviewTime } from '../expectAccessReviewTime';
import { server } from '../setup';

vi.mock('@/lib/toast', () => ({ toastReceipt: vi.fn() }));

const accountId = 'aa000000-1111-4111-a111-111111111111';
const serviceId = '33110000-1111-4111-a111-111111111111';
const spaceId = 'Space & 04';
const spaceName = 'Órbita 北';
const sharedSpace = 'Équipe 世界';
const serviceName = 'Runbooks / Откат';
const listingPath = `/api/organization-sharing/services/${serviceId}/listing`;
const approvedAt = '2026-05-01T21:47:29Z';
const organizationName = 'Platform Ops';
const endpoint = 'https://localhost/mcp/Space%20%26%2004';
const toml = '[mcp_servers.korat_Space___04]\nurl = "https://localhost/mcp/Space%20%26%2004"';
const json = `{
  "mcpServers": {
    "korat": {
      "type": "http",
      "url": "https://localhost/mcp/Space%20%26%2004"
    }
  }
}`;

function catalog(): CatalogDto {
  return {
    accountId,
    owned: {
      spaceId,
      spaceName,
      services: [
        { id: serviceId, name: serviceName, mode: 'http', action: 'setup' },
        { id: 'runtime-local', name: 'Hora local', mode: 'local', action: 'offline' },
        { id: 'synthetic.extra', name: 'Vendor Data', mode: 'http', action: 'setup' },
        { id: 'synthetic.second', name: 'Rutas', mode: 'http', action: 'setup' },
      ],
    },
    shared: {
      status: 'ready',
      services: [{ id: serviceId, name: serviceName, spaceName: sharedSpace, mode: 'localProfile' }],
    },
  };
}

function renderCatalog(options: { mobile?: boolean; serviceRequests?: () => Response } = {}) {
  vi.stubGlobal('matchMedia', (media: string) => ({
    matches: media === '(min-width: 1024px)' && !options.mobile,
    media, addEventListener: vi.fn(), removeEventListener: vi.fn(),
  }));
  server.use(
    http.get('/api/auth/me', () => HttpResponse.json({
      userId: accountId, displayName: 'Synthetic User', primaryEmail: 'synthetic@example.test',
    })),
    http.get('/api/version', () => HttpResponse.json({ version: 'test' })),
    http.get('/api/organization-sharing/service-requests', options.serviceRequests ?? (() => new HttpResponse(null, { status: 404 }))),
    http.get(listingPath, () => HttpResponse.json({
      accountId, id: serviceId, name: serviceName, spaceName: sharedSpace, organizationName,
      mode: 'localProfile', revision: '33110000-1111-4111-a111-333333333333', approvedAt,
    })),
  );
  const query = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const history = createMemoryHistory({ initialEntries: ['/app/catalog'] });
  const router = createRouter({ routeTree, basepath: '/app', history });
  render(
    <ThemeProvider>
      <QueryClientProvider client={query}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </ThemeProvider>,
  );
  return { user: userEvent.setup(), history, router, query };
}

afterEach(() => {
  act(() => {
    setLanguage('auto');
    onlineManager.setOnline(true);
  });
  vi.unstubAllGlobals();
  vi.clearAllMocks();
});

const cases = [
  {
    locale: 'en',
    heading: 'MCP Catalog',
    search: 'Search services',
    owned: 'Your services',
    shared: 'Shared with you',
    details: 'Service details',
    listingStatus: 'Service listing',
    listingDescription: 'The listing itself does not grant access to tools. Permissions depend on your account and app.',
    organization: 'Organization',
    approval: 'Publication approved at',
    execution: /publisher’s local runtime/,
    setup: 'Space connection instructions',
    dialogName: 'Connect an MCP client to your Space',
    tomlOption: 'Configure with TOML instead',
    otherClients: 'Other MCP clients',
    copyUrl: 'Copy URL',
    copyToml: 'Copy TOML',
    copyJson: 'Copy JSON',
    copied: 'Copied',
    copyFailed: 'Could not copy',
    offline: 'Publisher offline',
    serverDetails: 'View server details',
    noMatches: 'No matching services',
    refresh: 'Refresh catalog',
    unauthorized: 'Sign in again to view your catalog.',
    registrationChanged: 'An app registration changed on your account.',
    registeredAppGuidance: 'To continue, start the connection in a registered app, then choose the service you need.',
  },
  {
    locale: 'ru',
    heading: 'Каталог MCP',
    search: 'Поиск сервисов',
    owned: 'Ваши сервисы',
    shared: 'Поделились с вами',
    details: 'Сведения о сервисе',
    listingStatus: 'Карточка сервиса',
    listingDescription: 'Сама карточка не даёт доступа к инструментам. Права зависят от учётной записи и приложения.',
    organization: 'Организация',
    approval: 'Публикация одобрена',
    execution: /локальной среде публикатора/,
    setup: 'Как подключить Пространство',
    dialogName: 'Подключение MCP-клиента к Пространству',
    tomlOption: 'Настроить через TOML',
    otherClients: 'Другие MCP-клиенты',
    copyUrl: 'Копировать URL',
    copyToml: 'Копировать TOML',
    copyJson: 'Копировать JSON',
    copied: 'Скопировано',
    copyFailed: 'Не удалось скопировать',
    offline: 'Публикатор не в сети',
    serverDetails: 'Открыть сведения о сервере',
    noMatches: 'Сервисы не найдены',
    refresh: 'Обновить каталог',
    unauthorized: 'Войдите снова, чтобы открыть каталог.',
    registrationChanged: 'В вашей учётной записи изменилась регистрация одного из приложений.',
    registeredAppGuidance: 'Чтобы продолжить, начните подключение в зарегистрированном приложении, затем выберите нужный сервис.',
  },
  {
    locale: 'es',
    heading: 'Catálogo MCP',
    search: 'Buscar servicios',
    owned: 'Tus servicios',
    shared: 'Compartidos contigo',
    details: 'Detalles del servicio',
    listingStatus: 'Ficha del servicio',
    listingDescription: 'La ficha por sí sola no da acceso a las herramientas. Los permisos dependen de tu cuenta y de la aplicación.',
    organization: 'Organización',
    approval: 'Aprobación de la publicación',
    execution: /entorno de ejecución local del publicador/,
    setup: 'Instrucciones para conectar el Espacio',
    dialogName: 'Conectar un cliente MCP a tu Espacio',
    tomlOption: 'Configurar mediante TOML',
    otherClients: 'Otros clientes MCP',
    copyUrl: 'Copiar URL',
    copyToml: 'Copiar TOML',
    copyJson: 'Copiar JSON',
    copied: 'Copiado',
    copyFailed: 'No se pudo copiar',
    offline: 'Publicador sin conexión',
    serverDetails: 'Ver detalles del servidor',
    noMatches: 'No hay servicios que coincidan',
    refresh: 'Actualizar catálogo',
    unauthorized: 'Vuelve a iniciar sesión para ver tu catálogo.',
    registrationChanged: 'Cambió el registro de una aplicación en tu cuenta.',
    registeredAppGuidance: 'Para continuar, inicia la conexión en una aplicación registrada y elige el servicio que necesitas.',
  },
] as const;

describe('Catalog in English, Russian and Spanish', () => {
  it.each(cases)('$locale offers the registered app step separately from the account-wide notice', async ({
    locale, heading, shared, details, listingStatus, registrationChanged, registeredAppGuidance,
  }) => {
    setLanguage(locale);
    server.use(http.get('/api/catalog', () => HttpResponse.json(catalog())));
    const { user } = renderCatalog({ serviceRequests: () => HttpResponse.json({
      accountId, sent: [], received: [], registrationChanged: true,
    }) });
    expect(await screen.findByRole('heading', { name: heading })).toBeVisible();
    const results = within(await screen.findByRole('region', { name: shared }));
    await user.click(results.getByRole('button', { name: `${serviceName}, ${sharedSpace}, ${listingStatus}` }));
    const inspector = within(await screen.findByRole('region', { name: details }));
    const notice = await inspector.findByText(registrationChanged);
    expect(notice).toBeVisible();
    expect(notice).toHaveAttribute('role', 'status');
    const guidance = inspector.getByText(registeredAppGuidance);
    expect(guidance).toBeVisible();
    expect(guidance.closest('[role="status"]')).toBeNull();
  });

  it.each(cases)('$locale keeps identical URLs, setup payloads and ownership boundaries', async ({
    locale, heading, search, owned, shared, details, listingStatus, listingDescription, organization, approval, execution, setup, dialogName, tomlOption,
    otherClients, copyUrl, copyToml, copyJson, copied, copyFailed, offline, serverDetails, noMatches, refresh, unauthorized,
  }) => {
    setLanguage(locale);
    let status = 200;
    server.use(http.get('/api/catalog', () => status === 200
      ? HttpResponse.json(catalog())
      : new HttpResponse('private authorization detail', { status })));
    const { user, router } = renderCatalog();
    expect(await screen.findByRole('heading', { name: heading })).toBeVisible();
    const ownedServices = within(await screen.findByRole('region', { name: owned }));
    const sharedServices = within(screen.getByRole('region', { name: shared }));

    await user.click(sharedServices.getByRole('button', { name: `${serviceName}, ${sharedSpace}, ${listingStatus}` }));
    const inspector = () => within(screen.getByRole('region', { name: details }));
    expect(await inspector().findByRole('heading', { name: serviceName })).toBeVisible();
    expect(inspector().getByText(listingStatus)).toBeVisible();
    expect(inspector().getByText(listingDescription)).toBeVisible();
    expect(inspector().getByText(sharedSpace)).toBeVisible();
    expect(inspector().getByText(organization)).toBeVisible();
    expect(inspector().getByText(organizationName)).toBeVisible();
    expect(inspector().getByText(approval)).toBeVisible();
    const published = inspector().getByText(approval).nextElementSibling?.querySelector('time');
    expectAccessReviewTime(published, approvedAt, locale);
    expect(inspector().getByText(execution)).toBeVisible();
    expect(inspector().queryByRole('button', { name: setup })).toBeNull();
    expect(inspector().queryByRole('link')).toBeNull();
    expect(screen.queryByText(endpoint)).toBeNull();

    await user.click(ownedServices.getByRole('button', { name: /Runbooks/ }));
    expect(inspector().getByText(spaceName)).toBeVisible();
    await user.click(inspector().getByRole('button', { name: setup }));
    const dialog = within(await screen.findByRole('dialog', { name: dialogName }));
    expect(dialog.getByText(endpoint)).toBeVisible();
    expect(dialog.getByText(new RegExp(spaceName))).toBeVisible();
    await user.click(dialog.getByRole('button', { name: copyUrl }));
    expect(await navigator.clipboard.readText()).toBe(endpoint);
    expect(toastReceipt).toHaveBeenCalledWith('good', copied, 'URL');
    await user.click(dialog.getByText(tomlOption));
    await user.click(dialog.getByRole('button', { name: copyToml }));
    expect(await navigator.clipboard.readText()).toBe(toml);
    await user.click(dialog.getByRole('button', { name: otherClients }));
    await user.click(dialog.getByRole('button', { name: copyJson }));
    expect(await navigator.clipboard.readText()).toBe(json);

    const write = vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValueOnce(new Error('private clipboard detail'));
    await user.click(dialog.getByRole('button', { name: copyJson }));
    await waitFor(() => expect(toastReceipt).toHaveBeenCalledWith('bad', copyFailed, 'JSON'));
    write.mockRestore();
    await user.keyboard('{Escape}');

    await user.click(ownedServices.getByRole('button', { name: `Hora local, ${spaceName}, ${offline}` }));
    expect(inspector().getByRole('link', { name: serverDetails })).toHaveAttribute('href', '/app/servers/runtime-local');
    expect(inspector().queryByRole('button', { name: setup })).toBeNull();
    const searchField = screen.getByRole('searchbox', { name: search });
    if (locale === 'es') {
      await user.type(searchField, 'O\u0301RBITA');
      expect(screen.getByText('4 servicios encontrados')).toBeVisible();
      expect(screen.queryByRole('region', { name: shared })).toBeNull();
      await user.clear(searchField);
    }
    await user.type(searchField, 'no-match');
    expect(screen.getByText(noMatches)).toBeVisible();
    expect(router.history.location.href).toBe('/app/catalog');

    status = 403;
    await user.click(screen.getByRole('button', { name: refresh }));
    expect(await screen.findByText(unauthorized)).toBeVisible();
    expect(screen.queryByText('private authorization detail')).toBeNull();
  });

  it('keeps a mobile search and selection when the locale changes and clears a withdrawn selection', async () => {
    setLanguage('en');
    const data = catalog();
    server.use(http.get('/api/catalog', () => HttpResponse.json(data)));
    const { user, history } = renderCatalog({ mobile: true });
    const search = await screen.findByRole('searchbox', { name: 'Search services' });
    await user.type(search, 'ОТКАТ');
    expect(screen.getByText('2 services found')).toBeVisible();
    const row = within(screen.getByRole('region', { name: 'Shared with you' })).getByRole('button', { name: /Runbooks/ });
    await user.click(row);
    expect(await within(screen.getByRole('region', { name: 'Service details' })).findByText(sharedSpace)).toBeVisible();

    act(() => setLanguage('ru'));
    const inspector = screen.getByRole('region', { name: 'Сведения о сервисе' });
    const details = within(inspector);
    expect(details.getByText(sharedSpace)).toBeVisible();
    expect(details.getByText('Карточка сервиса')).toBeVisible();
    expectAccessReviewTime(inspector.querySelector('time'), approvedAt, 'ru');
    await user.click(details.getByRole('button', { name: 'Вернуться к результатам' }));
    expect(screen.getByRole('searchbox', { name: 'Поиск сервисов' })).toHaveValue('ОТКАТ');
    expect(screen.getByText('Найдено 2 сервиса')).toBeVisible();
    expect(history.location.href).toBe('/app/catalog');

    data.shared.services = [];
    await user.click(screen.getByRole('button', { name: 'Обновить каталог' }));
    expect(await screen.findByText('Найден 1 сервис')).toBeVisible();
    expect(screen.queryByRole('button', { name: 'Как подключить Пространство' })).toBeNull();
    expect(screen.queryByRole('region', { name: 'Сведения о сервисе' })).toBeNull();

    await user.click(screen.getByRole('button', { name: 'Очистить поиск' }));
    data.shared.services = catalog().shared.services;
    await user.click(screen.getByRole('button', { name: 'Обновить каталог' }));
    expect(await screen.findByText('5 сервисов')).toBeVisible();
  });

  it.each(['account', 'catalog'] as const)('hides verified results and owner actions while the %s refresh is paused', async (source) => {
    setLanguage('es');
    server.use(http.get('/api/catalog', () => HttpResponse.json(catalog())));
    const { user, query } = renderCatalog();
    expect(await screen.findByRole('button', { name: 'Instrucciones para conectar el Espacio' })).toBeVisible();

    act(() => onlineManager.setOnline(false));
    if (source === 'account') {
      act(() => { void query.refetchQueries({ queryKey: queryKeys.auth.me() }); });
    } else {
      await user.click(screen.getByRole('button', { name: 'Actualizar catálogo' }));
    }
    expect(await screen.findByText('No tienes conexión. Vuelve a conectarte y actualiza el catálogo.')).toBeVisible();
    expect(screen.getByRole('button', { name: 'Actualizar catálogo' })).toBeEnabled();
    expect(screen.queryByText(serviceName)).toBeNull();
    expect(screen.queryByRole('region', { name: 'Detalles del servicio' })).toBeNull();
    act(() => onlineManager.setOnline(true));

    expect(await screen.findByRole('button', { name: 'Instrucciones para conectar el Espacio' })).toBeVisible();
  });
});
