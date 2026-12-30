import { act, screen, waitFor, within } from '@testing-library/react';
import { http, HttpResponse } from 'msw';
import { afterEach, describe, expect, it } from 'vitest';
import { setLanguage } from '@/i18n';
import { queryKeys } from '@/lib/queryKeys';
import type { McpServerStatus } from '@/types/api';
import { httpServer, renderApp, space } from '../render-app';
import { server } from '../setup';

const DETAIL = 'Closing 1 session was not confirmed.';

afterEach(() => act(() => setLanguage('auto')));

/** A hub that disables at once, and answers with the problem while a session is stuck. */
function serve(problem: object = { code: 'teardown_incomplete', detail: DETAIL }) {
  const hub = {
    stuck: false, status: 'Published' as McpServerStatus, disabled: 0, enabled: 0, answers: Promise.resolve(),
  };
  server.use(
    http.get('/api/space', () => HttpResponse.json(space({ mcpServers: [httpServer({ status: hub.status })] }))),
    http.get('/api/grants', () => HttpResponse.json([])),
    http.get('/api/sessions', () => HttpResponse.json([])),
    http.post('/api/mcp-servers/notes/disable', async () => {
      hub.disabled += 1;
      hub.status = 'Disabled';
      await hub.answers;
      return hub.stuck
        ? HttpResponse.json(problem, { status: 503, headers: { 'Content-Type': 'application/problem+json' } })
        : new HttpResponse(null, { status: 204 });
    }),
    http.post('/api/mcp-servers/notes/enable', () => {
      hub.enabled += 1;
      hub.status = 'Published';
      return new HttpResponse(null, { status: 204 });
    }),
  );
  return hub;
}

/** Holds the answer to a click on Disable until the returned function is called. */
function hold(hub: { answers: Promise<void> }) {
  let answer = () => {};
  hub.answers = new Promise((resolve) => { answer = resolve; });
  return () => answer();
}

const TEXTS = [
  ['en', { disable: 'Disable', enable: 'Enable', retry: 'Retry', cancel: 'Cancel',
    title: 'Disable "Synthetic notes"?', closes: /immediately closes every open session/, stays: /your apps need no new approval/,
    employees: /employees .* their connection closes completely.* new review and approval/,
    unfinished: 'The server is disabled, but some sessions may still be open.' }],
  ['ru', { disable: 'Отключить', enable: 'Включить', retry: 'Повторить', cancel: 'Отмена',
    title: 'Отключить сервер «Synthetic notes»?', closes: /все открытые сессии .* сразу закроются/, stays: /вашим приложениям не нужно новое одобрение/,
    employees: /сотрудники, их подключение закроется целиком.* снова проверить и одобрить/,
    unfinished: 'Сервер отключён, но некоторые сессии могли остаться открытыми.' }],
  ['es', { disable: 'Deshabilitar', enable: 'Habilitar', retry: 'Reintentar', cancel: 'Cancelar',
    title: '¿Deshabilitar «Synthetic notes»?', closes: /se cerrarán de inmediato todas las sesiones abiertas/, stays: /tus aplicaciones no necesitarán una nueva aprobación/,
    employees: /empleados .* su conexión se cerrará por completo.* nueva revisión y aprobación/,
    unfinished: 'El servidor está deshabilitado, pero puede que algunas sesiones sigan abiertas.' }],
] as const;

