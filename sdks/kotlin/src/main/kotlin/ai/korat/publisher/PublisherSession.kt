package ai.korat.publisher

import io.modelcontextprotocol.kotlin.sdk.server.ServerOptions
import io.modelcontextprotocol.kotlin.sdk.server.ServerSession
import io.modelcontextprotocol.kotlin.sdk.shared.AbstractTransport
import io.modelcontextprotocol.kotlin.sdk.shared.TransportSendOptions
import io.modelcontextprotocol.kotlin.sdk.types.CallToolRequest
import io.modelcontextprotocol.kotlin.sdk.types.CallToolResult
import io.modelcontextprotocol.kotlin.sdk.types.Implementation
import io.modelcontextprotocol.kotlin.sdk.types.InitializeResult
import io.modelcontextprotocol.kotlin.sdk.types.JSONRPCError
import io.modelcontextprotocol.kotlin.sdk.types.JSONRPCMessage
import io.modelcontextprotocol.kotlin.sdk.types.JSONRPCNotification
import io.modelcontextprotocol.kotlin.sdk.types.JSONRPCRequest
import io.modelcontextprotocol.kotlin.sdk.types.JSONRPCResponse
import io.modelcontextprotocol.kotlin.sdk.types.ListToolsRequest
import io.modelcontextprotocol.kotlin.sdk.types.ListToolsResult
import io.modelcontextprotocol.kotlin.sdk.types.McpJson
import io.modelcontextprotocol.kotlin.sdk.types.Method
import io.modelcontextprotocol.kotlin.sdk.types.RPCError
import io.modelcontextprotocol.kotlin.sdk.types.ServerCapabilities
import io.modelcontextprotocol.kotlin.sdk.types.TextContent
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.serialization.SerializationException
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import kotlinx.serialization.json.jsonObject

/**
 * One host-authenticated foreground channel for a specific execution identity.
 * Register callbacks before receiving messages and signal termination through onClosed.
 * Deliver lifecycle messages in order, bound inbound frames before allocating and decoding them,
 * and stop delivery and pending writes when closed. Independent tool calls may run concurrently.
 */
public interface AdmittedMcpChannel {
    public suspend fun start(onMessage: suspend (String) -> Unit, onClosed: () -> Unit)
    public suspend fun send(message: String)
    public suspend fun close()
}

/** One disposable foreground publisher. The host owns the admission and the platform lifecycle. */
public class PublisherSession private constructor(
    tools: List<PublishedTool>,
    channel: AdmittedMcpChannel,
    maxConcurrent: Int,
    private val callTimeoutMillis: Long,
) {
    private val catalog = tools.associateBy { it.definition.name }
    private val workers = SupervisorJob()
    private val scope = CoroutineScope(workers + Dispatchers.Default)
    private val slots = Semaphore(maxConcurrent)
    private val transport = WireTransport(channel, JsonArray(tools.map { it.definition.wire })) { workers.cancel() }

    /** Close on backgrounding, revocation or channel loss. Cancellation is cooperative. */
    public suspend fun close() {
        withContext(NonCancellable) { transport.close() }
    }

    private suspend fun call(request: CallToolRequest): CallToolResult {
        val tool = catalog[request.name] ?: return failed
        val arguments = request.arguments ?: JsonObject(emptyMap())
        if (transport.closed || request.task != null || !arguments.fitsBody() || !slots.tryAcquire()) return failed

        val work = scope.async {
            try {
                val result = tool.invoke(arguments)
                if (McpJson.encodeToJsonElement(result).fitsBody()) result else failed
            } catch (cancelled: CancellationException) {
                throw cancelled
            } catch (_: Exception) {
                failed
            }
        }
        work.invokeOnCompletion { slots.release() }
        return try {
            val result = withTimeoutOrNull(callTimeoutMillis) { work.await() }
            if (transport.closed) failed else result ?: failed
        } catch (_: CancellationException) {
            currentCoroutineContext().ensureActive()
            failed
        } finally {
            work.cancel()
        }
    }

    public companion object {
        private val failed = CallToolResult(listOf(TextContent("Tool unavailable.")), isError = true)

        /** Start exactly one session on the admitted channel. No credentials or network setup. */
        public suspend fun open(
            name: String,
            tools: List<PublishedTool>,
            channel: AdmittedMcpChannel,
            maxConcurrent: Int = 4,
            callTimeoutMillis: Long = 10_000,
        ): PublisherSession {
            val catalog = tools.sortedBy { it.definition.name }
            require(name.isNotBlank() && name.encodeToByteArray().size <= 128) { "Invalid publisher name." }
            require(catalog.size in 1..MAX_TOOLS && catalog.distinctBy { it.definition.name }.size == catalog.size) {
                "Invalid tool catalog."
            }
            require(maxConcurrent in 1..32 && callTimeoutMillis in 1..60_000) { "Invalid publisher limits." }
            require(JsonArray(catalog.map { it.definition.wire }).fitsBody()) { "Catalog exceeds the size limit." }

            val publisher = PublisherSession(catalog, channel, maxConcurrent, callTimeoutMillis)
            val session = ServerSession(
                Implementation(name = name, version = "1"),
                ServerOptions(ServerCapabilities(tools = ServerCapabilities.Tools(listChanged = false))),
                instructions = null,
            )
            session.setRequestHandler<ListToolsRequest>(Method.Defined.ToolsList) { _, _ ->
                ListToolsResult(catalog.map { it.definition.sdkTool })
            }
            session.setRequestHandler<CallToolRequest>(Method.Defined.ToolsCall) { request, _ ->
                publisher.call(request)
            }
            try {
                session.connect(publisher.transport)
                check(!publisher.transport.closed) { "Publisher channel is closed." }
                return publisher
            } catch (error: Throwable) {
                try {
                    publisher.close()
                } catch (closeError: Throwable) {
                    if (closeError !== error) error.addSuppressed(closeError)
                }
                throw error
            }
        }
    }
}

