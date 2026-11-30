# Connect Claude Desktop to Korat Hub

In Korat Hub, open **MCP servers → Connect an MCP client to this Space**
and copy the Space URL. In a Claude Desktop account that supports remote MCP
connectors, add it as a custom connector and complete OAuth. Approve access
to the requested tools in Korat Hub.

Use your deployed HTTPS Space endpoint, not a local command in
`claude_desktop_config.json`. The old `korat connect --bridge` flow is
disabled. If your client or plan only supports stdio, use a client that
supports remote Streamable HTTP with OAuth.

The machine hosting a local stdio MCP server still publishes it with
`korat up` or `korat service install`. See the [user guide](getting-started-user.en.md).
