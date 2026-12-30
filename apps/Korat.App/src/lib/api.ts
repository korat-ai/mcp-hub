import type {
  AccessRequestDto,
  ApproveAccessRequestResponseDto,
  CatalogDto,
  CliTokenDto,
  GrantDto,
  EmployeeAccessDto,
  EmployeeAccessScope,
  EmployeeGrantPage,
  EmployeeGrantByRequest,
  EmployeeGrantDetails,
  EmployeeGrantActions,
  IdValue,
  MeDto,
  OrganizationSharingDto,
  OAuthConsentDto,
  PendingAccessRequestDto,
  PatchNodeRequest,
  PatchedNodeDto,
  SessionDto,
  ServiceRequestAction,
  ServiceRequestsDto,
  SharedServiceAction,
  SharedServiceAssignment,
  SharedServiceListing,
  SharedServicesDto,
  SharingBinding,
  SharingOperationIdentity,
  SharingOrganizationChoice,
  SharingRemovalDetailsPage,
  SharingRemovalPage,
  SharingRemovalScope,
  SpaceDto,
  VersionDto,
} from '@/types/api';
import type {
  CreateHttpMcpServerRequest,
  PatchHttpMcpServerRequest,
  CreatedHttpMcpServerDto,
  PatchedHttpMcpServerDto,
  ConnectActionDto,
  DetectAuthModeResponse,
} from '@/types/mcpServers';
import { attachCsrfHeader } from './csrf';

export type { IdValue } from '@/types/api';

const BASE = '';
const ORGANIZATION_SHARING_PATH = '/api/organization-sharing';
const SHARED_SERVICES_PATH = `${ORGANIZATION_SHARING_PATH}/services`;
const SERVICE_REQUESTS_PATH = `${ORGANIZATION_SHARING_PATH}/service-requests`;

export class ApiError extends Error {
  constructor(public status: number, public body: string) {
    super(`HTTP ${status}${body ? `: ${body}` : ''}`);
    this.name = 'ApiError';
  }
}

export function apiErrorCode(error: unknown, status: number): unknown {
  if (!(error instanceof ApiError) || error.status !== status) return undefined;
  try {
    return (JSON.parse(error.body) as { error?: unknown } | null)?.error;
  } catch {
    return undefined;
  }
}

/** Reads an application/problem+json answer with this status. */
export function apiProblem(error: unknown, status: number): { code?: unknown; detail?: unknown } | undefined {
  if (!(error instanceof ApiError) || error.status !== status) return undefined;
  try {
    return (JSON.parse(error.body) as { code?: unknown; detail?: unknown } | null) ?? undefined;
  } catch {
    return undefined;
  }
}

type AccountEmailResponse = { email: string } | { primaryEmail: string };
type ProfileResponse = Omit<MeDto, 'primaryEmail'> & AccountEmailResponse;

// The account endpoints send `email`. Preserve compatibility with `primaryEmail`
// payloads and keep the same client-side field for existing callers.
function accountEmail(response: AccountEmailResponse): string {
  return 'email' in response ? response.email : response.primaryEmail;
}

function normalizeProfile(profile: ProfileResponse): MeDto {
  return { ...profile, primaryEmail: accountEmail(profile) };
}

/**
 * Unwrap a strongly-typed Id struct serialized by ASP.NET as { value: string }.
 * Mutation endpoints accept a plain string in the URL; callers should pass
 * getIdValue(dto.id) rather than dto.id directly.
 */
export function getIdValue(id: IdValue | string): string {
  return typeof id === 'string' ? id : id.value;
}

async function request<T>(
  path: string,
  init?: RequestInit & { json?: unknown; expectedStatus?: number },
): Promise<T> {
  const { json, expectedStatus, headers: rawHeaders, body, method = 'GET', ...rest } = init ?? {};
  const headers = new Headers(rawHeaders as HeadersInit | undefined);
  if (json !== undefined) headers.set('Content-Type', 'application/json');
  attachCsrfHeader(headers, method.toUpperCase());
  const res = await fetch(`${BASE}${path}`, {
    ...rest,
    method,
    credentials: 'same-origin',
    headers,
    body: json !== undefined ? JSON.stringify(json) : body,
  });
  if (!res.ok) {
    const errBody = await res.text().catch(() => '');
    throw new ApiError(res.status, errBody);
  }
  if (expectedStatus !== undefined && res.status !== expectedStatus) {
    throw new Error('Unexpected response status');
  }
  if (res.status === 204) return undefined as T;
  const ct = res.headers.get('content-type') ?? '';
  if (!ct.includes('application/json')) return undefined as T;
  return (await res.json()) as T;
}

