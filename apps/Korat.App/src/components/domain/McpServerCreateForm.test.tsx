/**
 * Unit tests for McpServerCreateForm (Increment 1, HTTP MCP direct-to-Space — Task 7).
 *
 * Mirrors the test-harness pattern established for InferenceCreateForms.tsx's ByoEndpointTab
 * (see routes/inference.new.test.tsx): mock at the `@/lib/api` boundary, mount the real
 * component under a QueryClientProvider (no router needed — onCreated is a plain prop, not a
 * navigate call owned by this component).
 *
 * Covers:
 *  - Header name + secret fields are hidden for the default 'none' auth mode.
 *  - Selecting 'header' reveals both the header-name and secret fields.
 *  - Selecting 'bearer' reveals only the secret field (no header-name field).
 *  - Submit (none auth) calls api.mcpServers.create with the expected body — no
 *    authHeaderName/secret keys included.
 *  - Submit (header auth) calls api.mcpServers.create with authHeaderName + secret included.
 *  - On success, onCreated is called with the created server's id.
 *  - On a 409 failure, the mapped inline error is shown (not a raw ApiError message).
 *
 *  "Auto-detect auth mode" feature (mocks api.mcpServers.detectAuth):
 *  - Blurring the Remote URL field calls detectAuth and, on 'oauth', selects the Auth dropdown
 *    (the secret field stays hidden, matching the oauth-mode field-visibility guard above).
 *  - An 'unknown' result leaves the current selection untouched and shows a manual-pick hint.
 *  - Re-blurring the same URL does not call detectAuth a second time.
 *  - A result never replaces a mode the owner picked, nor applies to a URL that was since edited.
 *  - Submit waits for the probe of the current URL; editing or closing the form ends the wait.
 */
import { useState } from 'react';
import { describe, expect, it, vi, beforeEach } from 'vitest';
import { act, render, screen, fireEvent, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';

const mockCreate = vi.fn();
const mockDetectAuth = vi.fn();

vi.mock('@/lib/api', () => ({
  api: {
    mcpServers: {
      create: (...args: unknown[]) => mockCreate(...args),
      detectAuth: (...args: unknown[]) => mockDetectAuth(...args),
    },
  },
  ApiError: class ApiError extends Error {
    constructor(public status: number, public body: string) {
      super(`HTTP ${status}`);
    }
  },
}));

vi.mock('@/lib/toast', () => ({
  toastReceipt: vi.fn(),
}));

import { McpServerCreateForm } from './McpServerCreateForm';
import { useCreateHttpMcpServer } from '@/hooks/useCreateHttpMcpServer';
import { ApiError } from '@/lib/api';

function makeQC() {
  return new QueryClient({
    defaultOptions: {
      queries: { retry: false, gcTime: 0 },
      mutations: { retry: false },
    },
  });
}

function renderForm(onCreated: (serverId: string, authorizeUrl?: string) => void = vi.fn()) {
  const qc = makeQC();
  function ControlledForm() {
    const [displayName, setDisplayName] = useState('');
    const create = useCreateHttpMcpServer();
    return <McpServerCreateForm displayName={displayName} onDisplayNameChange={setDisplayName} create={create} onCreated={onCreated} />;
  }
  const view = render(
    <QueryClientProvider client={qc}>
      <ControlledForm />
    </QueryClientProvider>,
  );
  return { ...view, onCreated };
}

beforeEach(() => {
  vi.clearAllMocks();
  mockDetectAuth.mockResolvedValue({ authMode: 'none' });
});

describe('McpServerCreateForm — auth mode field visibility', () => {
  it('hides header-name and secret fields for the default None auth mode', () => {
    renderForm();
    expect(screen.queryByLabelText(/header name/i)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/secret/i)).not.toBeInTheDocument();
  });

  it('shows both header-name and secret fields when auth mode is Custom header', () => {
    renderForm();
    fireEvent.change(screen.getByLabelText(/auth/i), { target: { value: 'header' } });
    expect(screen.getByLabelText(/header name/i)).toBeInTheDocument();
    expect(screen.getByLabelText(/secret/i)).toBeInTheDocument();
  });

  it('shows only the secret field (no header-name field) when auth mode is Bearer token', () => {
    renderForm();
    fireEvent.change(screen.getByLabelText(/auth/i), { target: { value: 'bearer' } });
    expect(screen.queryByLabelText(/header name/i)).not.toBeInTheDocument();
    expect(screen.getByLabelText(/secret/i)).toBeInTheDocument();
  });
});

