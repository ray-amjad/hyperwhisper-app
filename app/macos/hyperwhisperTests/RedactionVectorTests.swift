//
//  RedactionVectorTests.swift
//  hyperwhisperTests
//
//  Runs `shared-conformance/redaction-vectors.json` (Rust-unification piece 8)
//  through the macOS entry points: `SentryRedaction` (credentials in requests,
//  spans, breadcrumbs and free text), the log-line scrub `AppLogger` applies to
//  recent logs, and the identifier rewrite and content-key rule the .NET heads
//  use. Every rule is the shared Rust core's (`hw_diag`); the Rust, Linux .NET
//  and Windows suites run the same file.
//

import Foundation
import Testing
@testable import HyperWhisper

struct RedactionVectorTests {

    // MARK: - Vector shapes

    struct Document: Decodable {
        let identifiers: [IdentifierCase]
        let freeText: [TextCase]
        let url: [TextCase]
        let queryString: [TextCase]
        let headerValue: [HeaderCase]
        let dataString: [DataCase]
        let dataKeyPolicy: [PolicyCase]
        let sensitiveName: [NameCase]
        let logLine: [TextCase]
        let contentExtraKey: [KeyCase]
    }

    struct Directory: Decodable {
        let path: String
        let token: String
    }

    struct Identifiers: Decodable {
        let directories: [Directory]
        let userName: String?
        let userToken: String
    }

    struct IdentifierCase: Decodable {
        let identifiers: Identifiers
        let input: String
        let expected: String
        let decision: String
    }

    struct TextCase: Decodable {
        let input: String
        let expected: String
        let decision: String
    }

    struct HeaderCase: Decodable {
        let name: String
        let value: String
        let expected: String
    }

    struct DataCase: Decodable {
        let key: String
        let value: String
        let expected: String
    }

    struct PolicyCase: Decodable {
        let key: String
        let policy: String
    }

    struct NameCase: Decodable {
        let name: String
        let expected: Bool
    }

    struct KeyCase: Decodable {
        let key: String
        let expected: Bool
    }

    // MARK: - Loading

    private let document: Document

    init() throws {
        let url = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .deletingLastPathComponent()
            .appendingPathComponent("shared-conformance/redaction-vectors.json")
        document = try JSONDecoder().decode(Document.self, from: Data(contentsOf: url))
    }

    // MARK: - The vectors

    @Test("identifier rewrite matches the vectors")
    func identifiers() {
        #expect(document.identifiers.count > 20)
        for vector in document.identifiers {
            let identifiers = HwUserIdentifiers(
                directories: vector.identifiers.directories.map { HwRedactionDirectory(path: $0.path, token: $0.token) },
                userName: vector.identifiers.userName,
                userToken: vector.identifiers.userToken
            )
            #expect(redactUserIdentifiers(value: vector.input, identifiers: identifiers) == vector.expected, "\(vector.input)")
            #expect(
                redactUserIdentifiersBatch(values: ["", vector.input], identifiers: identifiers) == ["", vector.expected],
                "batch \(vector.input)"
            )
        }
    }

    @Test("free text, URL and query scrubbing match the vectors")
    func freeTextURLAndQuery() {
        #expect(!document.freeText.isEmpty && !document.url.isEmpty && !document.queryString.isEmpty)
        for vector in document.freeText {
            #expect(SentryRedaction.scrubFreeText(vector.input) == vector.expected, "\(vector.input)")
        }
        for vector in document.url {
            #expect(SentryRedaction.scrubURL(vector.input) == vector.expected, "\(vector.input)")
        }
        for vector in document.queryString {
            #expect(SentryRedaction.scrubQueryString(vector.input) == vector.expected, "\(vector.input)")
        }
    }

    @Test("headers and data values match the vectors")
    func headersAndData() {
        for vector in document.headerValue {
            #expect(SentryRedaction.scrubHeaders([vector.name: vector.value])[vector.name] == vector.expected, "\(vector.name)")
        }
        for vector in document.dataString {
            let scrubbed = SentryRedaction.scrubData([vector.key: vector.value])
            #expect(scrubbed[vector.key] as? String == vector.expected, "\(vector.key)")
        }
        for vector in document.dataKeyPolicy {
            let expected: HwDataKeyPolicy
            switch vector.policy {
            case "headers": expected = .headers
            case "fragment": expected = .fragment
            case "url": expected = .url
            case "query": expected = .query
            case "sensitive": expected = .sensitive
            default: expected = .plain
            }
            #expect(redactionDataKeyPolicy(key: vector.key) == expected, "\(vector.key)")
        }
        for vector in document.sensitiveName {
            #expect(SentryRedaction.isSensitiveName(vector.name) == vector.expected, "\(vector.name)")
        }
    }

    @Test("log lines and content extra keys match the vectors")
    func logLinesAndExtraKeys() {
        #expect(!document.logLine.isEmpty)
        for vector in document.logLine {
            #expect(redactLogLine(line: vector.input) == vector.expected, "\(vector.input)")
        }
        for vector in document.contentExtraKey {
            #expect(redactionIsContentExtraKey(key: vector.key) == vector.expected, "\(vector.key)")
        }
    }
}
