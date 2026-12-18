from __future__ import annotations

import json
from collections.abc import AsyncIterator, Awaitable, Callable
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Any

import anyio
import pytest
from mcp import types
from mcp.client.session import ClientSession
from mcp.server import Server
from mcp.shared.memory import (
    create_client_server_memory_streams,
    create_connected_server_and_client_session,
)
from mcp.shared.exceptions import McpError
from pydantic import BaseModel

from korat_publisher import CONTRACT_VERSION, PublishedTool, Publisher

FIXTURE = json.loads(
    (Path(__file__).resolve().parents[2] / "conformance" / "runbooks-v1.json").read_text()
)
pytestmark = pytest.mark.anyio


@pytest.fixture
def anyio_backend() -> str:
    return "asyncio"


class Lookup(BaseModel):
    runbook_id: str


class Article(BaseModel):
    title: str
    marker: str
    document: str


def definition() -> types.Tool:
    return types.Tool.model_validate_json(json.dumps(FIXTURE["tool"]))


async def article(lookup: Lookup) -> Article:
    if lookup.runbook_id != FIXTURE["arguments"]["runbook_id"]:
        raise ValueError("internal lookup details")
    return Article.model_validate(FIXTURE["result"])


def typed(handler=article) -> PublishedTool:
    return PublishedTool.typed(definition(), Lookup, handler)


def assert_error(result: types.CallToolResult, message: str) -> None:
    assert result.isError
    assert result.structuredContent is None
    assert result.content == [types.TextContent(type="text", text=message)]


@asynccontextmanager
async def connected(publisher: Publisher) -> AsyncIterator[ClientSession]:
    with anyio.fail_after(10):
        async with create_client_server_memory_streams() as (client_streams, server_streams):
            async with anyio.create_task_group() as group:
                group.start_soon(publisher.serve, *server_streams)
                try:
                    async with ClientSession(*client_streams) as client:
                        initialization = await client.initialize()
                        assert initialization.serverInfo.version == CONTRACT_VERSION == "1"
                        assert initialization.capabilities.tools is not None
                        yield client
                finally:
                    group.cancel_scope.cancel()


def upstream(
    pages: Callable[[str | None], types.ListToolsResult] | None = None,
    call: Callable[[str, dict[str, Any]], Awaitable[types.CallToolResult]] | None = None,
) -> Server:
    server = Server("synthetic-upstream")

    @server.list_tools()
    async def list_tools(request: types.ListToolsRequest) -> types.ListToolsResult:
        cursor = request.params.cursor if request.params else None
        return pages(cursor) if pages else types.ListToolsResult(tools=[definition()])

    @server.call_tool(validate_input=False)
    async def call_tool(name: str, arguments: dict[str, Any]) -> types.CallToolResult:
        if call:
            return await call(name, arguments)
        return types.CallToolResult(content=[
            types.TextContent(type="text", text=json.dumps(FIXTURE["result"]))
        ])

    return server


async def assert_fixture(client: ClientSession, *, structured: bool) -> None:
    listed = await client.list_tools()
    assert len(listed.tools) == 1
    assert listed.tools[0].model_dump(mode="json", by_alias=True, exclude_none=True) == FIXTURE["tool"]
    result = await client.call_tool(FIXTURE["tool"]["name"], FIXTURE["arguments"])
    assert not result.isError
    assert len(result.content) == 1
    content = result.content[0]
    assert isinstance(content, types.TextContent)
    assert json.loads(content.text) == FIXTURE["result"]
    assert result.structuredContent == (FIXTURE["result"] if structured else None)


