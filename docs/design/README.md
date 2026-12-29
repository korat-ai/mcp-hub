# Korat Hub interface

The console uses Takt in light and dark themes, following the decision in
[#11](https://github.com/korat-ai/mcp-hub/issues/11) and the user flows in
[#10](https://github.com/korat-ai/mcp-hub/issues/10). The first implementation
is tracked in [#144](https://github.com/korat-ai/mcp-hub/issues/144).

## Where each idea fits

- **Decisions on the overview.** A pending request shows the client, server,
  space, time and scope before the allow and deny actions. With no requests,
  show what the user can connect or repair. A first-time user gets setup steps.
- **Inventory on Servers.** Keep the name, live availability and relevant
  actions together. The catalog remains a separate place to find services.
- **Activity in the session log.** Show observed sessions, timing and traffic.
  A session does not prove a tool call. There is no per-tool audit feed here.

The public sign-in and account-link pages have their own header with language
and theme controls. Keep provider destinations and return paths intact.
Inside a space, desktop and mobile navigation must reach the same destinations.
Keep the selected section visible when it is in the mobile More menu.

## Source files and checks

Use [the application tokens](../../apps/Korat.App/src/index.css) for colors,
Geist typography and focus rings. The lime accent pairs with dark ink on
filled actions. Use the semantic text colors for links, statuses and warnings.
[The console styles](../../apps/Korat.App/src/styles/) define responsive layout.
The four-bar mark lives in HubBrand.tsx and public/favicon.svg. The older
amber tokens and placeholder art in this directory remain for historical use.

In apps/Korat.App run npm ci, npm run build, npm run lint and npm test.
Check the built application at 320, 390 and 1440 CSS pixels in English,
Russian and Spanish. Verify both themes, keyboard access to overflow actions,
duplicate client names, offline and empty states, and cancellation of a
revocation. Use synthetic workspace data for actions. Check the public
sign-in screen on the target site before announcing a release.
