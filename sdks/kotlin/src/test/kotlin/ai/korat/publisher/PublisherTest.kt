package ai.korat.publisher

import io.modelcontextprotocol.kotlin.sdk.client.Client
import io.modelcontextprotocol.kotlin.sdk.server.ServerOptions
import io.modelcontextprotocol.kotlin.sdk.server.ServerSession
import io.modelcontextprotocol.kotlin.sdk.shared.AbstractTransport
import io.modelcontextprotocol.kotlin.sdk.shared.TransportSendOptions
import io.modelcontextprotocol.kotlin.sdk.types.CallToolRequest
import io.modelcontextprotocol.kotlin.sdk.types.CallToolRequestParams
import io.modelcontextprotocol.kotlin.sdk.types.CallToolResult
import io.modelcontextprotocol.kotlin.sdk.types.ImageContent
import io.modelcontextprotocol.kotlin.sdk.types.Implementation
import io.modelcontextprotocol.kotlin.sdk.types.JSONRPCMessage
import io.modelcontextprotocol.kotlin.sdk.types.JSONRPCRequest
import io.modelcontextprotocol.kotlin.sdk.types.ListToolsRequest
import io.modelcontextprotocol.kotlin.sdk.types.ListToolsResult
import io.modelcontextprotocol.kotlin.sdk.types.McpJson
import io.modelcontextprotocol.kotlin.sdk.types.Method
import io.modelcontextprotocol.kotlin.sdk.types.ServerCapabilities
import io.modelcontextprotocol.kotlin.sdk.types.TextContent
import java.io.File
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitCancellation
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class PublisherTest {
    private val fixture = Json.parseToJsonElement(
        File(checkNotNull(System.getProperty("runbooksFixture"))).readText(),
    ).jsonObject
    private val tool = fixture.getValue("tool").jsonObject
    private val arguments = fixture.getValue("arguments").jsonObject
    private val expected = fixture.getValue("result").jsonObject
    private val definition = ToolDefinition(
        name = tool.getValue("name").jsonPrimitive.content,
        description = tool.getValue("description").jsonPrimitive.content,
        inputSchema = tool.getValue("inputSchema").jsonObject,
        readOnlyHint = true,
    )

    @Serializable
    private data class Lookup(val runbook_id: String)

    // Independent example body. The consumer compares it to the shared fixture.
    @Serializable
    private data class Runbook(
        val title: String,
        val marker: String,
        val document: String,
    )

    private fun published(handler: suspend () -> Runbook = { rollback() }) =
        PublishedTool.typed(definition, Lookup.serializer(), Runbook.serializer()) { lookup ->
            require(lookup.runbook_id == "release-rollback")
            handler()
        }

    @Test
    fun typedRunbookMatchesTheSharedWireFixture() = runBlocking {
        val calls = AtomicInteger()
        val wire = MemoryChannel()
        val publisher = PublisherSession.open("runbooks", listOf(published {
            calls.incrementAndGet()
            rollback()
        }), wire)
        val client = wire.connectClient()
        try {
            assertEquals("runbooks", client.serverVersion?.name)
            assertFalse(client.serverCapabilities?.tools?.listChanged ?: true)
            assertEquals(listOf(definition.name), client.listTools().tools.map { it.name })
            assertEquals(tool, wire.discoveredTool())

            val success = client.getRunbook(arguments)
            assertEquals(false, success.isError)
            assertEquals(expected, success.structuredContent)
            assertEquals(expected, Json.parseToJsonElement((success.content.single() as TextContent).text))

            assertFailed(client.getRunbook(JsonObject(emptyMap())))
            assertFailed(client.getRunbook(JsonObject(arguments + ("extra" to JsonPrimitive(true)))))
            assertFailed(client.getRunbook(JsonObject(mapOf("runbook_id" to JsonPrimitive(7)))))
            assertFailed(client.getRunbook(arguments, name = "unreviewed"))
            assertFailed(client.getRunbook(JsonObject(mapOf("runbook_id" to JsonPrimitive("x".repeat(1024 * 1024))))))
            assertEquals(1, calls.get())
        } finally {
            publisher.close()
            client.close()
        }
    }

    @Test
    fun explicitUpstreamMirrorPassesOnlyReviewedText() = runBlocking {
        val upstreamWire = MemoryChannel()
        val hidden = ToolDefinition("unreviewed", "Hidden", definition.wire.getValue("inputSchema").jsonObject, true)
        val upstreamServer = upstreamWire.startUpstream(list = { request ->
            when (request.cursor) {
                null -> ListToolsResult(listOf(hidden.sdkTool), "second")
                "second" -> ListToolsResult(listOf(definition.sdkTool))
                else -> error("Unexpected cursor.")
            }
        }) {
            when (it.arguments?.get("runbook_id")) {
                JsonPrimitive("release-rollback") -> CallToolResult(
                    listOf(TextContent(expected.toString(), meta = JsonObject(mapOf("private" to JsonPrimitive("local only"))))),
                    structuredContent = JsonObject(mapOf("private" to JsonPrimitive("local only"))),
                )
                JsonPrimitive("bad-format") -> CallToolResult(listOf(ImageContent(data = "AA==", mimeType = "image/png")))
                else -> CallToolResult(listOf(TextContent("internal details")), isError = true)
            }
        }
        val upstream = upstreamWire.connectClient()
        val tools = PublishedTool.select(upstream, listOf(definition)) { _, input ->
            input["runbook_id"] != JsonPrimitive("blocked-by-host")
        }
        val downstreamWire = MemoryChannel()
        val publisher = PublisherSession.open("mirror", tools, downstreamWire)
        val downstream = downstreamWire.connectClient()
        try {
            assertEquals("second", upstream.listTools().nextCursor)
            assertEquals(listOf(definition.name), downstream.listTools().tools.map { it.name })
            assertEquals(tool, downstreamWire.discoveredTool())
            val result = downstream.getRunbook(arguments)
            assertEquals(expected, Json.parseToJsonElement((result.content.single() as TextContent).text))
            assertNull(result.content.single().meta)
            assertNull(result.structuredContent)
            assertFailed(downstream.getRunbook(arguments, name = "unreviewed"))
            for (id in listOf("bad-format", "error", "blocked-by-host")) {
                assertFailed(downstream.getRunbook(JsonObject(mapOf("runbook_id" to JsonPrimitive(id)))))
            }
            publisher.close()
            assertEquals("second", upstream.listTools().nextCursor)
        } finally {
            publisher.close()
            downstream.close()
            upstream.close()
            upstreamServer.close()
        }
    }

    @Test
    fun discoveryRejectsMissingDuplicateChangedOrCyclingUpstream() = runBlocking {
        val cases = listOf(
            listOf(ListToolsResult(emptyList())),
            listOf(ListToolsResult(listOf(definition.sdkTool, definition.sdkTool))),
            listOf(ListToolsResult(listOf(definition.sdkTool.copy(outputSchema = definition.sdkTool.inputSchema)))),
            listOf(ListToolsResult(listOf(definition.sdkTool.copy(annotations = null)))),
            listOf(ListToolsResult(emptyList(), "repeated"), ListToolsResult(emptyList(), "repeated")),
        )
        for (pages in cases) {
            val wire = MemoryChannel()
            val remaining = ArrayDeque(pages)
            val server = wire.startUpstream(list = { remaining.removeFirst() }) {
                error("Discovery must not call an upstream tool.")
            }
            val upstream = wire.connectClient()
            try {
                val result = runCatching { PublishedTool.select(upstream, listOf(definition)) { _, _ -> true } }
                assertTrue(result.exceptionOrNull() is IllegalArgumentException)
            } finally {
                upstream.close()
                server.close()
            }
        }
    }

    @Test
    fun capacityRemainsOccupiedUntilTimedOutHandlerActuallyFinishes() = runBlocking {
        val started = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        val wire = MemoryChannel()
        val calls = AtomicInteger()
        val publisher = PublisherSession.open("bounded", listOf(published {
            calls.incrementAndGet()
            withContext(NonCancellable) {
                started.complete(Unit)
                release.await()
            }
            rollback()
        }), wire, maxConcurrent = 1, callTimeoutMillis = 250)
        val client = wire.connectClient()
        try {
            val first = async { client.getRunbook(arguments) }
            withTimeout(2_000) { started.await() }
            assertFailed(client.getRunbook(arguments))
            assertFailed(withTimeout(2_000) { first.await() })
            assertFailed(client.getRunbook(arguments))
            assertEquals(1, calls.get())
        } finally {
            release.complete(Unit)
            publisher.close()
            client.close()
        }
    }

    @Test
    fun transportLossCancelsInFlightWorkAndSuppressesLateSuccess() = runBlocking {
        val entered = CompletableDeferred<Unit>()
        val cancelled = CompletableDeferred<Unit>()
        val wire = MemoryChannel()
        val publisher = PublisherSession.open("lifetime", listOf(published {
            entered.complete(Unit)
            try {
                awaitCancellation()
            } finally {
                cancelled.complete(Unit)
            }
        }), wire)
        val client = wire.connectClient()
        try {
            val call = async { runCatching { client.getRunbook(arguments) } }
            withTimeout(2_000) { entered.await() }
            wire.close()
            withTimeout(2_000) { cancelled.await() }
            assertTrue(withTimeout(2_000) { call.await() }.isFailure)
            assertTrue(wire.responses.none { expected.getValue("marker").jsonPrimitive.content in it })
        } finally {
            publisher.close()
            client.close()
        }
    }

    @Test
    fun failedWriteClosesTheChannelBeforeAnyFurtherToolCall() = runBlocking {
        val calls = AtomicInteger()
        val wire = MemoryChannel()
        val publisher = PublisherSession.open("write-failure", listOf(published {
            calls.incrementAndGet()
            rollback()
        }), wire)
        val client = wire.connectClient()
        try {
            wire.failWrites.set(true)
            assertTrue(runCatching { client.listTools() }.isFailure)
            wire.failWrites.set(false)
            assertTrue(runCatching { client.getRunbook(arguments) }.isFailure)
            assertEquals(0, calls.get())
        } finally {
            publisher.close()
            client.close()
        }
    }

    @Test
    fun rejectedFramesAndSessionCloseNeverReachTheHandler() = runBlocking {
        val calls = AtomicInteger()
        val wire = MemoryChannel()
        val publisher = PublisherSession.open("handshake", listOf(published {
            calls.incrementAndGet()
            rollback()
        }), wire)
        val early = """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_runbook","arguments":$arguments}}"""
        try {
            wire.receive("""{"jsonrpc":"2.0","method":"notifications/initialized"}""")
            wire.receive(early)
            wire.receive(early.replace("2.0", "1.0"))
            assertEquals(2, wire.responses.count { "error" in Json.parseToJsonElement(it).jsonObject })
            assertEquals(0, calls.get())
            publisher.close()
            wire.receive(early)
            assertEquals(2, wire.responses.size)
            assertEquals(0, calls.get())
        } finally {
            publisher.close()
        }
    }

    @Test
    fun rejectedResultsAndStartupErrorsStayInsideTheSession() = runBlocking {
        val failedStart = object : AdmittedMcpChannel {
            var cleaned = false
            override suspend fun start(onMessage: suspend (String) -> Unit, onClosed: () -> Unit) {
                error("Could not start.")
            }
            override suspend fun send(message: String) = Unit
            override suspend fun close() { cleaned = true }
        }
        val start = runCatching { PublisherSession.open("broken", listOf(published()), failedStart) }
        assertTrue(start.isFailure)
        assertTrue(failedStart.cleaned)

        val wire = MemoryChannel()
        val attempt = AtomicInteger()
        val publisher = PublisherSession.open("result-limits", listOf(published {
            if (attempt.incrementAndGet() == 1) error("internal app details")
            rollback().copy(document = "x".repeat(1024 * 1024))
        }), wire)
        val client = wire.connectClient()
        try {
            repeat(2) { assertFailed(client.getRunbook(arguments)) }
            assertEquals(2, attempt.get())
        } finally {
            publisher.close()
            client.close()
        }
    }

    private fun assertFailed(result: CallToolResult) {
        assertEquals(true, result.isError)
        assertEquals("Tool unavailable.", (result.content.single() as TextContent).text)
        assertNull(result.structuredContent)
    }

    private suspend fun Client.getRunbook(input: JsonObject, name: String = definition.name) =
        callTool(CallToolRequest(CallToolRequestParams(name, input)))

    private fun rollback() = Runbook(
        title = "Synthetic release rollback runbook",
        marker = "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1",
        document = "# Synthetic release rollback runbook\n\nFixture: SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1\n\n" +
            "This is a synthetic document. Reading it performs no rollback.",
    )
}

