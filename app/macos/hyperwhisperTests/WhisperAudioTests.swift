import Foundation
import Testing
@testable import HyperWhisper

struct WhisperAudioTests {
    private let rate = 16_000

    private struct TrimProbe: TranscriptionProvider {
        let name = "Trim probe"
        let isAvailable = true
        let clip: [Float]

        func transcribe(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> String {
            var samples = clip
            try LibWhisperProvider.trimTrailingSilence(&samples)
            #expect(clip.starts(with: samples))
            return String(samples.count)
        }
    }

    @Test func onlyUntrimmedPassesLoseTrailingSilence() async throws {
        let clip = [Float](repeating: 0.1, count: 2 * rate) + [Float](repeating: 0, count: 2 * rate)
        let provider = TrimProbe(clip: clip)
        func kept(vadTrimmed: Bool) async throws -> String {
            try await provider.transcribeDetailed(
                audioURL: URL(fileURLWithPath: "/dev/null"), vadTrimmed: vadTrimmed,
                language: nil, mode: nil, vocabulary: [], recordingID: RecordingID.make()
            ).text
        }
        #expect(try await kept(vadTrimmed: true) == "64000")
        #expect(try await kept(vadTrimmed: false) == "36800") // 2 s speech + 0.3 s tail
    }

    @Test func encoderWindowFitsSpeechWithTheMeasuredMargin() {
        func context(_ count: Int) -> Int32 {
            WhisperContext.audioContext(samples: [Float](repeating: 0.1, count: count), encoderLayers: 6, decoderLayers: 6)
        }
        #expect(context(0) == 0)
        #expect(context(38_400) == 384)   // 2.4 s
        #expect(context(171_200) == 896)  // 10.7 s
        #expect(context(368_640) == 1408) // 23.04 s
        #expect(context(368_641) == 0)
        #expect(context(31 * rate) == 0)
    }

    @Test func digitalSilenceAndTurboKeepTheFullWindow() {
        var samples = [Float](repeating: 3.0 / 32768, count: 2 * rate)
        #expect(WhisperContext.audioContext(samples: samples, encoderLayers: 6, decoderLayers: 6) == 0)
        samples[0] = -1e-4
        #expect(WhisperContext.audioContext(samples: samples, encoderLayers: 6, decoderLayers: 6) == 384)
        #expect(WhisperContext.audioContext(samples: samples, encoderLayers: 32, decoderLayers: 4) == 0)
    }

    @Test func onlyTextDenserThanSpeechNeedsAFullWindowRetry() {
        #expect(!WhisperContext.looksRunaway(characters: 110, sampleCount: 38_400))
        #expect(WhisperContext.looksRunaway(characters: 111, sampleCount: 38_400))
    }
}
