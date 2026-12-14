import Foundation
import Testing
import MCP
@testable import KoratPublisher

private struct Runbook: Codable, Sendable, Equatable {
    let title: String
    let marker: String
    let document: String
}

private struct Request: Decodable, Sendable { let runbook_id: String }

private struct Fixture: Decodable, Sendable {
    let tool: Tool
    let arguments: [String: Value]
    let result: Runbook

    static func read() throws -> Self {
        var path = URL(fileURLWithPath: #filePath)
        for _ in 0..<4 { path.deleteLastPathComponent() }
        path.appendPathComponent("conformance/runbooks-v1.json")
        return try JSONDecoder().decode(Self.self, from: Data(contentsOf: path))
    }

    func handler() throws -> PublishedTool {
        try PublishedTool(definition: tool) { (input: Request) in
            guard input.runbook_id == "release-rollback" else { throw PublisherError.invalidInput }
            return result
        }
    }
}

private func start(_ tool: PublishedTool) async throws -> (PublisherSession, Client) {
    let server = try PublisherSession(name: "runbooks", tools: [tool])
    let pair = await InMemoryTransport.createConnectedPair()
    try await server.start(admittedTransport: pair.server)
    let consumer = Client(name: "test", version: "1")
    _ = try await consumer.connect(transport: pair.client)
    return (server, consumer)
}

private func check(_ client: Client, _ f: Fixture) async throws {
    let list = try await client.listTools()
    #expect(list.tools == [f.tool])
    #expect(list.tools.first?.annotations.readOnlyHint == true)
    let response = try await client.callTool(name: "get_runbook", arguments: f.arguments)
    #expect(response.isError != true)
    guard case .text(let json, _, _) = response.content.first else {
        Issue.record("Missing text fallback")
        return
    }
    let body = try JSONDecoder().decode(Runbook.self, from: Data(json.utf8))
    #expect(body == f.result)
    #expect(body.title == "Synthetic release rollback runbook")
    #expect(body.marker == "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1")
}

@Test func initializeDiscoverAndRead() async throws {
    let f = try Fixture.read()
    let (server, client) = try await start(f.handler())
    try await check(client, f)
    await client.disconnect()
    await server.stop()
    let another = await InMemoryTransport.createConnectedPair()
    await #expect(throws: PublisherError.stopped) {
        try await server.start(admittedTransport: another.server)
    }
}

@Test func adapterIncludesOnlyChosenTextTools() async throws {
    let f = try Fixture.read()
    let (original, upstream) = try await start(f.handler())
    await #expect(throws: PublisherError.invalidCatalog) {
        _ = try await PublishedTool.select(["missing"], from: upstream)
    }
    let selected = try await PublishedTool.select(["get_runbook"], from: upstream)
    let (server, client) = try await start(try #require(selected.first))
    try await check(client, f)
    let response = try await client.callTool(name: "missing", arguments: [:])
    #expect(response.isError == true)
    await client.disconnect()
    await server.stop()
    await upstream.disconnect()
    await original.stop()
}

@Test func rejectsInvalidArgumentsAndDuplicateRegistrations() async throws {
    let f = try Fixture.read()
    let tool = try f.handler()
    #expect(throws: PublisherError.invalidCatalog) {
        _ = try PublisherSession(name: "runbooks", tools: [tool, tool])
    }
    let (server, client) = try await start(tool)
    for input: [String: Value] in [
        [:], ["runbook_id": "another"], ["runbook_id": "release-rollback", "extra": false],
        ["runbook_id": .string(String(repeating: "x", count: 1_048_577))]
    ] {
        let r = try await client.callTool(name: "get_runbook", arguments: input)
        #expect(r.isError == true)
        #expect(r.content == [.text(text: "Tool unavailable.", annotations: nil, _meta: nil)])
    }
    await client.disconnect()
    await server.stop()
}

@Test func privateFailureAndOversizeOutputAreRedacted() async throws {
    let f = try Fixture.read()
    for excessive in [true, false] {
        let entry = try PublishedTool(definition: f.tool) { (_: Request) -> Runbook in
            if excessive { return Runbook(title: "large", marker: "private", document: String(repeating: "z", count: 1_048_577)) }
            throw NSError(domain: "private-synthetic-error", code: 1)
        }
        let (server, client) = try await start(entry)
        let r = try await client.callTool(name: "get_runbook", arguments: f.arguments)
        #expect(r.isError == true)
        #expect(r.content == [.text(text: "Tool unavailable.", annotations: nil, _meta: nil)])
        await client.disconnect()
        await server.stop()
    }
}

