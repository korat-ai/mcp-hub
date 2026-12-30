import { onlineManager } from '@tanstack/react-query';
import { act, screen, waitFor, within } from '@testing-library/react';
import { delay, http, HttpResponse } from 'msw';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { setLanguage } from '@/i18n';
import { serversMessages } from '@/i18n/servers';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';
import type { McpServerDto } from '@/types/api';
import type { PatchHttpMcpServerRequest } from '@/types/mcpServers';
import { httpServer, renderApp, space } from '../render-app';
import { server } from '../setup';

vi.mock('@/lib/toast', () => ({ toastReceipt: vi.fn() }));

const t = serversMessages.en;
const url = 'https://one.example.test/mcp';
const secret = 'synthetic-new-value';

const started = { authorizeUrl: 'https://provider.example.test/authorize', error: null };
const notStarted = { authorizeUrl: null, error: 'synthetic' };

/** A hub with one server. It saves what it is sent, except for the settings in `ignores`. A sign-in ends as `connect`. */
function openForm(saved: Partial<McpServerDto> = {}, ignores: (keyof PatchHttpMcpServerRequest)[] = [], connect: unknown = null) {
  let current = httpServer({ displayName: 'notes', remoteUrl: url, authMode: 'none', authHeaderName: null, hasSecret: false, secretHint: null, ...saved });
  const sent: PatchHttpMcpServerRequest[] = [];
  server.use(
    http.get('/api/space', () => HttpResponse.json(space({ mcpServers: [current] }))),
    http.get('/api/grants', () => HttpResponse.json([])),
    http.get('/api/sessions', () => HttpResponse.json([])),
    http.patch('/api/mcp-servers/notes', async ({ request }) => {
      const body = await request.json() as PatchHttpMcpServerRequest;
      sent.push(body);
      const known = Object.fromEntries(Object.entries(body).filter(([key]) => !ignores.includes(key as never))) as PatchHttpMcpServerRequest;
      const authMode = known.authMode ?? current.authMode;
      const signsIn = authMode === 'oauth' && (known.authMode ?? known.remoteUrl) !== undefined;
      current = {
        ...current,
        status: signsIn ? 'NeedsReauth' : authMode === 'oauth' ? current.status : 'Published',
        displayName: known.displayName ?? current.displayName,
        remoteUrl: known.remoteUrl ?? current.remoteUrl,
        authMode,
        authHeaderName: known.clearAuthHeaderName ? null : known.authHeaderName ?? current.authHeaderName,
        hasSecret: known.secret === undefined ? current.hasSecret : known.secret !== '',
        secretHint: known.secret === undefined ? current.secretHint : known.secret === '' ? null : '…alue',
      };
      return HttpResponse.json({ ...current, id: 'notes', connect: signsIn || known.clientId ? connect : null });
    }),
  );
  const app = renderApp('/app/servers/notes/edit');
  return { ...app, sent, change: (next: Partial<McpServerDto>) => { current = { ...current, ...next }; } };
}

const nameField = () => screen.findByLabelText(t.name);
const saveButton = () => screen.getByRole('button', { name: t.save });

async function fill(user: ReturnType<typeof openForm>['user'], label: string, text: string) {
  const field = await screen.findByLabelText(label);
  await user.clear(field);
  if (text) await user.type(field, text);
}

/** Records where the page is sent instead of leaving it. */
function catchLeaving() {
  const left = vi.fn();
  const location = window.location;
  vi.spyOn(window, 'location', 'get').mockReturnValue(new Proxy(location, {
    get: (target, key) => {
      const value: unknown = Reflect.get(target, key, target);
      return typeof value === 'function' ? value.bind(target) : value;
    },
    set: (_, key, value) => {
      left(...(key === 'href' ? [value] : [key, value]));
      return true;
    },
  }));
  return left;
}

beforeEach(() => vi.clearAllMocks());
afterEach(() => {
  vi.restoreAllMocks();
  onlineManager.setOnline(true);
  act(() => setLanguage('en'));
});

