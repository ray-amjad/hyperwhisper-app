import Darwin
import Foundation
import FluidAudio

// QWEN3 ASR DOWNLOAD:
// FluidAudio 0.15.2 fetched the Qwen3 folder with
// `DownloadUtils.downloadSubdirectory(.qwen3Asr, ...)`. FluidAudio 0.15.3 removed its
// Qwen3 backend (and the `.qwen3Asr` `Repo` case) and 0.15.5 renamed `DownloadUtils` to
// `ModelHub`, whose `download` only takes a `Repo` case. This is the same walk
// done here: list the folder through the Hugging Face tree API, keep what
// `shouldSkip` keeps, and fetch each file into `repoDirectory/<remote path>`, where
// `downloadSubdirectory` put it. URLs come from FluidAudio's `ModelRegistry`, so a
// registry mirror configured for FluidAudio applies here too.
enum Qwen3AsrRepoDownloader {

    struct RemoteFile: Equatable {
        let path: String
        let size: Int64
    }

    enum Failure: LocalizedError {
        case listingFailed(statusCode: Int)
        case downloadFailed(path: String, statusCode: Int)
        case sizeMismatch(path: String, expected: Int64, actual: Int64)

        var errorDescription: String? {
            switch self {
            case .listingFailed(let statusCode):
                return "Could not list the Qwen3 ASR files (HTTP \(statusCode))."
            case .downloadFailed(let path, let statusCode):
                return "Could not download \(path) (HTTP \(statusCode))."
            case .sizeMismatch(let path, let expected, let actual):
                return "Downloaded \(path) is \(actual) bytes, expected \(expected)."
            }
        }
    }

    /// Per-request timeout, FluidAudio's `DownloadConfig.default.timeout`.
    private static let requestTimeout: TimeInterval = 1800

    /// Downloads every file under `subdirectory` of `remoteRepo` that `shouldSkip`
    /// keeps. `shouldSkip` is asked about each path and each of its parent folders,
    /// the way `downloadSubdirectory` asked it while walking the tree, so a `true`
    /// for a folder drops everything in it. A file already on disk at its published
    /// size is not fetched again. `progress` gets the byte-weighted fraction 0→1
    /// after each file.
    static func download(
        remoteRepo: String,
        subdirectory: String,
        to repoDirectory: URL,
        shouldSkip: (String) -> Bool,
        progress: @escaping @Sendable (Double) -> Void
    ) async throws {
        let listed = try await listFiles(remoteRepo: remoteRepo, subdirectory: subdirectory)
        let files = listed.filter { isKept($0.path, shouldSkip: shouldSkip) }
        let totalBytes = max(files.reduce(Int64(0)) { $0 + max($1.size, 0) }, 1)
        var completedBytes: Int64 = 0
        progress(0)

        for file in files {
            try Task.checkCancellation()
            try await fetch(file, subdirectory: subdirectory, to: repoDirectory) {
                let encodedPath = file.path.addingPercentEncoding(withAllowedCharacters: .urlPathAllowed) ?? file.path
                var request = URLRequest(url: try ModelRegistry.resolveModel(remoteRepo, encodedPath))
                request.timeoutInterval = requestTimeout
                return try await ModelHub.session.download(for: request)
            }
            completedBytes += max(file.size, 0)
            progress(min(Double(completedBytes) / Double(totalBytes), 1.0))
        }
    }

    /// True when neither `path` nor any folder above it is skipped.
    static func isKept(_ path: String, shouldSkip: (String) -> Bool) -> Bool {
        var prefix = ""
        for component in path.split(separator: "/", omittingEmptySubsequences: true) {
            prefix = prefix.isEmpty ? String(component) : prefix + "/" + component
            if shouldSkip(prefix) { return false }
        }
        return true
    }

