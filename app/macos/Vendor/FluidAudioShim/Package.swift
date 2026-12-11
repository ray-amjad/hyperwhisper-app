// swift-tools-version: 6.2
import PackageDescription

// FluidAudio, linked WITHOUT its `NemoTextProcessing` trait.
//
// Since 0.15.5 FluidAudio links a prebuilt Rust staticlib (NeMo text
// normalization, used only by its TTS frontends and ITN API). The app already
// links its own Rust staticlib (`libhyperwhisper_core.a`), and two Rust runtimes
// in one binary fail to link (`_rust_eh_personality` and std symbols,
// FluidAudio #880). The only switch is a package trait, and Xcode 26.3 has no
// project setting for traits, so this one-target package sets them and
// re-exports the module (FluidAudio Documentation/ASR/PostProcessing.md,
// "Opting out of the engine"). `import FluidAudio` keeps compiling.
//
// `TTS` and `Diarizer` stay on, the configuration FluidAudio measured on Xcode
// 26.3; HyperWhisper uses neither, and the 0.15.2 build compiled both.
//
// Bump FluidAudio HERE (and in Package.resolved), not in project.pbxproj.
let package = Package(
    name: "FluidAudioShim",
    platforms: [.macOS(.v14)],
    products: [
        .library(name: "FluidAudioShim", targets: ["FluidAudioShim"]),
    ],
    dependencies: [
        .package(url: "https://github.com/FluidInference/FluidAudio.git", exact: "0.18.6", traits: ["TTS", "Diarizer"]),
    ],
    targets: [
        .target(
            name: "FluidAudioShim",
            dependencies: [.product(name: "FluidAudio", package: "FluidAudio")]
        ),
    ]
)