describe('editing an HTTP server', () => {
  it('is reached from the page of the server and goes back there after saving', async () => {
    const { user, history, sent } = openForm();
    act(() => history.push('/app/servers/notes'));
    await user.click(await screen.findByRole('link', { name: t.edit }));
    await fill(user, t.name, ' other notes ');
    await user.click(saveButton());

    await waitFor(() => expect(history.location.pathname).toBe('/app/servers/notes'));
    expect(sent).toEqual([{ displayName: 'other notes' }]);
    expect(await screen.findByRole('heading', { name: 'other notes' })).toBeInTheDocument();
    expect(toastReceipt).toHaveBeenCalledExactlyOnceWith('good', t.saved, 'other notes');
  });

  it('shows what the hub has saved before the servers are read again', async () => {
    const { user, history } = openForm();
    await fill(user, t.name, 'other notes');
    server.use(http.get('/api/space', async () => { await delay('infinite'); }));
    await user.click(saveButton());
    await waitFor(() => expect(history.location.pathname).toBe('/app/servers/notes'));
    expect(await screen.findByRole('heading', { name: 'other notes' })).toBeInTheDocument();
  });

  it('shows at once that a server without a sign-in works again', async () => {
    const { user, history } = openForm({ authMode: 'oauth', status: 'NeedsReauth' });
    act(() => history.push('/app/servers/notes'));
    expect(await screen.findByRole('button', { name: t.reconnect })).toBeInTheDocument();
    await user.click(screen.getByRole('link', { name: t.edit }));
    await user.selectOptions(await screen.findByLabelText(t.auth), 'none');
    server.use(http.get('/api/space', async () => { await delay('infinite'); }));
    await user.click(saveButton());
    await waitFor(() => expect(history.location.pathname).toBe('/app/servers/notes'));
    expect(await screen.findByRole('button', { name: t.disable })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: t.reconnect })).not.toBeInTheDocument();
  });

  it('is not offered for a server that a runtime publishes', async () => {
    const { history } = openForm({ transport: 'Stdio', remoteUrl: null, authMode: null });
    expect(await screen.findByText(t.editOnlyHttp)).toBeInTheDocument();
    act(() => history.push('/app/servers/notes'));
    expect(await screen.findByRole('heading', { name: 'notes' })).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: t.edit })).not.toBeInTheDocument();
  });

  it.each<[string, Partial<McpServerDto>, (user: ReturnType<typeof openForm>['user']) => Promise<void>, PatchHttpMcpServerRequest, string[]]>([
    ['the name', {}, (user) => fill(user, t.name, 'other'),
      { displayName: 'other' }, [t.effectKeep, t.effectToolNames, t.effectEmployees]],
    ['the key', { authMode: 'bearer', hasSecret: true, secretHint: '…1234' }, async (user) => {
      await user.click(await screen.findByLabelText(t.secretReplace));
      await fill(user, t.bearerValue, secret);
    }, { secret }, [t.effectKeep, t.effectEmployees]],
    ['the key, away', { authMode: 'bearer', hasSecret: true, secretHint: '…1234' }, async (user) =>
      user.click(await screen.findByLabelText(t.secretRemove)), { secret: '' }, [t.effectKeep, t.effectEmployees]],
    ['the first key', { authMode: 'bearer' }, (user) => fill(user, t.bearerValue, secret), { secret }, [t.effectKeep, t.effectEmployees]],
    ['the address on the same host', { authMode: 'bearer', hasSecret: true, secretHint: '…1234' },
      (user) => fill(user, t.remoteUrl, 'https://one.example.test/other'),
      { remoteUrl: 'https://one.example.test/other' }, [t.effectSuspend, t.effectEmployees]],
    ['the header name', { authMode: 'header', authHeaderName: 'X-Old', hasSecret: true, secretHint: '…1234' },
      (user) => fill(user, t.headerName, 'X-New'), { authHeaderName: 'X-New' }, [t.effectSuspend, t.effectEmployees]],
    ['the sign-in, which also forgets the key', { authMode: 'header', authHeaderName: 'X-Old', hasSecret: true, secretHint: '…1234' },
      async (user) => user.selectOptions(await screen.findByLabelText(t.auth), 'none'),
      { authMode: 'none', clearAuthHeaderName: true, secret: '' }, [t.effectSuspend, t.effectEmployees]],
    ['the sign-in to OAuth', {}, async (user) => user.selectOptions(await screen.findByLabelText(t.auth), 'oauth'),
      { authMode: 'oauth' }, [t.effectSuspend, t.effectSignIn, t.effectEmployees]],
  ])('sends only %s and says beforehand what will happen', async (_, saved, change, expected, effects) => {
    const { user, sent } = openForm(saved, [], null);
    await nameField();
    expect(saveButton()).toBeDisabled();
    expect(screen.queryByText(t.effects)).not.toBeInTheDocument();

    await change(user);

    const notice = screen.getByText(t.effects).parentElement!;
    expect(within(notice).getAllByRole('listitem').map((item) => item.textContent)).toEqual(effects);
    await user.click(saveButton());
    await waitFor(() => expect(sent).toEqual([expected]));
  });

  it('asks for the key again when the server moves to another host', async () => {
    const { user, sent } = openForm({ authMode: 'bearer', hasSecret: true, secretHint: '…1234' });
    await fill(user, t.remoteUrl, 'https://two.example.test/mcp');
    expect(screen.getByText(t.secretNewHost)).toBeInTheDocument();
    expect(saveButton()).toBeDisabled();

    await user.click(screen.getByLabelText(t.secretReplace));
    expect(saveButton()).toBeDisabled();
    await fill(user, t.bearerValue, secret);
    await user.click(saveButton());
    await waitFor(() => expect(sent).toEqual([{ remoteUrl: 'https://two.example.test/mcp', secret }]));
  });

  it('shows only the ending of the stored key, and keeps a new one out of messages, the address and the memory', async () => {
    const { user, history, client } = openForm({ authMode: 'bearer', hasSecret: true, secretHint: '…1234' });
    expect(await screen.findByText('Stored value: …1234')).toBeInTheDocument();
    await user.click(screen.getByLabelText(t.secretReplace));
    expect(screen.getByLabelText(t.bearerValue)).toHaveValue('');
    await fill(user, t.bearerValue, secret);
    await user.click(saveButton());
    await waitFor(() => expect(toastReceipt).toHaveBeenCalled());
    expect(JSON.stringify(vi.mocked(toastReceipt).mock.calls)).not.toContain(secret);
    expect(history.location.href).not.toContain(secret);
    await waitFor(() => expect(client.getMutationCache().getAll()).toEqual([]));
  });

  it('starts the sign-in with a client that was entered by hand', async () => {
    const { user, sent } = openForm({ authMode: 'oauth' }, [], started);
    await fill(user, t.clientSecret, 'synthetic-client-secret');
    expect(screen.getByText(t.requiredClientId)).toBeInTheDocument();
    await fill(user, t.clientId, 'client-1');
    expect(screen.getByText(t.effectSignIn)).toBeInTheDocument();
    expect(screen.getByText(t.effectKeep)).toBeInTheDocument();
    const left = catchLeaving();
    await user.click(saveButton());
    await waitFor(() => expect(left).toHaveBeenCalledExactlyOnceWith(started.authorizeUrl));
    expect(sent).toEqual([{ clientId: 'client-1', clientSecret: 'synthetic-client-secret' }]);
    expect(toastReceipt).not.toHaveBeenCalled(); // nothing is saved until the sign-in is finished
  });

  it('keeps the client and says so when the sign-in cannot start', async () => {
    const { user, sent } = openForm({ authMode: 'oauth' }, [], notStarted);
    await fill(user, t.clientId, 'client-1');
    await fill(user, t.clientSecret, 'synthetic-client-secret');
    await user.click(saveButton());
    expect((await screen.findByRole('alert')).textContent).toBe(t.signInNotStartedClient);
    expect(screen.queryByRole('link', { name: t.signInContinue })).not.toBeInTheDocument();
    expect(toastReceipt).not.toHaveBeenCalled();
    await user.click(saveButton());
    await waitFor(() => expect(sent).toHaveLength(2));
    expect(sent[1]).toEqual({ clientId: 'client-1', clientSecret: 'synthetic-client-secret' });
  });

  it('asks for a client when the sign-in cannot start without one', async () => {
    const { user } = openForm({}, [], notStarted);
    await user.selectOptions(await screen.findByLabelText(t.auth), 'oauth');
    await user.click(saveButton());
    expect((await screen.findByRole('alert')).textContent).toBe(`Saved: ${t.auth}.${t.signInNotStarted}`);
  });
});

