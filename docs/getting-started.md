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

Choose the email for the first local administrator and start Cloud:

```bash
Bootstrap__AdminEmail=you@example.com \
  dotnet run --project apps/Korat.Cloud
```

Cloud serves the REST API and console at <http://localhost:5191> and the local
plaintext gRPC gateway at <http://localhost:5192>.

Open <http://localhost:5191/app/signin> and sign in with the configured email.
OAuth works when its provider credentials are configured. In Development, a
magic-link URL is written to the Cloud log when no Resend API key is present.
The matching bootstrap email creates the first administrator without an invite.

Leave Cloud running.

## 2. Authenticate the CLI

In a second terminal, run the device flow:

```bash
dotnet run --project apps/Korat.Cli -- login \
  --cloud http://localhost:5191 \
  --grpc http://localhost:5192
```

The CLI opens an approval page in the signed-in browser. After approval it
stores the CLI token separately from the browser session and points the local
runtime at this Cloud.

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

On **MCP servers**, copy your Space endpoint from **Connect an MCP client to
this Space**. Add it to a client that supports Streamable HTTP and MCP OAuth.
For a local development build the URL is
`http://localhost:5191/mcp/<space>`; use a client that permits loopback HTTP.
Deployed instances use HTTPS. Approve the client and any tool access requests
in the console; then list and invoke tools from that client.

Use a separate client registration when you need a separately revocable
identity. A publisher CLI token is not an OAuth credential for the MCP endpoint.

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
- If access stays pending, open the printed approval URL or use **Access** in the
  console.
- If a server is unavailable, keep its publisher `korat up` process running and
  check `korat runtimes`; availability is derived from recent heartbeats.
- If `/app/signin` says the SPA is missing, rerun `npm run build` in
  `apps/Korat.App`.

For implementation details, continue with [the developer guide](dev/README.md)
and [the current architecture](../ARCHITECTURE.md).