async def test_typed_fixture_and_input_result_errors() -> None:
    handler_calls = []

    async def handle(lookup: Lookup) -> Article:
        handler_calls.append(lookup.runbook_id)
        return await article(lookup)

    approved = definition()
    published = PublishedTool.typed(approved, Lookup, handle)
    approved.inputSchema["properties"]["runbook_id"]["type"] = "integer"
    copied = published.definition
    copied.description = "unreviewed change"
    async with connected(Publisher("runbooks", [published])) as client:
        await assert_fixture(client, structured=True)
        for args in (
            {},
            {"runbook_id": 3},
            {"runbook_id": None},
            {"runbook_id": "release-rollback", "unreviewed": True},
            {"runbook_id": "x" * (128 * 1024)},
        ):
            assert_error(await client.call_tool("get_runbook", args), "Invalid tool arguments")
        assert_error(await client.call_tool("get_runbook", {"runbook_id": "unknown"}), "Tool call failed")
        assert_error(await client.call_tool("not_published"), "Unknown tool")
        result = await client.send_request(
            types.ClientRequest(types.CallToolRequest(
                params=types.CallToolRequestParams(
                    name="get_runbook", arguments=FIXTURE["arguments"], task=types.TaskMetadata()
                )
            )),
            types.CallToolResult,
        )
        assert_error(result, "Task execution is unsupported")
    assert handler_calls == ["release-rollback", "unknown"]


async def test_typed_result_limit_and_declared_output_schema() -> None:
    async def huge(_: Lookup) -> str:
        return "x" * (128 * 1024)

    async with connected(Publisher("runbooks", [typed(huge)])) as client:
        assert_error(await client.call_tool("get_runbook", FIXTURE["arguments"]), "Tool call failed")

    reviewed = definition()
    reviewed.outputSchema = {
        "type": "object", "properties": {"title": {"type": "string"}}, "required": ["title"]
    }

    async def invalid(_: Lookup) -> dict:
        return {"title": 42}

    async with connected(Publisher("runbooks", [PublishedTool.typed(reviewed, Lookup, invalid)])) as client:
        assert_error(await client.call_tool("get_runbook", FIXTURE["arguments"]), "Invalid tool result")


async def test_existing_fixture_filters_input_and_metadata() -> None:
    calls = []
    server: Server

    async def handle(name: str, arguments: dict[str, Any]) -> types.CallToolResult:
        calls.append((name, arguments, server.request_context.meta))
        return types.CallToolResult(
            content=[types.TextContent(
                type="text", text=json.dumps(FIXTURE["result"]),
                annotations=types.Annotations(audience=["assistant"]),
                _meta={"upstream-note": "synthetic"},
            )],
            _meta={"upstream-note": "synthetic"},
        )

    server = upstream(call=handle)
    async with create_connected_server_and_client_session(server) as upstream_client:
        publisher = await Publisher.from_existing("runbooks", upstream_client, [definition()])
        async with connected(publisher) as client:
            await assert_fixture(client, structured=False)
            for args in ({}, {"runbook_id": 5}, {"runbook_id": "release-rollback", "_meta": True}):
                assert_error(await client.call_tool("get_runbook", args), "Invalid tool arguments")
            assert_error(await client.call_tool("unselected"), "Unknown tool")
            result = await client.call_tool(
                "get_runbook", FIXTURE["arguments"], meta={"caller-note": "synthetic"}
            )
            assert result.meta is None
            assert result.content == [
                types.TextContent(type="text", text=json.dumps(FIXTURE["result"]))
            ]
        assert not (await upstream_client.call_tool("get_runbook", FIXTURE["arguments"])).isError
    assert calls == [("get_runbook", FIXTURE["arguments"], None)] * 3


