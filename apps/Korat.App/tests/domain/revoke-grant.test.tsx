import { describe, expect, it, vi } from 'vitest';
import { useState } from 'react';
import { render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider, useQuery, useQueryClient } from '@tanstack/react-query';
import userEvent from '@testing-library/user-event';
import { http, HttpResponse } from 'msw';
import { server } from '../setup';
import { ConfirmDialog } from '@/components/domain/ConfirmDialog';
import { captureRevokeReceiptOwner, useRevokeGrant } from '@/hooks/useRevokeGrant';
import { queryKeys } from '@/lib/queryKeys';
import type { MeDto, SpaceDto } from '@/types/api';

// Stub next-themes for Toaster's useTheme dependency.
vi.mock('next-themes', () => ({ useTheme: () => ({ theme: 'light' }) }));

const { Toaster } = await import('@/components/ui/sonner');

const userId = '22000000-1111-4111-a111-111111111111';
const me: MeDto = {
  userId, primaryEmail: 'fixture@example.test', displayName: null, pendingEmailChange: null,
};
const space: SpaceDto = {
  id: { value: 'fixture-space' }, viewerId: userId, displayName: 'Fixture',
  nodes: [], mcpServers: [], pendingAccessRequests: [],
};

function Harness() {
  const [open, setOpen] = useState(true);
  useQuery({ queryKey: queryKeys.auth.me(), queryFn: async () => me, initialData: me, staleTime: Infinity });
  useQuery({ queryKey: queryKeys.space.all, queryFn: async () => space, initialData: space, staleTime: Infinity });
  const revoke = useRevokeGrant();
  const client = useQueryClient();
  return (
    <>
      <ConfirmDialog
        open={open}
        onOpenChange={setOpen}
        title="Revoke @anya's access to slack?"
        description="This stops new sessions immediately."
        confirmLabel="Revoke"
        destructive
        isPending={revoke.isPending}
        onConfirm={() =>
          revoke.mutate({
            grantId: 'g1', agentName: '@anya', serverName: 'slack',
            isReceiptOwnerCurrent: captureRevokeReceiptOwner(client),
          })
        }
      />
      <Toaster />
    </>
  );
}

function renderHarness() {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(<QueryClientProvider client={client}><Harness /></QueryClientProvider>);
}

describe('ConfirmDialog + useRevokeGrant', () => {
  it('confirm click fires receipt toast', async () => {
    server.use(
      http.post('/api/grants/g1/revoke', () => new HttpResponse(null, { status: 204 })),
    );
    const user = userEvent.setup();
    renderHarness();
    const revokeBtn = await screen.findByRole('button', { name: /^revoke$/i });
    await user.click(revokeBtn);
    await waitFor(() =>
      expect(screen.getByText(/permission revoked/i)).toBeInTheDocument(),
    );
    expect(screen.getByText(/@anya → slack/)).toBeInTheDocument();
  });

  it('Cancel button stays enabled while mutation is pending', async () => {
    // Keep the POST hanging so isPending stays true.
    let releasePost: () => void = () => undefined;
    const inflight = new Promise<void>((resolve) => {
      releasePost = resolve;
    });
    server.use(
      http.post('/api/grants/g1/revoke', async () => {
        await inflight;
        return new HttpResponse(null, { status: 204 });
      }),
    );

    const user = userEvent.setup();
    renderHarness();

    // Click Revoke to start the mutation.
    const revokeBtn = await screen.findByRole('button', { name: /^revoke$/i });
    await user.click(revokeBtn);

    // While pending, the Revoke button disables but Cancel stays enabled.
    await waitFor(() => expect(revokeBtn).toBeDisabled());
    const cancelBtn = screen.getByRole('button', { name: /cancel/i });
    expect(cancelBtn).toBeEnabled();

    // Release the stuck mutation so the test cleans up cleanly.
    releasePost();
  });
});
