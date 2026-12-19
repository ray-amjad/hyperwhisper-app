//
//  ModelLibraryRatingsTests.swift
//  hyperwhisperTests
//
//  The Model Library's Speed / Accuracy bars come from one measured benchmark
//  run. These pin a few of the measured values, check that every live cloud
//  speech and text row has a rating, and that every "not measured" id still
//  carries one (it keeps its previous bars rather than falling back).
//

import Foundation
import Testing
@testable import HyperWhisper

@MainActor
struct ModelLibraryRatingsTests {

    private func bars(_ rating: (speed: Int, accuracy: Int)?) -> [Int] {
        guard let rating else { return [] }
        return [rating.speed, rating.accuracy]
    }

    @Test func measuredValuesArePinned() {
        #expect(bars(ModelLibraryManager.whisperRatings["large-v3"]) == [2, 5])
        #expect(bars(ModelLibraryManager.whisperRatings["small.en"]) == [3, 3])
        #expect(bars(ModelLibraryManager.parakeetRatings["parakeet-tdt-0.6b-v3"]) == [5, 4])
        #expect(bars(ModelLibraryManager.nemotronRatings["nemotron-asr-3.5-latin"]) == [5, 2])
        #expect(bars(ModelLibraryManager.qwen3AsrRating) == [2, 3])
        #expect(bars(ModelLibraryManager.cohereRatings[CohereTranscribeModels.largeModelId]) == [1, 5])
        #expect(bars(ModelLibraryManager.cohereRatings[CohereTranscribeModels.nanoModelId]) == [4, 5])
        #expect(bars(ModelLibraryManager.cloudRatings["nova-3-general"]) == [3, 4])
        #expect(bars(ModelLibraryManager.cloudRatings["chirp_3"]) == [2, 4])
        #expect(bars(ModelLibraryManager.postProcessingRatings["gpt-oss-120b"]) == [5, 1])
        #expect(bars(ModelLibraryManager.postProcessingRatings["gemma-4-26B-A4B-it-UD-Q4_K_M.gguf"]) == [1, 5])
    }

    @Test func everyCloudSpeechRowHasARating() {
        for model in CloudTranscriptionModels.availableModels
        where !ModelLibraryManager.cloudNotYetRated.contains(model.id) {
            #expect(ModelLibraryManager.cloudRatings[model.id] != nil, "\(model.id) has no rating")
        }
    }

    @Test func notYetRatedRowsCarryNoCopiedRating() {
        for id in ModelLibraryManager.cloudNotYetRated {
            #expect(ModelLibraryManager.cloudRatings[id] == nil, "\(id) is not yet rated but has bars")
        }
    }

    /// 15 Dec 2026 lineup review: removed rows lose their bars, and the rows
    /// that replaced them start unrated instead of inheriting a predecessor's.
    @Test func lineupReviewRemovedRowsHaveNoRatingAndNewRowsAreUnrated() {
        for id in ["universal-3-5-pro", "universal-3-5-pro-medical", "nova-2-general", "nova-2-medical",
                   "mai-transcribe-1.5", "voxtral-mini-latest", "scribe_v1",
                   // #3216 (OpenAI + Gemini speech rows).
                   "whisper-1", "gpt-4o-transcribe", "gpt-4o-mini-transcribe", "gpt-4o-mini-transcribe-2025-12-15",
                   "gemini-2.5-flash-lite", "gemini-3.1-flash-lite", "gemini-3.6-flash", "gemini-3.1-pro-preview",
                   "gemini-3.5-transcribe"] {
            #expect(ModelLibraryManager.cloudRatings[id] == nil, "\(id) left the lineup but still has bars")
        }
        for id in ["voxtral-mini-transcribe-3-0", "mai-transcribe-2.5", "gemini-3.5-flash-lite", "gemini-transcribe-1"] {
            #expect(ModelLibraryManager.cloudNotYetRated.contains(id), "\(id) should be marked not yet rated")
        }
    }

    @Test func everyTextRowHasARating() {
        for model in PostProcessingModels.availableModels
        where !ModelLibraryManager.postProcessingUnrated.contains(model.id) {
            #expect(ModelLibraryManager.postProcessingRatings[model.id] != nil, "\(model.id) has no rating")
        }
    }

    /// New rows have no bars yet: they must not carry a rating copied from the
    /// model they replace, and each must still be a live picker row.
    @Test func unratedTextRowsHaveNoRating() {
        let liveIds = Set(PostProcessingModels.availableModels.map(\.id))
        for id in ModelLibraryManager.postProcessingUnrated {
            #expect(ModelLibraryManager.postProcessingRatings[id] == nil, "\(id) is unrated but has bars")
            #expect(liveIds.contains(id), "\(id) is not a live text row")
        }
    }

    @Test func everyCohereCheckpointHasARating() {
        for id in CohereTranscribeModels.allModelIds {
            #expect(ModelLibraryManager.cohereRatings[id] != nil, "\(id) has no rating")
        }
    }

    @Test func notMeasuredRowsKeepARating() {
        for id in ModelLibraryManager.postProcessingNotMeasured {
            #expect(ModelLibraryManager.postProcessingRatings[id] != nil, "\(id) is marked not measured but has no bars")
        }
        for id in ModelLibraryManager.cloudSpeedNotMeasured {
            #expect(ModelLibraryManager.cloudRatings[id] != nil, "\(id) is marked not measured but has no bars")
        }
    }
}
