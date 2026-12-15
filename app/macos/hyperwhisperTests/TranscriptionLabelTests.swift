//
//  TranscriptionLabelTests.swift
//  hyperwhisperTests
//
//  Option A model label: the maker's logo + model name + route badge. The
//  Windows/Linux counterpart is HyperWhisper.Application.Tests/TranscriptionLabelTests.cs.
//

import Foundation
import Testing
@testable import HyperWhisper

struct TranscriptionLabelTests {
    @Test("HyperWhisper Cloud names the tier's model and the catalog vendor")
    func hyperWhisperCloudGrok() {
        let label = TranscriptionLabel.forMode(
            model: "cloud",
            cloudProvider: "hyperwhisper",
            cloudAccuracyTier: "grokStt",
            cloudTranscriptionModel: "grok-voice-transcribe-2.0",
            localDisplayName: nil
        )
        #expect(label.route == .hyperwhisperCloud)
        #expect(label.vendorName == "SpaceXAI")
        #expect(label.modelName == "Grok Voice Transcribe 2")
        #expect(label.logoAssetName == "providerGrok")
        #expect(label.tooltip == "Grok Voice Transcribe 2 · SpaceXAI · via HyperWhisper Cloud")
    }

    @Test("A blank cloud provider is HyperWhisper Cloud, and an unoffered model falls back to the tier default")
    func blankProviderAndTierDefault() {
        let label = TranscriptionLabel.forMode(
            model: "cloud",
            cloudProvider: nil,
            cloudAccuracyTier: "grokStt",
            cloudTranscriptionModel: "whisper-1",
            localDisplayName: nil
        )
        #expect(label.route == .hyperwhisperCloud)
        #expect(label.modelId == "grok-voice-transcribe-2.0")
    }

    @Test("Own key uses the catalog vendor name, not the provider enum's")
    func ownKeyGrok() {
        let label = TranscriptionLabel.forMode(
            model: "cloud",
            cloudProvider: "grok",
            cloudAccuracyTier: nil,
            cloudTranscriptionModel: "",
            localDisplayName: nil
        )
        #expect(label.route == .ownKey)
        #expect(label.vendorName == "SpaceXAI")
        #expect(label.modelName == "Grok Voice Transcribe 2")
        #expect(label.tooltip == "Grok Voice Transcribe 2 · SpaceXAI · your SpaceXAI key")
    }

    @Test("On-device models name their maker")
    func onDevice() {
        let parakeet = TranscriptionLabel.forMode(
            model: "parakeet-tdt-0.6b-v2", cloudProvider: nil, cloudAccuracyTier: nil,
            cloudTranscriptionModel: nil, localDisplayName: "Parakeet V2 (English)"
        )
        #expect(parakeet.route == .onDevice)
        #expect(parakeet.vendorName == "NVIDIA")
        #expect(parakeet.logoAssetName == "providerNvidia")
        #expect(parakeet.tooltip == "Parakeet V2 (English) · NVIDIA · on this Mac")

        let whisper = TranscriptionLabel.forLocalModel("base")
        #expect(whisper.vendorName == "OpenAI")
        #expect(whisper.modelName == "base")
    }

    @Test("History: a stored label round-trips; a legacy row has none")
    func history() {
        let stored = TranscriptionLabel.fromStored(
            route: "hyperwhisperCloud", vendorKey: "xai",
            modelId: "grok-voice-transcribe-2.0", modelName: "Grok Voice Transcribe 2"
        )
        #expect(stored?.route == .hyperwhisperCloud)
        #expect(stored?.vendorName == "SpaceXAI")
        #expect(stored?.modelName == "Grok Voice Transcribe 2")

        #expect(TranscriptionLabel.fromStored(route: nil, vendorKey: nil, modelId: nil, modelName: nil) == nil)
        #expect(TranscriptionLabel.fromStored(route: "ownKey", vendorKey: "xai", modelId: "", modelName: nil) == nil)
        #expect(TranscriptionRoute(rawValue: "onDevice") == .onDevice)
    }
}
