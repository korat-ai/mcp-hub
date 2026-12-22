/** Takt's four bars are the same mark in the masthead and the browser tab. */
export function HubBrand() {
  return (
    <span className="hub-brand">
      <svg aria-hidden="true" width="27" height="27" viewBox="0 0 27 27">
        <rect width="27" height="27" rx="2" fill="var(--hub-mark)" />
        <path d="M5 22v-8h3v8zm5 0V9h3v13zm5 0V5h3v17zm5 0V12h3v10z" fill="var(--hub-bars)" />
      </svg>
      <span>Korat <span className="font-medium">Hub</span></span>
    </span>
  );
}
