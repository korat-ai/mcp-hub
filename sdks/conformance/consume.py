"""Run outside the checkout in an isolated interpreter with the built wheel."""

import json
from importlib.metadata import files
from pathlib import Path

import anyio
from korat_publisher import PublishedTool, Publisher
from mcp import ClientSession, types
from mcp.shared.memory import create_client_server_memory_streams
from pydantic import BaseModel, ConfigDict


class Lookup(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)
    runbook_id: str


async def read(lookup: Lookup) -> dict[str, str]:
    if lookup.runbook_id != "release-rollback":
        raise ValueError("Unknown example ID")
    title = "Synthetic release rollback runbook"
    marker = "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1"
    return {
        "title": title,
        "marker": marker,
        "document": (
            f"# {title}\n\nFixture: {marker}\n\n"
            "This is a synthetic document. Reading it performs no rollback."
        ),
    }


async def main() -> None:
    assert any(path.name == "LICENSE" for path in files("korat-publisher") or ())
    fixture = json.loads(Path("runbooks-v1.json").read_text(encoding="utf-8"))
    assert fixture["fixtureVersion"] == 1
    definition = types.Tool(
        name="get_runbook",
        description="Read the synthetic release rollback runbook.",
        inputSchema={
            "type": "object",
            "properties": {"runbook_id": {"type": "string"}},
            "required": ["runbook_id"],
            "additionalProperties": False,
        },
        annotations=types.ToolAnnotations(readOnlyHint=True),
    )
    publisher = Publisher("runbooks", [PublishedTool.typed(definition, Lookup, read)])
    async with create_client_server_memory_streams() as (peer, server):
        async with anyio.create_task_group() as group:
            group.start_soon(publisher.serve, *server)
            async with ClientSession(*peer) as client:
                assert (await client.initialize()).serverInfo.version == "1"
                catalog = await client.list_tools()
                assert catalog.nextCursor is None
                (tool,) = catalog.tools
                assert tool.model_dump(by_alias=True, exclude_none=True) == fixture["tool"]
                missing = await client.call_tool("get_runbook", {"runbook_id": "not-found"})
                assert missing.isError
                reply = await client.call_tool("get_runbook", fixture["arguments"])
                assert not reply.isError and reply.structuredContent == fixture["result"]
                (block,) = reply.content
                assert block.type == "text" and json.loads(block.text) == fixture["result"]
                print("Wheel consumer matched runbooks-v1:", reply.structuredContent["title"])
            group.cancel_scope.cancel()


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Assertions are required for this check")
    anyio.run(main)
