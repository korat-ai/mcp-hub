import { afterEach, describe, it, expect, vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryHistory, createRootRoute, createRoute, createRouter, RouterProvider } from '@tanstack/react-router';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ConnectAgentModal } from '@/routes/servers.how_to_connect';
import { setLanguage } from '@/i18n';
import { catalogMessages } from '@/i18n/catalog';
import { serversMessages } from '@/i18n/servers';
import { queryKeys } from '@/lib/queryKeys';
import { toastReceipt } from '@/lib/toast';

vi.mock('@/lib/toast', () => ({ toastReceipt: vi.fn() }));

function mount(populated = false) {
  const client = new QueryClient();
  function space(id: string, populated = false) {
    client.setQueryData(queryKeys.space.all, {
      id: { value: id }, displayName: 'Project ' + id, mcpServers: populated ? [{ id: 'docs' }] : [],
      nodes: [], pendingAccessRequests: [],
    });
  }
  space('alpha', populated);
  const root = createRootRoute();
  const routes = ['/servers/how_to_connect', '/servers', '/grants', '/connected-apps', '/'].map(path =>
    createRoute({ getParentRoute: () => root, path,
      component: path === '/servers/how_to_connect' ? ConnectAgentModal : () => <div>{path}</div> }));
  const router = createRouter({
    basepath: '/app',
    history: createMemoryHistory({ initialEntries: ['/app/servers/how_to_connect'] }),
    routeTree: root.addChildren(routes),
  });
  render(<QueryClientProvider client={client}><RouterProvider router={router} /></QueryClientProvider>);
  return space;
}

afterEach(() => {
  act(() => setLanguage('auto'));
});