@pytest.mark.parametrize("drift", [
    "description", "read_only", "schema", "output_schema", "tasks", "metadata",
    "missing", "duplicate", "repeated_cursor", "empty_cursor", "page_count", "tool_count", "page_size",
])
async def test_selection_rejects_drift_and_unbounded_discovery(drift: str) -> None:
    actual = definition()
    if drift == "description":
        actual.description = "Changed"
    elif drift == "read_only":
        actual.annotations = types.ToolAnnotations(readOnlyHint=False)
    elif drift == "schema":
        actual.inputSchema["properties"]["runbook_id"]["type"] = "integer"
    elif drift == "output_schema":
        actual.outputSchema = {"type": "object"}
    elif drift == "tasks":
        actual.execution = types.ToolExecution(taskSupport="required")
    elif drift == "metadata":
        actual.meta = {"unexpected": "note"}
    elif drift == "missing":
        actual.name = "other"

    def pages(cursor: str | None) -> types.ListToolsResult:
        if drift == "duplicate":
            return types.ListToolsResult(tools=[actual], nextCursor="second" if cursor is None else None)
        if drift == "repeated_cursor":
            return types.ListToolsResult(tools=[], nextCursor="same")
        if drift == "empty_cursor":
            return types.ListToolsResult(tools=[actual], nextCursor="")
        if drift == "page_count":
            return types.ListToolsResult(tools=[], nextCursor=str(int(cursor or "0") + 1))
        if drift == "page_size":
            return types.ListToolsResult(
                tools=[actual, definition().model_copy(update={"name": "other", "description": "x" * (128 * 1024)})]
            )
        if drift == "tool_count":
            others = [definition().model_copy(update={"name": f"other-{i}"}) for i in range(256)]
            return types.ListToolsResult(tools=[actual, *others])
        return types.ListToolsResult(tools=[actual])

    async with create_connected_server_and_client_session(upstream(pages=pages)) as client:
        with pytest.raises(ValueError, match="Existing tool discovery failed"):
            await Publisher.from_existing("runbooks", client, [definition()])


async def test_selection_reads_every_page_and_snapshots_before_awaiting() -> None:
    reviewed = definition()
    cursors = []

    def pages(cursor: str | None) -> types.ListToolsResult:
        cursors.append(cursor)
        reviewed.description = "Changed during discovery"
        reviewed.inputSchema["properties"]["runbook_id"]["type"] = "integer"
        if cursor is None:
            return types.ListToolsResult(
                tools=[definition().model_copy(update={"name": "other"})], nextCursor="selected"
            )
        return types.ListToolsResult(tools=[definition()])

    async with create_connected_server_and_client_session(upstream(pages=pages)) as client:
        publisher = await Publisher.from_existing("runbooks", client, [reviewed])
        assert cursors == [None, "selected"]
        async with connected(publisher) as downstream:
            await assert_fixture(downstream, structured=False)


@pytest.mark.parametrize("kind", ["error", "structured", "image", "empty", "empty_text", "task", "oversized"])
async def test_upstream_result_contract(kind: str) -> None:
    async def handle(*_) -> types.CallToolResult:
        content = [types.TextContent(type="text", text="internal synthetic details")]
        if kind == "error":
            return types.CallToolResult(content=content, isError=True)
        if kind == "structured":
            return types.CallToolResult(content=content, structuredContent={"title": "Other"})
        if kind == "image":
            return types.CallToolResult(content=[
                types.ImageContent(type="image", data="dGVzdA==", mimeType="image/png")
            ])
        if kind == "empty":
            return types.CallToolResult(content=[])
        if kind == "empty_text":
            return types.CallToolResult(content=[types.TextContent(type="text", text="")])
        if kind == "task":
            return types.CallToolResult(
                content=content, _meta={"io.modelcontextprotocol/related-task": {"taskId": "test"}}
            )
        return types.CallToolResult(content=[types.TextContent(type="text", text="x" * (128 * 1024))])

    async with create_connected_server_and_client_session(upstream(call=handle)) as client:
        publisher = await Publisher.from_existing("runbooks", client, [definition()])
        async with connected(publisher) as downstream:
            result = await downstream.call_tool("get_runbook", FIXTURE["arguments"])
            assert_error(result, "Tool call failed" if kind == "oversized" else "Upstream tool call failed")


async def test_deadline_retains_capacity_across_sessions_until_handler_returns() -> None:
    release = anyio.Event()
    returned = anyio.Event()
    started = anyio.Event()

    async def handle(lookup: Lookup) -> Article:
        if not started.is_set():
            started.set()
            with anyio.CancelScope(shield=True):
                await release.wait()
                returned.set()
        return await article(lookup)

    publisher = Publisher("runbooks", [typed(handle)], max_parallel=1, call_timeout=0.05)
    async with connected(publisher) as first, connected(publisher) as second:
        try:
            assert_error(await first.call_tool("get_runbook", FIXTURE["arguments"]), "Tool call timed out")
            assert started.is_set()
            assert not returned.is_set()
            assert_error(
                await second.call_tool("get_runbook", FIXTURE["arguments"]), "Publisher capacity exhausted"
            )
        finally:
            release.set()
        await returned.wait()
        await assert_fixture(second, structured=True)


