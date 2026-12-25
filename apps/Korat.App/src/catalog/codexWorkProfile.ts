import { requestHint } from '@/account/serviceRequests';
import type { CodexWorkProfile, ServiceRequestDto, SharedServiceListing } from '@/types/api';
import { verifiedRequestEndpoint } from './requestGuideEndpoint';

// Keep the address grammar aligned with operations/employee/codex_profile.py.
export function isCanonicalWorkEndpoint(endpoint: string): boolean {
  const match = /^https:\/\/([a-z0-9.-]+)(?::([1-9][0-9]{0,4}))?\/mcp$/.exec(endpoint);
  if (!match || match[0] !== endpoint) return false;
  const [, host, port] = match;
  if (port && (Number(port) === 443 || Number(port) > 65535)) return false;
  const labels = host.split('.');
  if (labels.length === 4 && labels.every(label => /^(?:0|[1-9][0-9]{0,2})$/.test(label) && Number(label) <= 255)) return true;
  return host.length <= 253 && !/^(?:[0-9]+|0x[0-9a-f]*)$/.test(labels[labels.length - 1])
    && labels.every(label => !label.startsWith('xn--') && /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label));
}

function isRequestGuid(value: unknown): value is string {
  return typeof value === 'string' && value.length === 36
    && /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value)
    && value !== '00000000-0000-0000-0000-000000000000';
}

// A malformed optional extension must not break the existing IT instructions
// or be retained in the query cache. Only the expected public fields survive.
export function readCodexWorkProfile(value: unknown, listing: SharedServiceListing): CodexWorkProfile | undefined {
  const endpoint = verifiedRequestEndpoint(listing);
  if (!endpoint || !isCanonicalWorkEndpoint(endpoint) || typeof value !== 'object' || value === null || Array.isArray(value)) return;
  const profile = value as Record<string, unknown>;
  if (Object.keys(profile).some(key => !['cliVersion', 'clientId', 'callbackPort', 'requestId', 'requestVersion'].includes(key))) return;
  const { cliVersion, clientId, callbackPort, requestId, requestVersion } = profile;
  if (cliVersion !== '0.144.5' || typeof clientId !== 'string'
    || clientId.trim() !== clientId || !/^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$/.test(clientId)
    || typeof callbackPort !== 'number' || !Number.isInteger(callbackPort) || callbackPort < 1024 || callbackPort > 65535) return;
  if (!('requestId' in profile) && !('requestVersion' in profile)) return { cliVersion, clientId, callbackPort };
  if (isRequestGuid(requestId) && isRequestGuid(requestVersion)) return { cliVersion, clientId, callbackPort, requestId, requestVersion };
}

// The callback port is an independent setting supplied by the server after
// checking the exact registered URI. A request's callback number is an ordinal.
export function codexWorkSettings(listing: SharedServiceListing, approval?: { now: number; row: ServiceRequestDto }): string | undefined {
  const endpoint = verifiedRequestEndpoint(listing);
  const profile = listing.codexWorkProfile;
  if (!endpoint || !profile) return;
  if (approval) {
    const { row, now } = approval;
    if (profile.requestId !== row.id || profile.requestVersion !== row.version
      || profile.clientId !== row.clientId || row.resource !== endpoint
      || row.offlineAccess || requestHint(row, 'sent', now) !== 'employeeReturnToApp') return;
  } else if (profile.requestId !== undefined || profile.requestVersion !== undefined) return;
  return `mcp_oauth_callback_port = ${profile.callbackPort}\n\n[mcp_servers.work_catalog]\nurl = "${endpoint}"\nscopes = ["korat:mcp"]\n\n[mcp_servers.work_catalog.oauth]\nclient_id = "${profile.clientId}"\n`;
}