describe('Space connection wizard', () => {
  it('shows the personal setup choice before copying in both client tabs and updates it with the locale', async () => {
    setLanguage('en');
    const user = userEvent.setup();
    mount();
    const t = catalogMessages.en;
    const choice = await screen.findByText(t.personalSetupChoice);
    expect(screen.getByRole('checkbox', { name: serversMessages.en.useSpaceAddress })).not.toBeChecked();
    expect(screen.getByText(serversMessages.en.chooseSpaceOnSignIn)).toBeInTheDocument();
    const copyUrl = screen.getByRole('button', { name: 'Copy URL' });
    expect(choice.compareDocumentPosition(copyUrl)).toBe(Node.DOCUMENT_POSITION_FOLLOWING);
    await user.click(copyUrl);
    expect(await navigator.clipboard.readText()).toBe(location.origin + '/mcp');
    await user.click(screen.getByRole('button', { name: t.otherClients }));
    for (const locale of ['ru', 'es'] as const) {
      act(() => setLanguage(locale));
      const translated = catalogMessages[locale];
      expect(screen.getByRole('button', { name: translated.otherClients })).toHaveAttribute('aria-pressed', 'true');
      const copyJson = screen.getByRole('button', { name: translated.copy.replace('{format}', 'JSON') });
      const addressChoice = screen.getByRole('checkbox', { name: serversMessages[locale].useSpaceAddress });
      expect(addressChoice).not.toBeChecked();
      expect(screen.getByText(serversMessages[locale].chooseSpaceOnSignIn)).toBeInTheDocument();
      expect(screen.getByText(translated.signInInstruction)).toBeInTheDocument();
      await user.click(copyJson);
      expect(JSON.parse(await navigator.clipboard.readText())).toEqual({
        mcpServers: { korat: { type: 'http', url: location.origin + '/mcp' } },
      });
      await user.click(addressChoice);
      expect(addressChoice).toBeChecked();
      expect(screen.queryByText(serversMessages[locale].chooseSpaceOnSignIn)).not.toBeInTheDocument();
      await user.click(copyJson);
      expect(JSON.parse(await navigator.clipboard.readText())).toEqual({
        mcpServers: { korat: { type: 'http', url: location.origin + '/mcp/alpha' } },
      });
      await user.click(addressChoice);
      expect(screen.getByText(translated.personalSetupChoice).compareDocumentPosition(copyJson))
        .toBe(Node.DOCUMENT_POSITION_FOLLOWING);
      expect(screen.queryByText(translated.requestGuideCodex)).toBeNull();
    }
  });

  it('copies the common endpoint with distinct TOML names as the active Space changes', async () => {
    const user = userEvent.setup();
    const space = mount();
    expect(await screen.findByText('Project alpha')).toBeInTheDocument();
    expect(screen.getByText(/no servers yet/)).toBeInTheDocument();
    expect(screen.getByText(/separate permission/)).toBeInTheDocument();
    await user.click(screen.getByText('Configure with TOML instead'));
    await user.click(screen.getByRole('button', { name: 'Copy TOML' }));
    expect(await navigator.clipboard.readText()).toBe(
      `[mcp_servers.korat_alpha]\nurl = "${location.origin}/mcp"`);
    act(() => space('beta-2', true));
    expect(await screen.findByText('Project beta-2')).toBeInTheDocument();
    expect(screen.queryByText(/no servers yet/)).not.toBeInTheDocument();
    expect(screen.queryByText(/alpha/)).not.toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Copy TOML' }));
    expect(await navigator.clipboard.readText()).toBe(
      `[mcp_servers.korat_beta-2]\nurl = "${location.origin}/mcp"`);
    await user.click(screen.getByRole('button', { name: 'Other MCP clients' }));
    await user.click(screen.getByRole('button', { name: 'Copy JSON' }));
    expect(JSON.parse(await navigator.clipboard.readText())).toEqual({
      mcpServers: { korat: { type: 'http', url: location.origin + '/mcp' } },
    });
  });

  it.each([false, true])('switches URL, TOML and JSON explicitly (populated=%s)', async populated => {
    setLanguage('en');
    const user = userEvent.setup();
    const space = mount(populated);
    const t = catalogMessages.en;
    const messages = serversMessages.en;
    const commonEndpoint = location.origin + '/mcp';
    const copy = async (format: 'URL' | 'TOML' | 'JSON') => {
      await user.click(screen.getByRole('button', { name: t.copy.replace('{format}', format) }));
      return navigator.clipboard.readText();
    };

    await screen.findByText('Project alpha');
    const checkbox = screen.getByRole('checkbox', { name: messages.useSpaceAddress });
    expect(checkbox).not.toBeChecked();
    expect(screen.getByText(messages.chooseSpaceOnSignIn)).toBeInTheDocument();
    expect(screen.getByText(t.signInInstruction)).toBeInTheDocument();
    expect(await copy('URL')).toBe(commonEndpoint);
    await user.click(screen.getByText(t.tomlOption));
    expect(await copy('TOML')).toBe(`[mcp_servers.korat_alpha]\nurl = "${commonEndpoint}"`);

    await user.click(checkbox);
    expect(checkbox).toBeChecked();
    expect(screen.queryByText(messages.chooseSpaceOnSignIn)).not.toBeInTheDocument();
    expect(screen.getByText(t.signInInstruction)).toBeInTheDocument();
    expect(await copy('URL')).toBe(commonEndpoint + '/alpha');
    expect(await copy('TOML')).toBe(`[mcp_servers.korat_alpha]\nurl = "${commonEndpoint}/alpha"`);

    act(() => space('beta/2 ?', true));
    await screen.findByText('Project beta/2 ?');
    expect(screen.queryByText(/alpha/)).not.toBeInTheDocument();
    expect(screen.getByRole('checkbox', { name: messages.useSpaceAddress })).toBeChecked();
    const scopedEndpoint = commonEndpoint + '/beta%2F2%20%3F';
    expect(await copy('URL')).toBe(scopedEndpoint);
    expect(await copy('TOML')).toBe(`[mcp_servers.korat_beta_2__]\nurl = "${scopedEndpoint}"`);

    await user.click(screen.getByRole('button', { name: t.otherClients }));
    expect(JSON.parse(await copy('JSON'))).toEqual({
      mcpServers: { korat: { type: 'http', url: scopedEndpoint } },
    });
    await user.click(screen.getByRole('checkbox', { name: messages.useSpaceAddress }));
    expect(screen.getByRole('checkbox', { name: messages.useSpaceAddress })).not.toBeChecked();
    expect(screen.getByText(messages.chooseSpaceOnSignIn)).toBeInTheDocument();
    expect(JSON.parse(await copy('JSON'))).toEqual({
      mcpServers: { korat: { type: 'http', url: commonEndpoint } },
    });
    await user.click(screen.getByRole('button', { name: 'Codex' }));
    expect(await copy('URL')).toBe(commonEndpoint);
    await user.click(screen.getByText(t.tomlOption));
    expect(await copy('TOML')).toBe(`[mcp_servers.korat_beta_2__]\nurl = "${commonEndpoint}"`);
  });

  it('points to the actual request, app and grant routes, and reports denied clipboard access', async () => {
    const user = userEvent.setup();
    mount();
    const url = await screen.findByRole('button', { name: 'Copy URL' });
    expect(screen.getByRole('link', { name: 'Pending requests' })).toHaveAttribute('href', '/app/');
    expect(screen.getByRole('link', { name: /disconnect apps/ })).toHaveAttribute('href', '/app/connected-apps');
    expect(screen.getByRole('link', { name: /revoke permissions/ })).toHaveAttribute('href', '/app/grants');
    vi.spyOn(navigator.clipboard, 'writeText').mockRejectedValueOnce(new Error('unavailable'));
    await user.click(url);
    expect(toastReceipt).toHaveBeenLastCalledWith('bad', 'Could not copy', 'URL');
  });
});