async def test_protocol_cancellation_keeps_slot_and_notifies_local_handler() -> None:
    started = anyio.Event()
    cancelled = anyio.Event()
    release = anyio.Event()
    returned = anyio.Event()

    async def handle(lookup: Lookup) -> Article:
        if not started.is_set():
            started.set()
            try:
                await anyio.sleep_forever()
            finally:
                cancelled.set()
                with anyio.CancelScope(shield=True):
                    await release.wait()
                    returned.set()
        return await article(lookup)

    publisher = Publisher("runbooks", [typed(handle)], max_parallel=1)
    async with connected(publisher) as first, connected(publisher) as second:
        async def call() -> None:
            with pytest.raises(McpError):
                await first.call_tool("get_runbook", FIXTURE["arguments"])

        async with anyio.create_task_group() as group:
            group.start_soon(call)
            try:
                await started.wait()
                # MCP 1.30.0 assigns sequential IDs, with initialize at 0
                # and the first tools/call (above) at 1.
                await first.send_notification(types.ClientNotification(types.CancelledNotification(
                    params=types.CancelledNotificationParams(requestId=1, reason="synthetic cancellation")
                )))
                await cancelled.wait()
                assert_error(
                    await second.call_tool("get_runbook", FIXTURE["arguments"]), "Publisher capacity exhausted"
                )
            finally:
                release.set()
            await returned.wait()
        await assert_fixture(second, structured=True)


async def test_peer_disconnect_cancels_running_handler_and_restores_capacity() -> None:
    started = anyio.Event()
    cancelled = anyio.Event()
    stopped = anyio.Event()

    async def handle(lookup: Lookup) -> Article:
        if not started.is_set():
            started.set()
            try:
                await anyio.sleep_forever()
            finally:
                cancelled.set()
        return await article(lookup)

    publisher = Publisher("runbooks", [typed(handle)], max_parallel=1)
    with anyio.fail_after(5):
        async with create_client_server_memory_streams() as (client_streams, server_streams):
            async with anyio.create_task_group() as group:
                async def serve() -> None:
                    await publisher.serve(*server_streams)
                    stopped.set()

                group.start_soon(serve)
                async with ClientSession(*client_streams) as client:
                    await client.initialize()

                    async def call() -> None:
                        with pytest.raises(McpError):
                            await client.call_tool("get_runbook", FIXTURE["arguments"])

                    group.start_soon(call)
                    await started.wait()
                    await client_streams[1].aclose()
                    await cancelled.wait()
                    await stopped.wait()
                group.cancel_scope.cancel()

        async with connected(publisher) as client:
            await assert_fixture(client, structured=True)


async def test_adapter_disconnect_is_bounded_and_upstream_remains_owned_by_host() -> None:
    started = anyio.Event()
    release = anyio.Event()
    stopped = anyio.Event()

    async def handle(*_) -> types.CallToolResult:
        if not started.is_set():
            started.set()
            await release.wait()
        return types.CallToolResult(content=[
            types.TextContent(type="text", text=json.dumps(FIXTURE["result"]))
        ])

    async with create_connected_server_and_client_session(upstream(call=handle)) as upstream_client:
        publisher = await Publisher.from_existing(
            "runbooks", upstream_client, [definition()], max_parallel=1, upstream_timeout=0.15
        )
        try:
            with anyio.fail_after(5):
                async with create_client_server_memory_streams() as (client_streams, server_streams):
                    async with anyio.create_task_group() as group:
                        async def serve() -> None:
                            await publisher.serve(*server_streams)
                            stopped.set()

                        group.start_soon(serve)
                        async with ClientSession(*client_streams) as client:
                            await client.initialize()

                            async def call() -> None:
                                with pytest.raises(McpError):
                                    await client.call_tool("get_runbook", FIXTURE["arguments"])

                            group.start_soon(call)
                            await started.wait()
                            await client_streams[1].aclose()
                            await stopped.wait()
                        group.cancel_scope.cancel()
        finally:
            release.set()
        assert not (await upstream_client.call_tool("get_runbook", FIXTURE["arguments"])).isError
        async with connected(publisher) as downstream:
            await assert_fixture(downstream, structured=False)


