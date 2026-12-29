import { describe, it, expect, beforeEach, afterEach } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { setLanguage } from '@/i18n';
import {
  StatusBadge,
  ServerAvailabilityBadge,
  AccessRequestStatusBadge,
  NodeStatusBadge,
  McpServerStatusBadge,
  GrantStatusBadge,
  SessionStatusBadge,
} from './StatusBadges';

beforeEach(() => setLanguage('en'));
afterEach(() => act(() => setLanguage('auto')));

async function hoverTooltip(label: string) {
  await userEvent.setup().hover(screen.getByText(label));
  return screen.findByRole('tooltip');
}

// ---------------------------------------------------------------------------
// StatusBadge (base)
// ---------------------------------------------------------------------------

describe('StatusBadge', () => {
  it('renders the label', () => {
    render(<StatusBadge tone="good" label="available" />);
    expect(screen.getByText('available')).toBeInTheDocument();
  });

  it('does not render a tooltip when no tooltip prop is given', async () => {
    render(<StatusBadge tone="idle" label="disabled" />);
    await userEvent.setup().hover(screen.getByText('disabled'));
    expect(screen.queryByRole('tooltip')).toBeNull();
  });

  it('renders tooltip content when tooltip prop is provided and the badge is hovered', async () => {
    render(<StatusBadge tone="warn" label="unavailable" tooltip="Run korat service reinstall" />);
    expect(screen.queryByRole('tooltip')).toBeNull();
    expect(await hoverTooltip('unavailable')).toHaveTextContent(
      'Run korat service reinstall',
    );
  });

  it('wraps badge in TooltipTrigger when tooltip prop is provided', () => {
    render(<StatusBadge tone="good" label="ok" tooltip="All good" />);
    expect(screen.getByText('ok')).toHaveAttribute('data-slot', 'tooltip-trigger');
  });
});

// ---------------------------------------------------------------------------
// ServerAvailabilityBadge — explicitly requested in #107
// ---------------------------------------------------------------------------

describe('ServerAvailabilityBadge', () => {
  it.each([
    ['Available',   /✅ Available/],
    ['Unavailable', /⏸ Unavailable/],
    ['Disabled',    /⛔ Disabled/],
  ] as const)('%s renders label and tooltip', async (availability, tipPattern) => {
    render(<ServerAvailabilityBadge availability={availability} />);
    // CSS `lowercase` is visual-only; DOM text node retains original casing.
    expect(screen.getByText(availability)).toBeInTheDocument();
    expect(await hoverTooltip(availability)).toHaveTextContent(tipPattern);
  });

  it('Available tooltip mentions publisher runtime being online', async () => {
    render(<ServerAvailabilityBadge availability="Available" />);
    expect(await hoverTooltip('Available')).toHaveTextContent(/publisher runtime is online/i);
  });

  it('Unavailable tooltip mentions korat service reinstall', async () => {
    render(<ServerAvailabilityBadge availability="Unavailable" />);
    expect(await hoverTooltip('Unavailable')).toHaveTextContent(/korat service reinstall/i);
  });

  it('Disabled tooltip mentions administratively disabled', async () => {
    render(<ServerAvailabilityBadge availability="Disabled" />);
    expect(await hoverTooltip('Disabled')).toHaveTextContent(/administratively disabled/i);
  });

  it('renders the NeedsReauth badge', () => {
    render(<ServerAvailabilityBadge availability="NeedsReauth" />);
    expect(screen.getByText('Needs reauthorization')).toHaveAttribute('data-slot', 'tooltip-trigger');
  });
});

// ---------------------------------------------------------------------------
// AccessRequestStatusBadge — explicitly requested in #107
// ---------------------------------------------------------------------------

describe('AccessRequestStatusBadge', () => {
  it.each([
    ['Pending',  /waiting for a space owner/i],
    ['Approved', /active permission exists/i],
    ['Denied',   /space owner rejected/i],
    ['Expired',  /not acted on in time/i],
    ['Canceled', /withdrew this access request/i],
  ] as const)('%s renders label and tooltip', async (status, tipPattern) => {
    render(<AccessRequestStatusBadge status={status} />);
    // CSS `lowercase` is visual-only; DOM text node retains original casing.
    expect(screen.getByText(status)).toBeInTheDocument();
    expect(await hoverTooltip(status)).toHaveTextContent(tipPattern);
  });
});

// ---------------------------------------------------------------------------
// NodeStatusBadge
// ---------------------------------------------------------------------------

