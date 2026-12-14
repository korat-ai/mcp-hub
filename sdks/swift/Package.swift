// swift-tools-version: 6.1
import PackageDescription

let package = Package(
    name: "KoratPublisher",
    platforms: [.iOS(.v16), .macOS(.v13)],
    products: [.library(name: "KoratPublisher", targets: ["KoratPublisher"])],
    dependencies: [
        .package(url: "https://github.com/modelcontextprotocol/swift-sdk.git", exact: "0.12.1")
    ],
    targets: [
        .target(name: "KoratPublisher", dependencies: [.product(name: "MCP", package: "swift-sdk")]),
        .testTarget(name: "KoratPublisherTests", dependencies: ["KoratPublisher"])
    ]
)