// The owner API still emits agentClientId, while console routes use consumerId.
type ConsumerWireDto<T extends { consumerId: string }> = Omit<T, 'consumerId'> & {
  agentClientId?: string;
  consumerId?: string;
};

function normalizeConsumerId<T extends { consumerId: string }>(row: ConsumerWireDto<T>): T {
  const { agentClientId, ...dto } = row;
  const consumerId = agentClientId ?? dto.consumerId;
  if (typeof consumerId !== 'string' || !consumerId.trim()) {
    throw new Error('Owner API response is missing the consumer ID');
  }
  return { ...dto, consumerId } as T;
}

function pendingLinkHeaders(attempt: string | null, promptId?: string | null): HeadersInit | undefined {
  if (attempt) return { 'X-Korat-Link-Attempt': attempt };
  return promptId != null ? { 'X-Korat-Link-Prompt': promptId } : undefined;
}

export const api = {
  meta: {
    version: (signal?: AbortSignal) => request<VersionDto>('/api/version', {
      cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
    }),
  },
  space: {
    get: () => request<SpaceDto>('/api/space'),
  },
  catalog: {
    list: (signal: AbortSignal) => request<CatalogDto>('/api/catalog', {
      cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
    }),
  },
  nodes: {
    // node-visibility-doctor (2026-07-02): the only mutable field is the owner note (null
    // clears it). There is no dedicated GET /api/nodes/{id} — node data is read from
    // /api/space, mirroring how inference points have no GET-by-id (see api.inference.update).
    update: (id: IdValue | string, body: PatchNodeRequest) =>
      request<PatchedNodeDto>(`/api/nodes/${encodeURIComponent(getIdValue(id))}`, {
        method: 'PATCH',
        json: body,
      }),
  },
  grants: {
    list: async () => (await request<ConsumerWireDto<GrantDto>[]>('/api/grants'))
      .map(normalizeConsumerId<GrantDto>),
    revoke: (id: IdValue | string) =>
      request<void>(`/api/grants/${encodeURIComponent(getIdValue(id))}/revoke`, { method: 'POST' }),
  },
  oauthConsents: {
    // Space-MCP inc-2a, Task 8: owner console — OAuth consents (client × Space).
    list: () => request<OAuthConsentDto[]>('/api/oauth/consents'),
    revoke: (id: string) =>
      request<void>(`/api/oauth/consents/${encodeURIComponent(id)}/revoke`, { method: 'POST' }),
  },
  accessRequests: {
    listPending: () => request<PendingAccessRequestDto[]>('/api/access-requests'),
    get: async (id: IdValue | string) => normalizeConsumerId<AccessRequestDto>(
      await request<ConsumerWireDto<AccessRequestDto>>(`/api/access-requests/${encodeURIComponent(getIdValue(id))}`),
    ),
    /** `definitionDigest` names the server definition the owner saw; a mismatch approves nothing. */
    approve: (id: IdValue | string, definitionDigest?: string) =>
      request<ApproveAccessRequestResponseDto>(
        `/api/access-requests/${encodeURIComponent(getIdValue(id))}/approve`,
        { method: 'POST', json: definitionDigest === undefined ? undefined : { definitionDigest } },
      ),
    deny: (id: IdValue | string) =>
      request<void>(`/api/access-requests/${encodeURIComponent(getIdValue(id))}/deny`, { method: 'POST' }),
  },
  mcpServers: {
    // Increment 1 (HTTP MCP direct-to-Space, Task 3/Task 7): owner registers a cloud-hosted
    // HTTP MCP server. `body` serializes 1:1 to CreateHttpMcpServerRequest — no field remapping.
    // Static auth only — authMode 'oauth' is Increment 2 and is not offered by this type.
    create: (body: CreateHttpMcpServerRequest) =>
      request<CreatedHttpMcpServerDto>('/api/mcp-servers', { method: 'POST', json: body }),
    // Partial update — see PatchHttpMcpServerRequest's partial-update contract (omitted secret
    // = keep, "" = clear). Not yet driven by any console UI this increment (no edit form) —
    // added alongside `create` for API-surface parity with inference points; ready for a future
    // edit form to call.
    patch: (id: IdValue | string, body: PatchHttpMcpServerRequest) =>
      request<PatchedHttpMcpServerDto>(`/api/mcp-servers/${encodeURIComponent(getIdValue(id))}`, {
        method: 'PATCH',
        json: body,
      }),
    disable: (id: IdValue | string) =>
      request<void>(`/api/mcp-servers/${encodeURIComponent(getIdValue(id))}/disable`, { method: 'POST' }),
    enable: (id: IdValue | string) =>
      request<void>(`/api/mcp-servers/${encodeURIComponent(getIdValue(id))}/enable`, { method: 'POST' }),
    delete: (id: IdValue | string) =>
      request<void>(`/api/mcp-servers/${encodeURIComponent(getIdValue(id))}`, { method: 'DELETE' }),
    // Increment 2 (HTTP MCP OAuth, Task 6): produces a fresh connect action for a server already
    // in NeedsReauth (initial consent never finished, or a refresh failure).
    reconnect: (id: IdValue | string) =>
      request<ConnectActionDto>(`/api/mcp-servers/${encodeURIComponent(getIdValue(id))}/reconnect`, { method: 'POST' }),
    // "Auto-detect auth mode" feature: probed on the Add-HTTP-MCP-server form's Remote URL field
    // onBlur — classifies the endpoint's auth challenge without running full OAuth discovery/DCR.
    // Best-effort: the server never 500s here, always 200 with authMode 'none'|'oauth'|'unknown'.
    detectAuth: (remoteUrl: string) =>
      request<DetectAuthModeResponse>('/api/mcp-servers/detect-auth', { method: 'POST', json: { remoteUrl } }),
  },
  sessions: {
    list: async () => (await request<ConsumerWireDto<SessionDto>[]>('/api/sessions'))
      .map(normalizeConsumerId<SessionDto>),
  },
  auth: {
    signinOptions: async (signal: AbortSignal) => {
      const data = await request<{ workSignIn?: unknown } | null | undefined>('/api/auth/signin-options', {
        cache: 'no-store', redirect: 'error', expectedStatus: 200, referrerPolicy: 'no-referrer', signal,
      });
      return data?.workSignIn === true;
    },
    me: () => request<ProfileResponse>('/api/auth/me', { cache: 'no-store' }).then(normalizeProfile),
    updateMe: (body: { displayName: string }) =>
      request<ProfileResponse>('/api/auth/me', { method: 'PUT', json: body }).then(normalizeProfile),
    sessions: {
      list: () => request<Array<{ id: string; userAgent: string | null; createdFromIp: string | null; createdAt: string; lastUsedAt: string; expiresAt: string; current: boolean }>>('/api/auth/sessions'),
      revoke: (id: string) => request<void>(`/api/auth/sessions/${id}/revoke`, { method: 'POST' }),
      revokeOthers: () => request<void>('/api/auth/sessions/revoke-others', { method: 'POST' }),
    },
    email: {
      change: (body: { newEmail: string }) =>
        request<void>('/api/auth/email/change', { method: 'POST', json: body }),
      confirm: async (body: { token: string }) => {
        const result = await request<AccountEmailResponse | undefined>('/api/auth/email/change/confirm', { method: 'POST', json: body });
        return result && { primaryEmail: accountEmail(result) };
      },
    },
    signout: () => request<void>('/api/auth/signout', { method: 'POST' }),
    requestMagicLink: (email: string, returnUrl?: string) =>
      request<void>('/signin/magic-link', { method: 'POST', json: { email, returnUrl } }),
    pendingLink: {
      read: (attempt: string | null, signal: AbortSignal) =>
        request<{ provider: string; email: string; displayName: string | null; returnUrl?: string | null; promptId?: string | null }>('/api/auth/pending-link', {
          headers: pendingLinkHeaders(attempt), cache: 'no-store', redirect: 'error', signal,
        }),
      confirm: async (attempt: string | null, promptId?: string | null) => {
        try {
          return await request<{ workReturnUrl?: unknown } | undefined>('/api/auth/pending-link/confirm', {
            method: 'POST', headers: pendingLinkHeaders(attempt, promptId), cache: 'no-store', redirect: 'error',
          });
        } catch (error) {
          // An unreadable JSON success response may follow a completed link.
          // Ask the user to restart the app connection instead of retrying it.
          if (attempt && error instanceof SyntaxError) return undefined;
          throw error;
        }
      },
      cancel: (attempt: string | null, promptId?: string | null) => request<void>('/api/auth/pending-link/cancel', {
        method: 'POST', headers: pendingLinkHeaders(attempt, promptId), cache: 'no-store', redirect: 'error',
      }),
    },
  },
  organizationSharing: {
    overview: (signal: AbortSignal) => request<OrganizationSharingDto>(ORGANIZATION_SHARING_PATH, {
      cache: 'no-store', signal,
    }),
    enable: (id: string, body: SharingOperationIdentity & SharingOrganizationChoice) =>
      postSharingCommand(`/spaces/${encodeURIComponent(id)}/enable`, body),
    disable: (id: string, body: SharingOperationIdentity & SharingBinding) =>
      postSharingCommand(`/spaces/${encodeURIComponent(id)}/disable`, body),
    invite: (id: string, body: SharingOperationIdentity & SharingBinding & { recipientId: string }) =>
      postSharingCommand(`/spaces/${encodeURIComponent(id)}/invite`, body),
    respond: (id: string, action: 'accept' | 'decline' | 'revoke', body: SharingOperationIdentity) =>
      postSharingCommand(`/invitations/${encodeURIComponent(id)}/${action}`, body),
    removals: {
      list: (scope: SharingRemovalScope, after: string | null, signal: AbortSignal) =>
        readSharingRemovals<SharingRemovalPage>(scope, null, after, signal),
      details: (scope: SharingRemovalScope, assignmentId: string, after: string | null, signal: AbortSignal) =>
        readSharingRemovals<SharingRemovalDetailsPage>(scope, assignmentId, after, signal),
    },
    employeeAccess: {
      read: (scope: EmployeeAccessScope, signal: AbortSignal, directoryOffset?: number) => {
        const params = new URLSearchParams({ accountId: scope.accountId });
        if (directoryOffset !== undefined) params.set('directoryOffset', String(directoryOffset));
        return request<EmployeeAccessDto>(`${ORGANIZATION_SHARING_PATH}${employeeAccessPath(scope)}?${params}`, {
          signal, cache: 'no-store', redirect: 'error', expectedStatus: 200,
        });
      },
      update: (scope: EmployeeAccessScope, action: 'pause' | 'resume', body: SharingOperationIdentity & { version: string }) =>
        postSharingCommand(`${employeeAccessPath(scope)}/${action}`, body),
    },
    employeeGrants: {
      list: (accountId: string, after: string | null, signal: AbortSignal) => {
        const params = new URLSearchParams({ accountId });
        if (after !== null) params.set('after', after);
        return request<EmployeeGrantPage>(`${ORGANIZATION_SHARING_PATH}/employee-grants?${params}`, {
          cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
        });
      },
      details: (accountId: string, activationId: string, grantId: string, signal: AbortSignal) => {
        const params = new URLSearchParams({ accountId, grantId });
        return request<EmployeeGrantDetails>(`${ORGANIZATION_SHARING_PATH}/employee-grants/${encodeURIComponent(activationId)}?${params}`, {
          cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
        });
      },
      byRequest: (accountId: string, requestId: string, signal: AbortSignal) => {
        const params = new URLSearchParams({ accountId });
        return request<EmployeeGrantByRequest>(`${ORGANIZATION_SHARING_PATH}/employee-grants/by-request/${encodeURIComponent(requestId)}?${params}`, {
          cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
        });
      },
      actions: (accountId: string, activationId: string, grantId: string, after: string | null, signal: AbortSignal) => {
        const params = new URLSearchParams({ accountId, grantId });
        if (after !== null) params.set('after', after);
        return request<EmployeeGrantActions>(`${ORGANIZATION_SHARING_PATH}/employee-grants/${encodeURIComponent(activationId)}/actions?${params}`, {
          headers: { 'X-Korat-Action-View': '2', 'X-Korat-Action-Fields': '1' },
          cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
        });
      },
      searchActions: (accountId: string, activationId: string, grantId: string, query: string | null, changesOnly: boolean, after: string | null, signal: AbortSignal) => {
        const params = new URLSearchParams({ accountId, grantId });
        return request<EmployeeGrantActions>(`${ORGANIZATION_SHARING_PATH}/employee-grants/${encodeURIComponent(activationId)}/actions/search?${params}`, {
          headers: { 'X-Korat-Action-View': '2', 'X-Korat-Action-Fields': '1' },
          method: 'POST', json: {
            ...(query === null ? {} : { query }), ...(changesOnly ? { changesOnly: true } : {}),
            ...(after === null ? {} : { after }),
          },
          cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
        });
      },
    },
    serviceRequests: {
      list: (signal: AbortSignal) => request<ServiceRequestsDto>(SERVICE_REQUESTS_PATH, {
        cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
      }),
      update: (id: string, action: ServiceRequestAction, json: { accountId: string; version: string }) =>
        request<void>(`${SERVICE_REQUESTS_PATH}/${encodeURIComponent(id)}/${action}`, {
          method: 'POST', json, redirect: 'error', expectedStatus: 204,
        }),
    },
    services: {
      list: (signal: AbortSignal) => request<SharedServicesDto>(SHARED_SERVICES_PATH, {
        cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
      }),
      listing: (id: string, signal: AbortSignal) =>
        request<SharedServiceListing>(`${SHARED_SERVICES_PATH}/${encodeURIComponent(id)}/listing`, {
          // Older Catalog tabs validate the original response shape strictly.
          headers: { 'X-Korat-Request-Guide': '1', 'X-Korat-Codex-Profile': '1' },
          cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
        }),
      assign: (body: SharingOperationIdentity & SharedServiceAssignment) =>
        postSharedServiceCommand('/assign', body),
      update: (id: string, action: SharedServiceAction, body: SharingOperationIdentity) =>
        postSharedServiceCommand(`/${encodeURIComponent(id)}/${action}`, body),
    },
  },
  cli: {
    approve: (userCode: string) =>
      request<void>('/api/auth/cli/approve', { method: 'POST', json: { user_code: userCode } }),
    deny: (userCode: string) =>
      request<void>('/api/auth/cli/deny', { method: 'POST', json: { user_code: userCode } }),
    tokens: {
      list: () => request<CliTokenDto[]>('/api/cli/tokens'),
      revoke: (id: string) => request<void>(`/api/cli/tokens/${id}/revoke`, { method: 'POST' }),
    },
  },
};