describe('NodeStatusBadge', () => {
  it('Online tooltip mentions heartbeating', async () => {
    render(<NodeStatusBadge status="Online" />);
    expect(await hoverTooltip('Online')).toHaveTextContent(/heartbeating/i);
  });

  it('Offline tooltip mentions korat service reinstall', async () => {
    render(<NodeStatusBadge status="Offline" />);
    expect(await hoverTooltip('Offline')).toHaveTextContent(/korat service reinstall/i);
  });
});

// ---------------------------------------------------------------------------
// McpServerStatusBadge
// ---------------------------------------------------------------------------

describe('McpServerStatusBadge', () => {
  it('Published tooltip mentions publisher runtime availability', async () => {
    render(<McpServerStatusBadge status="Published" />);
    expect(await hoverTooltip('Published')).toHaveTextContent(/publisher runtime is online/i);
  });

  it('Disabled tooltip mentions administratively disabled', async () => {
    render(<McpServerStatusBadge status="Disabled" />);
    expect(await hoverTooltip('Disabled')).toHaveTextContent(/administratively disabled/i);
  });

  it('Unavailable tooltip mentions korat service reinstall', async () => {
    render(<McpServerStatusBadge status="Unavailable" />);
    expect(await hoverTooltip('Unavailable')).toHaveTextContent(/korat service reinstall/i);
  });

  it('NeedsReauth tooltip explains that OAuth must be authorized again', async () => {
    render(<McpServerStatusBadge status="NeedsReauth" />);
    expect(await hoverTooltip('NeedsReauth')).toHaveTextContent(/OAuth reauthorization/i);
  });
});

// ---------------------------------------------------------------------------
// GrantStatusBadge
// ---------------------------------------------------------------------------

describe('GrantStatusBadge', () => {
  it('Active tooltip mentions permission to connect', async () => {
    render(<GrantStatusBadge status="Active" />);
    expect(await hoverTooltip('Active')).toHaveTextContent(/consumer may connect/i);
  });

  it('Revoked tooltip mentions new access request', async () => {
    render(<GrantStatusBadge status="Revoked" />);
    expect(await hoverTooltip('Revoked')).toHaveTextContent(/Approve a new access request/i);
  });
});

// ---------------------------------------------------------------------------
// SessionStatusBadge
// ---------------------------------------------------------------------------

describe('SessionStatusBadge', () => {
  it.each([
    ['Opening', /being established/i],
    ['Active',  /exchanging messages/i],
    ['Closing', /shutting down/i],
    ['Failed',  /terminated unexpectedly/i],
    ['Denied',  /did not have an active permission/i],
  ] as const)('%s has the correct tooltip', async (status, tipPattern) => {
    render(<SessionStatusBadge status={status} />);
    expect(await hoverTooltip(status)).toHaveTextContent(tipPattern);
  });

  const localizations = [
    ['Closed', 'Closed', 'Session has ended.', 'Закрыт', 'Сеанс завершён.', 'Cerrada', 'La sesión ha finalizado.'],
    ['Stale', 'Stale', 'Could not confirm that all participants are online.', 'Нет связи', 'Не удалось подтвердить связь со всеми участниками.', 'Sin actividad', 'No se ha podido confirmar que todos los participantes estén en línea.'],
  ] as const;

  it.each(localizations)('%s shows the factual tooltip on hover in every locale', async (
    status, enLabel, enHint, ruLabel, ruHint, esLabel, esHint,
  ) => {
    const cases = [
      ['en', enLabel, enHint],
      ['ru', ruLabel, ruHint],
      ['es', esLabel, esHint],
    ] as const;
    for (const [language, label, hint] of cases) {
      setLanguage(language);
      const view = render(<SessionStatusBadge status={status} />);
      expect(screen.queryByRole('tooltip')).toBeNull();
      const tooltip = await hoverTooltip(label);
      expect(tooltip.textContent).toBe(hint);
      expect(tooltip.closest('[data-slot="tooltip-content"]')).toBeVisible();
      view.unmount();
    }
  });

  it.each(localizations)('%s gives a factual tooltip even when the language changes during hover', async (
    status, enLabel, enHint, ruLabel, ruHint, esLabel, esHint,
  ) => {
    render(<SessionStatusBadge status={status} />);
    const tooltip = await hoverTooltip(enLabel);
    expect(tooltip.textContent).toBe(enHint);
    expect(tooltip.closest('[data-slot="tooltip-content"]')).toBeVisible();

    act(() => setLanguage('ru'));
    expect(screen.getByText(ruLabel)).toBeVisible();
    expect(screen.getByRole('tooltip').textContent).toBe(ruHint);

    act(() => setLanguage('es'));
    expect(screen.getByText(esLabel)).toBeVisible();
    expect(screen.getByRole('tooltip').textContent).toBe(esHint);
  });
});

// ---------------------------------------------------------------------------
// InferenceStatusBadge
// ---------------------------------------------------------------------------