private class MemoryChannel : AdmittedMcpChannel {
    val responses = ConcurrentLinkedQueue<String>()
    val failWrites = AtomicBoolean()
    private val closed = AtomicBoolean()
    private val deliveries = CoroutineScope(SupervisorJob() + Dispatchers.Default)
    private lateinit var onMessage: suspend (String) -> Unit
    private lateinit var onClosed: () -> Unit
    private lateinit var toClient: suspend (String) -> Unit
    private lateinit var closeClient: () -> Unit

    override suspend fun start(onMessage: suspend (String) -> Unit, onClosed: () -> Unit) {
        this.onMessage = onMessage
        this.onClosed = onClosed
    }

    override suspend fun send(message: String) {
        check(!closed.get() && !failWrites.get())
        responses.add(message)
        if (::toClient.isInitialized) toClient(message)
    }

    override suspend fun close() {
        if (closed.compareAndSet(false, true)) {
            onClosed()
            if (::closeClient.isInitialized) closeClient()
            deliveries.cancel()
        }
    }

    suspend fun receive(message: String) = onMessage(message)

    fun discoveredTool(): JsonObject = responses.map { Json.parseToJsonElement(it).jsonObject }
        .first { it["result"]?.jsonObject?.containsKey("tools") == true }
        .getValue("result").jsonObject.getValue("tools").jsonArray.single().jsonObject

