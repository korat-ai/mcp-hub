import Foundation
import MCP

public enum PublisherError: Error, Sendable, Equatable {
    case invalidCatalog, invalidInput, invalidOutput, capacity, stopped, upstream
}

// Both handlers and adapters expose only an explicitly declared set of keys.
// The actual service still enforces domain and nested JSON schema constraints.
private struct InputKeys: Sendable {
    let allowed: Set<String>
    let required: Set<String>

    init(_ definition: Tool) throws {
        guard let schema = definition.inputSchema.objectValue, schema["type"]?.stringValue == "object",
              let properties = schema["properties"]?.objectValue,
              schema["additionalProperties"] == nil || schema["additionalProperties"] == .bool(false),
              schema["patternProperties"] == nil, schema["$ref"] == nil,
              let keys = (schema["required"] ?? .array([])).arrayValue else { throw PublisherError.invalidCatalog }
        allowed = Set(properties.keys)
        required = Set(keys.compactMap { $0.stringValue })
        guard required.count == keys.count, required.isSubset(of: allowed) else {
            throw PublisherError.invalidCatalog
        }
    }

    func validate(_ args: [String: Value]) throws {
        let keys = Set(args.keys)
        guard keys.isSubset(of: allowed), required.isSubset(of: keys) else { throw PublisherError.invalidInput }
    }
}

/// An explicit tool definition approved by the host. No tool is exposed by discovery alone.
public struct PublishedTool: Sendable {
    public let definition: Tool
    fileprivate let invoke: @Sendable ([String: Value]) async throws -> CallTool.Result
    static let maxBody = 1024 * 1024

    /// Bind one object-shaped request to an async, typed handler.
    /// The host must enforce domain validation and the actual allowed side effects.
    public init<Input: Decodable & Sendable, Output: Encodable & Sendable>(
        definition: Tool,
        handler: @escaping @Sendable (Input) async throws -> Output
    ) throws {
        let keys = try InputKeys(definition)
        self.definition = definition
        self.invoke = { args in
            try keys.validate(args)
            let request = try JSONDecoder().decode(Input.self, from: JSONEncoder().encode(args))
            try Task.checkCancellation()
            let output = try await handler(request)
            try Task.checkCancellation()
            let encoded = try JSONEncoder().encode(output)
            guard encoded.count <= Self.maxBody else { throw PublisherError.invalidOutput }
            let value = try JSONDecoder().decode(Value.self, from: encoded)
            guard value.objectValue != nil else { throw PublisherError.invalidOutput }
            return .init(content: [.text(text: String(decoding: encoded, as: UTF8.self), annotations: nil, _meta: nil)],
                         structuredContent: Optional(value), isError: false)
        }
    }

    // Only this explicit, reviewed tool is adapted. No passthrough of arbitrary tool names,
    // resource links, hidden metadata, or remote errors. Client ownership stays with the host.
    private init(_ tool: Tool, client: Client) throws {
        let keys = try InputKeys(tool)
        definition = tool
        invoke = { arguments in
            try keys.validate(arguments)
            try Task.checkCancellation()
            let answer = try await client.callTool(name: tool.name, arguments: arguments)
            guard answer.isError != true, !answer.content.isEmpty else { throw PublisherError.upstream }
            let blocks = try answer.content.map { item -> Tool.Content in
                guard case .text(let text, _, _) = item else { throw PublisherError.invalidOutput }
                return .text(text: text, annotations: nil, _meta: nil)
            }
            return .init(content: blocks, isError: false)
        }
    }

    /// Adapt a fixed set of text-only tools from a connected, trusted upstream MCP client.
    public static func select(_ names: Set<String>, from client: Client) async throws -> [PublishedTool] {
        guard !names.isEmpty, names.count <= 64 else { throw PublisherError.invalidCatalog }
        var selected: [String: PublishedTool] = [:]
        var visited: Set<String> = []
        var cursor: String?
        for _ in 0..<32 {
            try Task.checkCancellation()
            let page = try await client.listTools(cursor: cursor)
            for tool in page.tools where names.contains(tool.name) {
                guard selected[tool.name] == nil, tool.outputSchema == nil else { throw PublisherError.invalidCatalog }
                // Publish only the metadata required for the supported text profile.
                let safe = Tool(name: tool.name, description: tool.description, inputSchema: tool.inputSchema,
                                annotations: tool.annotations)
                selected[tool.name] = try PublishedTool(safe, client: client)
            }
            guard let next = page.nextCursor else {
                guard selected.count == names.count else { throw PublisherError.invalidCatalog }
                return names.sorted().compactMap { selected[$0] }
            }
            guard !next.isEmpty, visited.insert(next).inserted else { throw PublisherError.invalidCatalog }
            cursor = next
        }
        throw PublisherError.invalidCatalog
    }
}

