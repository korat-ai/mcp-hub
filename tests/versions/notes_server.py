"""An MCP server with one tool, for tests. Adds a line to the file it is given for every start."""

import json
import sys

with open(sys.argv[1], "a", encoding="utf-8") as starts:
    starts.write("started\n")

TOOL = {"name": "read_note", "description": "Reads a note.",
        "inputSchema": {"type": "object", "properties": {"id": {"type": "string"}}}}

for line in sys.stdin:
    request = json.loads(line)
    if "id" not in request:
        continue
    match request["method"]:
        case "initialize":
            result = {"protocolVersion": request["params"]["protocolVersion"],
                      "capabilities": {"tools": {}}, "serverInfo": {"name": "notes", "version": "1"}}
        case "tools/list":
            result = {"tools": [TOOL]}
        case "tools/call":
            result = {"content": [{"type": "text", "text": f"note {request['params']['arguments']['id']}"}]}
        case _:
            result = {}
    print(json.dumps({"jsonrpc": "2.0", "id": request["id"], "result": result}), flush=True)
