// Vendored from app/macos/hyperwhisper/Models/BackupModels.swift for the
// standalone parser fuzzer. Keep in sync: JSONValue's Codable + deepMerged.

import Foundation

indirect enum JSONValue: Codable {
    case null
    case bool(Bool)
    case number(Double)
    case string(String)
    case array([JSONValue])
    case object([String: JSONValue])

    init(from decoder: Decoder) throws {
        let c = try decoder.singleValueContainer()
        if c.decodeNil() {
            self = .null
        } else if let b = try? c.decode(Bool.self) {
            self = .bool(b)
        } else if let n = try? c.decode(Double.self) {
            self = .number(n)
        } else if let s = try? c.decode(String.self) {
            self = .string(s)
        } else if let a = try? c.decode([JSONValue].self) {
            self = .array(a)
        } else if let o = try? c.decode([String: JSONValue].self) {
            self = .object(o)
        } else {
            throw DecodingError.dataCorrupted(
                .init(codingPath: decoder.codingPath, debugDescription: "Unsupported JSON value")
            )
        }
    }

    func encode(to encoder: Encoder) throws {
        var c = encoder.singleValueContainer()
        switch self {
        case .null: try c.encodeNil()
        case .bool(let b): try c.encode(b)
        case .number(let n): try c.encode(n)
        case .string(let s): try c.encode(s)
        case .array(let a): try c.encode(a)
        case .object(let o): try c.encode(o)
        }
    }

    var objectValue: [String: JSONValue]? {
        if case .object(let o) = self { return o }
        return nil
    }
    var stringValue: String? {
        if case .string(let s) = self { return s }
        return nil
    }

    func deepMerged(over base: JSONValue) -> JSONValue {
        guard case .object(let overrideObj) = self, case .object(let baseObj) = base else {
            return self
        }
        var merged = baseObj
        for (key, overrideValue) in overrideObj {
            if let baseValue = merged[key] {
                merged[key] = overrideValue.deepMerged(over: baseValue)
            } else {
                merged[key] = overrideValue
            }
        }
        return .object(merged)
    }
}