async def test_adapter_retains_capacity_until_upstream_call_returns() -> None:
    started = anyio.Event()
    release = anyio.Event()
    calls = []

    async def handle(name, args) -> types.CallToolResult:
        calls.append((name, args))
        if not started.is_set():
            started.set()
            await release.wait()
        return types.CallToolResult(content=[
            types.TextContent(type="text", text=json.dumps(FIXTURE["result"]))
        ])

    async with create_connected_server_and_client_session(upstream(call=handle)) as client:
        publisher = await Publisher.from_existing(
            "runbooks", client, [definition()], max_parallel=1, call_timeout=0.05, upstream_timeout=2
        )
        async with connected(publisher) as first, connected(publisher) as second:
            try:
                assert_error(await first.call_tool("get_runbook", FIXTURE["arguments"]), "Tool call timed out")
                assert started.is_set()
                assert_error(
                    await second.call_tool("get_runbook", FIXTURE["arguments"]), "Publisher capacity exhausted"
                )
                assert len(calls) == 1
            finally:
                release.set()
            with anyio.fail_after(1):
                while True:
                    result = await second.call_tool("get_runbook", FIXTURE["arguments"])
                    if not result.isError:
                        break
                    assert_error(result, "Publisher capacity exhausted")
                    await anyio.sleep(0)
            assert len(calls) == 2


async def test_catalog_and_option_limits() -> None:
    with pytest.raises(ValueError):
        Publisher("runbooks", [typed(), typed()])
    with pytest.raises(ValueError):
        Publisher("runbooks", [typed()], max_parallel=33)
    with pytest.raises(ValueError):
        Publisher("runbooks", [typed()], call_timeout=301)
    oversized = [
        PublishedTool.typed(
            definition().model_copy(update={"name": f"tool-{i}", "description": "x" * (10 * 1024)}),
            Lookup,
            article,
        )
        for i in range(14)
    ]
    with pytest.raises(ValueError, match="size limit"):
        Publisher("runbooks", oversized)
    malformed = definition().model_copy(update={"name": "unsupported name"})
    with pytest.raises(ValueError, match="Invalid tool name"):
        PublishedTool.typed(malformed, Lookup, article)
    metadata = definition().model_copy(update={"meta": {"synthetic": "note"}})
    with pytest.raises(ValueError, match="metadata"):
        PublishedTool.typed(metadata, Lookup, article)


@pytest.mark.parametrize("schema", [{}, {"type": "string"}, {"type": "array"}])
async def test_output_schema_must_declare_an_object(schema: dict[str, Any]) -> None:
    reviewed = definition()
    reviewed.outputSchema = schema
    with pytest.raises(ValueError, match="Output schema must describe a JSON object"):
        PublishedTool.typed(reviewed, Lookup, article)


@pytest.mark.parametrize("output", [False, True])
async def test_top_level_properties_are_portable_to_typescript(output: bool) -> None:
    reviewed = definition()
    if output:
        reviewed.outputSchema = {"type": "object", "properties": {"title": True}}
    else:
        reviewed.inputSchema["properties"]["runbook_id"] = True
    with pytest.raises(ValueError, match="Top-level property definitions must be objects"):
        PublishedTool.typed(reviewed, Lookup, article)

    # An empty property schema also allows any value and works with both clients.
    if output:
        reviewed.outputSchema = {"type": "object", "properties": {"title": {}}}
    else:
        reviewed.inputSchema["properties"]["runbook_id"] = {}
    async with connected(Publisher("runbooks", [PublishedTool.typed(reviewed, Lookup, article)])) as client:
        assert not (await client.call_tool("get_runbook", FIXTURE["arguments"])).isError
