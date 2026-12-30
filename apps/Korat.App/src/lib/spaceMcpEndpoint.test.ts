import { describe, expect, it } from 'vitest';
import { personalMcpEndpoint, spaceMcpEndpoint } from './spaceMcpEndpoint';

describe('spaceMcpEndpoint', () => {
  it('uses the app origin and current Space ID', () => {
    expect(spaceMcpEndpoint('https://hub.korat.ai', 'ab'.repeat(16)))
      .toBe(`https://hub.korat.ai/mcp/${'ab'.repeat(16)}`);
  });

  it('supports a local loopback development server', () => {
    expect(spaceMcpEndpoint('http://localhost:5191', 'local')).toBe('http://localhost:5191/mcp/local');
  });
});

it('encodes reserved characters in a Space-bound endpoint', () => {
  expect(spaceMcpEndpoint('https://hub.korat.ai', 'beta/2 ?')).toBe('https://hub.korat.ai/mcp/beta%2F2%20%3F');
});

describe('personalMcpEndpoint', () => {
  it.each(['https://hub.korat.ai', 'http://localhost:5191'])('uses the root MCP path at %s', origin => {
    expect(personalMcpEndpoint(origin)).toBe(origin + '/mcp');
  });
});
