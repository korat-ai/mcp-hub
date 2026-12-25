import { describe, expect, it } from 'vitest';
import { isCanonicalWorkEndpoint, readCodexWorkProfile } from '@/catalog/codexWorkProfile';
import type { SharedServiceListing } from '@/types/api';

const listing: SharedServiceListing = {
  id: '33110000-1111-4111-a111-111111111111', revision: '33110000-1111-4111-a111-333333333333',
  accountId: 'aa000000-1111-4111-a111-111111111111', name: 'Synthetic Service', spaceName: 'Synthetic Space',
  mode: 'anonymousHttp', organizationName: 'Synthetic Organization', approvedAt: '2026-05-01T13:47:29Z',
  requestEndpoint: 'https://localhost/mcp',
};
const profile = { cliVersion: '0.144.5', clientId: 'public-example', callbackPort: 45127 };
const id = '44a00000-1111-4111-a111-111111111111';
const version = '55a00000-1111-4111-a111-111111111111';

describe('the offline Codex profile address grammar', () => {
  it.each(['https://team.example.test/mcp', 'https://127.0.0.1:8443/mcp', 'https://0.0.0.0/mcp', 'https://localhost/mcp'])(
    'accepts %s', endpoint => expect(isCanonicalWorkEndpoint(endpoint)).toBe(true));
  it.each(['https://team.example.test:443/mcp', 'https://team.example.test:0444/mcp', 'https://team.example.test:65536/mcp',
    'https://team.example.test/mcp/', 'https://team.example.test/mcp\n', 'https://Team.example.test/mcp',
    'https://team.example.test/mcp?one=two', 'https://127.1/mcp', 'https://127.0.00.1/mcp', 'https://256.0.0.1/mcp',
    'https://test.01/mcp', 'https://test.0x/mcp', 'https://0x7f000001/mcp', 'https://[::1]/mcp',
    'https://xn--example.test/mcp', 'https://a_.test/mcp', 'https://a..test/mcp', 'https://a-.test/mcp',
    'https://a.test./mcp', 'http://team.example.test/mcp', 'https://a.test@b.test/mcp'])(
    'rejects %s', endpoint => expect(isCanonicalWorkEndpoint(endpoint)).toBe(false));
});

describe('Codex profile listing extension', () => {
  it('accepts only the negotiated public settings in both valid shapes', () => {
    expect(readCodexWorkProfile(profile, listing)).toEqual(profile);
    expect(readCodexWorkProfile({ ...profile, requestId: id, requestVersion: version }, listing))
      .toEqual({ ...profile, requestId: id, requestVersion: version });
    expect(readCodexWorkProfile({ ...profile, callbackPort: 1024 }, listing)?.callbackPort).toBe(1024);
    expect(readCodexWorkProfile({ ...profile, callbackPort: 65535 }, listing)?.callbackPort).toBe(65535);
  });
  it.each([undefined, null, [profile], true, {}, { ...profile, cliVersion: '0.144.6' }, { ...profile, callbackPort: 1023 },
    { ...profile, callbackPort: 65536 }, { ...profile, callbackPort: 45127.5 }, { ...profile, callbackPort: '45127' },
    { ...profile, clientId: '-invalid' }, { ...profile, clientId: 'invalid\n' }, { ...profile, clientId: 'invalid"' },
    { ...profile, clientId: 'a'.repeat(101) }, { ...profile, clientId: 'клиент' }, { ...profile, clientId: '' },
    { ...profile, requestId: id }, { ...profile, requestVersion: version }, { ...profile, requestId: null, requestVersion: null },
    { ...profile, requestId: '00000000-0000-0000-0000-000000000000', requestVersion: version },
    { ...profile, requestId: id, requestVersion: version, extra: 'unexpected' }])(
    'discards incoherent or unexpected fields (%j)', invalid => expect(readCodexWorkProfile(invalid, listing)).toBeUndefined());
  it.each(['https://team.example.test/mcp', 'https://localhost/mcp/', 'https://localhost/mcp/personal', 'https://localhost:443/mcp', undefined])(
    'withholds settings for an address that is not the exact origin (%s)', requestEndpoint => {
      expect(readCodexWorkProfile(profile, { ...listing, requestEndpoint })).toBeUndefined();
    });
});
