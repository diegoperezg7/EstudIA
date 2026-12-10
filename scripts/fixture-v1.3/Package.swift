// swift-tools-version: 6.0
import PackageDescription

// Genera Tests/Fixtures/library-v1.3: una biblioteca ficticia con el esquema de la 1.3 (ver README de esta carpeta).
let package = Package(
    name: "FixtureV13",
    platforms: [.macOS("26.0")],
    targets: [.executableTarget(name: "FixtureV13")],
    swiftLanguageModes: [.v5]
)
