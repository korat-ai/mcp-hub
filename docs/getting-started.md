# Getting started

This guide runs one Korat Cloud, publishes a real stdio MCP server, approves a
consumer, and sends a JSON-RPC request through the relay.

## Prerequisites

- The .NET 10 SDK specified in `global.json`
- Node.js 24 LTS (or a newer supported LTS) and npm
- Docker with Compose v2
- a browser

Clone the repository and work from its root:

```bash
git clone https://github.com/korat-ai/mcp-hub.git
cd mcp-hub
```

## 1. Build the console and start Cloud

The React console is embedded in the Cloud host. Build it once before starting
a Development host:

```bash
cd apps/Korat.App
npm ci
npm run build
cd ../..

docker compose up -d
dotnet build
```

Start Cloud with the same configuration for all users.

```bash
dotnet run --project apps/Korat.Cloud
```

Cloud serves the REST API and console at <http://localhost:5191> and the local
plaintext gRPC gateway at <http://localhost:5192>.

Open <http://localhost:5191/app/signin> and sign in.
OAuth works when its provider credentials are configured. In Development and
without a Resend API key, Cloud prints the sign-in link in the terminal it runs in,
for `localhost` only. Use a Chromium-based browser or Firefox: Safari may
reject the console's secure cookies over plain HTTP.

Your first sign-in creates an account and a personal Space that you own.
You can connect the CLI without a platform role. Signing in or linking
another provider leaves the account’s stored platform role unchanged.

Leave Cloud running.

## 2. Authenticate the CLI

In a second terminal, run the device flow:

```bash
dotnet run --project apps/Korat.Cli -- login \
  --cloud http://localhost:5191 \
  --grpc http://localhost:5192
```

The CLI opens an approval page of your Cloud in the browser. Compare the code
with the one in the terminal and approve it. The CLI then stores its own token,
separate from the browser session, and points the local runtime at this Cloud.

The sign-in ends after 90 days without use and after one year in any case. You
can revoke it earlier under **Account → CLI tokens** or with `korat logout`.

To sign in through an OpenID Connect provider instead, see
[Use a sign-in provider](#use-a-sign-in-provider).

## 3. Publish a real MCP server

Register the MCP reference server and run the publisher in the foreground:

```bash
dotnet run --project apps/Korat.Cli -- mcp add everything \
  --command "npx -y @modelcontextprotocol/server-everything"

dotnet run --project apps/Korat.Cli -- up
```

The first request may take longer while `npx` downloads the package. `korat up`
keeps the publisher runtime online and publishes every locally registered
server. Leave it running.

For an installed `korat` binary, `korat service install` can run the publisher
as a background service. During repository development, use `dotnet run ... up`
so the service does not capture a transient `dotnet run` command.

## 4. Connect an MCP client and approve access

On **MCP servers**, copy the URL from **Connect an MCP client to this Space**.
For a personal connection, add your Hub address ending in `/mcp` to a client
that supports Streamable HTTP and MCP OAuth. Use HTTPS for a deployed Hub
(for example, `https://hub.korat.ai/mcp`). For this local build, use
`http://localhost:5191/mcp` with a client that permits loopback HTTP.

Start OAuth in the client, choose one Space in the browser and approve the
connection. For another Space, create a new entry with a different name in
your MCP settings and authorize it separately. Each server needs separate
permission. List tools in the client, use
`request-access__<server>` if offered, and approve the request in the console.
Then invoke a known read-only tool and check the result.

For a Space-specific URL, open **Setup details for Codex and other clients**,
select **Use a URL specific to this Space** and copy the generated
`/mcp/<space>` URL. Existing connections can keep their URLs.

Use a separate client registration when you need a separately revocable
identity. A publisher CLI token is not an OAuth credential for the MCP endpoint.

## Use a sign-in provider

This step is optional. With an OpenID Connect provider, people sign in to the CLI
with their provider account, and the tokens come from the provider. The Cloud
then tells `korat login` to use a provider instead of its own approval page.

Stop Cloud and start it again with the provider settings:

```bash
Sso__Issuer=https://id.example.com/ \
Sso__AllowedClients__0=korat-cli \
Sso__ClientId=your-hub-client \
Sso__ClientSecret=your-hub-client-secret \
  dotnet run --project apps/Korat.Cloud
```

| Setting | Meaning |
|---|---|
| `Sso__Issuer` | The provider that issues the tokens. |
| `Sso__AllowedClients__0` | The public client the CLI signs in with. It must support the device flow. |
| `Sso__ClientId`, `Sso__ClientSecret` | A confidential client of your Cloud, used for the browser sign-in. Its redirect URL is `http://localhost:5191/signin/korat/callback`. |

Then open <http://localhost:5191/signin/korat> once and sign in with the same
person you will use in the CLI. This links the provider account to your Korat
account. The CLI cannot create that link.

The CLI signs in at `https://id.korat.dev/` by default. For another provider, set
`KORAT_SSO_ISSUER`, and `KORAT_SSO_CLIENT_ID` when its client is not called
`korat-cli`, before you run `korat login`.

If the CLI is refused with `401` right after `korat login`, the Cloud does not
trust the provider, or the provider account is not linked.

## Inspect and troubleshoot

```bash
korat status
korat runtimes
korat mcp list --ids
korat mcp list --json
```

- If Cloud cannot reach PostgreSQL, run `docker compose ps` and confirm port
  `5432` is free.
- If the CLI reports `HTTP_1_1_REQUIRED`, its gateway URL points to the REST
  port. Local gRPC must use `http://localhost:5192`.
- If `korat login` opens the page of a sign-in provider although your Cloud has
  none, check that `KORAT_SSO_ISSUER` is not set and that the Cloud is reachable
  and up to date.
- If access stays pending, open the printed approval URL or use **Access** in the
  console.
- If a server is unavailable, keep its publisher `korat up` process running and
  check `korat runtimes`; availability is derived from recent heartbeats.
- If `/app/signin` says the SPA is missing, rerun `npm run build` in
  `apps/Korat.App`.

For implementation details, continue with [the developer guide](dev/README.md)
and [the current architecture](../ARCHITECTURE.md).
