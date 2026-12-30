/** Personal connections can choose one Space during sign-in on this Hub. */
export function personalMcpEndpoint(origin: string): string {
  return new URL('/mcp', origin).href;
}

/** Space IDs are accepted by the server even before a slug is assigned. */
export function spaceMcpEndpoint(origin: string, spaceId: string): string {
  return new URL(`/mcp/${encodeURIComponent(spaceId)}`, origin).href;
}
