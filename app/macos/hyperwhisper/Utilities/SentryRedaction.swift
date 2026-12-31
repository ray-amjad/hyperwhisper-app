//
//  SentryRedaction.swift
//  hyperwhisper
//
//  Credential scrubbing for everything the Sentry SDK builds on its own from a
//  network request: the HTTPClientError event's `request`, the `http.client`
//  span's data and description, and the http breadcrumb's data.
//
//  Why this exists: `failedRequestTargets` makes the SDK report a 5xx from
//  our own servers, and the request it attaches can carry the user's Account Key
//  and their own provider API keys — in `Authorization`, in an `x-api-key` /
//  `xi-api-key` / `x-goog-api-key` style header, or in the query (Gemini's
//  `?key=`). The SDK's own header filter only knows a fixed list of names.
//
//  Every string decision is the shared Rust core's (`hw_diag::credentials`,
//  pinned by shared-conformance/redaction-vectors.json, which
//  RedactionVectorTests also runs). What stays here is walking Swift's own
//  `[String: Any]` values. No Sentry import: `hyperwhisperTests` does not link
//  the Sentry package, so the hooks in SentryService+Privacy.swift stay thin
//  wrappers over this.
//

import Foundation

enum SentryRedaction {

    static let redacted = "[redacted]"

    // MARK: - Which servers are watched

    /// The servers whose 5xx answers the SDK reports: HyperWhisper's own, and
    /// nothing else. A user's own endpoint or provider is not ours to report on,
    /// and the local llama.cpp runtime answers 503 while it warms up
    /// (HYPERWHISPER-EW). An `NSRegularExpression` on purpose: the SDK reads a
    /// plain `String` target as a substring, so a pattern in one matches no URL
    /// and nothing was ever reported (#3105).
    static let failedRequestTargets: [NSRegularExpression] = [
        // swiftlint:disable:next force_try
        try! NSRegularExpression(pattern: #"^https://([a-z0-9-]+\.)*hyperwhisper\.com(:[0-9]+)?([/?#]|$)"#, options: [.caseInsensitive])
    ]

    // MARK: - Names

    /// True for a header, query parameter or data key whose value must not
    /// leave this machine. Case-insensitive; `-` and `_` are ignored so
    /// `X-Api-Key`, `xi-api-key`, `api_key` and `apiKey` all match. The name
    /// lists are `hw_diag::credentials`'s.
    static func isSensitiveName(_ name: String) -> Bool {
        redactionIsSensitiveName(name: name)
    }

    // MARK: - Headers

    /// Every header whose NAME looks like a credential (Authorization,
    /// Proxy-Authorization, Cookie, Set-Cookie, X-Api-Key, …) becomes
    /// `[redacted]`. The rest keep their value, with any key-shaped substring
    /// in it redacted too, so Content-Type and User-Agent still help a triage.
    static func scrubHeaders(_ headers: [String: String]) -> [String: String] {
        var result: [String: String] = [:]
        for (name, value) in headers {
            result[name] = redactHeaderValue(name: name, value: value)
        }
        return result
    }

    // MARK: - URLs and queries

    /// A URL with its query, fragment and `user:password@` removed, and any
    /// key-shaped path segment redacted. Used for fields that name WHERE a
    /// request went (`request.url`, span `url`): the query has its own field.
    static func scrubURL(_ url: String) -> String {
        redactUrl(url: url)
    }

    /// A query string (`a=1&key=…`, with or without a leading `?`) with every
    /// sensitively-named parameter's value redacted and every other value
    /// passed through `scrubFreeText`. Nil and empty stay as they are.
    static func scrubQueryString(_ query: String?) -> String? {
        guard let query, !query.isEmpty else { return query }
        return redactQueryString(query: query)
    }

    // MARK: - Free text

    /// Text from an exception value, a message, a span description or a data
    /// value, with every URL's `user:password@` removed and every
    /// sensitively-named URL parameter's value and key-shaped substring
    /// redacted. Everything else is left byte for byte.
    static func scrubFreeText(_ text: String) -> String {
        redactCredentials(text: text)
    }

    // MARK: - Span, breadcrumb and context data

    /// A span's, breadcrumb's or event context's data with every URL, query
    /// and credential scrubbed: URL keys lose their query, query keys keep
    /// only benign parameters, fragments go, `headers` dictionaries go through
    /// `scrubHeaders`, sensitively-named keys are redacted, and every other
    /// String is scrubbed as free text. Numbers and Bools pass through;
    /// nested dictionaries and arrays are walked. Which key is which is
    /// `redactionDataKeyPolicy`'s decision.
    static func scrubData(_ data: [String: Any]) -> [String: Any] {
        var result: [String: Any] = [:]
        for (key, value) in data {
            result[key] = scrubDataValue(value, forKey: key)
        }
        return result
    }

    private static func scrubDataValue(_ value: Any, forKey key: String) -> Any {
        let policy = redactionDataKeyPolicy(key: key)
        if policy == .headers, let headers = value as? [String: Any] {
            var result: [String: Any] = [:]
            for (name, headerValue) in headers {
                if let string = headerValue as? String {
                    result[name] = redactHeaderValue(name: name, value: string)
                } else {
                    result[name] = isSensitiveName(name) ? redacted : scrubAny(headerValue)
                }
            }
            return result
        }
        if policy == .fragment { return redacted }
        if let string = value as? String {
            return redactDataString(key: key, value: string)
        }
        if policy == .sensitive, !(value is Bool), !(value is NSNumber) { return redacted }
        return scrubAny(value)
    }

    private static func scrubAny(_ value: Any) -> Any {
        switch value {
        case let string as String: return scrubFreeText(string)
        case let dictionary as [String: Any]: return scrubData(dictionary)
        case let array as [Any]: return array.map(scrubAny)
        default: return value
        }
    }
}
