package ai.korat.conformance.android

import android.app.Activity
import android.os.Bundle
import android.widget.TextView

class MainActivity : Activity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val toolLabel = rollbackTool()
        setContentView(TextView(this).apply { text = toolLabel })
    }

    private fun rollbackTool(): String =
        // These strings are present in DEX without defining or calling the SDK.
        "Lai/korat/publisher/PublishedTool; PublishedTool.typed PublisherSession.open"
}