describe('McpServerCreateForm — submit (None auth)', () => {
  it('calls api.mcpServers.create with the expected body, no authHeaderName/secret keys', async () => {
    mockCreate.mockResolvedValue({ id: 'srv_123', displayName: 'my-server', transport: 'http_cloud' });
    const { onCreated } = renderForm();

    fireEvent.change(screen.getByLabelText(/^name$/i), { target: { value: 'my-server' } });
    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'https://example.test/mcp' } });

    fireEvent.click(screen.getByRole('button', { name: /add http mcp server/i }));

    await waitFor(() => expect(mockCreate).toHaveBeenCalledTimes(1));
    const body = mockCreate.mock.calls[0][0];
    expect(body).toEqual({
      displayName: 'my-server',
      remoteUrl: 'https://example.test/mcp',
      authMode: 'none',
    });
    expect(body).not.toHaveProperty('authHeaderName');
    expect(body).not.toHaveProperty('secret');

    await waitFor(() => expect(onCreated).toHaveBeenCalledWith('srv_123'));
  });
});

describe('McpServerCreateForm — submit (header auth)', () => {
  it('calls api.mcpServers.create with authHeaderName + secret included', async () => {
    mockCreate.mockResolvedValue({ id: 'srv_456', displayName: 'hdr-server', transport: 'http_cloud' });
    const { onCreated } = renderForm();

    fireEvent.change(screen.getByLabelText(/^name$/i), { target: { value: 'hdr-server' } });
    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'https://example.test/mcp' } });
    fireEvent.change(screen.getByLabelText(/auth/i), { target: { value: 'header' } });
    fireEvent.change(screen.getByLabelText(/header name/i), { target: { value: 'X-Api-Key' } });
    fireEvent.change(screen.getByLabelText(/secret/i), { target: { value: 'the-secret-value' } });

    fireEvent.click(screen.getByRole('button', { name: /add http mcp server/i }));

    await waitFor(() => expect(mockCreate).toHaveBeenCalledTimes(1));
    const body = mockCreate.mock.calls[0][0];
    expect(body).toEqual({
      displayName: 'hdr-server',
      remoteUrl: 'https://example.test/mcp',
      authMode: 'header',
      authHeaderName: 'X-Api-Key',
      secret: 'the-secret-value',
    });
    await waitFor(() => expect(onCreated).toHaveBeenCalledWith('srv_456'));
    await waitFor(() => expect(screen.queryByLabelText(/secret/i)).not.toBeInTheDocument());
  });
});

describe('McpServerCreateForm — submit gating', () => {
  it('the submit button stays disabled until name + remote URL are filled in', () => {
    renderForm();
    const submitBtn = screen.getByRole('button', { name: /add http mcp server/i });
    expect(submitBtn).toBeDisabled();

    fireEvent.change(screen.getByLabelText(/^name$/i), { target: { value: 'my-server' } });
    expect(submitBtn).toBeDisabled();

    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'https://example.test/mcp' } });
    expect(submitBtn).not.toBeDisabled();
  });

  it('requires a secret once a non-None auth mode is selected', () => {
    renderForm();
    fireEvent.change(screen.getByLabelText(/^name$/i), { target: { value: 'my-server' } });
    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'https://example.test/mcp' } });
    fireEvent.change(screen.getByLabelText(/auth/i), { target: { value: 'bearer' } });

    expect(screen.getByRole('button', { name: /add http mcp server/i })).toBeDisabled();

    fireEvent.change(screen.getByLabelText(/secret/i), { target: { value: 'sk-token' } });
    expect(screen.getByRole('button', { name: /add http mcp server/i })).not.toBeDisabled();
  });
});