describe('a save that does not go through', () => {
  it.each([
    ['the name is taken', 409, { error: 'taken' }, t.duplicate],
    ['the address is private', 400, { error: 'remoteUrl: private address blocked' }, t.privateAddressBlocked],
    ['there are too many requests', 429, {}, t.saveFailed],
    ['the hub fails half-way', 500, {}, t.saveUnconfirmed],
    ['the storage of the hub fails', 400, { code: 'data_store_unavailable' }, t.saveUnconfirmed],
  ])('keeps what was entered when %s', async (_, status, body, message) => {
    const { user } = openForm({ authMode: 'bearer', hasSecret: true, secretHint: '…1234' });
    await fill(user, t.name, 'other');
    await user.click(screen.getByLabelText(t.secretReplace));
    await fill(user, t.bearerValue, secret);
    server.use(http.patch('/api/mcp-servers/notes', () => HttpResponse.json(body, { status })));
    await user.click(saveButton());

    expect(await screen.findByRole('alert')).toHaveTextContent(message);
    expect(await nameField()).toHaveValue('other');
    expect(screen.getByLabelText(t.bearerValue)).toHaveValue(secret);
    expect(saveButton()).toBeEnabled();
  });

  it.each([
    ['cannot be confirmed', () => new HttpResponse(null, { status: 502 }), t.saveUnconfirmedShort],
    ['is refused', () => HttpResponse.json({ error: 'taken' }, { status: 409 }), t.saveFailed],
    ['is saved in part', () => HttpResponse.json({ ...httpServer({ displayName: 'notes' }), id: 'notes' }), t.savedPartly],
    ['needs a sign-in', () => HttpResponse.json({ ...httpServer({ displayName: 'other' }), id: 'notes', connect: started }), t.signInUnfinished],
    ['cannot start the sign-in', () => HttpResponse.json({ ...httpServer({ displayName: 'other' }), id: 'notes', connect: notStarted }), t.signInUnfinished],
  ])('is reported on the next page when it %s after the owner has left the form', async (_, answer, message) => {
    const { user, history } = openForm();
    await fill(user, t.name, 'other');
    let release = () => {};
    const waiting = new Promise<void>((resolve) => { release = resolve; });
    server.use(http.patch('/api/mcp-servers/notes', async () => { await waiting; return answer(); }));
    await user.click(saveButton());
    act(() => history.push('/app/servers'));
    await waitFor(() => expect(screen.queryByLabelText(t.name)).not.toBeInTheDocument());
    release();
    await waitFor(() => expect(toastReceipt).toHaveBeenCalledExactlyOnceWith('bad', message, message === t.signInUnfinished ? 'other' : 'notes'));
  });

  it('is not sent later when there is no connection', async () => {
    const { user, sent } = openForm();
    await fill(user, t.name, 'other');
    act(() => onlineManager.setOnline(false));
    await user.click(saveButton());
    expect(await screen.findByRole('alert')).toHaveTextContent(t.saveOffline);
    act(() => onlineManager.setOnline(true));
    await waitFor(() => expect(screen.queryByText(t.refreshFailed)).not.toBeInTheDocument());
    expect(sent).toEqual([]);
    expect(await nameField()).toHaveValue('other');
  });

  it('keeps what was entered when the state of the server cannot be read any more', async () => {
    const { user, client } = openForm();
    await fill(user, t.name, 'other');
    server.use(http.get('/api/space', () => new HttpResponse(null, { status: 403 })));
    await act(() => client.invalidateQueries({ queryKey: queryKeys.space.all }));
    expect(await screen.findByText(t.refreshFailed)).toBeInTheDocument();
    expect(await nameField()).toHaveValue('other');
  });

  it('does not undo what was changed elsewhere meanwhile', async () => {
    const { user, client, sent, change } = openForm();
    await fill(user, t.name, 'other');
    change({ remoteUrl: 'https://two.example.test/mcp' });
    await act(() => client.invalidateQueries({ queryKey: queryKeys.space.all }));
    await waitFor(() => expect(screen.getByLabelText(t.remoteUrl)).toHaveValue('https://two.example.test/mcp'));
    await user.click(saveButton());
    await waitFor(() => expect(sent).toEqual([{ displayName: 'other' }]));
  });
});

