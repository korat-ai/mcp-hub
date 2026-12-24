import KoratPublisher
import MCP
import SwiftUI

private struct RunbookLookup: Decodable, Sendable {
    let runbook_id: String
}

private struct Runbook: Encodable, Sendable {
    let title: String
}

private let rollbackTitle = "Synthetic release rollback runbook"

@main
struct Consumer: App {
    private let publisher: PublisherSession

    init() {
        do {
            let definition = Tool(
                name: "get_runbook",
                description: "Read the synthetic rollback title",
                inputSchema: [
                    "type": "object",
                    "properties": ["runbook_id": ["type": "string"]],
                    "required": ["runbook_id"],
                    "additionalProperties": false,
                ],
                annotations: .init(readOnlyHint: true))
            let lookup = try PublishedTool(definition: definition) { (input: RunbookLookup) in
                guard input.runbook_id == "release-rollback" else {
                    throw PublisherError.invalidInput
                }
                return Runbook(title: rollbackTitle)
            }
            publisher = try PublisherSession(name: "runbooks", tools: [lookup])
        } catch {
            preconditionFailure("Invalid fixture: \(error)")
        }
    }

    var body: some Scene {
        WindowGroup { Text("Offline build check · No connection") }
    }
}
