# Android foreground publisher

This Android library uses the [official Kotlin MCP SDK 0.14.0](https://github.com/modelcontextprotocol/kotlin-sdk/tree/0.14.0).
It targets Android API 26 or later. The app supplies one authenticated and
authorized `AdmittedMcpChannel` per foreground session. The channel exchanges
individual JSON-RPC messages. Device enrollment, consent, network transport and
Android lifecycle integration belong to the embedding app.

## Register an app operation

Include this directory as an Android library module in the app's Gradle build
and depend on that module. Set the Android library and Kotlin serialization
plugin versions in the app's settings or root build, as shown in
[`settings.gradle.kts`](settings.gradle.kts). Enable Kotlin serialization in
the app when it generates serializers for its DTOs. The example returns
synthetic data.

```kotlin
import ai.korat.publisher.AdmittedMcpChannel
import ai.korat.publisher.PublishedTool
import ai.korat.publisher.PublisherSession
import ai.korat.publisher.ToolDefinition
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject

@Serializable data class Lookup(val runbook_id: String)
@Serializable data class Article(val title: String)

suspend fun attach(channel: AdmittedMcpChannel): PublisherSession {
    val schema = Json.parseToJsonElement(
        """{
            "type": "object",
            "properties": {"runbook_id": {"type": "string"}},
            "required": ["runbook_id"],
            "additionalProperties": false
        }""",
    ).jsonObject
    val definition = ToolDefinition("get_runbook", "Read the synthetic rollback title", schema, readOnlyHint = true)
    val tool = PublishedTool.typed(definition, Lookup.serializer(), Article.serializer()) { lookup ->
        require(lookup.runbook_id == "release-rollback")
        Article("Synthetic release rollback runbook")
    }
    return PublisherSession.open("runbooks", listOf(tool), channel)
}
```

For an existing MCP service, pass the app's already connected Kotlin MCP
`Client` and a fixed list of reviewed definitions to
`PublishedTool.select(client, listOf(definition)) { _, args -> validate(args) }`.
Use a validator that explicitly enforces the approved inputs at the upstream
boundary. The adapter compares the properties and other fields represented by
the Kotlin SDK's schema model and advertises the full locally reviewed schema.
It accepts only ordinary tools with text output and forwards only the text.
The app owns the upstream client. Open a fresh publisher after a reviewed
definition or execution identity changes.

## Lifecycle and limits

Call `session.close()` when the app backgrounds, admission is revoked or the
channel is lost. The channel should signal peer closure, stop I/O and discard
pending writes when closed. Send initialization messages in order. The host is
responsible for bounding inbound frames before allocating or decoding them
and for controlling the number of concurrent message deliveries. Use a
separate publisher and upstream client for each execution identity.

Each publisher accepts at most 64 tools. Upstream selection reads up to 32
pages with a 10-second deadline. Calls default to four concurrent handlers
with no waiting queue and a 10-second deadline. A handler that ignores
cancellation keeps its slot until it returns. The publisher bounds the
serialized catalog, arguments and results to 1 MiB each and accepts inbound
messages up to 2 MiB. Cancellation is cooperative, so an external action may
already have run when a call times out or the channel closes. Leave retries of
such actions to the service's own execution semantics.

Input schemas require a fixed top-level object shape. The SDK enforces declared
and required top-level keys. Full JSON Schema validation, domain rules and
authorization remain the application's responsibility. Read-only annotations
describe intent. Enforce allowed side effects at the service.

## Reproduce from the repository root

Use JDK 17 or newer, Gradle 9.4.1 or newer, and Android SDK platform and build
tools 36. Set `ANDROID_HOME` to the installed SDK.

```sh
gradle -p sdks/kotlin testDebugUnitTest assembleRelease lintRelease
```

The build produces `sdks/kotlin/build/outputs/aar/korat-publisher-kotlin-release.aar`.
The JVM tests exchange serialized messages in memory through official MCP
clients and server sessions. Both publisher paths compare discovery and call
output against the shared [Runbooks fixture](../conformance/runbooks-v1.json).
Device behavior, Android lifecycle integration, sign-in and live MCP endpoints
require separate testing.

For an integrator consuming a transferred AAR, use the
[standalone Android app check](../conformance/android/README.md). It builds
an unsigned APK offline from the verified AAR and inspects the packaged
publisher classes and the sample's calls to the typed API.