private actor BlockedCall {
    var entered = false
    var wasCancelled = false

    func run() async throws -> Runbook {
        entered = true
        do {
            try await Task.sleep(for: .seconds(10))
            throw PublisherError.upstream
        } catch {
            wasCancelled = Task.isCancelled
            throw error
        }
    }
}

@Test func saturationAndDisconnectCancelTheOutstandingHandler() async throws {
    let f = try Fixture.read()
    let handler = BlockedCall()
    let tool = try PublishedTool(definition: f.tool) { (_: Request) in try await handler.run() }
    let server = try PublisherSession(name: "test", tools: [tool], maxConcurrent: 1)
    let pair = await InMemoryTransport.createConnectedPair()
    try await server.start(admittedTransport: pair.server)
    let client = Client(name: "client", version: "1")
    _ = try await client.connect(transport: pair.client)
    let first = Task { try? await client.callTool(name: "get_runbook", arguments: f.arguments) }
    for _ in 0..<200 {
        if await handler.entered { break }
        try await Task.sleep(for: .milliseconds(5))
    }
    #expect(await handler.entered)
    let full = try await client.callTool(name: "get_runbook", arguments: f.arguments)
    #expect(full.isError == true)
    await client.disconnect()
    for _ in 0..<200 {
        if await handler.wasCancelled { break }
        try await Task.sleep(for: .milliseconds(5))
    }
    #expect(await handler.wasCancelled)
    await server.stop()
    first.cancel()
    _ = await first.value
}

private actor UpstreamRecorder {
    var inputs: [[String:Value]] = []
    func record(_ input: [String:Value]) { inputs.append(input) }
}

@Test func adaptedToolsCheckKeysBeforeForwarding() async throws {
    let f = try Fixture.read()
    let probe = UpstreamRecorder()
    let svc = Server(name: "upstream", version: "1", capabilities: .init(tools: .init(listChanged: false)), configuration: .strict)
    await svc.withMethodHandler(ListTools.self) { _ in .init(tools: [f.tool]) }
    await svc.withMethodHandler(CallTool.self) { request in
        await probe.record(request.arguments ?? [:])
        return .init(content: [.text(text: f.result.title, annotations: nil, _meta: nil)], isError: false)
    }
    let pair = await InMemoryTransport.createConnectedPair()
    try await svc.start(transport: pair.server)
    let upstream = Client(name: "test", version: "1")
    _ = try await upstream.connect(transport: pair.client)
    let selected = try await PublishedTool.select(["get_runbook"], from: upstream)
    let (session, downstream) = try await start(try #require(selected.first))
    var extra = f.arguments
    extra["extra"] = .bool(true)
    let answer = try await downstream.callTool(name: f.tool.name, arguments: extra)
    #expect(answer.isError == true)
    let missing = try await downstream.callTool(name: f.tool.name, arguments: [:])
    #expect(missing.isError == true)
    #expect(await probe.inputs.isEmpty)
    let valid = try await downstream.callTool(name: f.tool.name, arguments: f.arguments)
    #expect(valid.isError == false)
    #expect(await probe.inputs == [f.arguments])
    await downstream.disconnect()
    await session.stop()
    await upstream.disconnect()
    await svc.stop()
}

private actor DelayedTransport: Transport {
    nonisolated let logger = InMemoryTransport().logger
    var connected = false
    var connecting = false
    var startNow: CheckedContinuation<Void, Never>?
    func connect() async throws {
        connecting = true
        await withCheckedContinuation { startNow = $0 }
        connected = true
    }
    func finishConnecting() { startNow?.resume() }
    func disconnect() async { connected = false }
    func send(_ data: Data) async throws { }
    func receive() -> AsyncThrowingStream<Data, Swift.Error> { .init { $0.finish() } }
}

@Test func stopDuringConnectClosesLateTransport() async throws {
    let f = try Fixture.read()
    let t = DelayedTransport()
    let session = try PublisherSession(name: "test", tools: [f.handler()])
    let startTask = Task { try await session.start(admittedTransport: t) }
    for _ in 0..<200 {
        if await t.connecting { break }
        try await Task.sleep(for: .milliseconds(5))
    }
    try #require(await t.connecting)
    await session.stop()
    await t.finishConnecting()
    await #expect(throws: PublisherError.stopped) { try await startTask.value }
    #expect(await t.connected == false)
}
