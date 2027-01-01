import Foundation
import Testing
@testable import HyperWhisper

struct CloudSessionReuseTests {
    private static let cloud = "app/macos/hyperwhisper/Managers/Transcription/Providers/Cloud/"

    // The providers' request paths are private and require live audio and a
    // network. Check the wiring, including Gemini's detached delete.
    @Test(arguments: ["GeminiTranscriptionProvider", "AssemblyAIProvider"])
    func dictationsDoNotCreateOrInvalidateSessions(_ provider: String) throws {
        let source = try ProductionSource.code(of: Self.cloud + provider + ".swift")
        let start = try #require(source.range(of: "func transcribe("))
        let requests = String(source[start.lowerBound...])
        #expect(!requests.contains("URLSession(configuration:"))
        #expect(!requests.contains("invalidateAndCancel()"))
        if provider == "GeminiTranscriptionProvider" {
            #expect(source.contains("static let session = URLSession("))
            let cleanup = try #require(requests.range(of: "private func performDeleteCleanup("))
            #expect(requests[..<cleanup.lowerBound].contains("session: Self.session"))
            #expect(requests[cleanup.upperBound...].contains("session: Self.session"))
        } else {
            #expect(requests.contains("session: Self.dictationSession, timeoutInterval: Self.dictationTimeoutSeconds"))
            #expect(source.contains("TimeInterval(assemblyaiDictationTimeoutMs()) / 1000"))
        }
    }

    @Test func dictationTimeoutIsLocalToOneRequest() throws {
        let request = HttpRequest(method: .post, url: "https://example.invalid/", headers: [], body: .empty)
        let timeout = TimeInterval(assemblyaiDictationTimeoutMs()) / 1000
        let dictation = try RustHTTPExecutor.buildURLRequest(from: request, timeoutInterval: timeout)
        let ordinary = try RustHTTPExecutor.buildURLRequest(from: request)
        #expect(dictation.timeoutInterval == timeout)
        let url = try #require(ordinary.url)
        #expect(ordinary.timeoutInterval == URLRequest(url: url).timeoutInterval)
    }
}
