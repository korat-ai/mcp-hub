import { describe, expect, it } from 'vitest';
import { http, HttpResponse } from 'msw';
import { server } from '../setup';
import { ApiError, api, getIdValue } from '@/lib/api';

describe('api wrapper', () => {
  it('opts in to the request guide and Codex profile only on the selected shared listing', async () => {
    const guideHeader = 'X-Korat-Request-Guide';
    const profileHeader = 'X-Korat-Codex-Profile';
    const id = '66110000-1111-4111-a111-111111111111';
    const services = '/api/organization-sharing/services';
    const calls: Array<[string, string | null, string | null]> = [];
    server.use(...['/api/catalog', services, `${services}/${id}/listing`, '/api/organization-sharing/service-requests']
      .map(path => http.get(path, ({ request }) => {
        calls.push([path, request.headers.get(guideHeader), request.headers.get(profileHeader)]);
        return HttpResponse.json({});
      })));
    const signal = new AbortController().signal;
    await api.catalog.list(signal);
    await api.organizationSharing.services.list(signal);
    await api.organizationSharing.services.listing(id, signal);
    await api.organizationSharing.serviceRequests.list(signal);
    expect(calls).toEqual([
      ['/api/catalog', null, null],
      [services, null, null],
      [`${services}/${id}/listing`, '1', '1'],
      ['/api/organization-sharing/service-requests', null, null],
    ]);
  });

  it('returns parsed JSON on 200', async () => {
    const data = await api.space.get();
    expect(data.displayName).toBe('Test Space');
  });

  it('throws ApiError with status and body on 401', async () => {
    server.use(http.get('/api/space', () => new HttpResponse('nope', { status: 401 })));
    const err = await api.space.get().catch((e) => e);
    expect(err).toBeInstanceOf(ApiError);
    expect((err as ApiError).status).toBe(401);
    expect((err as ApiError).body).toBe('nope');
    expect((err as ApiError).message).toContain('401');
  });

  it('returns undefined on 204 no-content', async () => {
    server.use(http.post('/api/grants/g1/revoke', () => new HttpResponse(null, { status: 204 })));
    const out = await api.grants.revoke('g1');
    expect(out).toBeUndefined();
  });

  it('only acknowledges the direct no-content response to a sharing decision', async () => {
    const statuses = [200, 202, 204];
    const modes: RequestRedirect[] = [];
    server.use(http.post('/api/organization-sharing/invitations/invite/revoke', ({ request }) => {
      modes.push(request.redirect);
      return new HttpResponse(null, { status: statuses.shift() });
    }));
    const revoke = () => api.organizationSharing.respond('invite', 'revoke', {
      accountId: 'owner', operationId: 'operation',
    });
    await expect(revoke()).rejects.toThrow('Unexpected response status');
    await expect(revoke()).rejects.toThrow('Unexpected response status');
    await expect(revoke()).resolves.toBeUndefined();
    expect(modes).toEqual(['error', 'error', 'error']);
  });

  it('posts the owner service approval revocation to its own endpoint and acknowledges only 204', async () => {
    const id = '44000000-1111-4111-a111-111111111111';
    const accountId = '22000000-1111-4111-a111-111111111111';
    const version = '55000000-1111-4111-a111-111111111111';
    const calls: Array<{ body: unknown; redirect: RequestRedirect }> = [];
    const statuses = [202, 204];
    server.use(http.post(`/api/organization-sharing/service-requests/${id}/revoke`, async ({ request }) => {
      calls.push({ body: await request.json(), redirect: request.redirect });
      return new HttpResponse(null, { status: statuses.shift() });
    }));
    const revoke = () => api.organizationSharing.serviceRequests.update(id, 'revoke', { accountId, version });
    await expect(revoke()).rejects.toThrow('Unexpected response status');
    await expect(revoke()).resolves.toBeUndefined();
    expect(calls).toEqual([{ body: { accountId, version }, redirect: 'error' }, { body: { accountId, version }, redirect: 'error' }]);
  });

  it('accepts IdValue or string in mutations', async () => {
    server.use(http.post('/api/grants/g2/revoke', () => new HttpResponse(null, { status: 204 })));
    await expect(api.grants.revoke('g2')).resolves.toBeUndefined();
    server.use(http.post('/api/grants/g3/revoke', () => new HttpResponse(null, { status: 204 })));
    await expect(api.grants.revoke({ value: 'g3' })).resolves.toBeUndefined();
  });
});

describe('getIdValue', () => {
  it('returns the string itself when given a string', () => {
    expect(getIdValue('abc')).toBe('abc');
  });

  it('returns .value when given an IdValue object', () => {
    expect(getIdValue({ value: 'xyz' })).toBe('xyz');
  });
});