/// One foreground session for a transport already admitted by the embedding app.
/// Use a separate instance and separate upstream clients for each execution identity.
public actor PublisherSession {
    private let catalog: [String: PublishedTool]
    private let maxConcurrent: Int
    private var active: [UUID: Task<CallTool.Result, Error>] = [:]
    private let server: Server
    private enum Phase { case fresh, starting, serving, closed }
    private var phase = Phase.fresh

    public init(name: String, tools: [PublishedTool], maxConcurrent: Int = 4) throws {
        guard !name.isEmpty, (1...64).contains(tools.count), (1...32).contains(maxConcurrent) else {
            throw PublisherError.invalidCatalog
        }
        var entries: [String: PublishedTool] = [:]
        for tool in tools {
            let key = tool.definition.name
            guard (1...128).contains(key.utf8.count),
                  key.utf8.allSatisfy({ byte in
                      (65...90).contains(byte) || (97...122).contains(byte) || (48...57).contains(byte)
                        || [45, 46, 95].contains(byte)
                  }), entries[key] == nil else { throw PublisherError.invalidCatalog }
            entries[key] = tool
        }
        guard try JSONEncoder().encode(tools.map(\.definition)).count <= PublishedTool.maxBody else {
            throw PublisherError.invalidCatalog
        }
        catalog = entries
        self.maxConcurrent = maxConcurrent
        server = Server(name: name, version: "1", capabilities: .init(tools: .init(listChanged: false)),
                        configuration: .strict)
    }

    public func start(admittedTransport transport: any Transport) async throws {
        guard phase == .fresh else { throw PublisherError.stopped }
        phase = .starting
        await server.withMethodHandler(ListTools.self) { [weak self] _ in
            guard let self else { return .init(tools: []) }
            return .init(tools: await self.tools())
        }
        await server.withMethodHandler(CallTool.self) { [weak self] input in
            guard let self else { return Self.failed }
            return await self.call(input)
        }
        guard phase == .starting else { throw PublisherError.stopped }
        phase = .serving
        do {
            try Task.checkCancellation()
            try await server.start(transport: transport)
            try Task.checkCancellation()
            guard phase == .serving else { throw PublisherError.stopped }
            Task { [weak self, server] in
                await server.waitUntilCompleted()
                await self?.stop()
            }
        } catch {
            // stop() can reset the MCP server's connection while connect() is suspended.
            // A late completion then needs an explicit disconnect of this very channel.
            await stop()
            await transport.disconnect()
            throw error
        }
    }

    /// Call on loss of admission, backgrounding or transport termination. Never reuse the session.
    public func stop() async {
        phase = .closed
        for task in active.values { task.cancel() }
        await server.stop()
    }

    private func tools() -> [Tool] {
        guard phase == .serving else { return [] }
        return catalog.values.map(\.definition).sorted { $0.name < $1.name }
    }

    static let failed = CallTool.Result(content: [.text(text: "Tool unavailable.", annotations: nil, _meta: nil)], isError: true)

    private func call(_ input: CallTool.Parameters) async -> CallTool.Result {
        let args = input.arguments ?? [:]
        guard phase == .serving, !Task.isCancelled, active.count < maxConcurrent,
              let entry = catalog[input.name],
              let request = try? JSONEncoder().encode(args), request.count <= PublishedTool.maxBody else {
            return Self.failed
        }
        let id = UUID()
        let task = Task {
            try Task.checkCancellation()
            return try await entry.invoke(args)
        }
        active[id] = task
        defer { active[id] = nil }
        do {
            let output = try await withTaskCancellationHandler {
                try await task.value
            } onCancel: { task.cancel() }
            try Task.checkCancellation()
            guard phase == .serving, try JSONEncoder().encode(output).count <= PublishedTool.maxBody else {
                return Self.failed
            }
            return output
        } catch {
            return Self.failed
        }
    }
}
