// swift-tools-version: 5.9
import PackageDescription

let package = Package(
    name: "WorkFunnyMac",
    platforms: [
        .macOS(.v13)
    ],
    products: [
        .executable(name: "WorkFunnyMac", targets: ["WorkFunnyMac"])
    ],
    targets: [
        .executableTarget(
            name: "WorkFunnyMac",
            path: "Sources/WorkFunnyMac",
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("WebKit"),
                .linkedFramework("UniformTypeIdentifiers")
            ]
        )
    ]
)
