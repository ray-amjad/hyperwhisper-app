//
//  RecordingID.swift
//  hyperwhisper
//
//  One random id per recording, so HyperWhisper Cloud can count repeated sends
//  of it. Saved on the History row before the first send, kept through every
//  retry, and cleared in the save that stores the final text.
//

import CoreData
import Foundation

enum RecordingID {
    static let header = "X-HyperWhisper-Recording-Id"

    /// The id of the recording this task is sending; nil sends no header. A
    /// task-local, because the providers are shared: a value stored on one
    /// could go out with another recording's overlapping request.
    @TaskLocal static var current: String?

    /// Lower case: the shared core drops an upper-case UUID.
    static func make() -> String {
        UUID().uuidString.lowercased()
    }
}

extension TranscriptionProvider {
    /// Scope the VAD result and recording ID to this pass. Only the ID goes
    /// on requests to HyperWhisper Cloud.
    func transcribeDetailed(
        audioURL: URL,
        vadTrimmed: Bool = false,
        language: String?,
        mode: Mode?,
        vocabulary: [Vocabulary],
        recordingID: String
    ) async throws -> TranscriptionOutcome {
        try await RecordingID.$current.withValue(recordingID) {
            try await VADProcessingResult.$currentAudioWasTrimmed.withValue(vadTrimmed) {
                try await transcribeDetailed(audioURL: audioURL, language: language, mode: mode, vocabulary: vocabulary)
            }
        }
    }
}

extension Transcript {
    /// A completed row whose save failed still has changes: its text is not
    /// stored yet, so it keeps its id.
    private var hasSavedFinalText: Bool {
        status == "completed" && !hasChanges
    }

    /// The id for this row's next send. A row with none, or with its text
    /// already stored, gets a new one; the caller saves it.
    @discardableResult
    func claimRecordingID() -> String {
        if let recordingID, !hasSavedFinalText { return recordingID }
        let id = RecordingID.make()
        recordingID = id
        return id
    }

    /// The id for a "Retry with" copy of this row: the same recording, unless
    /// this row already has its text.
    func recordingIDForCopy() -> String {
        hasSavedFinalText ? RecordingID.make() : claimRecordingID()
    }
}

extension PersistenceController {
    /// The id to send for the recording of `transcriptID`, saved on the row
    /// first. With no row, `fallback` or a new id, in memory only. A failed
    /// save still returns the id.
    func recordingIDForSend(of transcriptID: NSManagedObjectID?, fallback: String? = nil) async -> String {
        let unsaved = fallback ?? RecordingID.make()
        guard let transcriptID else { return unsaved }
        return await performWrite { context -> String in
            guard let transcript = try? context.existingObject(with: transcriptID) as? Transcript else {
                return unsaved
            }
            return transcript.claimRecordingID()
        }
    }

    /// Clears the finished recording's id on every row that shares it (a
    /// "Retry with" copy and its source). Returns those rows, so a failed save
    /// can put it back. Call on `context`'s queue; the caller saves.
    @discardableResult
    static func retireRecordingID(of transcript: Transcript, in context: NSManagedObjectContext) -> [Transcript] {
        guard let id = transcript.recordingID else { return [] }
        let request: NSFetchRequest<Transcript> = Transcript.fetchRequest()
        request.predicate = NSPredicate(format: "recordingID == %@ AND SELF != %@", id, transcript)
        let rows = [transcript] + ((try? context.fetch(request)) ?? [])
        rows.forEach { $0.recordingID = nil }
        return rows
    }
}
