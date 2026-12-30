import Foundation
import AVFoundation
import os

// LOCAL AUDIO SAMPLE LOADER:
//
// Decodes a recording into 16 kHz mono Float32 samples for the on-device
// providers that take a raw sample array (Nemotron, Qwen3 ASR). Both used to
// carry an identical private copy of this recipe; it lives here once so a fix
// lands in both.
//
// READ FAULTS ARE NOT END-OF-STREAM (#771):
// `.endOfStream` is the converter's word for "the audio finished normally", so
// `convert` returns without setting its `error` out-parameter. If a read fault
// is only reported as `.endOfStream`, the caller gets the frames converted so
// far and a silently truncated transcript. The input block therefore captures
// the read error, and the loader throws it after `convert` returns.
//
// END OF FILE IS DECIDED BEFORE THE READ:
// `AVAudioFile.read(into:)` throws when the file is already at its end
// (`framePosition >= length`) instead of returning zero frames. The old code
// hid that by mapping every throw to `.endOfStream`. So the input block checks
// the position first and ends the stream without reading, like the
// `while framesRead < totalFrames` loops in `Utilities/AudioConverter.swift`,
// and the default reader never asks for more than the frames left. A read that
// succeeds with zero frames is still a silent end. Only a read that starts
// before the end and throws is a #771 failure.
//
// A FILE WITH NO AUDIO FRAMES IS REFUSED (#1516):
// `AVAudioFile(forReading:)` opens a WAV whose `data` chunk is empty, or that
// has a `fmt ` chunk and no `data` chunk at all, with `length` 0. Converting
// it yields an empty array, and Nemotron then decoded nothing and returned ""
// as a success. A file with no frames cannot hold speech, so the loader throws
// `TranscriptionError.invalidAudioFormat` (Local API `AUDIO_DECODE_FAILED`) —
// before any conversion, and again if the conversion produced no samples — the
// same refusal Apple Speech gives such a file (`AppleSpeechAudioInput`, #1515).
//
// This is deliberately NOT `Utilities/AudioConverter.swift`: its chunked,
// downmixing path can produce different samples. Keep this recipe as it is.
enum LocalAudioSampleLoader {

    /// Fills `buffer` with the next chunk of `file`. Production reads the file;
    /// tests inject a reader that throws part way through the recording.
    typealias ChunkReader = (_ file: AVAudioFile, _ buffer: AVAudioPCMBuffer) throws -> Void

    static let targetSampleRate: Double = 16000

    /// The same refusal for an engine that reads the file itself (Parakeet,
    /// #1855). A file that does not open here is left to that engine's reader.
    static func refuseIfNoFrames(at url: URL, providerName: String, logger: Logger) throws {
        guard let file = try? AVAudioFile(forReading: url) else { return }
        try refuseIfNoFrames(file, providerName: providerName, logger: logger)
    }

    private static func refuseIfNoFrames(_ file: AVAudioFile, providerName: String, logger: Logger) throws {
        guard file.length > 0 else {
            logger.error("\(providerName, privacy: .public) audio file has no audio frames; refusing it before inference; frames=\(file.length, privacy: .public)")
            throw TranscriptionError.invalidAudioFormat
        }
    }

    /// Load `url` and convert it to 16 kHz mono Float32 samples.
    ///
    /// - Parameters:
    ///   - providerName: the `provider:` value for every `providerNotAvailable` thrown.
    ///   - logger: the calling provider's logger. A read fault logs one line with
    ///     the error domain/code and the frame count only — never the path or audio.
    ///   - readChunk: the read step. Defaults to `AVAudioFile.read(into:frameCount:)`,
    ///     capped to the frames left in the file. It is only called while the
    ///     file position is before the end.
    /// - Throws: `TranscriptionError.invalidAudioFormat` when the file opens with
    ///   no audio frames, or converts to no samples (#1516).
    static func loadMono16kSamples(
        from url: URL,
        providerName: String,
        logger: Logger,
        readChunk: @escaping ChunkReader = { file, buffer in
            let remaining = file.length - file.framePosition
            let frameCount = AVAudioFrameCount(min(AVAudioFramePosition(buffer.frameCapacity), max(remaining, 0)))
            try file.read(into: buffer, frameCount: frameCount)
        }
    ) throws -> [Float] {
        let file = try AVAudioFile(forReading: url)
        try refuseIfNoFrames(file, providerName: providerName, logger: logger)
        let targetFormat = AVAudioFormat(commonFormat: .pcmFormatFloat32, sampleRate: targetSampleRate, channels: 1, interleaved: false)!

        guard let converter = AVAudioConverter(from: file.processingFormat, to: targetFormat) else {
            throw TranscriptionError.providerNotAvailable(provider: providerName, reason: "Cannot create audio converter")
        }

        let ratio = targetSampleRate / file.processingFormat.sampleRate
        let estimatedFrames = AVAudioFrameCount(Double(file.length) * ratio) + 1024
        guard let outputBuffer = AVAudioPCMBuffer(pcmFormat: targetFormat, frameCapacity: estimatedFrames) else {
            throw TranscriptionError.providerNotAvailable(provider: providerName, reason: "Cannot allocate audio buffer")
        }

        guard let inputBuffer = AVAudioPCMBuffer(pcmFormat: file.processingFormat, frameCapacity: 4096) else {
            throw TranscriptionError.providerNotAvailable(provider: providerName, reason: "Cannot allocate input buffer for processing format \(file.processingFormat)")
        }

        var error: NSError?
        var readError: Error?
        var framesRead = 0
        converter.convert(to: outputBuffer, error: &error) { _, outStatus in
            if file.framePosition >= file.length {
                // Real end of file. Reading here would throw, so do not read.
                outStatus.pointee = .endOfStream
                return nil
            }
            do {
                try readChunk(file, inputBuffer)
                if inputBuffer.frameLength == 0 {
                    // A read that succeeds with no frames is also the end: silent by design.
                    outStatus.pointee = .endOfStream
                    return nil
                }
                framesRead += Int(inputBuffer.frameLength)
                outStatus.pointee = .haveData
                return inputBuffer
            } catch {
                // Stop the converter, but remember why: the throw below turns
                // this into a failure instead of a short sample array.
                readError = error
                let nsError = error as NSError
                logger.error("\(providerName, privacy: .public) audio read failed after \(framesRead) frames; errorDomain=\(nsError.domain, privacy: .public) errorCode=\(nsError.code, privacy: .public)")
                outStatus.pointee = .endOfStream
                return nil
            }
        }

        if let readError {
            throw TranscriptionError.providerNotAvailable(provider: providerName, reason: "Audio read failed: \(readError.localizedDescription)")
        }

        if let error {
            throw error
        }

        guard let channelData = outputBuffer.floatChannelData?[0] else {
            throw TranscriptionError.providerNotAvailable(provider: providerName, reason: "No audio data after conversion")
        }

        guard outputBuffer.frameLength > 0 else {
            logger.error("\(providerName, privacy: .public) audio conversion produced no samples; refusing it before inference; frames=\(file.length, privacy: .public)")
            throw TranscriptionError.invalidAudioFormat
        }

        return Array(UnsafeBufferPointer(start: channelData, count: Int(outputBuffer.frameLength)))
    }
}