describe('an older hub that cannot change everything', () => {
  it('says which part was saved, and offers only the rest again', async () => {
    const { user, history, sent } = openForm({ authMode: 'bearer', hasSecret: true, secretHint: '…1234' }, ['displayName']);
    await fill(user, t.name, 'other');
    await fill(user, t.remoteUrl, 'https://one.example.test/other');
    await user.click(screen.getByLabelText(t.secretReplace));
    await fill(user, t.bearerValue, secret);
    await user.click(saveButton());

    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Saved: Remote URL, Secret.');
    expect(alert).toHaveTextContent('Not saved: Name.');
    expect(toastReceipt).not.toHaveBeenCalled(); // it would cover this on a phone
    expect(history.location.pathname).toBe('/app/servers/notes/edit');
    expect(screen.queryByLabelText(t.bearerValue)).not.toBeInTheDocument();

    await waitFor(() => expect(saveButton()).toBeEnabled());
    await user.click(saveButton());
    await waitFor(() => expect(sent).toHaveLength(2));
    expect(sent[1]).toEqual({ displayName: 'other' });
  });

  it('says so when only the name was changed', async () => {
    const { user } = openForm({}, ['displayName']);
    await fill(user, t.name, 'other');
    await user.click(saveButton());
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Not saved: Name.');
    expect(alert).not.toHaveTextContent('Saved:');
  });

  it('says so when it does not use the entered client', async () => {
    const { user } = openForm({ authMode: 'oauth' }, ['clientId']);
    await fill(user, t.clientId, 'client-1');
    await user.click(saveButton());
    expect(await screen.findByRole('alert')).toHaveTextContent('Not saved: Client ID.');
  });

  /** Renames the server and switches it to a sign-in with a client that is entered by hand. */
  async function renameAndSignIn(user: ReturnType<typeof openForm>['user']) {
    await fill(user, t.name, 'other');
    await user.selectOptions(screen.getByLabelText(t.auth), 'oauth');
    await fill(user, t.clientId, 'client-1');
    await fill(user, t.clientSecret, 'synthetic-client-secret');
    await user.click(saveButton());
    return screen.findByRole('alert');
  }

  it('does not call a client saved, sends only the name again, and keeps the sign-in on offer', async () => {
    const ignores: (keyof PatchHttpMcpServerRequest)[] = ['displayName'];
    const { user, sent } = openForm({}, ignores, started);
    const text = `Saved: ${t.auth}.Not saved: ${t.name}.${t.notSavedHint}`;
    expect((await renameAndSignIn(user)).textContent).toBe(text);
    const link = () => screen.getByRole('link', { name: t.signInContinue });
    expect(link()).toHaveAttribute('href', started.authorizeUrl);
    for (const label of [t.clientId, t.clientSecret]) expect(screen.getByLabelText(label)).toHaveValue('');

    await user.click(saveButton());
    await waitFor(() => expect(screen.getByRole('alert').textContent).toBe(`Not saved: ${t.name}.${t.notSavedHint}`));
    expect(sent.slice(1)).toEqual([{ displayName: 'other' }]);
    expect(link()).toHaveAttribute('href', started.authorizeUrl);

    // The hub has been updated meanwhile. With the name saved, only the sign-in is left.
    ignores.length = 0;
    const left = catchLeaving();
    await user.click(saveButton());
    await waitFor(() => expect(left).toHaveBeenCalledExactlyOnceWith(started.authorizeUrl));
    expect(sent.slice(2)).toEqual([{ displayName: 'other' }]);
  });

  it('forgets the sign-in on offer when the server needs none any more', async () => {
    const { user, history, sent } = openForm({}, ['displayName'], started);
    await renameAndSignIn(user);
    await user.selectOptions(screen.getByLabelText(t.auth), 'none');
    await user.click(saveButton());
    await waitFor(() => expect(sent).toHaveLength(2));
    expect((await screen.findByRole('alert')).textContent).toBe(`Saved: ${t.auth}.Not saved: ${t.name}.${t.notSavedHint}`);
    expect(screen.queryByRole('link', { name: t.signInContinue })).not.toBeInTheDocument();
    expect(history.location.pathname).toBe('/app/servers/notes/edit');
  });

  it('keeps the entered client for another try when the sign-in did not start', async () => {
    const { user, sent } = openForm({}, ['displayName'], notStarted);
    expect((await renameAndSignIn(user)).textContent)
      .toBe(`Saved: ${t.auth}.Not saved: ${t.name}.${t.notSavedHint}${t.signInNotStartedClient}`);
    expect(screen.queryByRole('link', { name: t.signInContinue })).not.toBeInTheDocument();
    await user.click(saveButton());
    await waitFor(() => expect(sent).toHaveLength(2));
    expect(sent[1]).toEqual({ displayName: 'other', clientId: 'client-1', clientSecret: 'synthetic-client-secret' });
  });
});

it.each(['ru', 'es'] as const)('is in the language of the console: %s', async (language) => {
  act(() => setLanguage(language));
  const { user } = openForm({ authMode: 'bearer', hasSecret: true, secretHint: '…1234' });
  const words = serversMessages[language];
  await fill(user, words.name, 'other');
  for (const text of [words.secretKeep, words.secretReplace, words.secretRemove]) expect(screen.getByLabelText(text)).toBeInTheDocument();
  for (const text of [words.effects, words.effectKeep, words.effectToolNames, words.effectEmployees]) expect(screen.getByText(text)).toBeInTheDocument();
  expect(screen.getByRole('button', { name: words.save })).toBeEnabled();
});
