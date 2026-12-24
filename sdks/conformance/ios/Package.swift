// swift-tools-version: 6.1
import PackageDescription

let package = Package(
    name: "Consumer",
    platforms: [.iOS(.v16)],
    dependencies: [
        .package(name: "KoratPublisher", path: "vendor/sdks/swift"),
        .package(url: "https://github.com/modelcontextprotocol/swift-sdk.git", exact: "0.12.1"),
    ],
    targets: [
        .executableTarget(
            name: "Consumer",
            dependencies: [
                .product(name: "KoratPublisher", package: "KoratPublisher"),
                .product(name: "MCP", package: "swift-sdk"),
            ]),
    ])
