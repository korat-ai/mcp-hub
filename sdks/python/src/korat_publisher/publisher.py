"""A fixed, bounded catalog served using the official MCP SDK."""

from __future__ import annotations

import json
import math
import re
from collections.abc import Awaitable, Callable, Sequence
from datetime import timedelta
from typing import Any, TypeVar

import anyio
from anyio.abc import TaskGroup
from anyio.streams.memory import MemoryObjectReceiveStream, MemoryObjectSendStream
from jsonschema import Draft202012Validator
from mcp import types
from mcp.client.session import ClientSession
from mcp.server import Server
from mcp.shared.message import SessionMessage
from pydantic import BaseModel, ValidationError
from referencing import Registry

CONTRACT_VERSION = "1"
_MAX_BODY = 128 * 1024
_MAX_TOOLS = 32
_MAX_PAGES = 8
_MAX_DISCOVERED_TOOLS = 256
_DISCOVERY_TIMEOUT = 15.0

Request = TypeVar("Request", bound=BaseModel)
ToolValue = str | dict[str, Any] | BaseModel
ToolHandler = Callable[[dict[str, Any]], Awaitable[types.CallToolResult]]


def _json(value: Any) -> str:
    return json.dumps(
        value, ensure_ascii=False, allow_nan=False, separators=(",", ":"), sort_keys=True
    )


def _bounded_json(value: Any) -> str:
    encoded = _json(value)
    if len(encoded.encode("utf-8")) > _MAX_BODY:
        raise ValueError("Publisher body exceeds size limit")
    return encoded


def _tool_wire(tool: types.Tool) -> dict[str, Any]:
    return tool.model_dump(mode="json", by_alias=True, exclude_none=True)


def _error(message: str) -> types.CallToolResult:
    return types.CallToolResult(
        content=[types.TextContent(type="text", text=message)], isError=True
    )


def _text_result(text: str) -> types.CallToolResult:
    return types.CallToolResult(content=[types.TextContent(type="text", text=text)])


def _schema_validator(schema: dict[str, Any]) -> Draft202012Validator:
    dialect = "https://json-schema.org/draft/2020-12/schema"
    if schema.get("$schema", dialect) != dialect:
        raise ValueError("Only Draft 2020-12 schemas are supported")
    Draft202012Validator.check_schema(schema)
    # The TypeScript MCP client parses every tool before returning a catalog.
    # Its top-level property definitions must be objects, even for a no-op schema.
    if any(not isinstance(prop, dict) for prop in schema.get("properties", {}).values()):
        raise ValueError("Top-level property definitions must be objects")
    # Resolve references only against this document and the bundled metaschemas.
    return Draft202012Validator(schema, registry=Registry())


def _snapshot(definition: types.Tool) -> types.Tool:
    return types.Tool.model_validate_json(_bounded_json(_tool_wire(definition)))


def _validate_definition(definition: types.Tool) -> None:
    if re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", definition.name) is None:
        raise ValueError("Invalid tool name")
    if definition.meta is not None or definition.icons is not None or definition.model_extra:
        raise ValueError("Tool metadata and extensions are unsupported")
    if definition.execution and (
        definition.execution.taskSupport not in (None, "forbidden")
        or definition.execution.model_extra
    ):
        raise ValueError("Task-enabled tools are unsupported")
    schema = definition.inputSchema
    if (
        schema.get("type") != "object"
        or not isinstance(schema.get("properties"), dict)
        or schema.get("additionalProperties") is not False
    ):
        raise ValueError("A fixed object input schema is required")
    _schema_validator(schema)
    if not set(schema.get("required", [])).issubset(schema["properties"]):
        raise ValueError("Required input keys must be declared properties")
    if definition.outputSchema is not None:
        if definition.outputSchema.get("type") != "object":
            raise ValueError("Output schema must describe a JSON object")
        _schema_validator(definition.outputSchema)


