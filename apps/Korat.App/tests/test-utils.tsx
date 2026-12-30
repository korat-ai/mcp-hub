import type { ReactNode } from 'react';
import { onTestFinished, vi } from 'vitest';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

/**
 * Wrap a tree in a fresh QueryClient with retry/refetch disabled — guarantees
 * tests don't share cache state or fire background refetches between assertions.
 */
export function withQueryClient(children: ReactNode) {
  const qc = new QueryClient({
    defaultOptions: {
      queries: { retry: false },
      mutations: { retry: false },
    },
  });
  return <QueryClientProvider client={qc}>{children}</QueryClientProvider>;
}

/** jsdom cannot load another page. Returns what the console asked the browser to load instead. */
export function catchPageLoads() {
  const original = window.location;
  const replace = vi.fn<(url: string) => void>();
  const set = (value: unknown) =>
    Object.defineProperty(window, 'location', { configurable: true, writable: true, value });
  set({ ...original, replace });
  onTestFinished(() => { set(original); });
  return replace.mock.calls;
}
