// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "ClipCore",
    platforms: [.iOS("27.0"), .macOS(.v14)],
    products: [.library(name: "ClipCore", targets: ["ClipCore"])],
    targets: [
        .target(name: "WindowsSupport", linkerSettings: [
            .linkedLibrary("winsqlite3"), .linkedLibrary("bcrypt")
        ]),
        .target(name: "ClipCore", dependencies: [
            .target(name: "WindowsSupport", condition: .when(platforms: [.windows]))
        ]),
        .testTarget(name: "ClipCoreTests", dependencies: ["ClipCore"])
    ]
)
