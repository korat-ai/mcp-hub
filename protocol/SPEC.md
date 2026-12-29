# Korat Node Protocol — Wire Spec

Protocol package: `korat.relay.v1`. Transport: gRPC over HTTP/2 + TLS. The single RPC
is `NodeGatewayService.Connect` — a bidirectional stream. See `node-gateway.proto` for
message shapes; this document covers semantics the proto comments cannot express.

## 1. Connection & handshake

1. Node opens the stream and sends `NodeHello` as the first `NodeToGatewayMessage`.
2. Cloud replies with `GatewayHello` (or `AccessDenied`, then closes).
3. `NodeHello.node_kind`: `"publisher"` (hosts MCP servers) or `"agent"` (consumes one).
   Empty ⇒ publisher (back-compat). A phone is always `"publisher"`.

### Authentication

- Send `Authorization: Bearer <token>` as call-level gRPC metadata. The token comes from a
  device-code login (§5). `NodeHello.node_auth_token` is ignored.
- Without a valid token the cloud sends `AccessDenied("Invalid node auth token")` and closes.
- The cloud checks the token again while the stream is open. When it has been revoked or has
  expired, the stream ends with the gRPC status `Unauthenticated`. Do not reconnect with the
  same token.
- A token of the sign-in provider (§5) expires after hours. The cloud then ends the stream that it
  opened with `Unauthenticated`, after an allowance of 30 seconds for clocks that differ. This applies
  to every node, also to one that cannot renew. When `GatewayHello.accepts_sign_in_renewal` is true,
  get a new token well before that and send
  `RenewSignIn { access_token, request_id }` on the open stream, with a new `request_id` each time.
  The cloud answers `SignInRenewed { accepted, request_id }`:
  - `true`: the stream goes on until the new token expires.
  - `false`: the cloud could not verify the token. Nothing has changed; try again later.
  - A valid token that is not for the active account that opened the stream ends the stream with
    `Unauthenticated`.
  - Without an answer, try again with a new `request_id`. Ignore an answer to an earlier one.
- Without `accepts_sign_in_renewal` do not send `RenewSignIn`: an older cloud does not answer it, and
  other tokens are not renewed this way.

## 2. Heartbeat & presence

- After the handshake the node sends `Heartbeat { node_id, sent_at_unix_ms }` periodically;
  the cloud replies `HeartbeatAck`.
- **Presence rule:** a node marked Online whose last heartbeat is older than the stale
  threshold is treated as Offline. The current threshold is **90 seconds**
  (`Korat.Domain.NodePresenceRules.StaleThreshold`). Send heartbeats well inside this
  window — 30–60s is the recommended cadence.
- A published MCP server is "online" to agents iff: it is published AND its owner node is
  connected AND the heartbeat is fresh.

## 3. Publishing MCP servers

- `PublishMcpServer` (single) → `PublishMcpServerAck { mcp_server_id }`. Idempotent by
  `(node_id, display_name)` — re-publishing returns the same id.
- `UnpublishMcpServer` takes one server offline.
- `SyncMcpServers` is the declarative full-set reconcile: send the COMPLETE set of servers
  this node hosts, ONCE per connection, after an authoritative config load. The cloud
  upserts every server in the set and soft-retires any it has for this node that is absent.
  It replies with one `PublishMcpServerAck` per server so the node can rebuild its routing
  map (display_name → mcp_server_id). Idempotent; safe to resend on reconnect.
- A phone publishes exactly one server (the device itself) via `SyncMcpServers`.

## 4. Session lifecycle

1. (Agent side, elsewhere) An agent requests access; the publisher node receives traffic
   only after a grant exists.
2. `RequestSession { request_id, agent_client_id, mcp_server_id }` →
   - `AccessPending { access_request_id }` — waiting for owner approval, or
   - `AccessDenied { reason }`, or
   - `SessionOpened { session_id, home_gateway_id, payload_limits }`.
3. Data flows as `RelayFrame`:
   - `session_id`, `source_node_id`, `target_node_id`, `sequence_number` (monotonic per
     session/direction), `direction`, `ciphertext` (opaque payload), and `mcp_server_id`
     (stamped by the cloud ONLY on frames relayed TO the publisher node, so a multi-server
     node routes to the right local server; empty toward the agent and on node-sent frames).
   - The payload bytes carry MCP JSON-RPC. The cloud neither stores nor logs them.
4. `CloseSession { session_id, reason }` from either side ends it.

## 5. Enrollment (device-code login)

The cloud accepts two kinds of token:

- **A token of the sign-in provider.** `korat login` runs the device flow against the OpenID
  Connect provider, and the cloud verifies the signature. The cloud must be configured to trust
  the provider and the client (`Sso:Issuer`, `Sso:AllowedClients`), and the provider account must
  be linked to a Korat account by one browser sign-in.
- **A token of the cloud itself**, from its own device-code endpoints. `korat login` uses them
  when `GET /api/auth/cli/sign-in` answers `{ "method": "hub" }`, which a cloud without a provider
  does. With a provider it answers `"provider"`.
  - `POST /api/auth/cli/device-code` → `{ device_code, user_code, verification_uri,
    verification_uri_complete?, interval, expires_in }`.
  - Show `user_code` + `verification_uri` to the user; they approve in a browser
    that is signed in to the cloud.
  - Poll `POST /api/auth/cli/token` with `{ device_code }` until it returns the CLI token
    (or `authorization_pending` / `slow_down` / `expired_token`).
  - Store the token in platform secure storage; send it as `Authorization: Bearer` on Connect.

The pending login attempt is in-memory cloud-side (not persisted) — if the cloud restarts
mid-login the app retries from `device-code`. Only the issued token is durable.

## 6. Payload limits

`SessionOpened.payload_limits` carries `PayloadLimitPolicy { per_message_limit_bytes,
session_warning_bytes, session_hard_limit_bytes }`. Exceeding a limit yields
`PayloadLimitExceeded { session_id, limit_name, limit_bytes }`. Nodes serving list-shaped
data (notifications, SMS, photos) MUST paginate/truncate to stay within the per-message
limit rather than relying on the cloud to cut them off.

## 7. Version negotiation

- `NodeHello.cli_version` — the client's bare SemVer ("" for legacy). Mobile apps report
  their own app version here.
- `GatewayHello.current_cli_version` / `min_supported_cli_version` — what the cloud
  considers latest / oldest-served. Clients below the minimum should surface an upgrade
  prompt.
