// swift-tools-version:5.9
//
// Swift Package manifest for development: `swift build`, `swift test`, and IDE
// indexing (open this folder in Xcode or any SourceKit-LSP editor).
//
// It never installs anything. The distributable, signed WarpKM.app bundle is
// still assembled by ./build.sh, which compiles the same sources.
import PackageDescription

let package = Package(
    name: "WarpKM",
    platforms: [.macOS(.v14)],
    products: [
        .executable(name: "WarpKM", targets: ["WarpKM"]),
        .executable(name: "warpkm-cli", targets: ["WarpKMCLI"]),
    ],
    targets: [
        .executableTarget(
            name: "WarpKM",
            path: "Sources/WarpKM"
        ),
        .executableTarget(
            name: "WarpKMCLI",
            path: "Sources/WarpKMCLI"
        ),
        .testTarget(
            name: "WarpKMTests",
            dependencies: ["WarpKM"],
            path: "Tests/WarpKMTests"
        ),
    ]
)
