import Foundation
import Testing
@testable import HyperWhisper

struct ModelDownloadPathTests {
    @Test func treeEntriesStayInsideTheRequestedModelFolder() {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        for (folder, bundle) in [("f32", "qwen3_asr_audio_encoder_v2.mlmodelc"), ("q8", "cohere_encoder_v3.mlmodelc")] {
            let prefix = "\(folder)/\(bundle)"
            let valid = "\(prefix)/weights/weight.bin"
            let destination = ModelDownloadPath.destination(for: valid, under: root, subdirectory: folder)
            #expect(destination?.path == root.appendingPathComponent(valid).path)
            for path in ["../other", "/" + valid, "\(folder)-other/file", "\(prefix)/../../other",
                         "\(prefix)/./file", "\(prefix)//file", "\(prefix)/file\0name"] {
                #expect(ModelDownloadPath.destination(for: path, under: root, subdirectory: folder) == nil)
            }
        }
    }

    @Test func anExistingLinkCannotRedirectADownload() throws {
        let fm = FileManager.default
        let root = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let folder = root.appendingPathComponent("f32")
        try fm.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: root) }
        let link = folder.appendingPathComponent("weights")
        try fm.createSymbolicLink(at: link, withDestinationURL: root.appendingPathComponent("missing"))
        #expect(ModelDownloadPath.destination(for: "f32/weights/file", under: root, subdirectory: "f32") == nil)
    }
}
