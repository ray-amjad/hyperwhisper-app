import Foundation

/// A tree entry must stay in the requested model folder, including when a
/// partial download already exists. Never follow links in the cache.
enum ModelDownloadPath {
    static func destination(for path: String, under root: URL, subdirectory: String) -> URL? {
        let parts = path.split(separator: "/", omittingEmptySubsequences: false)
        guard parts.first.map(String.init) == subdirectory, !path.contains("\0"),
              (try? FileManager.default.destinationOfSymbolicLink(atPath: root.path)) == nil else {
            return nil
        }

        var destination = root
        for part in parts {
            guard !part.isEmpty, part != ".", part != ".." else { return nil }
            destination.appendPathComponent(String(part), isDirectory: false)
            // Check even dangling links, which fileExists would miss.
            guard (try? FileManager.default.destinationOfSymbolicLink(atPath: destination.path)) == nil else {
                return nil
            }
        }
        return destination
    }
}
