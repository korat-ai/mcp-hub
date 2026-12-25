import { createContext, useContext } from 'react';
import { useQuery } from '@tanstack/react-query';
import type { FetchStatus } from '@tanstack/react-query';
import { api, ApiError } from '@/lib/api';
import type { OrganizationSharingDto, SharingInvitationDto, SharingRemovalScope, SharingSpaceDto } from '@/types/api';

export function normalizeAccountId(value: string): string | undefined {
  const trimmed = value.trim();
  const isCompact = /^[0-9a-f]{32}$/i.test(trimmed);
  const isHyphenated = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(trimmed);
  if (!isCompact && !isHyphenated) return undefined;

  return trimmed.replaceAll('-', '').toLowerCase().replace(
    /^(.{8})(.{4})(.{4})(.{4})(.{12})$/,
    '$1-$2-$3-$4-$5',
  );
}

export function invitationIsExpired(invitation: SharingInvitationDto, now: number) {
  if (invitation.status !== 'pending') return false;
  const expires = Date.parse(invitation.expiresAt ?? '');
  return !Number.isFinite(expires) || expires <= now;
}

export function removalScopeKey({ accountId, organizationId, spaceId, bindingId }: SharingRemovalScope) {
  return [accountId, organizationId, spaceId, bindingId] as const;
}

export function removalScopeForSpace(
  accountId: string,
  organizations: OrganizationSharingDto['organizations'],
  { spaceId, organizationId, bindingId, needsReset }: SharingSpaceDto,
): SharingRemovalScope | undefined {
  if (needsReset || !organizationId || !bindingId || !organizations.some(({ id }) => id === organizationId)) return;
  return { accountId, organizationId, spaceId, bindingId };
}

export type ConfirmedRemoval = { scopeKey: string; assignmentId: string };

export function isTemporarySharingReadError(error: unknown) {
  if (error instanceof ApiError) {
    return error.status === 408 || error.status === 429 || (error.status >= 500 && error.status < 600);
  }
  // Browser fetch rejects with TypeError when the network request fails.
  return error instanceof TypeError;
}

export function useOrganizationSharing(accountId: string | undefined) {
  const expectedAccountId = accountId && normalizeAccountId(accountId);
  return useQuery({
    queryKey: ['organization-sharing', expectedAccountId],
    enabled: Boolean(expectedAccountId),
    queryFn: async ({ signal }) => {
      const overview = await api.organizationSharing.overview(signal);
      if (typeof overview?.accountId !== 'string' || normalizeAccountId(overview.accountId) !== expectedAccountId) {
        throw new ApiError(401, 'Account changed');
      }
      return overview;
    },
    retry: false,
    gcTime: 0,
    staleTime: 0,
  });
}

export const OrganizationSharingContext = createContext<{
  data: OrganizationSharingDto | undefined;
  error: Error | null;
  fetchStatus: FetchStatus;
  refresh: (options?: { cancelRefetch: boolean }) => Promise<unknown>;
} | null>(null);

export function useOrganizationSharingPage() {
  const state = useContext(OrganizationSharingContext);
  if (!state) throw new Error('Team sharing requires the Account layout');
  return state;
}
