import { describe, expect, it } from 'vitest';
import { spaceMcpEndpoint } from './spaceMcpEndpoint';

describe('spaceMcpEndpoint', () => {
  it('uses the app origin and current Space ID', () => {
    expect(spaceMcpEndpoint('https://hub.korat.ai', 'ab'.repeat(16)))
      .toBe(`https://hub.korat.ai/mcp/${'ab'.repeat(16)}`);
  });

  it('supports a local loopback development server', () => {
    expect(spaceMcpEndpoint('http://localhost:5191', 'local')).toBe('http://localhost:5191/mcp/local');
  });
});