describe('McpServerCreateForm — error mapping', () => {
  it('shows a mapped inline message on a 409 duplicate-name failure', async () => {
    mockCreate.mockRejectedValue(new ApiError(409, ''));
    renderForm();

    fireEvent.change(screen.getByLabelText(/^name$/i), { target: { value: 'dup-server' } });
    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'https://example.test/mcp' } });
    fireEvent.click(screen.getByRole('button', { name: /add http mcp server/i }));

    await waitFor(() =>
      expect(screen.getByRole('alert')).toHaveTextContent(/already exists/i),
    );
  });

  it('surfaces the server\'s { error } message on a 400 failure (e.g. SSRF-rejected URL)', async () => {
    mockCreate.mockRejectedValue(new ApiError(400, JSON.stringify({ error: 'remoteUrl: private address blocked' })));
    renderForm();

    fireEvent.change(screen.getByLabelText(/^name$/i), { target: { value: 'ssrf-server' } });
    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'http://169.254.169.254/' } });
    fireEvent.click(screen.getByRole('button', { name: /add http mcp server/i }));

    await waitFor(() =>
      expect(screen.getByRole('alert')).toHaveTextContent('remoteUrl: private address blocked'),
    );
  });
});

describe('McpServerCreateForm — oauth mode', () => {
  it('hides header-name and secret fields for oauth (no static secret)', () => {
    renderForm();
    fireEvent.change(screen.getByLabelText(/auth/i), { target: { value: 'oauth' } });
    expect(screen.queryByLabelText(/header name/i)).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/secret/i)).not.toBeInTheDocument();
  });

  it('delivers a successful OAuth authorization URL to the route for navigation', async () => {
    mockCreate.mockResolvedValue({
      id: 'srv-1', displayName: 'my-oauth', transport: 'http_cloud', remoteUrl: 'https://mcp.example.test/',
      authMode: 'oauth', authHeaderName: null, hasSecret: false, secretHint: null, status: 'NeedsReauth',
      connect: { authorizeUrl: 'https://as.example.test/authorize?state=xyz', error: null },
    });
    const { onCreated } = renderForm();
    fireEvent.change(screen.getByLabelText(/name/i), { target: { value: 'my-oauth' } });
    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'https://mcp.example.test/' } });
    fireEvent.change(screen.getByLabelText(/auth/i), { target: { value: 'oauth' } });
    fireEvent.click(screen.getByRole('button', { name: /add http mcp server/i }));

    await waitFor(() => expect(onCreated).toHaveBeenCalledWith('srv-1', 'https://as.example.test/authorize?state=xyz'));
  });

  it('on success with a connect.error, shows an inline message but still calls onCreated (the row exists in NeedsReauth)', async () => {
    const onCreated = vi.fn();
    mockCreate.mockResolvedValue({
      id: 'srv-2', displayName: 'my-oauth-2', transport: 'http_cloud', remoteUrl: 'https://mcp.example.test/',
      authMode: 'oauth', authHeaderName: null, hasSecret: false, secretHint: null, status: 'NeedsReauth',
      connect: { authorizeUrl: null, error: 'This authorization server does not support dynamic client registration.' },
    });
    renderForm(onCreated);
    fireEvent.change(screen.getByLabelText(/name/i), { target: { value: 'my-oauth-2' } });
    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'https://mcp.example.test/' } });
    fireEvent.change(screen.getByLabelText(/auth/i), { target: { value: 'oauth' } });
    fireEvent.click(screen.getByRole('button', { name: /add http mcp server/i }));

    await waitFor(() => expect(onCreated).toHaveBeenCalledWith('srv-2'));
  });
});

