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

On HTTPS the SPA also mirrors a saved manual choice in a host-only
`__Host-korat-language` cookie (Secure, SameSite=Lax, path /, up to one
year). This is a presentation preference shared across accounts on that
host. It contains only `en`, `ru` or `es`. Automatic clears it. Use the same
host for the console and its auth pages. A reverse proxy must preserve the
external HTTPS scheme through the existing trusted forwarding configuration.

The consent screen, expired links and account emails use that choice, then
the highest-quality supported Accept-Language range in request order, then
English. With cookies blocked, these pages can therefore use a different
language from a manually selected SPA. If storage permissions change, the
UI can clear a writable cookie even while local storage is blocked. A
previous local setting may return on reload when the browser restores
storage access.

Each email follows the browser making the request that triggers the
message. A notification to an old address may use a different language
than the original verification email. Without a request context the
language defaults to English. No preference is stored on an account.
Never use a language value to select a recipient or authorize an action.

| Surface | Coverage |
| --- | --- |
| Console header, navigation, version, sync, theme and common dialogs | Local labels, language metadata, keyboard controls and feedback |
| SPA sign-in, magic link request and account linking | Validation, structured failures, expiry and confirmation |
| Personal catalog and client setup | Owned and team results, offline, SSO, no results, permission guidance and copy feedback |
| Account navigation and Team sharing | Invitations, role assignment, submission, approval, rejection and withdrawal |
| Overview, Access and Activity | Requests, approval and denial, definition changes, grants, app consent withdrawal, filters, dates and counters |
| Servers and runtimes | Registration, setup and download instructions, details, status, connection, actions, notes and copy feedback |
| Account and CLI authorization in the browser | Profile, sessions, email change, CLI codes and token withdrawal |
| Server-rendered pages and account emails | Owner consent, optional employee choice, request preview, confirmation and receipt, expired sign-in links, sign-in email, new-address verification and address change alert |
| User guides | [English](getting-started-user.en.md), [Русский](getting-started-user.ru.md), [Español](getting-started-user.es.md) |
| Remaining surfaces | Track standalone downloads, command-line output and in-client help separately in #43 |

## Server presentation checks

Test both Space selection and a preselected Space, the unverified-client
warning, the original signed-in request fields and the deny action without
form validation. For each account message compare subject, recipient, HTML,
plain text, the decoded action URL and expiry. The release run includes
`WebLanguageTests` with both sender suites. Local checks use an in-memory
mail handler. They cannot confirm delivery, a provider's rendering or a
completed OAuth session.

## Implementation and review

Keep resources in [src/i18n](../apps/Korat.App/src/i18n) with no hosted
translation dependency. Use `defineMessages` for each set and `useMessages`
or `useLocale` for reactive rendering. Keep identifiers or translation keys
in state. Interpolate values once with `formatMessage`. Preserve the original
names of Spaces and services. Keep technical snippets, commands, URLs,
identifiers, API inputs and audit facts unchanged. Make decisions by stable
IDs and status codes. Never authorize by localized text or copy a raw
server response into an error message.

### Personal Space titles

On first registration, keep a suitable initial name as the entire title.
For example, the same Space reads **Ana O’Connor** for a Spanish-speaking
owner and a Russian-speaking colleague. If the name is missing or unsuitable,
generate an independent display label such as **Korat · 1234abcd**.
Its suffix is unrelated to account, directory or Space IDs. Equal titles are
possible. Continue to use the existing IDs and publication references on
decision screens.

Treat every saved title as data, including `default`, `My space` and older
English titles. There is no reliable way to tell whether a person typed
one of those titles. The default Space flag controls routing. Never use it
as proof that a title was generated. Changing the interface language or
editing a profile must leave the saved title alone. Omit the sidebar
title while loading or if the stored value is blank.

Check the sidebar, catalog, invitation, decision and removal history with
different owner and employee languages. Change language while a decision is
pending and verify its exact target again after reopening the page.

### Status and actions

When a verification pauses or fails, hide the affected stale identity and
actions. Dismiss pending confirmations when their target disappears. Keep
the same target and any entered values through a language change. A browser
email confirmation consumes the link once even under React Strict Mode.
On the overview a changed server offers a link to a comparison instead of
a direct approval. Only the owner's pending review carries the two command
lines. The console reads the detail again on entry before offering actions.
The server also returns the comparison to the owner on the pending list.
The general Space overview carries a flag only. In the detail view, keep
the command and its arguments in distinct fields with their original spacing.

Bind session and CLI token lists to the verified account. A change of
account discards the old draft and confirmations. A returning publisher or
a change of server invalidates the delete confirmation. Explicit owner
decisions and account edits made offline require a new action after
reconnecting. Avoid queuing them against a potentially different session.
This client behavior does not replace server-side authorization.

Account responses with `email` and the older `primaryEmail` form both map
to the same field in the view.

For the [optional employee consent trial](operations/reviewed-services.md#employee-consent-trial),
test EN, RU and ES on the request, retry, receipt and unavailable pages.
The form is rendered on the server. Changing the language in a second
tab changes the next response, without changing the selected application
or publication. Do not translate the requested scopes or resource URL.
Keep the distinction between saving a decision and granting access explicit.

For [service requests](operations/reviewed-services.md#service-request-trial),
follow the receipt to the catalog. Use separate accounts to approve, withdraw
and deny. Repeat in all three languages at 320, 390 and 1440 CSS pixels.
Compare identically named services from different organizations. Verify the
owner, employee, application, deadline, mode, requested scopes and callback
number when present. Check the first load after a registration change, SSO
expiry and a failed read. Include a recipient with no personal Space. Keep
the same service selected on a language change. A translated approval must
make clear that the app still cannot connect.

On a [return from the app](operations/reviewed-services.md#restart-the-client-during-review),
compare the publication approval time with the original request deadline
in UTC. Switch the saved language and reopen the form. Keep the same
publication reference, owner, deadline and decision. Verify the pending and
approved wording, the route to the catalog and the distinction between
canceling this attempt and withdrawing a request. Repeat with all listings
already requested and with one remaining choice.

Run `npm run build` and `npm test -- --maxWorkers 4` in `apps/Korat.App`.
Type checking rejects missing keys. The language tests enumerate dictionaries
and verify all placeholder sets. Exercise the route in Chrome at desktop
and phone widths, including focus after closing a dialog, a browser reload,
blocked storage and a change of language during search. Compare copied
configuration byte for byte for the same Space. Check a second account and
refresh after withdrawal. These tests do not replace verification of actual
client consent, tool access or a deployment.