    /// Every file under `subdirectory`, following the API's `Link: rel="next"` pages.
    private static func listFiles(remoteRepo: String, subdirectory: String) async throws -> [RemoteFile] {
        var next: URL? = try ModelRegistry.apiModels(remoteRepo, "tree/main/\(subdirectory)?recursive=true")
        var files: [RemoteFile] = []
        while let url = next {
            try Task.checkCancellation()
            let (data, response) = try await ModelHub.fetchWithAuth(from: url)
            let http = response as? HTTPURLResponse
            guard let http, (200..<300).contains(http.statusCode) else {
                throw Failure.listingFailed(statusCode: http?.statusCode ?? -1)
            }
            files += try parseTree(data)
            next = nextPage(from: http)
        }
        return files
    }

    /// Files (not folders) from one page of `/api/models/<repo>/tree/...`.
    /// An LFS file's real size is `lfs.size`.
    static func parseTree(_ data: Data) throws -> [RemoteFile] {
        guard let entries = try JSONSerialization.jsonObject(with: data) as? [[String: Any]] else {
            throw Failure.listingFailed(statusCode: 200)
        }
        return entries.compactMap { entry in
            guard entry["type"] as? String == "file", let path = entry["path"] as? String else { return nil }
            let lfsSize = (entry["lfs"] as? [String: Any])?["size"] as? NSNumber
            let size = lfsSize ?? (entry["size"] as? NSNumber)
            return RemoteFile(path: path, size: size?.int64Value ?? -1)
        }
    }

    private static func nextPage(from response: HTTPURLResponse) -> URL? {
        guard let link = response.value(forHTTPHeaderField: "Link") else { return nil }
        for part in link.split(separator: ",") where part.contains("rel=\"next\"") {
            guard let open = part.firstIndex(of: "<"), let close = part.firstIndex(of: ">"), open < close else { continue }
            return URL(string: String(part[part.index(after: open)..<close]))
        }
        return nil
    }

    static func fetch(
        _ file: RemoteFile,
        subdirectory: String,
        to repoDirectory: URL,
        download: () async throws -> (URL, URLResponse)
    ) async throws {
        guard let destination = ModelDownloadPath.destination(
            for: file.path, under: repoDirectory, subdirectory: subdirectory
        ), file.path != subdirectory else {
            throw CocoaError(.fileWriteInvalidFileName)
        }
        guard fileSize(at: destination) != file.size else { return }

        let (tempURL, response) = try await download()
        defer { try? FileManager.default.removeItem(at: tempURL) }

        let statusCode = (response as? HTTPURLResponse)?.statusCode ?? -1
        guard (200..<300).contains(statusCode) else {
            throw Failure.downloadFailed(path: file.path, statusCode: statusCode)
        }
        if file.size >= 0, let actual = fileSize(at: tempURL), actual != file.size {
            throw Failure.sizeMismatch(path: file.path, expected: file.size, actual: actual)
        }

        try install(tempURL, at: destination)
    }

    // A directory checked before the transfer may now be a link. Open each
    // component relative to its parent and keep the final parent open through
    // the rename. renameat replaces the leaf without following it.
    private static func install(_ tempURL: URL, at destination: URL) throws {
        let parts = destination.pathComponents
        guard parts.first == "/", parts.count > 1, let name = parts.last,
              !parts.contains("."), !parts.contains("..") else {
            throw CocoaError(.fileWriteInvalidFileName)
        }
        func failure() -> POSIXError { POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        let flags = O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC
        var parent = open("/", flags)
        guard parent >= 0 else { throw failure() }
        defer { close(parent) }

        for part in parts.dropFirst().dropLast() {
            var child = openat(parent, part, flags)
            if child < 0 && errno == ENOENT {
                guard mkdirat(parent, part, 0o755) == 0 || errno == EEXIST else { throw failure() }
                child = openat(parent, part, flags)
            }
            guard child >= 0 else { throw failure() }
            close(parent)
            parent = child
        }
        guard renameat(AT_FDCWD, tempURL.path, parent, name) == 0 else {
            throw failure()
        }
    }

    private static func fileSize(at url: URL) -> Int64? {
        (try? FileManager.default.attributesOfItem(atPath: url.path))?[.size] as? Int64
    }
}