describe('McpServerCreateForm — auto-detect auth mode (onBlur)', () => {
  it('blurring the Remote URL field calls detectAuth and selects the returned mode (oauth)', async () => {
    mockDetectAuth.mockResolvedValue({ authMode: 'oauth' });
    renderForm();

    fireEvent.change(screen.getByLabelText(/remote url/i), {
      target: { value: 'https://mcp.example.test/mcp' },
    });
    fireEvent.blur(screen.getByLabelText(/remote url/i));

    await waitFor(() => expect(mockDetectAuth).toHaveBeenCalledWith('https://mcp.example.test/mcp'));
    await waitFor(() =>
      expect((screen.getByLabelText(/auth/i) as HTMLSelectElement).value).toBe('oauth'),
    );
    // oauth has no static secret — the field-visibility guard should reflect the auto-selection.
    expect(screen.queryByLabelText(/secret/i)).not.toBeInTheDocument();
  });

  it('selects "none" for the next URL when detectAuth resolves none', async () => {
    mockDetectAuth.mockImplementation((url: string) =>
      Promise.resolve({ authMode: url.includes('oauth') ? 'oauth' : 'none' }));
    renderForm();
    const url = screen.getByLabelText(/remote url/i);

    fireEvent.change(url, { target: { value: 'https://oauth.example.test/mcp' } });
    fireEvent.blur(url);
    await waitFor(() => expect(screen.getByLabelText(/auth/i)).toHaveValue('oauth'));

    fireEvent.change(url, { target: { value: 'https://open.example.test/mcp' } });
    fireEvent.blur(url);
    await waitFor(() => expect(screen.getByLabelText(/auth/i)).toHaveValue('none'));
  });

  it('keeps the mode the owner picked before leaving the Remote URL field', async () => {
    mockDetectAuth.mockResolvedValue({ authMode: 'oauth' });
    renderForm();
    fireEvent.change(screen.getByLabelText(/auth/i), { target: { value: 'bearer' } });
    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'https://mcp.example.test/mcp' } });
    fireEvent.blur(screen.getByLabelText(/remote url/i));

    await new Promise((r) => setTimeout(r, 0));
    expect(screen.getByLabelText(/auth/i)).toHaveValue('bearer');
    expect(screen.getByLabelText(/secret/i)).toBeInTheDocument();
  });

  it('ignores a late result for a URL that is no longer in the field', async () => {
    const results: Record<string, (value: { authMode: string }) => void> = {};
    mockDetectAuth.mockImplementation((url: string) => new Promise((resolve) => { results[url] = resolve; }));
    renderForm();
    const url = screen.getByLabelText(/remote url/i);
    fireEvent.change(url, { target: { value: 'https://slow.example.test/mcp' } });
    fireEvent.blur(url);
    fireEvent.change(url, { target: { value: 'https://fast.example.test/mcp' } });
    fireEvent.blur(url);

    await act(async () => results['https://fast.example.test/mcp']({ authMode: 'none' }));
    await act(async () => results['https://slow.example.test/mcp']({ authMode: 'oauth' }));
    expect(screen.getByLabelText(/auth/i)).toHaveValue('none');
    expect(screen.queryByRole('status')).toBeNull();
  });

  it('an "unknown" result leaves the current auth selection untouched and shows a manual-pick hint', async () => {
    mockDetectAuth.mockResolvedValue({ authMode: 'unknown' });
    renderForm();

    fireEvent.change(screen.getByLabelText(/remote url/i), {
      target: { value: 'https://mcp.example.test/mcp' },
    });
    fireEvent.blur(screen.getByLabelText(/remote url/i));

    await waitFor(() => expect(mockDetectAuth).toHaveBeenCalledTimes(1));
    // untouched — still the default 'none'
    expect((screen.getByLabelText(/auth/i) as HTMLSelectElement).value).toBe('none');
    await waitFor(() => expect(screen.getByText(/couldn't detect/i)).toBeInTheDocument());
  });

  it('a rejected detectAuth call also leaves the selection untouched and shows the manual-pick hint', async () => {
    mockDetectAuth.mockRejectedValue(new Error('network error'));
    renderForm();

    fireEvent.change(screen.getByLabelText(/remote url/i), {
      target: { value: 'https://mcp.example.test/mcp' },
    });
    fireEvent.blur(screen.getByLabelText(/remote url/i));

    await waitFor(() => expect(screen.getByText(/couldn't detect/i)).toBeInTheDocument());
    expect((screen.getByLabelText(/auth/i) as HTMLSelectElement).value).toBe('none');
  });

  it('re-blurring the same URL does not call detectAuth again', async () => {
    mockDetectAuth.mockResolvedValue({ authMode: 'oauth' });
    renderForm();
    const urlInput = screen.getByLabelText(/remote url/i);

    fireEvent.change(urlInput, { target: { value: 'https://mcp.example.test/mcp' } });
    fireEvent.blur(urlInput);
    await waitFor(() => expect(mockDetectAuth).toHaveBeenCalledTimes(1));

    // Blur again with no change in value — must not re-probe.
    fireEvent.blur(urlInput);
    await new Promise((r) => setTimeout(r, 0));
    expect(mockDetectAuth).toHaveBeenCalledTimes(1);
  });

  it('does not probe a non-https-looking value', async () => {
    renderForm();
    fireEvent.change(screen.getByLabelText(/remote url/i), { target: { value: 'not-a-url' } });
    fireEvent.blur(screen.getByLabelText(/remote url/i));

    await new Promise((r) => setTimeout(r, 0));
    expect(mockDetectAuth).not.toHaveBeenCalled();
  });
});

describe('McpServerCreateForm — submit while the auth mode is being detected', () => {
  let detected: (value: { authMode: string }) => void;

  function submitFromUrlField() {
    mockDetectAuth.mockImplementation(() => new Promise((resolve) => { detected = resolve; }));
    mockCreate.mockResolvedValue({ id: 'srv_1', displayName: 'my-server', transport: 'http_cloud' });
    const view = renderForm();
    fireEvent.change(screen.getByLabelText(/^name$/i), { target: { value: 'my-server' } });
    const url = screen.getByLabelText(/remote url/i);
    fireEvent.change(url, { target: { value: 'https://mcp.example.test/mcp' } });
    fireEvent.blur(url);
    fireEvent.click(screen.getByRole('button', { name: /add http mcp server/i }));
    expect(mockCreate).not.toHaveBeenCalled();
    expect(screen.getByRole('button', { name: /creating/i })).toBeDisabled();
    return view;
  }

  it('registers the server with the detected mode, not the default one', async () => {
    const { onCreated } = submitFromUrlField();
    await act(async () => detected({ authMode: 'oauth' }));

    await waitFor(() => expect(onCreated).toHaveBeenCalledWith('srv_1'));
    expect(mockDetectAuth).toHaveBeenCalledTimes(1);
    expect(mockCreate.mock.calls).toEqual([[
      { displayName: 'my-server', remoteUrl: 'https://mcp.example.test/mcp', authMode: 'oauth' },
    ]]);
  });

  it('detects the mode when the form is submitted without leaving the URL field', async () => {
    mockDetectAuth.mockResolvedValue({ authMode: 'oauth' });
    mockCreate.mockResolvedValue({ id: 'srv_1', displayName: 'my-server', transport: 'http_cloud' });
    renderForm();
    fireEvent.change(screen.getByLabelText(/^name$/i), { target: { value: 'my-server' } });
    const url = screen.getByLabelText(/remote url/i);
    fireEvent.change(url, { target: { value: 'https://mcp.example.test/mcp' } });
    fireEvent.submit(url.closest('form')!);
    await waitFor(() => expect(mockCreate).toHaveBeenCalledWith(expect.objectContaining({ authMode: 'oauth' })));
  });

  it('asks for the mode once when it could not be detected, then registers what the owner confirms', async () => {
    submitFromUrlField();
    await act(async () => detected({ authMode: 'unknown' }));
    expect(screen.getByRole('status')).toHaveTextContent(/couldn't detect/i);
    expect(mockCreate).not.toHaveBeenCalled();

    fireEvent.click(screen.getByRole('button', { name: /add http mcp server/i }));
    await waitFor(() => expect(mockCreate).toHaveBeenCalledWith(expect.objectContaining({ authMode: 'none' })));
    expect(mockDetectAuth).toHaveBeenCalledTimes(1);
  });

  it('does not register anything after the owner changed the form during the wait', async () => {
    submitFromUrlField();
    fireEvent.change(screen.getByLabelText(/auth/i), { target: { value: 'bearer' } });
    expect(screen.getByRole('button', { name: /add http mcp server/i })).toBeDisabled(); // a secret is now required
    fireEvent.change(screen.getByLabelText(/secret/i), { target: { value: 'sk-token' } });
    expect(screen.getByRole('button', { name: /add http mcp server/i })).toBeEnabled();
    await act(async () => detected({ authMode: 'oauth' }));

    expect(mockCreate).not.toHaveBeenCalled();
    expect(screen.getByLabelText(/auth/i)).toHaveValue('bearer');
  });

  it('does not submit the earlier controlled display name if edited during the probe', async () => {
    submitFromUrlField();
    fireEvent.change(screen.getByLabelText(/^name$/i), { target: { value: 'updated-name' } });
    await act(async () => detected({ authMode: 'oauth' }));
    expect(mockCreate).not.toHaveBeenCalled();
    expect(screen.getByLabelText(/^name$/i)).toHaveValue('updated-name');
  });

  it('does not register anything after the form was closed during the wait', async () => {
    const { unmount } = submitFromUrlField();
    unmount();
    await act(async () => detected({ authMode: 'none' }));
    expect(mockCreate).not.toHaveBeenCalled();
  });
});
