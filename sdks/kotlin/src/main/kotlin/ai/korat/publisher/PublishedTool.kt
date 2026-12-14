package ai.korat.publisher

import io.modelcontextprotocol.kotlin.sdk.client.Client
import io.modelcontextprotocol.kotlin.sdk.types.CallToolRequest
import io.modelcontextprotocol.kotlin.sdk.types.CallToolRequestParams
import io.modelcontextprotocol.kotlin.sdk.types.CallToolResult
import io.modelcontextprotocol.kotlin.sdk.types.ListToolsRequest
import io.modelcontextprotocol.kotlin.sdk.types.McpJson
import io.modelcontextprotocol.kotlin.sdk.types.PaginatedRequestParams
import io.modelcontextprotocol.kotlin.sdk.types.TaskSupport
import io.modelcontextprotocol.kotlin.sdk.types.TextContent
import io.modelcontextprotocol.kotlin.sdk.types.Tool
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.withTimeout
import kotlinx.serialization.KSerializer
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.decodeFromJsonElement
import kotlinx.serialization.json.encodeToJsonElement
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.put

/** The tool definition reviewed by the host before it opens an admitted session. */
public class ToolDefinition(
    public val name: String,
    public val description: String,
    inputSchema: JsonObject,
    public val readOnlyHint: Boolean,
) {
    private val schema: JsonObject
    private val allowed: Set<String>
    private val required: Set<String>

    init {
        require(name.matches(Regex("[a-zA-Z0-9_.-]{1,128}"))) { "Invalid tool name." }
        require(inputSchema.fitsBody()) { "Tool schema exceeds the size limit." }
        val reviewedSchema = Json.parseToJsonElement(inputSchema.toString()).jsonObject
        val properties = reviewedSchema["properties"] as? JsonObject
        require(reviewedSchema["type"] == JsonPrimitive("object") && properties != null) {
            "Tool input must declare object properties."
        }
        require(reviewedSchema["additionalProperties"].let { it == null || it == JsonPrimitive(false) }) {
            "Tool input must use a closed set of top-level properties."
        }
        val requiredProperties = reviewedSchema["required"] ?: JsonArray(emptyList())
        require(requiredProperties is JsonArray) { "Invalid required tool parameters." }
        allowed = properties.keys
        required = requiredProperties.map { property ->
            require(property is JsonPrimitive && property.isString && property.content in allowed) {
                "Required parameters must be declared properties."
            }
            property.content
        }.toSet()
        require(required.size == requiredProperties.size) { "Duplicate required parameters." }
        schema = JsonObject(reviewedSchema + ("additionalProperties" to JsonPrimitive(false)))
    }

    internal val wire = buildJsonObject {
        put("name", name)
        put("description", description)
        put("inputSchema", schema)
        put("annotations", buildJsonObject { put("readOnlyHint", readOnlyHint) })
    }
    internal val sdkTool = McpJson.decodeFromJsonElement<Tool>(wire)

    internal fun accepts(arguments: JsonObject): Boolean =
        allowed.containsAll(arguments.keys) && arguments.keys.containsAll(required)
}

/** One permitted tool and the operation bound to it. */
public class PublishedTool private constructor(
    public val definition: ToolDefinition,
    private val operation: suspend (JsonObject) -> CallToolResult,
) {
    internal suspend fun invoke(arguments: JsonObject): CallToolResult {
        require(definition.accepts(arguments)) { "Invalid tool parameters." }
        currentCoroutineContext().ensureActive()
        return operation(arguments)
    }

    public companion object {
        /** Decode an application DTO and return a JSON object and its text representation. */
        public fun <Input, Output> typed(
            definition: ToolDefinition,
            input: KSerializer<Input>,
            output: KSerializer<Output>,
            handler: suspend (Input) -> Output,
        ): PublishedTool = PublishedTool(definition) { arguments ->
            val request = Json.decodeFromJsonElement(input, arguments)
            currentCoroutineContext().ensureActive()
            val result = handler(request)
            currentCoroutineContext().ensureActive()
            val json = Json.encodeToJsonElement(output, result).jsonObject
            CallToolResult(listOf(TextContent(json.toString())), isError = false, structuredContent = json)
        }

        /**
         * Bind only host-reviewed tools from an already connected, admitted client. The host owns
         * the client and must validate domain rules before forwarding each set of arguments.
         */
        public suspend fun select(
            upstream: Client,
            reviewed: List<ToolDefinition>,
            validate: (ToolDefinition, JsonObject) -> Boolean,
        ): List<PublishedTool> = withTimeout(10_000L) {
            require(reviewed.size in 1..MAX_TOOLS) { "Invalid reviewed catalog size." }
            val allowed = reviewed.associateBy(ToolDefinition::name)
            require(allowed.size == reviewed.size) { "Duplicate reviewed tools." }
            require(JsonArray(reviewed.map(ToolDefinition::wire)).fitsBody()) {
                "Reviewed catalog exceeds the size limit."
            }

            val seenTools = mutableSetOf<String>()
            val seenCursors = mutableSetOf<String>()
            var cursor: String? = null
            repeat(32) {
                val page = upstream.listTools(ListToolsRequest(cursor?.let { PaginatedRequestParams(cursor = it) }))
                require(McpJson.encodeToJsonElement(page).fitsBody()) { "Upstream page exceeds the size limit." }
                for (tool in page.tools) {
                    val expected = allowed[tool.name] ?: continue
                    val taskSupport = tool.execution?.taskSupport
                    require(
                        seenTools.add(tool.name) &&
                            tool.inputSchema == expected.sdkTool.inputSchema &&
                            tool.annotations?.readOnlyHint == expected.readOnlyHint &&
                            tool.outputSchema == null &&
                            (taskSupport == null || taskSupport == TaskSupport.Forbidden)
                    ) { "Unsupported or changed upstream tool definition." }
                }
                val next = page.nextCursor
                if (next == null) {
                    require(seenTools.size == allowed.size) { "Reviewed tool is missing upstream." }
                    return@withTimeout reviewed.sortedBy(ToolDefinition::name).map { definition ->
                        PublishedTool(definition) { arguments ->
                            require(validate(definition, arguments)) { "Invalid upstream arguments." }
                            currentCoroutineContext().ensureActive()
                            val request = CallToolRequest(CallToolRequestParams(definition.name, arguments))
                            val answer = upstream.callTool(request)
                            require(answer.isError != true && answer.content.isNotEmpty()) { "Upstream call failed." }
                            val text = answer.content.map { block ->
                                require(block is TextContent) { "Unsupported upstream content." }
                                TextContent(block.text)
                            }
                            CallToolResult(text, isError = false)
                        }
                    }
                }
                require(next.isNotEmpty() && seenCursors.add(next)) { "Invalid upstream pagination." }
                cursor = next
            }
            error("Upstream discovery exceeds the page limit.")
        }
    }
}

internal const val MAX_TOOLS = 64
internal const val MAX_BODY_BYTES = 1024 * 1024
internal fun JsonElement.fitsBody(): Boolean =
    toString().encodeToByteArray().size <= MAX_BODY_BYTES
