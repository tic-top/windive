// swift-tools-version: 5.10
import PackageDescription

// Shared logic is the Rust crate in core/. Run core/build-apple.sh (build.sh
// does) before `swift build`; it writes core/build/apple/libSkydiveCore.a.
let coreLibrary = Context.packageDirectory + "/core/build/apple"

let package = Package(
    name: "OpenSkydive",
    platforms: [.macOS(.v14)],
    dependencies: [
        .package(url: "https://github.com/livekit/webrtc-xcframework.git", exact: "150.7871.10"),
        .package(url: "https://github.com/sparkle-project/Sparkle.git", exact: "2.11.0"),
    ],
    targets: [
        .systemLibrary(name: "SkydiveCore", path: "core/include"),
        .executableTarget(name: "CaptureBackdrop", path: "tests/CaptureBackdrop"),
        .executableTarget(
            name: "OpenSkydive",
            dependencies: [
                "SkydiveCore",
                .product(name: "LiveKitWebRTC", package: "webrtc-xcframework"),
                .product(name: "Sparkle", package: "Sparkle"),
            ],
            path: "clients/macos",
            linkerSettings: [.unsafeFlags([
                "-L", coreLibrary,
                "-Xlinker", "-rpath", "-Xlinker", "@executable_path/../Frameworks",
            ])]
        ),
    ]
)
