import type { SharedServiceListing } from '@/types/api';

export function verifiedRequestEndpoint(listing: SharedServiceListing) {
  const endpoint = listing.requestEndpoint;
  // Accept the server's exact address for this installation only. Never
  // normalize a different URL or derive an address from a personal Space.
  return window.location.protocol === 'https:' && endpoint === `${window.location.origin}/mcp`
    ? endpoint : undefined;
}
