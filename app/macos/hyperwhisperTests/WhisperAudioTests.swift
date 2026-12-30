import Foundation
import os
import Testing
@testable import HyperWhisper

struct WhisperAudioTests {
    private let rate = 16_000

    private struct ConversionProbe: TranscriptionProvider {
        let name = "Whisper conversion"
        let isAvailable = true
        let clip: [Float]

        func transcribe(audioURL: URL, language: String?, mode: Mode?, vocabulary: [Vocabulary]) async throws -> String {
            let samples = try await LibWhisperProvider.loadAndConvertAudio(from: audioURL, logger: Logger())
            #expect(clip.starts(with: samples))
            return String(samples.count)
        }
    }

    @Test func onlyUntrimmedPassesLoseTrailingSilence() async throws {
        // The last voiced 50 ms window ends at 4.95 s in this 5.67 s recording.
        let url = ProductionSource.url("app/windows/HyperWhisper/Assets/Sounds/onboarding-sample.wav")
        let clip = try await AudioConverter().convert(from: url)
        let provider = ConversionProbe(clip: clip)
        func kept(vadTrimmed: Bool) async throws -> String {
            try await provider.transcribeDetailed(
                audioURL: url, vadTrimmed: vadTrimmed,
                language: nil, mode: nil, vocabulary: [], recordingID: RecordingID.make()
            ).text
        }
        #expect(try await kept(vadTrimmed: true) == "90720")
        #expect(try await kept(vadTrimmed: false) == "84000") // 4.95 s speech + 0.3 s tail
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

    @Test func onlyTextDenserThanSpeechNeedsAFullWindowRetry() async {
        let context = WhisperContext()
        await context.setLanguage("en")
        let samples = [Float](repeating: 0.1, count: 38_400)

        func windows(for segments: [String]) async -> [Int32] {
            var windows: [Int32] = []
            let decoder = WhisperContext.Decoder(
                layers: { (6, 6) },
                resetTimings: {},
                full: { params, _, _ in
                    windows.append(params.audio_ctx)
                    return 0
                },
                segmentCount: { Int32(segments.count) },
                segmentText: { segments[Int($0)] }
            )
            let success = await context.fullTranscribe(samples: samples, decoder: decoder)
            #expect(success)
            return windows
        }

        let segment = String(repeating: "a", count: 55)
        #expect(await windows(for: [segment, segment]) == [384])
        #expect(await windows(for: [segment, segment + "b"]) == [384, 0])
    }
}
