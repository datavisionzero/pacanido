// swift-tools-version: 6.0
import PackageDescription
let package = Package(name: "Pacanido", platforms: [.macOS(.v13), .iOS(.v16)],
    products: [.library(name: "Pacanido", targets: ["Pacanido"]), .executable(name:"examples",targets:["Examples"])],
    targets: [.target(name:"Pacanido"), .executableTarget(name:"Examples",dependencies:["Pacanido"])])
