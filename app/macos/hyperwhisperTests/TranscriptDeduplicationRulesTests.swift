//
//  TranscriptDeduplicationRulesTests.swift
//  hyperwhisperTests
//
//  Cover for issue #909.
//
//  `PersistenceController` has two rules that delete transcript rows:
//  - the idempotency guard: a new processing row for an audio path that
//    already has one reuses it, and collapses any extra processing rows;
//  - the transient-twin collapse: completing a row deletes a processing or
//    completed row for the same path within 20 s and (0.5 s of duration or
//    the same text).
//  Each rule used to be written twice, once for the serial writer and once for
//  `viewContext`. They are now one helper each. These tests drive all four
//  entry points against an in-memory store, so both contexts are held to the
//  same rule, window edges included.
//

import CoreData
import Foundation
import Testing

@testable import HyperWhisper

@Suite("Both Core Data contexts apply the same transcript de-duplication rules (#909)")
struct TranscriptDeduplicationRulesTests {

    private struct Seed {
        var status: String
        var date: Date
        var duration: TimeInterval = 3
        var text: String = "seeded text"
        var transcribedText: String? = nil
        var path: String
        var recordingID: String? = nil
    }

    private struct Row: Sendable, Equatable {
        let id: UUID
        let status: String?
    }

    /// Saves the seeds to the store through `viewContext` and returns their ids.
    @MainActor
    private func seed(_ seeds: [Seed], in persistence: PersistenceController) throws -> [UUID] {
        let context = persistence.container.viewContext
        let ids = seeds.map { seed -> UUID in
            let transcript = Transcript(context: context)
            let id = UUID()
            transcript.id = id
            transcript.text = seed.text
            transcript.date = seed.date
            transcript.duration = seed.duration
            transcript.audioFilePath = seed.path
            transcript.recordingID = seed.recordingID
            transcript.setValue(seed.status, forKey: "status")
            transcript.setValue(seed.transcribedText, forKey: "transcribedText")
            return id
        }
        try context.save()
        return ids
    }

    /// Every row the store holds for `path`, read through a fresh context.
    private func rows(for path: String, in persistence: PersistenceController) async -> [Row] {
        let context = persistence.container.newBackgroundContext()
        return await context.perform {
            let request: NSFetchRequest<Transcript> = Transcript.fetchRequest()
            request.predicate = NSPredicate(format: "audioFilePath == %@", path)
            let found = (try? context.fetch(request)) ?? []
            return found.compactMap { transcript in
                transcript.id.map { Row(id: $0, status: transcript.value(forKey: "status") as? String) }
            }
        }
    }

    enum Writer: CaseIterable, Sendable {
        case serialWriter
        case viewContext
    }

    // MARK: - The tolerances

    @Test func theTolerancesKeepTheirValues() {
        #expect(PersistenceController.reusableTranscriptStatus == "processing")
        #expect(PersistenceController.transientTwinDateWindow == 20)
        #expect(PersistenceController.transientTwinDurationWindow == 0.5)
    }

    // MARK: - Idempotency guard

