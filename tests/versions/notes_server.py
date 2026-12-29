"""An MCP server with one tool, for tests. Adds a line to the file it is given for every start and call."""

import json
import sys
import time


def note(event: str) -> None:
    with open(sys.argv[1], "a", encoding="utf-8") as file:
        file.write(f"{event}\n")


note("started")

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
        case "tools/call" if request["params"]["name"] == TOOL["name"]:
            note("called")
            time.sleep(request["params"]["arguments"].get("seconds", 0))
            result = {"content": [{"type": "text", "text": f"note {request['params']['arguments']['id']}"}]}
        case _:
            result = {}
    print(json.dumps({"jsonrpc": "2.0", "id": request["id"], "result": result}), flush=True)
