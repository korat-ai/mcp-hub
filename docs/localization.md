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

| Surface | First delivery |
| --- | --- |
| Console header, navigation, version, sync, theme and common dialogs | Local labels, language metadata, keyboard controls and feedback |
| SPA sign-in, magic link request and account linking | Validation, structured failures, expiry and confirmation |
| Personal catalog and client setup | Owned and team results, offline, SSO, no results, permission guidance and copy feedback |
| Account navigation and Team sharing | Invitations, role assignment, submission, approval, rejection and withdrawal |
| Remaining surfaces | Track dashboard, server and runtime management, grants, activity, account details, server-rendered pages, emails, downloads and help separately in #43 |

## Implementation and review

Keep resources in [src/i18n](../apps/Korat.App/src/i18n) with no hosted
translation dependency. Use `defineMessages` for each set and `useMessages`
or `useLocale` for reactive rendering. Keep identifiers or translation keys
in state. Interpolate values once with `formatMessage`. Preserve the original
names of Spaces and services. Keep technical snippets, commands, URLs,
identifiers, API inputs and audit facts unchanged. Make decisions by stable
IDs and status codes. Never authorize by localized text or copy a raw
server response into an error message.

Run `npm run build` and `npm test -- --maxWorkers 4` in `apps/Korat.App`.
Type checking rejects missing keys. The language tests enumerate dictionaries
and verify all placeholder sets. Exercise the route in Chrome at desktop
and phone widths, including focus after closing a dialog, a browser reload,
blocked storage and a change of language during search. Compare copied
configuration byte for byte for the same Space. Check a second account and
refresh after withdrawal. These tests do not replace verification of actual
client consent, tool access or a deployment.
