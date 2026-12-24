package ai.korat.conformance.android

import ai.korat.publisher.AdmittedMcpChannel
import ai.korat.publisher.PublishedTool
import ai.korat.publisher.PublisherSession
import ai.korat.publisher.ToolDefinition
import android.app.Activity
import android.os.Bundle
import android.widget.TextView
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject

@Serializable
private data class RunbookLookup(val runbook_id: String)

@Serializable
private data class Runbook(val title: String)

class MainActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val tool = rollbackTool()
        setContentView(TextView(this).apply { text = tool.definition.name })
    }

    // An embedding app would supply an already admitted channel explicitly.
    suspend fun attach(channel: AdmittedMcpChannel): PublisherSession =
        PublisherSession.open("runbooks", listOf(rollbackTool()), channel)

    private fun rollbackTool(): PublishedTool {
        val schema = Json.parseToJsonElement(
            """{
                "type": "object",
                "properties": {"runbook_id": {"type": "string"}},
                "required": ["runbook_id"],
                "additionalProperties": false
            }""",
        ).jsonObject
        val definition = ToolDefinition(
            name = "get_runbook",
            description = "Read the synthetic rollback title",
            inputSchema = schema,
            readOnlyHint = true,
        )
        return PublishedTool.typed(definition, RunbookLookup.serializer(), Runbook.serializer()) { lookup ->
            require(lookup.runbook_id == "release-rollback")
            Runbook("Synthetic release rollback runbook")
        }
    }
}