    @MainActor
    private func createProcessing(
        _ writer: Writer,
        path: String,
        duration: TimeInterval,
        recordingID: String? = nil,
        in persistence: PersistenceController
    ) async throws -> UUID? {
        switch writer {
        case .serialWriter:
            let objectID = try #require(await persistence.createProcessingTranscriptInBackground(
                duration: duration,
                mode: "Dedup",
                audioFilePath: path,
                trimmedAudioPath: nil,
                recordingID: recordingID
            ))
            let context = persistence.container.newBackgroundContext()
            return await context.perform {
                (try? context.existingObject(with: objectID) as? Transcript)?.id
            }
        case .viewContext:
            return persistence.createProcessingTranscript(
                duration: duration, mode: "Dedup", audioFilePath: path, recordingID: recordingID
            ).id
        }
    }

    @MainActor
    @Test(arguments: Writer.allCases)
    func aSecondCreateReusesTheNewestProcessingRowAndCollapsesTheRest(_ writer: Writer) async throws {
        let persistence = PersistenceController(inMemory: true)
        let path = "/tmp/hw-909-reuse-\(writer).wav"
        let now = Date()
        let recordingID = RecordingID.make()
        let ids = try seed([
            Seed(status: "processing", date: now.addingTimeInterval(-600), duration: 2, path: path, recordingID: recordingID),
            Seed(status: "processing", date: now.addingTimeInterval(-60), duration: 2, path: path, recordingID: recordingID),
            Seed(status: "completed", date: now.addingTimeInterval(-30), duration: 2, path: path),
        ], in: persistence)

        // Rows saved by older builds may have lost trailing whitespace.
        let reusedID = try await createProcessing(writer, path: path + " ", duration: 5, recordingID: recordingID, in: persistence)

        #expect(reusedID == ids[1], "the newest processing row is the one reused")
        let original = await rows(for: path, in: persistence)
        let reused = await rows(for: path + " ", in: persistence)
        let left = original + reused
        #expect(reused.map(\.id) == [ids[1]])
        #expect(Set(left.map(\.id)) == [ids[1], ids[2]], "the older processing duplicate goes; the completed row stays")
        #expect(left.first { $0.id == ids[1] }?.status == "processing")
    }

    @MainActor
    @Test(arguments: Writer.allCases)
    func aTrimmedPathAloneDoesNotIdentifyTheRecording(_ writer: Writer) async throws {
        let incomingIDs: [String?] = [nil, RecordingID.make()]
        for incomingID in incomingIDs {
            let persistence = PersistenceController(inMemory: true)
            let path = "/tmp/hw-distinct-\(writer).wav"
            let original = try #require(try await createProcessing(writer, path: path, duration: 3, in: persistence))
            let padded = try #require(try await createProcessing(
                writer, path: path + " ", duration: 3, recordingID: incomingID, in: persistence
            ))
            #expect(padded != original)
            let unpaddedRows = await rows(for: path, in: persistence)
            let paddedRows = await rows(for: path + " ", in: persistence)
            #expect(unpaddedRows.map(\.id) == [original])
            #expect(paddedRows.map(\.id) == [padded])
        }
    }

    @MainActor
    @Test(arguments: Writer.allCases)
    func exactAudioPathWinsOverANewerTrimmedRow(_ writer: Writer) async throws {
        let persistence = PersistenceController(inMemory: true)
        let path = "/tmp/hw-exact-\(writer).wav"
        let ids = try seed([
            Seed(status: "processing", date: Date().addingTimeInterval(-60), path: path + " "),
            Seed(status: "processing", date: Date(), path: path),
        ], in: persistence)
        let reused = try await createProcessing(writer, path: path + " ", duration: 5, in: persistence)
        let other = await rows(for: path, in: persistence)
        #expect(reused == ids[0])
        #expect(other.map(\.id) == [ids[1]])
    }

    @MainActor
    @Test(arguments: Writer.allCases)
    func aCreateWithNoProcessingRowMakesANewOne(_ writer: Writer) async throws {
        let persistence = PersistenceController(inMemory: true)
        let path = "/tmp/hw-909-new-\(writer).wav"
        let ids = try seed([Seed(status: "completed", date: Date(), path: path)], in: persistence)

        let createdID = try #require(try await createProcessing(writer, path: path, duration: 3, in: persistence))

        #expect(createdID != ids[0])
        let left = await rows(for: path, in: persistence)
        #expect(Set(left.map(\.id)) == [ids[0], createdID])
    }

    /// Both writers build the new row through `makeProcessingTranscript`
    /// (#2292), so its fields match, including the exact path.
    @MainActor
    @Test(arguments: Writer.allCases)
    func aNewProcessingRowHasTheSameFieldsFromEitherWriter(_ writer: Writer) async throws {
        let persistence = PersistenceController(inMemory: true)
        let path = "/tmp/hw-2292-new-\(writer).wav"
        let padded = path + " "
        let before = Date()

        let createdID = try #require(try await createProcessing(writer, path: padded, duration: 4, in: persistence))
        let after = Date()

        let context = persistence.container.newBackgroundContext()
        let fields = await context.perform { () -> [String?]? in
            let request: NSFetchRequest<Transcript> = Transcript.fetchRequest()
            request.predicate = NSPredicate(format: "id == %@", createdID as CVarArg)
            guard let row = (try? context.fetch(request))?.first else { return nil }
            return [
                row.text,
                row.mode,
                row.audioFilePath,
                row.value(forKey: "status") as? String,
                String(row.duration),
                row.date.map { $0 >= before && $0 <= after ? "now" : "not now" },
            ]
        }
        #expect(fields == ["Processing transcription...", "Dedup", padded, "processing", "4.0", "now"])
        let reusedID = try await createProcessing(writer, path: padded, duration: 5, in: persistence)
        #expect(reusedID == createdID)
        let left = await rows(for: padded, in: persistence)
        #expect(left.map(\.id) == [createdID], "exactly one row is inserted")
    }

    // MARK: - Transient-twin collapse

    /// Seeds an anchor processing row plus `twin`, completes the anchor through
    /// `writer`, and returns whether the twin survived.
    @MainActor
    private func twinSurvives(_ writer: Writer, _ twin: (String) -> Seed, label: String) async throws -> Bool {
        let persistence = PersistenceController(inMemory: true)
        let path = "/tmp/hw-909-twin-\(writer)-\(label).wav"
        let ids = try seed([
            Seed(status: "processing", date: Date(), duration: 3, text: "Processing transcription...", path: path),
            twin(path),
        ], in: persistence)

        switch writer {
        case .serialWriter:
            let context = persistence.container.viewContext
            let request: NSFetchRequest<Transcript> = Transcript.fetchRequest()
            request.predicate = NSPredicate(format: "id == %@", ids[0] as CVarArg)
            let anchor = try #require(try context.fetch(request).first)
            let saved = await persistence.updateTranscriptWithTranscriptionInBackground(
                transcriptID: anchor.objectID,
                transcribedText: "anchor words"
            )
            #expect(saved)
        case .viewContext:
            let context = persistence.container.viewContext
            let request: NSFetchRequest<Transcript> = Transcript.fetchRequest()
            request.predicate = NSPredicate(format: "id == %@", ids[0] as CVarArg)
            let anchor = try #require(try context.fetch(request).first)
            persistence.updateTranscriptWithTranscription(anchor, transcribedText: "anchor words")
        }

        let left = await rows(for: path, in: persistence).map(\.id)
        #expect(left.contains(ids[0]), "the completed row itself is never deleted")
        return left.contains(ids[1])
    }

    @MainActor
    @Test(arguments: Writer.allCases)
    func aNearNowTwinIsDeleted(_ writer: Writer) async throws {
        let survived = try await twinSurvives(writer, { path in
            Seed(status: "processing", date: Date().addingTimeInterval(-19), duration: 3.4, path: path)
        }, label: "near")
        #expect(!survived)
    }

    @MainActor
    @Test(arguments: Writer.allCases)
    func aCompletedTwinWithTheSameRawTextIsDeletedWhateverItsDuration(_ writer: Writer) async throws {
        let survived = try await twinSurvives(writer, { path in
            Seed(status: "completed", date: Date().addingTimeInterval(-5), duration: 9, transcribedText: "anchor words", path: path)
        }, label: "same-text")
        #expect(!survived)
    }

    @MainActor
    @Test(arguments: Writer.allCases)
    func aRowOutsideTheDateWindowStays(_ writer: Writer) async throws {
        let survived = try await twinSurvives(writer, { path in
            Seed(status: "completed", date: Date().addingTimeInterval(-25), duration: 3, transcribedText: "anchor words", path: path)
        }, label: "old")
        #expect(survived)
    }

    @MainActor
    @Test(arguments: Writer.allCases)
    func aRowOutsideTheDurationWindowWithOtherTextStays(_ writer: Writer) async throws {
        let survived = try await twinSurvives(writer, { path in
            Seed(status: "completed", date: Date().addingTimeInterval(-5), duration: 3.7, transcribedText: "other words", path: path)
        }, label: "long")
        #expect(survived)
    }

    @MainActor
    @Test(arguments: Writer.allCases)
    func aFailedRowStaysEvenWhenNearNow(_ writer: Writer) async throws {
        let survived = try await twinSurvives(writer, { path in
            Seed(status: "failed", date: Date(), duration: 3, transcribedText: "anchor words", path: path)
        }, label: "failed")
        #expect(survived)
    }
}
