import Darwin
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

    @Test func qwenRejectsADirectorySwappedDuringTransfer() async throws {
        let fm = FileManager.default
        // Foundation can shorten /private/var back to /var, itself a link.
        // Start the no-follow walk at a physical path before swapping f32.
        let physical = try #require(realpath(fm.temporaryDirectory.path, nil))
        defer { free(physical) }
        let root = URL(fileURLWithPath: String(cString: physical), isDirectory: true)
            .appendingPathComponent(UUID().uuidString)
        let repo = root.appendingPathComponent("repo")
        let folder = repo.appendingPathComponent("f32")
        let outside = root.appendingPathComponent("outside")
        try fm.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: root) }
        let temp = root.appendingPathComponent("transfer")
        let response = try #require(HTTPURLResponse(url: temp, statusCode: 200, httpVersion: nil, headerFields: nil))
        let path = "f32/vocab.json"
        try Data([1]).write(to: temp)
        try await Qwen3AsrRepoDownloader.fetch(.init(path: path, size: 1), subdirectory: "f32", to: repo) {
            (temp, response)
        }
        #expect(try Data(contentsOf: repo.appendingPathComponent(path)) == Data([1]))

        try Data([2, 3]).write(to: temp)
        await #expect(throws: POSIXError.self) {
            try await Qwen3AsrRepoDownloader.fetch(.init(path: path, size: 2), subdirectory: "f32", to: repo) {
                try fm.moveItem(at: folder, to: outside)
                try fm.createSymbolicLink(at: folder, withDestinationURL: outside)
                return (temp, response)
            }
        }
        #expect(try Data(contentsOf: outside.appendingPathComponent("vocab.json")) == Data([1]))
        #expect(!fm.fileExists(atPath: temp.path))
    }
}