    suspend fun connectClient(): Client = Client(Implementation(name = "synthetic-test", version = "1")).apply {
        connect(object : AbstractTransport() {
            override suspend fun start() {
                toClient = { _onMessage(McpJson.decodeFromString<JSONRPCMessage>(it)) }
                closeClient = { invokeOnCloseCallback() }
            }

            override suspend fun send(message: JSONRPCMessage, options: TransportSendOptions?) {
                check(!closed.get())
                val encoded = McpJson.encodeToString(message)
                if (message is JSONRPCRequest && message.method == Method.Defined.ToolsCall.value) {
                    deliveries.launch { receive(encoded) }
                } else {
                    receive(encoded)
                }
            }

            override suspend fun close() = this@MemoryChannel.close()
        })
    }

    suspend fun startUpstream(
        list: (ListToolsRequest) -> ListToolsResult,
        call: suspend (CallToolRequest) -> CallToolResult,
    ): ServerSession = ServerSession(
        Implementation(name = "synthetic-upstream", version = "1"),
        ServerOptions(ServerCapabilities(tools = ServerCapabilities.Tools(listChanged = false))),
        instructions = null,
    ).apply {
        setRequestHandler<ListToolsRequest>(Method.Defined.ToolsList) { request, _ -> list(request) }
        setRequestHandler<CallToolRequest>(Method.Defined.ToolsCall) { request, _ -> call(request) }
        connect(object : AbstractTransport() {
            override suspend fun start() {
                this@MemoryChannel.start(
                    onMessage = { _onMessage(McpJson.decodeFromString<JSONRPCMessage>(it)) },
                    onClosed = { invokeOnCloseCallback() },
                )
            }

            override suspend fun send(message: JSONRPCMessage, options: TransportSendOptions?) =
                this@MemoryChannel.send(McpJson.encodeToString(message))

            override suspend fun close() = this@MemoryChannel.close()
        })
    }
}
