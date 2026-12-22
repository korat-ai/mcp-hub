/** Static sign-in illustration. No connected apps or live activity are implied. */
export function HubDiagram() {
  return (
    <svg className="signin-diagram" viewBox="0 0 360 182" fill="none" aria-hidden="true">
      <defs>
        <pattern id="wiring-grid" width="12" height="12" x="6" y="7" patternUnits="userSpaceOnUse">
          <circle cx="6" cy="6" r="1" fill="var(--takt-stroke)" opacity=".5" />
        </pattern>
      </defs>
      <path d="M0 0h360v182H0z" fill="url(#wiring-grid)" />
      <g stroke="var(--takt-stroke)" strokeWidth="1.4">
        <path d="M60 43h36l36 36h31M60 139h36l36-36h31M202 91h98M216 79h12l48-48h24M216 103h12l48 48h24" />
        <path stroke="var(--takt-focus)" d="M60 43h36l36 36h31M216 103h12l48 48h24" />
      </g>
      <g fill="var(--takt-surface)" stroke="var(--takt-stroke)" strokeWidth="1.4">
        <rect x="18" y="22" width="42" height="42" rx="4" />
        <rect x="18" y="118" width="42" height="42" rx="4" />
        {[10, 70, 130].map(y => <rect key={y} x="300" y={y} width="42" height="42" rx="4" />)}
      </g>
      <g stroke="currentColor" strokeWidth="1.7" strokeLinecap="round" strokeLinejoin="round">
        <path d="m30 37 6 6-6 6m9 0h9" />
        <path d="M30 130h18a1 1 0 0 1 1 1v12a1 1 0 0 1-1 1H35l-6 5v-18a1 1 0 0 1 1-1ZM34 135h10m-10 4h6" />
        <path d="M313 24h6l3 3h7v11h-16z" />
        <ellipse cx="321" cy="85" rx="8" ry="3" />
        <path d="M313 85v12c0 4 16 4 16 0V85m-16 6c0 4 16 4 16 0" />
        <path d="M313 142h12l4 4v14h-16zM318 150h6m-6 4h4" />
      </g>
      <g fill="var(--takt-focus)">
        <circle cx="96" cy="43" r="3" />
        <circle cx="276" cy="151" r="3" />
      </g>
      <rect x="144" y="55" width="72" height="72" rx="4" fill="var(--hub-mark)" />
      <path d="M159 112V93h7v19zm12 0V80h7v32zm12 0V70h7v42zm12 0V87h7v25z" fill="var(--hub-bars)" />
    </svg>
  );
}
