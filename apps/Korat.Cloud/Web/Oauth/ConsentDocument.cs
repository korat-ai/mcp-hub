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
              --paper: #fffefa;
              --quiet: #f9f6ef;
              --line: #ddd6c9;
              --ink: #201b15;
              --muted: #61584d;
              --accent: #8e4c12;
              --accent-hover: #753b09;
              color: var(--ink);
              background: #f1ede5;
              font: 1rem/1.45 system-ui, sans-serif;
            }
            *, *::before, *::after { box-sizing: border-box; }
            body, h1, h2, p, dl, dd { margin: 0; }
            :focus-visible { outline: 2px solid var(--accent); outline-offset: 3px; }
            header { background: var(--paper); border-bottom: 1px solid var(--line); }
            .brand { max-width: 70rem; margin-inline: auto; padding: .85rem clamp(1rem, 4vw, 1.5rem); font-weight: 700; }
            .brand::before {
              content: ""; display: inline-block; width: .38rem; height: .38rem; margin-inline-end: .48rem;
              background: var(--accent); border-radius: 50%; vertical-align: .15em;
            }
            main { max-width: 38rem; margin-inline: auto; padding: clamp(1rem, 4.5vw, 2.5rem) clamp(.85rem, 3vw, 1.25rem); }
            .card {
              padding: clamp(1.05rem, 5vw, 2rem); border: 1px solid var(--line); border-radius: 1rem;
              background: var(--paper); box-shadow: 0 1px 2px #201b1512; overflow-wrap: anywhere;
            }
            h1 { font-size: clamp(1.55rem, 5vw, 2rem); line-height: 1.16; letter-spacing: -.02em; }
            .lede { margin-top: .5rem; color: var(--muted); }
            .context { margin-block: 1rem; border: 1px solid var(--line); border-radius: .65rem; background: var(--quiet); }
            .warning, .dcr-badge { padding: .7rem .8rem; background: #fff0d5; color: #653204; border-radius: .6rem .6rem 0 0; }
            .identity {
              display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 11rem), 1fr));
              gap: .45rem .9rem; padding: .7rem .8rem;
            }
            .application, .request-field { grid-column: 1 / -1; }
            #request-permissions-note { border-top: 1px solid var(--line); padding: .55rem .8rem; color: var(--muted); font-size: .875rem; }
            dt, .hint { color: var(--muted); font-size: .875rem; }
            dd, legend, summary, .publication-name { font-weight: 650; }
            fieldset { min-inline-size: 0; border: 0; padding: 0; margin: 0; }
            legend { padding: 0; }
            .hint { margin: .2rem 0 .65rem; }
            .options { display: grid; gap: .5rem; }
            .existing-requests { margin-block: 1rem; }
            .existing-requests h2 { font-size: 1rem; font-weight: 650; margin-bottom: .55rem; }
            .existing-requests ul { list-style: none; margin: 0; padding: 0; }
            .existing-request {
              background: var(--quiet); border: 1px solid var(--line); border-radius: .6rem; padding: .65rem .75rem;
            }
            .request-status { border-top: 1px solid var(--line); margin-top: .45rem; padding-top: .45rem; font-size: .9rem; }
            .request-expiry, .existing-requests > p { color: var(--muted); font-size: .875rem; }
            .existing-requests > p { margin-top: .45rem; }
            .existing-requests a, .actions a { color: var(--accent); text-underline-offset: .15em; }
            .existing-request:has(.activation) { border-color: #c9ad89; background: var(--paper); }
            .activation { margin-top: .65rem; font-size: .875rem; }
            .activation-identity {
              display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 10rem), 1fr));
              gap: .35rem .75rem; padding: .5rem .65rem; background: var(--quiet); border-radius: .4rem;
            }
            .activation p { margin-top: .5rem; }
            .activation-offline { padding-inline-start: .55rem; border-inline-start: 2px solid var(--accent); }
            .activation .actions { margin-top: .65rem; }
            .option {
              display: grid; grid-template-columns: auto minmax(0, 1fr); align-items: start; gap: .65rem;
              border: 1px solid var(--line); border-radius: .6rem; padding: .65rem .75rem; cursor: pointer;
            }
            .option:hover { background: var(--quiet); }
            .option:has(input:checked) { background: #fbf0dc; border-color: var(--accent); }
            .option:focus-within { outline: 2px solid var(--accent); outline-offset: 2px; }
            .option input { margin: .23rem 0 0; accent-color: var(--accent); inline-size: 1rem; block-size: 1rem; cursor: pointer; }
            .option-details { font-size: .875rem; color: var(--muted); }
            .option-details > * { display: block; }
            .publication-name { color: var(--ink); font-size: .95rem; }
            .effect {
              margin-top: 1rem; padding: .62rem .75rem; background: var(--quiet); border-inline-start: 2px solid var(--accent);
              border-radius: 0 .5rem .5rem 0; font-size: .9rem;
            }
            .effect p + p { margin-top: .3rem; }
            .actions { display: flex; flex-wrap: wrap; gap: .55rem; margin-top: .9rem; }
            button { font: inherit; color: inherit; min-height: 2.75rem; max-inline-size: 100%; }
            button {
              min-inline-size: 0; padding: .45rem .85rem; border: 1px solid #b5a798; border-radius: .5rem;
              background: var(--quiet); cursor: pointer; font-weight: 650; overflow-wrap: anywhere;
            }
            button:hover { background: #f0e8d9; }
            .primary, .owner-actions button[value="allow"] { background: var(--accent); color: var(--paper); border-color: var(--accent); }
            .primary:hover, .owner-actions button[value="allow"]:hover { background: var(--accent-hover); }
            .owned { border-top: 1px solid var(--line); margin-top: 1rem; }
            summary { cursor: pointer; padding-block: .7rem; }
            .owned .effect { margin-top: 0; }
            .permissions { margin-block: .75rem; }
            .permissions div + div { margin-top: .25rem; }
            {{OwnerConsentFields.Styles}}
            @media (forced-colors: active) {
              .option:has(input:checked) { border-color: Highlight; }
              :focus-visible, .option:focus-within { outline-color: Highlight; }
            }
          </style>
        </head>
        <body><header><div class="brand">Korat Hub</div></header>
          <main><div class="card">{{body}}</div></main>
        </body>
        </html>
        """;
}