describe.each(TEXTS)('disabling a server (%s)', (locale, t) => {
  it('says before the click what closes and which permissions stay', async () => {
    setLanguage(locale);
    const hub = serve();
    const { user } = renderApp('/app/servers/notes');
    await user.click(await screen.findByRole('button', { name: t.disable }));
    let dialog = await screen.findByRole('dialog', { name: t.title });
    expect(dialog).toHaveTextContent(t.closes);
    expect(dialog).toHaveTextContent(t.stays);
    expect(dialog).toHaveTextContent(t.employees);

    await user.click(within(dialog).getByRole('button', { name: t.cancel }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(hub.disabled).toBe(0);

    await user.click(screen.getByRole('button', { name: t.disable }));
    dialog = await screen.findByRole('dialog', { name: t.title });
    await user.click(within(dialog).getByRole('button', { name: t.disable }));
    expect(await screen.findByRole('button', { name: t.enable })).toBeEnabled();
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(screen.queryByRole('button', { name: t.retry })).toBeNull();
    expect(hub.disabled).toBe(1);
  });

  it('lets the owner finish when sessions may still be open', async () => {
    setLanguage(locale);
    const hub = serve();
    hub.stuck = true;
    const { user } = renderApp('/app/servers/notes');
    await user.click(await screen.findByRole('button', { name: t.disable }));
    const dialog = within(await screen.findByRole('dialog'));
    await user.click(dialog.getByRole('button', { name: t.disable }));

    const problem = await dialog.findByRole('alert');
    expect(problem).toHaveTextContent(t.unfinished);
    expect(problem).toHaveTextContent(DETAIL);

    // The page shows the disabled server meanwhile. Neither that nor Cancel loses the way back.
    expect(await screen.findByRole('button', { name: t.enable, hidden: true })).toBeInTheDocument();
    expect(dialog.getByRole('button', { name: t.retry })).toBeEnabled();
    await user.click(dialog.getByRole('button', { name: t.cancel }));
    await user.click(await screen.findByRole('button', { name: t.retry }));
    const again = within(await screen.findByRole('dialog'));
    expect(again.getByRole('alert')).toHaveTextContent(DETAIL);

    hub.stuck = false;
    await user.click(again.getByRole('button', { name: t.retry }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(screen.getByRole('button', { name: t.enable })).toBeEnabled();
    expect(screen.queryByRole('button', { name: t.retry })).toBeNull();
    expect(hub.disabled).toBe(2);
  });
});

describe('a server that was not disabled completely', () => {
  async function leaveUnfinished(problem?: object, path = '/app/servers/notes') {
    setLanguage('en');
    const hub = serve(problem);
    hub.stuck = true;
    const app = renderApp(path);
    await app.user.click(await screen.findByRole('button', { name: 'Disable' }));
    const dialog = within(await screen.findByRole('dialog'));
    await app.user.click(dialog.getByRole('button', { name: 'Disable' }));
    return { hub, dialog, alert: await dialog.findByRole('alert'), ...app };
  }

  it('is reported as disabled also without an explanation from the hub', async () => {
    const { alert } = await leaveUnfinished({ code: 'teardown_incomplete' });
    expect(alert).toHaveTextContent(/^The server is disabled/);
    expect(screen.queryByText(/disable failed/)).toBeNull();
  });

  it.each([
    ['its page', 'the list', '/app/servers'],
    ['the list', 'its page', '/app/servers/notes'],
  ])('can be finished after going from %s to %s and back', async (_from, _to, path) => {
    const here = path === '/app/servers' ? '/app/servers/notes' : '/app/servers';
    const { hub, dialog, history, user } = await leaveUnfinished(undefined, here);
    await user.click(dialog.getByRole('button', { name: 'Cancel' }));

    for (const next of [path, here, '/app/sessions', path]) {
      act(() => history.push(next));
      if (next === '/app/sessions') await waitFor(() => expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull());
      else expect(await screen.findByRole('button', { name: 'Retry' })).toBeEnabled();
    }
    hub.stuck = false;
    await user.click(screen.getByRole('button', { name: 'Retry' }));
    const again = within(await screen.findByRole('dialog'));
    expect(again.getByRole('alert')).toHaveTextContent(DETAIL);
    await user.click(again.getByRole('button', { name: 'Retry' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    act(() => history.push(here));
    expect(await screen.findByRole('button', { name: 'Enable' })).toBeEnabled();
    expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
    expect(hub).toMatchObject({ disabled: 2, enabled: 0 });
  });

  it.each([['the list', '/app/servers'], ['another page', '/app/sessions']])(
    'can be finished when the owner went to %s before the hub answered', async (_name, path) => {
      setLanguage('en');
      const hub = serve();
      hub.stuck = true;
      const answer = hold(hub);
      const { client, history, user } = renderApp('/app/servers/notes');
      await user.click(await screen.findByRole('button', { name: 'Disable' }));
      const dialog = within(await screen.findByRole('dialog'));
      await user.click(dialog.getByRole('button', { name: 'Disable' }));
      await waitFor(() => expect(hub.disabled).toBe(1));

      act(() => history.push(path));
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
      answer();
      await waitFor(() => expect(client.isMutating()).toBe(0));
      act(() => history.push('/app/servers'));

      expect(await screen.findByRole('button', { name: 'Retry' })).toBeEnabled();
      expect(hub.disabled).toBe(1);
    });

  it('is not offered any more once the server has been enabled elsewhere', async () => {
    const { client, hub, dialog, user } = await leaveUnfinished();
    await user.click(dialog.getByRole('button', { name: 'Cancel' }));
    await screen.findByRole('button', { name: 'Retry' });
    for (const status of ['Published', 'Disabled'] as const) {
      hub.status = status;
      await act(() => client.invalidateQueries({ queryKey: queryKeys.space.all }));
      expect(await screen.findByRole('button', { name: status === 'Disabled' ? 'Enable' : 'Disable' })).toBeEnabled();
      expect(screen.queryByRole('button', { name: 'Retry' })).toBeNull();
    }
  });

  it('starts anew once it has been enabled again', async () => {
    const { hub, dialog, user } = await leaveUnfinished();
    await user.click(dialog.getByRole('button', { name: 'Cancel' }));
    await user.click(await screen.findByRole('button', { name: 'Enable' }));
    await user.click(await screen.findByRole('button', { name: 'Disable' }));
    const next = within(await screen.findByRole('dialog', { name: 'Disable "Synthetic notes"?' }));
    expect(next.queryByRole('alert')).toBeNull();
    expect(next.getByRole('button', { name: 'Disable' })).toBeEnabled();
    expect(hub).toMatchObject({ disabled: 1, enabled: 1 });
  });
});

it('drops the question when the server is disabled elsewhere', async () => {
  setLanguage('en');
  const hub = serve();
  const { client, user } = renderApp('/app/servers/notes');
  await user.click(await screen.findByRole('button', { name: 'Disable' }));
  await screen.findByRole('dialog');
  hub.status = 'Disabled';
  await act(() => client.invalidateQueries({ queryKey: queryKeys.space.all }));
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  expect(screen.getByRole('button', { name: 'Enable' })).toBeEnabled();
  expect(hub.disabled).toBe(0);
});

it('keeps the question and the server when disabling fails', async () => {
  setLanguage('en');
  serve();
  server.use(http.post('/api/mcp-servers/notes/disable', () => new HttpResponse(null, { status: 500 })));
  const { user } = renderApp('/app/servers/notes');
  await user.click(await screen.findByRole('button', { name: 'Disable' }));
  const dialog = within(await screen.findByRole('dialog'));
  await user.click(dialog.getByRole('button', { name: 'Disable' }));
  await waitFor(() => expect(dialog.getByRole('button', { name: 'Disable' })).toBeEnabled());
  expect(dialog.queryByRole('alert')).toBeNull();
  expect(screen.queryByRole('button', { name: 'Enable', hidden: true })).toBeNull();
});
