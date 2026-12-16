// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "HomeAvDesktop",
    platforms: [.macOS(.v13)],
    targets: [
        .executableTarget(
            name: "HomeAvDesktop",
            path: "Sources/HomeAvDesktop"
        )
    ]
)
