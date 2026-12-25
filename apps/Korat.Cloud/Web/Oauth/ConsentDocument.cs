namespace Korat.Cloud.Web.Oauth;

internal static class ConsentDocument
{
    public static string Render(string language, string title, string body) => $$"""
        <!doctype html>
        <html lang="{{language}}">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'">
          <title>{{title}} · Korat Hub</title>
          <style>
            :root {
              color-scheme: light;
              --takt-base: #F4F6F2;
              --paper: #FFFFFF;
              --ink: #1A231E;
              --muted: #4F5F55;
              --line: #BFCBC2;
              --primary: #CCF170;
              --on-primary: #233311;
              --selected: #E5F3C7;
              --quiet: #EBF0EB;
              --warn: #704C00;
              --good: #226345;
              --accent: #36743F;
              --hero: #EEF2E7;
              --stroke: #8B9E8C;
              --hub-mark: #243A2C;
              --hub-bars: var(--primary);
              color: var(--ink);
              background: var(--takt-base);
              font: 1rem/1.5 system-ui, -apple-system, "Segoe UI", sans-serif;
              letter-spacing: -.005em;
            }
            @media (prefers-color-scheme: dark) {
              :root {
                color-scheme: dark;
                --takt-base: #161D19;
                --paper: #1E2822;
                --ink: #EDF2E9;
                --muted: #AEBFB1;
                --line: #405046;
                --primary: #C2E96D;
                --on-primary: #1D2A10;
                --selected: #364326;
                --quiet: #26322A;
                --warn: #EDCB77;
                --good: #99DBAA;
                --accent: #BEE681;
                --hero: #243026;
                --stroke: #758C75;
                --hub-mark: var(--primary);
                --hub-bars: var(--on-primary);
              }
            }
            *, *::before, *::after { box-sizing: border-box; }
            body, h1, h2, p, dl, dd { margin: 0; }
            body { min-height: 100vh; }
            :focus-visible { outline: 3px solid var(--accent); outline-offset: 2px; }
            header { background: var(--paper); border-bottom: 1px solid var(--line); }
            .brand {
              width: min(1250px, 100% - 64px); min-height: 64px; margin-inline: auto;
              display: flex; align-items: center; gap: 8px;
              font-size: 1.16rem; font-weight: 720; line-height: 1; letter-spacing: -.05em;
            }
            .brand::before {
              content: ""; flex: 0 0 27px; height: 27px; border-radius: 2px;
              background:
                linear-gradient(var(--hub-bars), var(--hub-bars)) 5px 14px / 3px 8px,
                linear-gradient(var(--hub-bars), var(--hub-bars)) 10px 9px / 3px 13px,
                linear-gradient(var(--hub-bars), var(--hub-bars)) 15px 5px / 3px 17px,
                linear-gradient(var(--hub-bars), var(--hub-bars)) 20px 12px / 3px 10px,
                var(--hub-mark);
              background-repeat: no-repeat;
            }
            main { width: min(100% - 64px, 632px); margin-inline: auto; padding-block: clamp(32px, 6vh, 64px); }
            .card {
              padding: 32px; border: 1px solid var(--line); border-top: 4px solid var(--ink);
              border-radius: 2px; background: var(--paper); overflow-wrap: anywhere;
              font-size: 0.9375rem;
            }
            h1 { font-size: 1.875rem; font-weight: 650; line-height: 1.15; letter-spacing: -.04em; }
            .lede { margin-top: 8px; color: var(--muted); }
            .context { margin-block: 16px; border: 1px solid var(--line); border-radius: 4px; background: var(--hero); }
            .warning, .dcr-badge {
              padding: 12px; background: color-mix(in srgb, var(--warn) 12%, var(--paper));
              color: var(--warn); border-inline-start: 3px solid var(--warn); border-bottom: 1px solid var(--line);
              border-radius: 3px 3px 0 0; font-weight: 600;
            }
            .identity {
              display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 11rem), 1fr));
              gap: 8px 16px; padding: 12px;
            }
            .application, .request-field { grid-column: 1 / -1; }
            #request-permissions-note { border-top: 1px solid var(--line); padding: 8px 12px; color: var(--muted); font-size: 0.875rem; }
            dt, .hint { color: var(--muted); font-size: 0.875rem; }
            dd, legend, summary, .publication-name { font-weight: 650; }
            code, .scope {
              font-family: ui-monospace, "SF Mono", Menlo, Consolas, monospace;
              font-size: 0.8125rem; letter-spacing: 0;
            }
            fieldset { min-inline-size: 0; border: 0; padding: 0; margin: 0; }
            legend { padding: 0; font-size: 1rem; }
            .hint { margin: 4px 0 12px; }
            .options { display: grid; gap: 8px; }
            .existing-requests { margin-block: 16px; }
            .existing-requests h2 { font-size: 1rem; font-weight: 650; margin-bottom: 8px; }
            .existing-requests ul { list-style: none; margin: 0; padding: 0; }
            .existing-request {
              background: var(--quiet); border: 1px solid var(--line); border-radius: 4px; padding: 12px;
            }
            .request-status { border-top: 1px solid var(--line); margin-top: 8px; padding-top: 8px; font-size: 0.875rem; }
            .existing-request[data-request-status="pending"] .request-status { color: var(--warn); }
            .existing-request[data-request-status="approved"] .request-status { color: var(--good); }
            .request-expiry, .existing-requests > p { color: var(--muted); font-size: 0.875rem; }
            .existing-requests > p { margin-top: 8px; }
            a { color: var(--good); text-underline-offset: 3px; }
            .existing-request:has(.activation) { border-color: var(--good); background: var(--paper); }
            .activation { margin-top: 12px; font-size: 0.875rem; }
            .activation-identity {
              display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 10rem), 1fr));
              gap: 8px 12px; padding: 8px 12px; background: var(--quiet); border-radius: 4px;
            }
            .activation p { margin-top: 8px; }
            .activation-offline { padding-inline-start: 8px; border-inline-start: 2px solid var(--warn); }
            .activation .actions { margin-top: 12px; }
            .option {
              display: grid; grid-template-columns: auto minmax(0, 1fr); align-items: start; gap: 12px;
              border: 1px solid var(--stroke); border-radius: 4px; padding: 12px; cursor: pointer;
            }
            .option:hover { background: var(--quiet); }
            .option:has(input:checked) { background: var(--selected); border-color: var(--accent); }
            .option:focus-within { outline: 2px solid var(--accent); outline-offset: 2px; }
            .option input { margin: 3px 0 0; accent-color: var(--accent); inline-size: 16px; block-size: 16px; cursor: pointer; }
            .option-details { font-size: 0.875rem; color: var(--muted); }
            .option-details > * { display: block; }
            .publication-name { color: var(--ink); font-size: 0.9375rem; }
            .effect {
              margin-top: 16px; padding: 12px; background: var(--quiet); border-inline-start: 2px solid var(--accent);
              border-radius: 0 4px 4px 0; font-size: 0.875rem;
            }
            .effect p + p { margin-top: 4px; }
            .actions { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 16px; }
            button {
              font: 600 0.9375rem/1.35 system-ui, -apple-system, "Segoe UI", sans-serif; color: var(--ink);
              min-height: 46px; min-inline-size: 0; max-inline-size: 100%; padding: 10px 12px;
              border: 1px solid var(--stroke); border-radius: 4px;
              background: var(--paper); cursor: pointer; overflow-wrap: anywhere;
            }
            .actions button { flex: 1 1 auto; }
            button:hover { background: var(--quiet); }
            .primary, .actions button[value="allow"] { background: var(--primary); color: var(--on-primary); border-color: var(--primary); }
            .primary:hover, .actions button[value="allow"]:hover { background: color-mix(in srgb, var(--primary) 85%, white); }
            .owned { border-top: 1px solid var(--line); margin-top: 16px; }
            summary { cursor: pointer; padding-block: 12px; }
            .owned .effect { margin-top: 0; }
            .permissions { margin-block: 12px; }
            .permissions div + div { margin-top: 8px; }
            {{OwnerConsentFields.Styles}}
            /* Match the same visual language on the owner fields while preserving the tested picker layout. */
            .owner-context { gap: 8px; padding: 12px; }
            .owner-context .scope { font-family: ui-monospace, "SF Mono", Menlo, Consolas, monospace; }
            .owner-permissions { margin-block: 16px; font-size: 0.9375rem; }
            #korat-space legend { margin-bottom: 8px; }
            .consent-space-options { gap: 8px; }
            .consent-space-option { padding: 8px 12px; gap: 4px 12px; border-color: var(--stroke); border-radius: 4px; }
            .consent-space-option:has(input:checked) { background: var(--selected); border-color: var(--accent); }
            .consent-space-option input { inline-size: 16px; block-size: 16px; }
            .consent-space-option-id { color: var(--muted); }
            .consent-space-option-id code { color: var(--ink); }
            .consent-space-confirmation, .consent-fixed-confirmation, .consent-client-confirmation {
              margin-block-start: 8px; padding: 8px 12px; border-radius: 0 2px 2px 0;
            }
            .consent-reconnect-hint { margin-block: 12px; }
            @media (max-width: 759px) {
              .brand { min-height: 56px; width: calc(100% - 32px); }
              main { width: min(100% - 32px, 632px); padding-block: 20px 28px; }
              .card { padding: 24px 20px; }
              h1 { font-size: 1.625rem; }
            }
            @media (max-width: 359px) {
              main { width: calc(100% - 24px); padding-block: 16px; }
              .card { padding: 16px; }
              h1 { font-size: 1.5rem; }
              button { font-size: 0.875rem; padding: 9px; }
            }
            @media (forced-colors: active) {
              .brand::before { forced-color-adjust: none; --hub-mark: CanvasText; --hub-bars: Canvas; }
              .option:has(input:checked), .consent-space-option:has(input:checked) { border-color: Highlight; }
              :focus-visible, .option:focus-within, .consent-space-option:focus-within { outline-color: Highlight; }
            }
          </style>
        </head>
        <body><header><div class="brand">Korat Hub</div></header>
          <main><div class="card">{{body}}</div></main>
        </body>
        </html>
        """;
}