function employeeAccessPath({ organizationId, memberId }: EmployeeAccessScope) {
  return `/organizations/${encodeURIComponent(organizationId)}/members/${encodeURIComponent(memberId)}/access`;
}

function postSharingCommand(path: string, json: SharingOperationIdentity) {
  return request<void>(`${ORGANIZATION_SHARING_PATH}${path}`, {
    method: 'POST', json, redirect: 'error', expectedStatus: 204,
  });
}

function readSharingRemovals<T>(
  { bindingId, accountId, organizationId, spaceId }: SharingRemovalScope,
  assignmentId: string | null,
  after: string | null,
  signal: AbortSignal,
) {
  const bindingPath = `${ORGANIZATION_SHARING_PATH}/removals/${encodeURIComponent(bindingId)}`;
  const path = assignmentId === null ? bindingPath : `${bindingPath}/${encodeURIComponent(assignmentId)}`;
  const params = new URLSearchParams({ accountId, organizationId, spaceId });
  if (after !== null) params.set('after', after);
  return request<T>(`${path}?${params}`, {
    cache: 'no-store', redirect: 'error', expectedStatus: 200, signal,
  });
}

function postSharedServiceCommand(path: string, json: SharingOperationIdentity) {
  return request<void>(`${SHARED_SERVICES_PATH}${path}`, {
    method: 'POST', json, redirect: 'error', expectedStatus: 204,
  });
}