/** Bridges the official SDK to the host's wire channel while keeping the full approved schemas. */
private class WireTransport(
    private val channel: AdmittedMcpChannel,
    private val catalog: JsonArray,
    private val onTerminated: () -> Unit,
) : AbstractTransport() {
    private enum class Phase { NEW, INITIALIZING, NEGOTIATED, READY }
    private val phase = AtomicReference(Phase.NEW)
    private val terminated = AtomicBoolean()
    private val writer = Mutex()
    val closed: Boolean get() = terminated.get()

    override suspend fun start() {
        channel.start(::receive) { terminate() }
    }

    override suspend fun send(message: JSONRPCMessage, options: TransportSendOptions?) {
        try {
            writer.withLock {
                if (closed) return
                val encoded = McpJson.encodeToJsonElement(message).jsonObject
                val result = (message as? JSONRPCResponse)?.result
                val wire = if (result is ListToolsResult) {
                    JsonObject(encoded + ("result" to buildJsonObject { put("tools", catalog) }))
                } else {
                    encoded
                }
                if (result is InitializeResult) phase.compareAndSet(Phase.INITIALIZING, Phase.NEGOTIATED)
                channel.send(wire.toString())
            }
        } catch (cancelled: CancellationException) {
            throw cancelled
        } catch (failure: Exception) {
            withContext(NonCancellable) {
                try {
                    close()
                } catch (closeError: Exception) {
                    if (closeError !== failure) failure.addSuppressed(closeError)
                }
            }
            throw failure
        }
    }

    override suspend fun close() {
        if (terminate()) channel.close()
    }

    private fun terminate(): Boolean {
        if (!terminated.compareAndSet(false, true)) return false
        onTerminated()
        invokeOnCloseCallback()
        return true
    }

    private suspend fun receive(wire: String) {
        if (closed) return
        if (wire.length > 2 * MAX_BODY_BYTES || wire.encodeToByteArray().size > 2 * MAX_BODY_BYTES) {
            send(JSONRPCError(null, RPCError(-32600, "Message exceeds the size limit.")))
            return
        }
        val message = try {
            val envelope = McpJson.parseToJsonElement(wire) as? JsonObject
            if (envelope?.get("jsonrpc") != JsonPrimitive("2.0")) null
            else McpJson.decodeFromJsonElement<JSONRPCMessage>(envelope)
        } catch (_: SerializationException) {
            null
        }
        when (message) {
            is JSONRPCRequest -> {
                val allowed = when (message.method) {
                    Method.Defined.Initialize.value -> phase.compareAndSet(Phase.NEW, Phase.INITIALIZING)
                    Method.Defined.Ping.value -> true
                    else -> phase.get() == Phase.READY
                }
                if (allowed) _onMessage(message)
                else send(JSONRPCError(message.id, RPCError(-32600, "Invalid session state.")))
            }
            is JSONRPCNotification -> {
                if (message.method == Method.Defined.NotificationsInitialized.value &&
                    phase.compareAndSet(Phase.NEGOTIATED, Phase.READY)
                ) {
                    _onMessage(message)
                }
            }
            else -> send(JSONRPCError(null, RPCError(-32600, "Invalid publisher message.")))
        }
    }
}
