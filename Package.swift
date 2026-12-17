// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "LivePilot",
    platforms: [.macOS(.v14)],
    targets: [
        .target(name: "LivePilotCore"),
        .executableTarget(name: "LivePilot", dependencies: ["LivePilotCore"]),
        .testTarget(name: "LivePilotCoreTests", dependencies: ["LivePilotCore"]),
    ]
)
