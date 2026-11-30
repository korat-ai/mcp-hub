/** Space IDs are accepted by the server even before a slug is assigned. */
export function spaceMcpEndpoint(origin: string, spaceId: string): string {
  return new URL(`/mcp/${encodeURIComponent(spaceId)}`, origin).href;
}
