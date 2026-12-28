# Connect Claude Desktop to Korat Hub

In Korat Hub, open **MCP servers → Connect an MCP client to this Space**
and copy the Space URL. In a Claude Desktop account that supports remote MCP
connectors, add it as a custom connector and complete OAuth. Approve access
to the requested tools in Korat Hub.

The hub can read the messages of this connection while it relays them.

## With end-to-end encryption

To keep the hub from reading them, or if your plan only supports local servers,
connect one server at a time through the CLI. On the computer with Claude Desktop:

```sh
korat connect <server> --agent claude --setup
```

Add the printed entry to `claude_desktop_config.json` and restart Claude Desktop.
This works for the owner of the Space. The [CLI guide](dev/cli.md#5-connect--encrypted-access-for-one-app)
lists the limits. The old `korat connect --bridge` entry no longer works.

## The computer that runs the server

The machine hosting a local stdio MCP server still publishes it with
`korat up` or `korat service install`. See the [user guide](getting-started-user.en.md).