class PublishedTool:
    """A reviewed immutable catalog entry and its asynchronous implementation."""

    def __init__(self, definition: types.Tool, *, _invoke: ToolHandler) -> None:
        self._definition = _snapshot(definition)
        _validate_definition(self._definition)
        self._validator = _schema_validator(self._definition.inputSchema)
        self._invoke = _invoke

    @property
    def definition(self) -> types.Tool:
        """Return a copy of the approved MCP definition."""
        return self._definition.model_copy(deep=True)

    @classmethod
    def typed(
        cls,
        definition: types.Tool,
        request_type: type[Request],
        handler: Callable[[Request], Awaitable[ToolValue]],
    ) -> PublishedTool:
        """Validate arguments, then invoke a typed Pydantic request handler."""
        approved = _snapshot(definition)
        _validate_definition(approved)
        output_validator = (
            _schema_validator(approved.outputSchema)
            if approved.outputSchema is not None else None
        )

        async def invoke(arguments: dict[str, Any]) -> types.CallToolResult:
            try:
                request = request_type.model_validate(arguments, strict=True, extra="forbid")
            except ValidationError:
                return _error("Invalid tool arguments")
            value = await handler(request)
            if isinstance(value, str):
                if approved.outputSchema is not None:
                    return _error("Invalid tool result")
                return _text_result(value)
            if isinstance(value, BaseModel):
                value = value.model_dump(mode="json")
            if isinstance(value, dict):
                if output_validator is not None and not output_validator.is_valid(value):
                    return _error("Invalid tool result")
                payload = _bounded_json(value)
                return types.CallToolResult(
                    content=[types.TextContent(type="text", text=payload)],
                    structuredContent=json.loads(payload),
                )
            return _error("Invalid tool result")

        return cls(approved, _invoke=invoke)


