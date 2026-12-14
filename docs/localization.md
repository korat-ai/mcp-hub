# Languages in Hub

[Product issue #43](https://github.com/korat-ai/mcp-hub/issues/43) covers
English, Russian and neutral Spanish in hosted and self-managed installations.

## Initial user journey

Choose a language in the header before or after signing in. The globe and
language code open a native selector with English, Русский and Español.
Automatic mode picks the first supported language in the browser's ordered
list, including regional variants such as es-MX. If none match, it uses
English. Switching languages keeps the route and form state. Only the manual
choice is stored under `korat:language` on this browser. It applies to the
device's current browser profile across accounts on the same origin.
With storage blocked the choice lasts until the page closes.

| Surface | Coverage |
| --- | --- |
| Console header, navigation, version, sync, theme and common dialogs | Local labels, language metadata, keyboard controls and feedback |
| SPA sign-in, magic link request and account linking | Validation, structured failures, expiry and confirmation |
| Personal catalog and client setup | Owned and team results, offline, SSO, no results, permission guidance and copy feedback |
| Account navigation and Team sharing | Invitations, role assignment, submission, approval, rejection and withdrawal |
| Overview, Access and Activity | Requests, approval and denial, definition changes, grants, app consent withdrawal, filters, dates and counters |
| Servers and runtimes | Registration, setup and download instructions, details, status, connection, actions, notes and copy feedback |
| Account and CLI authorization in the browser | Profile, sessions, email change, CLI codes and token withdrawal |
| Remaining surfaces | Track [server-rendered pages and mail](https://github.com/korat-ai/mcp-hub/issues/47), standalone downloads, command-line output and help separately in #43 |

## Implementation and review

Keep resources in [src/i18n](../apps/Korat.App/src/i18n) with no hosted
translation dependency. Use `defineMessages` for each set and `useMessages`
or `useLocale` for reactive rendering. Keep identifiers or translation keys
in state. Interpolate values once with `formatMessage`. Preserve the original
names of Spaces and services. Keep technical snippets, commands, URLs,
identifiers, API inputs and audit facts unchanged. Make decisions by stable
IDs and status codes. Never authorize by localized text or copy a raw
server response into an error message.

When a verification pauses or fails, hide the affected stale identity and
actions. Dismiss pending confirmations when their target disappears. Keep
the same target and any entered values through a language change. A browser
email confirmation consumes the link once even under React Strict Mode.
On the overview a changed server offers a link to a comparison instead of
a direct approval. Only the owner's pending review carries the two command
lines. The console reads the detail again on entry before offering actions.
The server also returns the comparison to the owner on the pending list.
The general Space overview carries a flag only.

Bind session and CLI token lists to the verified account. A change of
account discards the old draft and confirmations. A returning publisher or
a change of server invalidates the delete confirmation. Explicit owner
decisions and account edits made offline require a new action after
reconnecting. Avoid queuing them against a potentially different session.
This client behavior does not replace server-side authorization.

Account responses with `email` and the older `primaryEmail` form both map
to the same field in the view.

Run `npm run build` and `npm test -- --maxWorkers 4` in `apps/Korat.App`.
Type checking rejects missing keys. The language tests enumerate dictionaries
and verify all placeholder sets. Exercise the route in Chrome at desktop
and phone widths, including focus after closing a dialog, a browser reload,
blocked storage and a change of language during search. Compare copied
configuration byte for byte for the same Space. Check a second account and
refresh after withdrawal. These tests do not replace verification of actual
client consent, tool access or a deployment.
