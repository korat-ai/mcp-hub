import type { serversMessages } from '@/i18n/servers';
import { ApiError } from '@/lib/api';
import type { McpServerDto } from '@/types/api';
import type { McpServerAuthMode, PatchedHttpMcpServerDto, PatchHttpMcpServerRequest } from '@/types/mcpServers';

export type ServerMessageKey = keyof typeof serversMessages.en;

/** The settings of an HTTP server that the console shows. The secret is not one of them. */
export interface HttpMcpServerSettings {
  displayName: string;
  remoteUrl: string;
  authMode: McpServerAuthMode;
  authHeaderName: string;
}

export function needsSecret(authMode: McpServerAuthMode): boolean {
  return authMode === 'bearer' || authMode === 'header';
}

/** A cheap check before sending. The hub decides, and its answer goes through httpMcpServerErrorKey. */
export function missingSetting(settings: HttpMcpServerSettings): ServerMessageKey | null {
  if (!settings.displayName.trim()) return 'requiredName';
  if (!settings.remoteUrl.trim()) return 'requiredUrl';
  if (settings.authMode === 'header' && !settings.authHeaderName.trim()) return 'requiredHeader';
  return null;
}

/** The text for a refusal by the hub, or undefined when it is not known what happened. */
export function httpMcpServerErrorKey(error: unknown): ServerMessageKey | undefined {
  if (!(error instanceof ApiError)) return undefined;
  if (error.status === 409) return 'duplicate';
  if (error.status === 403) return 'unauthorized';
  if (error.status !== 400) return undefined;
  try {
    const reason = (JSON.parse(error.body) as { error?: unknown } | null)?.error;
    if (typeof reason === 'string') {
      if (reason === 'displayName must not be empty.') return 'requiredName';
      if (reason === "authHeaderName is required when authMode is 'header'.") return 'requiredHeader';
      if (reason === 'remoteUrl: private address blocked') return 'privateAddressBlocked';
      if (reason.startsWith('remoteUrl:')) return 'invalidUrl';
      if (reason.startsWith('authHeaderName:')) return 'invalidHeader';
      if (reason.startsWith('secret is required when remoteUrl moves')) return 'secretNewHost';
    }
  } catch {
    // A body that is not JSON still gets a safe, local validation message.
  }
  return 'invalid';
}

/** What the owner has entered in the edit form. A field that was not touched is not here. */
export interface HttpMcpServerEdits extends Partial<HttpMcpServerSettings> {
  secretChoice?: 'keep' | 'replace' | 'remove';
  secret?: string;
  clientId?: string;
  clientSecret?: string;
}

/** The settings as the hub has them now. */
export function savedSettings(server: McpServerDto): HttpMcpServerSettings {
  return {
    displayName: server.displayName,
    remoteUrl: server.remoteUrl ?? '',
    authMode: server.authMode ?? 'none',
    authHeaderName: server.authHeaderName ?? '',
  };
}

/** The hub does not send a stored secret to another host. */
export function movesToAnotherHost(server: McpServerDto, edits: HttpMcpServerEdits): boolean {
  const url = edits.remoteUrl?.trim();
  if (url === undefined || url === server.remoteUrl) return false;
  try {
    return new URL(url).origin !== new URL(server.remoteUrl ?? '').origin;
  } catch {
    return false;
  }
}

/** Send only the owner's edits, so untouched fields never undo a change from elsewhere. */
export function httpMcpServerPatch(server: McpServerDto, edits: HttpMcpServerEdits): PatchHttpMcpServerRequest {
  const saved = savedSettings(server);
  const patch: PatchHttpMcpServerRequest = {};
  const name = edits.displayName?.trim();
  const url = edits.remoteUrl?.trim();
  const header = edits.authHeaderName?.trim();
  const authMode = edits.authMode ?? saved.authMode;
  const otherMode = authMode !== saved.authMode;
  // The hub saves the new mode before clearing NeedsReauth. After an interrupted save
  // let the owner retry that choice, without turning a rename into a connection edit.
  const unfinishedSwitch = edits.authMode !== undefined && authMode !== 'oauth' && server.status === 'NeedsReauth';

  if (name !== undefined && name !== saved.displayName) patch.displayName = name;
  if (url !== undefined && url !== saved.remoteUrl) patch.remoteUrl = url;
  if (otherMode || unfinishedSwitch) patch.authMode = authMode;
  if (authMode === 'header') {
    if (header !== undefined && header !== saved.authHeaderName) patch.authHeaderName = header;
  } else if (otherMode && saved.authHeaderName) {
    patch.clearAuthHeaderName = true;
  }

  const secret = edits.secret?.trim();
  if (needsSecret(authMode)) {
    if (server.hasSecret && edits.secretChoice === 'remove') patch.secret = '';
    else if (secret && (!server.hasSecret || edits.secretChoice === 'replace')) patch.secret = secret;
  } else if (otherMode && server.hasSecret) {
    patch.secret = '';
  }

  const clientId = edits.clientId?.trim();
  const clientSecret = edits.clientSecret?.trim();
  if (authMode === 'oauth' && clientId) {
    patch.clientId = clientId;
    if (clientSecret) patch.clientSecret = clientSecret;
  }
  return patch;
}

/** What is still missing before the changes can be sent. */
export function missingInEdits(server: McpServerDto, edits: HttpMcpServerEdits): ServerMessageKey | null {
  const settings = { ...savedSettings(server), ...edits };
  const missing = missingSetting(settings);
  if (missing) return missing;
  if (settings.authMode === 'oauth') return edits.clientSecret?.trim() && !edits.clientId?.trim() ? 'requiredClientId' : null;
  if (!needsSecret(settings.authMode) || edits.secret?.trim() && edits.secretChoice !== 'keep') return null;
  if (server.hasSecret) {
    if (edits.secretChoice === 'remove') return null;
    if (edits.secretChoice === 'replace') return 'requiredSecret';
    return movesToAnotherHost(server, edits) ? 'secretNewHost' : null;
  }
  return settings.authMode === savedSettings(server).authMode ? null : 'requiredSecret';
}

/**
 * The labels of the sent settings that the answer of the hub does not have. An older hub ignores some.
 * A client is missing here only when the hub ignored it. It is not saved either while the sign-in is open.
 */
export function settingsNotSaved(sent: PatchHttpMcpServerRequest, answer: PatchedHttpMcpServerDto): ServerMessageKey[] {
  const keys: ServerMessageKey[] = [];
  if (sent.displayName !== undefined && sent.displayName !== answer.displayName) keys.push('name');
  if (sent.remoteUrl !== undefined && sent.remoteUrl !== answer.remoteUrl) keys.push('remoteUrl');
  if (sent.authMode !== undefined && sent.authMode !== answer.authMode) keys.push('auth');
  if (sent.authHeaderName !== undefined && sent.authHeaderName !== answer.authHeaderName) keys.push('headerName');
  if (sent.secret !== undefined && (sent.secret !== '') !== answer.hasSecret) keys.push('secret');
  if (sent.clientId !== undefined && !answer.connect) keys.push('clientId');
  return keys;
}