class Publisher:
    """A fixed catalog with shared, fail-fast execution capacity."""

    version = CONTRACT_VERSION

    def __init__(
        self,
        name: str,
        tools: Sequence[PublishedTool],
        *,
        max_parallel: int = 4,
        call_timeout: float = 30.0,
    ) -> None:
        if not name:
            raise ValueError("A publisher name is required")
        if (
            not isinstance(max_parallel, int)
            or isinstance(max_parallel, bool)
            or not 1 <= max_parallel <= 32
        ):
            raise ValueError("max_parallel must be between 1 and 32")
        if (
            isinstance(call_timeout, bool)
            or not math.isfinite(call_timeout)
            or not 0 < call_timeout <= 300
        ):
            raise ValueError("call_timeout must be positive and at most 300 seconds")
        self._name = name
        self._tools = {tool._definition.name: tool for tool in tools}
        if not 0 < len(tools) <= _MAX_TOOLS or len(self._tools) != len(tools):
            raise ValueError("Catalog must contain 1–32 uniquely named tools")
        _bounded_json(types.ListToolsResult(
            tools=[tool.definition for tool in self._tools.values()]
        ).model_dump(mode="json", by_alias=True, exclude_none=True))
        self._capacity = anyio.CapacityLimiter(max_parallel)
        self._call_timeout = call_timeout

    @classmethod
    async def from_existing(
        cls,
        name: str,
        client: ClientSession,
        reviewed: Sequence[types.Tool],
        *,
        max_parallel: int = 4,
        call_timeout: float = 30.0,
        upstream_timeout: float = 60.0,
    ) -> Publisher:
        """Select only explicitly approved text tools from an initialized client."""
        if (
            isinstance(upstream_timeout, bool)
            or not math.isfinite(upstream_timeout)
            or not 0 < upstream_timeout <= 300
        ):
            raise ValueError("upstream_timeout must be positive and at most 300 seconds")
        if not 0 < len(reviewed) <= _MAX_TOOLS:
            raise ValueError("Select 1–32 uniquely named tools")
        approved = [_snapshot(tool) for tool in reviewed]
        by_name = {tool.name: _json(_tool_wire(tool)) for tool in approved}
        if len(by_name) != len(approved):
            raise ValueError("Select 1–32 uniquely named tools")
        for tool in approved:
            _validate_definition(tool)
            if tool.outputSchema is not None:
                raise ValueError("Existing tools must have text output")
        def adapt(definition: types.Tool) -> PublishedTool:
            async def invoke(arguments: dict[str, Any]) -> types.CallToolResult:
                # ClientSession doesn't expose a request ID or cancel hook for
                # call_tool. Keep the local slot until the awaited call exits.
                with anyio.fail_after(upstream_timeout, shield=True):
                    result = await client.call_tool(
                        definition.name,
                        arguments,
                        read_timeout_seconds=timedelta(seconds=upstream_timeout),
                    )
                if (
                    result.isError
                    or result.structuredContent is not None
                    or not result.content
                    or result.model_extra
                    or "io.modelcontextprotocol/related-task" in (result.meta or {})
                ):
                    return _error("Upstream tool call failed")
                _bounded_json(result.model_dump(mode="json", by_alias=True, exclude_none=True))
                texts = []
                for content in result.content:
                    if (
                        not isinstance(content, types.TextContent)
                        or content.model_extra
                        or "io.modelcontextprotocol/related-task" in (content.meta or {})
                    ):
                        return _error("Upstream tool call failed")
                    texts.append(types.TextContent(type="text", text=content.text))
                if not any(content.text for content in texts):
                    return _error("Upstream tool call failed")
                return types.CallToolResult(content=texts)

            return PublishedTool(definition, _invoke=invoke)

        publisher = cls(
            name,
            [adapt(tool) for tool in approved],
            max_parallel=max_parallel,
            call_timeout=call_timeout,
        )
        try:
            with anyio.fail_after(_DISCOVERY_TIMEOUT):
                await cls._discover(client, by_name)
        except Exception:
            raise ValueError("Existing tool discovery failed") from None
        return publisher

    @staticmethod
    async def _discover(client: ClientSession, approved: dict[str, str]) -> None:
        found: set[str] = set()
        cursors: set[str] = set()
        cursor: str | None = None
        count = 0
        for _ in range(_MAX_PAGES):
            page = await client.list_tools(
                params=types.PaginatedRequestParams(cursor=cursor) if cursor else None
            )
            _bounded_json(page.model_dump(mode="json", by_alias=True, exclude_none=True))
            count += len(page.tools)
            if count > _MAX_DISCOVERED_TOOLS:
                raise ValueError("Too many upstream tools")
            for tool in page.tools:
                if tool.name not in approved:
                    continue
                if tool.name in found or _json(_tool_wire(tool)) != approved[tool.name]:
                    raise ValueError("Changed or duplicate upstream tool")
                found.add(tool.name)
            cursor = page.nextCursor
            if cursor is None:
                if found != approved.keys():
                    raise ValueError("Reviewed tool missing")
                return
            if not cursor or cursor in cursors:
                raise ValueError("Invalid upstream cursor")
            cursors.add(cursor)
        raise ValueError("Too many upstream pages")

    async def serve(
        self,
        read_stream: MemoryObjectReceiveStream[SessionMessage | Exception],
        write_stream: MemoryObjectSendStream[SessionMessage],
    ) -> None:
        """Serve one admitted session until peer close or cancellation."""
        server = Server(self._name, version=self.version)
        async with anyio.create_task_group() as workers:
            @server.list_tools()
            async def list_tools() -> list[types.Tool]:
                return [tool.definition for tool in self._tools.values()]

            @server.call_tool(validate_input=False)
            async def call_tool(name: str, arguments: dict[str, Any]) -> types.CallToolResult:
                if server.request_context.experimental.is_task:
                    return _error("Task execution is unsupported")
                return await self._call(workers, name, arguments)

            try:
                await server.run(
                    read_stream, write_stream, server.create_initialization_options()
                )
            finally:
                workers.cancel_scope.cancel()

    async def _call(
        self, workers: TaskGroup, name: str, arguments: dict[str, Any]
    ) -> types.CallToolResult:
        tool = self._tools.get(name)
        if tool is None:
            return _error("Unknown tool")
        try:
            _bounded_json(arguments)
        except (ValueError, TypeError, UnicodeError, RecursionError):
            return _error("Invalid tool arguments")

        borrower = object()
        try:
            self._capacity.acquire_on_behalf_of_nowait(borrower)
        except anyio.WouldBlock:
            return _error("Publisher capacity exhausted")

        finished = anyio.Event()
        invocation = anyio.CancelScope()
        result = _error("Tool call failed")

        async def execute() -> None:
            nonlocal result
            try:
                with invocation:
                    await anyio.lowlevel.checkpoint()
                    if (
                        not arguments.keys() <= tool._definition.inputSchema["properties"].keys()
                        or not tool._validator.is_valid(arguments)
                    ):
                        result = _error("Invalid tool arguments")
                        return
                    reply = await tool._invoke(arguments)
                    _bounded_json(reply.model_dump(mode="json", by_alias=True, exclude_none=True))
                    result = reply
            except Exception:
                # Validation and callback errors may contain caller data.
                result = _error("Tool call failed")
            finally:
                self._capacity.release_on_behalf_of(borrower)
                finished.set()

        try:
            workers.start_soon(execute)
        except BaseException:
            self._capacity.release_on_behalf_of(borrower)
            raise
        try:
            with anyio.move_on_after(self._call_timeout) as deadline:
                await finished.wait()
            if deadline.cancel_called:
                return _error("Tool call timed out")
            return result
        finally:
            invocation.cancel()
