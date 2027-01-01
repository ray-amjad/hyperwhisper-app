//! HyperWhisper Cloud transcription request/response (sans-I/O).
//!
//! Built-in cloud STT routed through the Fly transcribe service. **No API key** —
//! the caller is identified by its account key (paid), sent in the
//! `Authorization` header and never in the URL, or by `device_id` (trial), a
//! query parameter on `POST {base_url}/transcribe`.
//!
//! Parity references:
//! - macOS `HyperWhisperCloudProvider.swift`
//! - Windows `HyperWhisperCloudService.cs`
//!
//! ## Wire shape (matches the shipped clients)
//!
//! - `POST {base_url}/transcribe?<query>`
//!   - query: `device_id` (only without an account key),
//!     `language` (omitted when absent / empty / `"auto"`),
//!     `initial_prompt` (vocabulary CSV; omitted when empty).
//!   - headers: `Content-Type: <audio mime>`, `Authorization: Bearer <key>`
//!     (only with an account key), plus the optional routed STT
//!     headers (`X-STT-Provider` / `X-STT-Model` / `X-STT-Domain`) when the
//!     caller supplied `routed_provider` / `routed_model` / `routed_domain`.
//!     The base HyperWhisper Cloud provider leaves these `None`; the routed
//!     sibling providers (`azure_mai`, `google_chirp`) set them.
//!   - body: **raw audio bytes streamed by the platform** — never read here.
//!
//! ## Body representation (contract divergence, documented)
//!
//! The shipped clients stream the *raw* audio file as the entire POST body
//! (macOS `session.upload(for:fromFile:)`, Windows `StreamContent(fileStream)`)
//! — NOT a `multipart/form-data` envelope. The sans-I/O [`Body`] enum only
//! references a file via [`Part::FileRef`], which lives inside
//! [`Body::Multipart`]. To keep audio out of FFI while staying inside the fixed
//! contract, a raw-streamed body is represented as a `Body::Multipart` carrying
//! **exactly one** `Part::FileRef` whose `field` is the sentinel
//! [`RAW_BODY_FIELD`]. The platform recognises this shape and streams the file
//! as the raw body (using the `FileRef.mime` as the `Content-Type`), bypassing
//! multipart assembly. This is the agreed unification: macOS and Windows both
//! stream raw, so there is no real divergence to reconcile — only a contract
//! representation choice.
//!
//! ## Response shape
//!
//! `{ "text": "...", "language": "en", "duration": 1.2,
//!    "cost": { "usd": 0.0007, "credits": 4.3 },
//!    "no_speech_detected": false }`
//!
//! - `no_speech_detected: true` → no speech, retaining any positive credit charge.
//! - `credits_remaining` is reported by the backend on the `cost` object as the
//!   *used* `credits` field in the shipped clients; the running *balance* is
//!   surfaced via response headers (`X-Device-Credits-Remaining`) which the
//!   platform reads. Here we expose `cost.credits` as `Transcript.cost` and the
//!   header-derived balance via [`parse_credits_remaining`] for the platform.

use crate::contract::{
    Body, Header, HttpMethod, HttpRequest, HttpResponse, Part, TranscribeParams, Transcript,
    TranscriptionError,
};
use crate::helpers::{
    normalize_vocabulary_capped, resolve_mime, HW_CLOUD_MAX_VOCAB_TERMS, MULTIPART_BOUNDARY,
};
use crate::providers::common::filename_of;

/// Sentinel multipart field name marking a single-`FileRef` body that the
/// platform must stream as the **raw** request body (not a multipart envelope).
/// See the module docs for why this exists.
pub const RAW_BODY_FIELD: &str = "@raw";

/// Endpoint path appended to `base_url`.
pub const TRANSCRIBE_PATH: &str = "/transcribe";

/// Header that tells the backend this user opted OUT of anonymous latency
/// collection. Sent with value `"1"` and only when opted out; an absent header
/// means opted in. This is the ONLY place any platform emits it: the native
/// copies (Windows `LatencyOptOut.cs`, Linux `LinuxLatencyOptOutHandler.cs`)
/// were deleted, and macOS `LatencyOptOut.swift` now only reads the user's
/// setting and passes it in as `TranscribeParams::share_anonymous_speed_data`.
pub const LATENCY_OPT_OUT_HEADER: &str = "X-Latency-Opt-Out";

/// Header carrying the random per-recording id, so the backend can count
/// repeated sends of one recording. Hosted `/transcribe` and `/post-process`
/// only.
pub const RECORDING_ID_HEADER: &str = "X-HyperWhisper-Recording-Id";

/// The recording-id header, or `None` unless `id` is a lower-case UUID v4. A
/// bad id is dropped silently: it must never fail or delay a recording.
pub(crate) fn recording_id_header(id: Option<&str>) -> Option<Header> {
    id.filter(|id| is_lowercase_uuid_v4(id))
        .map(|id| Header::new(RECORDING_ID_HEADER, id))
}

/// `Authorization: Bearer <key>` for the trimmed account key, or `None` when the
/// text cannot be a key: empty, or holding anything but printable ASCII without
/// a space. Such text is not a legal header value, and no HTTP client may see
/// it. A URL ends up in access logs and error reports, so the key is never put
/// in one (#2012).
pub(crate) fn account_key_header(key: &str) -> Option<Header> {
    let key = key.trim();
    (!key.is_empty() && key.bytes().all(|b| b.is_ascii_graphic()))
        .then(|| Header::new("Authorization", format!("Bearer {key}")))
}

fn is_lowercase_uuid_v4(id: &str) -> bool {
    id.len() == 36
        && id.bytes().enumerate().all(|(i, b)| match i {
            8 | 13 | 18 | 23 => b == b'-',
            14 => b == b'4',
            19 => matches!(b, b'8' | b'9' | b'a' | b'b'),
            _ => matches!(b, b'0'..=b'9' | b'a'..=b'f'),
        })
}

/// Build the HyperWhisper Cloud transcription request.
///
/// `params.base_url` is required (the platform passes the resolved HW Cloud base,
/// e.g. `https://transcribe-prod-v2.hyperwhisper.com`). Exactly one of
/// `license_key` / `device_id` must be present.
pub fn build_transcribe_request(
    params: &TranscribeParams,
) -> Result<HttpRequest, TranscriptionError> {
    build_routed_request(params)
}

/// Shared request builder for HyperWhisper Cloud and its routed siblings
/// (`azure_mai`, `google_chirp`). The only difference between them is the
/// `X-STT-Provider` / `-Model` / `-Domain` headers, which come from the
/// `routed_*` fields on [`TranscribeParams`] — so this one builder serves all
/// three, exactly mirroring `HyperWhisperRoutedTranscription` reusing the same
/// `/transcribe` contract as `HyperWhisperCloudProvider`.
pub(crate) fn build_routed_request(
    params: &TranscribeParams,
) -> Result<HttpRequest, TranscriptionError> {
    let base = params.base_url.as_deref().unwrap_or("").trim_end_matches('/');
    if base.is_empty() {
        return Err(TranscriptionError::BadRequest {
            status: 0,
            message: "HyperWhisper Cloud requires base_url".to_string(),
        });
    }

    // Exactly one identifier. license_key wins when both are set (matches the
    // `isLicensed` branch in the shipped clients: licensed users send their
    // account key, trial users send device_id). Text that cannot be a key gets
    // the answer the server gives an unknown key, without a request.
    let mut account_key = None;
    let mut query: Vec<(String, String)> = Vec::new();
    match (params.license_key.as_deref(), params.device_id.as_deref()) {
        (Some(key), _) if !key.is_empty() => {
            account_key =
                Some(account_key_header(key).ok_or(TranscriptionError::Unauthorized)?);
        }
        (_, Some(dev)) if !dev.is_empty() => {
            query.push(("device_id".to_string(), dev.to_string()));
        }
        _ => {
            return Err(TranscriptionError::BadRequest {
                status: 0,
                message: "HyperWhisper Cloud requires license_key or device_id".to_string(),
            });
        }
    }

    // language: omitted when absent / empty / "auto" (case-insensitive).
    //
    // PARITY NOTE / unification choice: macOS `HyperWhisperCloudProvider`
    // truncates to a 2-char code (`String(lang.prefix(2))`), while the routed
    // path (`HyperWhisperRoutedTranscription`) sends the full BCP-47 tag
    // (Azure/Google need the region subtag) and Windows sends the value
    // verbatim. We send the language **verbatim** (lowercased), matching the
    // routed path + Windows. The caller is responsible for passing the code it
    // wants; the backend BCP-47 maps it. (The 2-char truncation was a macOS-only
    // quirk that breaks region-sensitive upstreams — not preserved.)
    if let Some(lang) = params.language.as_deref() {
        let lang = lang.trim().to_lowercase();
        if !lang.is_empty() && lang != "auto" {
            query.push(("language".to_string(), lang));
        }
    }

    // initial_prompt: bare-comma-separated vocabulary, omitted when empty.
    //
    // PARITY: the shipped clients join with "," (no space) — macOS
    // `entries.joined(separator: ",")`, Windows `string.Join(",", uniqueTerms)`.
    // `encode_query` then leaves the comma literal (matching macOS `URLQueryItem`,
    // which does NOT escape `,`), so we emit `initial_prompt=Rust,UniFFI` exactly
    // like the macOS wire bytes.
    //
    // Re-applies the shipped client behavior: case-insensitive de-dup (first
    // occurrence wins, order preserved) + cap at 100 terms (a soft backend limit),
    // then bare-comma join.
    let csv = normalize_vocabulary_capped(&params.vocabulary, HW_CLOUD_MAX_VOCAB_TERMS).join(",");
    if !csv.is_empty() {
        query.push(("initial_prompt".to_string(), csv));
    }

    let mut url = format!("{base}{TRANSCRIBE_PATH}");
    if !query.is_empty() {
        url.push('?');
        url.push_str(&encode_query(&query));
    }

    // Content-Type is the audio MIME (raw streamed body).
    let mime = params
        .audio_mime
        .clone()
        .unwrap_or_else(|| resolve_mime(&params.audio_path));

    let mut headers = vec![Header::new("Content-Type", mime.clone())];
    headers.extend(account_key);

    // Routed STT headers — set only by the routed siblings.
    if let Some(p) = params.routed_provider.as_deref() {
        if !p.is_empty() {
            headers.push(Header::new("X-STT-Provider", p.to_string()));
        }
    }
    if let Some(m) = params.routed_model.as_deref() {
        if !m.is_empty() {
            headers.push(Header::new("X-STT-Model", m.to_string()));
        }
    }
    if let Some(d) = params.routed_domain.as_deref() {
        if !d.is_empty() {
            headers.push(Header::new("X-STT-Domain", d.to_string()));
        }
    }

    // Anonymous latency data. There is no "yes please" header: the backend
    // treats an absent header as opted IN, so only the opt-out is sent.
    //
    // This lives in the *routed* builder, not in `build_transcribe_request`,
    // because `azure_mai` and `google_chirp` funnel through here too. Putting
    // it one level up would silently drop the opt-out on every Azure MAI and
    // Google Chirp transcription. Equally, no direct-vendor builder calls this
    // function, so the header cannot reach `api.openai.com` and friends by
    // construction — that is the invariant the old host-side hostname gate was
    // reaching for.
    if !params.share_anonymous_speed_data {
        headers.push(Header::new(LATENCY_OPT_OUT_HEADER, "1"));
    }

    // In the routed builder for the same reason as the opt-out above.
    headers.extend(recording_id_header(params.recording_id.as_deref()));

    let body = Body::Multipart {
        boundary: MULTIPART_BOUNDARY.to_string(),
        parts: vec![Part::FileRef {
            field: RAW_BODY_FIELD.to_string(),
            path: params.audio_path.clone(),
            mime,
            filename: filename_of(&params.audio_path),
        }],
    };

    Ok(HttpRequest {
        method: HttpMethod::Post,
        url,
        headers,
        body,
    })
}

/// Parse a HyperWhisper Cloud `/transcribe` response.
///
/// Silence returns [`TranscriptionError::ChargedNoSpeech`] if billed, otherwise
/// [`TranscriptionError::NoSpeech`]. Speech returns `text` plus `cost.credits`.
/// Non-2xx status → [`TranscriptionError`] via the body's `error`/`message`.
pub fn parse_transcribe_response(resp: &HttpResponse) -> Result<Transcript, TranscriptionError> {
    parse_routed_response(resp)
}

/// Shared response parser for HyperWhisper Cloud and routed siblings.
pub(crate) fn parse_routed_response(
    resp: &HttpResponse,
) -> Result<Transcript, TranscriptionError> {
    let text = resp.text();
    let json: serde_json::Value = serde_json::from_str(&text).map_err(|e| {
        // Surface HTTP errors with their own variants even when the body is not
        // JSON (e.g. a proxy 502 with an HTML body).
        if resp.status != 200 {
            classify_status(resp.status, &text)
        } else {
            TranscriptionError::Parse {
                message: format!("invalid JSON: {e}"),
            }
        }
    })?;

    if resp.status != 200 {
        return Err(classify_status_json(resp.status, &json, &text));
    }

    // Token-billed requests can cost credits even when the audio is silent.
    let cost = json
        .get("cost")
        .and_then(|c| c.get("credits"))
        .and_then(|v| v.as_f64());
    if json
        .get("no_speech_detected")
        .and_then(|v| v.as_bool())
        .unwrap_or(false)
    {
        return Err(match cost {
            Some(credits) if credits > 0.0 => TranscriptionError::ChargedNoSpeech { credits },
            _ => TranscriptionError::NoSpeech,
        });
    }

    // Prefer `corrected` (server post-processed) → `text` → `original`,
    // mirroring the Windows client's preference order. macOS reads `text`.
    let text_value = json
        .get("corrected")
        .and_then(|v| v.as_str())
        .filter(|s| !s.is_empty())
        .or_else(|| json.get("text").and_then(|v| v.as_str()))
        .or_else(|| json.get("original").and_then(|v| v.as_str()))
        .map(|s| s.to_string());

    let Some(text_value) = text_value else {
        return Err(TranscriptionError::Parse {
            message: "response missing text/corrected/original".to_string(),
        });
    };

    // credits_remaining: balance left after the call. The backend reports this
    // primarily via the `X-Device-Credits-Remaining` response header (read by
    // the platform), but some responses also embed `credits_remaining` in the
    // JSON body (notably 402 errors). Read the body field opportunistically.
    let credits_remaining = json
        .get("credits_remaining")
        .and_then(|v| v.as_f64());

    let raw_provider = resp
        .header("X-STT-Provider")
        .map(|s| s.to_string())
        .or_else(|| {
            json.get("provider")
                .and_then(|v| v.as_str())
                .map(|s| s.to_string())
        });

    Ok(Transcript {
        text: text_value,
        credits_remaining,
        cost,
        raw_provider,
    })
}

/// Read the running credit balance from a response header
/// (`X-Device-Credits-Remaining`), for the platform to surface in the UI.
/// Returns `None` when the header is absent/unparseable.
pub fn parse_credits_remaining(resp: &HttpResponse) -> Option<f64> {
    resp.header("X-Device-Credits-Remaining")
        .and_then(|v| v.trim().parse::<f64>().ok())
}

/// How urgent a Cloud balance is.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CreditBalanceState {
    Ok,
    Low,
    Exhausted,
}

/// Grade a balance. The server floors minutes, so a balance under one minute
/// arrives as 0 minutes with credits left: that is low, not exhausted.
pub fn credit_balance_state(credits_remaining: f64, minutes_remaining: i64) -> CreditBalanceState {
    if credits_remaining <= 0.0 {
        CreditBalanceState::Exhausted
    } else if minutes_remaining < 10 {
        CreditBalanceState::Low
    } else {
        CreditBalanceState::Ok
    }
}

/// Read credits *used* from the `X-Credits-Used` response header.
pub fn parse_credits_used(resp: &HttpResponse) -> Option<f64> {
    resp.header("X-Credits-Used")
        .and_then(|v| v.trim().parse::<f64>().ok())
}

// ---------------------------------------------------------------------------
// internals
// ---------------------------------------------------------------------------

/// Map an HTTP status to a [`TranscriptionError`], mirroring `handleHTTPError`
/// (macOS) / `HandleErrorResponseAsync` (Windows). The `message` thunk supplies
/// the BadRequest text — only evaluated for the BadRequest arm, so JSON/non-JSON
/// callers keep their distinct message shapes without duplicating the table.
fn classify_status_with_message(
    status: u16,
    message: impl FnOnce() -> String,
) -> TranscriptionError {
    match status {
        401 | 403 => TranscriptionError::Unauthorized,
        402 => TranscriptionError::QuotaExceeded,
        413 => TranscriptionError::FileTooLarge,
        429 => TranscriptionError::RateLimited {
            retry_after_secs: None,
        },
        500..=599 => TranscriptionError::ProviderUnavailable { status },
        _ => TranscriptionError::BadRequest {
            status,
            message: message(),
        },
    }
}

/// Status mapping with a parsed JSON body: BadRequest carries the extracted
/// `message`/`error` string (falling back to the raw body).
fn classify_status_json(
    status: u16,
    json: &serde_json::Value,
    raw: &str,
) -> TranscriptionError {
    classify_status_with_message(status, || {
        json.get("message")
            .and_then(|v| v.as_str())
            .or_else(|| json.get("error").and_then(|v| v.as_str()))
            .unwrap_or(raw)
            .to_string()
    })
}

/// Same mapping when the body is not JSON: BadRequest carries the raw body
/// truncated to 200 chars.
fn classify_status(status: u16, raw: &str) -> TranscriptionError {
    classify_status_with_message(status, || raw.chars().take(200).collect())
}

/// Percent-encode a query string. Deterministic, no deps.
///
/// PARITY: byte-matches how macOS `URLComponents.queryItems` encodes query
/// **values** (the verified reference platform — see the module-level parity
/// refs). Empirically (confirmed by running Swift `URLComponents` /
/// `percentEncodedQuery`), Foundation leaves the RFC 3986 unreserved set plus
/// the sub-delims / extra chars in `CharacterSet.urlQueryAllowed` unescaped, and
/// additionally percent-encodes only `&` and `=` (the key/value separators) so
/// they cannot be confused with delimiters. Concretely it keeps these literal:
/// `! $ ' ( ) * + , - . / : ; ? @ _ ~` and alphanumerics, while space → `%20`,
/// `&` → `%26`, `=` → `%3D`, etc.
///
/// This matters for the vocabulary CSV: macOS sends `initial_prompt=Rust,UniFFI`
/// with a **literal** comma (URLQueryItem does NOT escape `,`). Matching that
/// here keeps true wire-byte parity with macOS. (Windows
/// `HttpUtility.ParseQueryString().ToString()` diverges — it lowercases to `%2c`
/// and turns space into `+`; we follow macOS, the verified platform, per the
/// parity rule.) Functionally all forms are equivalent — the Fly backend
/// URL-decodes `,`, `%2C`, and `%2c` identically — but this keeps the bytes
/// identical to the verified client.
pub(crate) fn encode_query(pairs: &[(String, String)]) -> String {
    pairs
        .iter()
        .map(|(k, v)| format!("{}={}", percent_encode(k), percent_encode(v)))
        .collect::<Vec<_>>()
        .join("&")
}

/// True iff `b` is left unescaped inside a macOS `URLComponents` query value:
/// `CharacterSet.urlQueryAllowed` minus the `&` and `=` separators.
fn is_query_value_unreserved(b: u8) -> bool {
    matches!(b,
        b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9'
        | b'!' | b'$' | b'\'' | b'(' | b')' | b'*' | b'+' | b','
        | b'-' | b'.' | b'/' | b':' | b';' | b'?' | b'@' | b'_' | b'~'
    )
}

fn percent_encode(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for b in s.bytes() {
        if is_query_value_unreserved(b) {
            out.push(b as char);
        } else {
            out.push('%');
            out.push(hex_upper(b >> 4));
            out.push(hex_upper(b & 0x0f));
        }
    }
    out
}

fn hex_upper(nibble: u8) -> char {
    match nibble {
        0..=9 => (b'0' + nibble) as char,
        _ => (b'A' + (nibble - 10)) as char,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Sharing ON by default, so the opt-out header is absent unless a test
    /// asks for it. The derived `Default` is `false` (opted out), which would
    /// otherwise add a header to every request built here.
    fn base_params() -> TranscribeParams {
        TranscribeParams {
            audio_path: "/tmp/rec.wav".to_string(),
            base_url: Some("https://transcribe-prod-v2.hyperwhisper.com".to_string()),
            share_anonymous_speed_data: true,
            ..Default::default()
        }
    }

    fn resp(status: u16, body: &str) -> HttpResponse {
        HttpResponse {
            status,
            headers: vec![],
            body: body.as_bytes().to_vec(),
        }
    }

    #[test]
    fn credit_balance_state_grades_by_credits_then_minutes() {
        use CreditBalanceState::{Exhausted, Low, Ok};
        for (credits, minutes, expected) in [
            (1.5, 0, Low), // under a minute (#2618, #2656)
            (11.7, 7, Low),
            (20.0, 9, Low),
            (20.0, 10, Ok),
            (0.0, 0, Exhausted),
            (-1.0, 0, Exhausted),
        ] {
            assert_eq!(
                credit_balance_state(credits, minutes),
                expected,
                "{credits} credits, {minutes} minutes"
            );
        }
    }

    #[test]
    fn builds_request_with_license_key() {
        let mut p = base_params();
        p.license_key = Some("LIC-123".to_string());
        let req = build_transcribe_request(&p).unwrap();
        assert_eq!(req.method, HttpMethod::Post);
        assert_eq!(
            req.url,
            "https://transcribe-prod-v2.hyperwhisper.com/transcribe"
        );
        // Content-Type = audio mime resolved from .wav
        assert_eq!(req.headers[0], Header::new("Content-Type", "audio/wav"));
        assert_eq!(
            req.headers[1],
            Header::new("Authorization", "Bearer LIC-123")
        );
        // No routed headers for the base provider.
        assert_eq!(req.headers.len(), 2);
        // Body is the raw-stream sentinel single-FileRef multipart.
        match &req.body {
            Body::Multipart { boundary, parts } => {
                assert_eq!(boundary, MULTIPART_BOUNDARY);
                assert_eq!(parts.len(), 1);
                assert_eq!(
                    parts[0],
                    Part::FileRef {
                        field: RAW_BODY_FIELD.to_string(),
                        path: "/tmp/rec.wav".to_string(),
                        mime: "audio/wav".to_string(),
                        filename: "rec.wav".to_string(),
                    }
                );
            }
            other => panic!("expected multipart, got {other:?}"),
        }
    }

    #[test]
    fn builds_request_with_device_id_and_language_and_vocab() {
        let mut p = base_params();
        p.device_id = Some("dev abc".to_string()); // space → %20
        p.language = Some("EN-US".to_string());
        p.vocabulary = vec!["Rust".to_string(), "UniFFI".to_string()];
        let req = build_transcribe_request(&p).unwrap();
        assert_eq!(
            req.url,
            "https://transcribe-prod-v2.hyperwhisper.com/transcribe?device_id=dev%20abc&language=en-us&initial_prompt=Rust,UniFFI"
        );
    }

    // -----------------------------------------------------------------------
    // X-Latency-Opt-Out
    // -----------------------------------------------------------------------

    fn has_opt_out(req: &HttpRequest) -> bool {
        req.headers
            .iter()
            .any(|h| h.name == LATENCY_OPT_OUT_HEADER && h.value == "1")
    }

    #[test]
    fn opting_out_adds_the_latency_header() {
        let mut p = base_params();
        p.device_id = Some("d".to_string());
        p.share_anonymous_speed_data = false;
        let req = build_transcribe_request(&p).unwrap();
        assert!(
            has_opt_out(&req),
            "an opted-out user must send X-Latency-Opt-Out: 1, got {:?}",
            req.headers
        );
    }

    /// There is no "yes please" header: sharing is expressed by the header's
    /// ABSENCE, because the backend reads a missing header as opted in.
    #[test]
    fn sharing_sends_no_latency_header_at_all() {
        let mut p = base_params();
        p.device_id = Some("d".to_string());
        p.share_anonymous_speed_data = true;
        let req = build_transcribe_request(&p).unwrap();
        assert!(
            !req.headers
                .iter()
                .any(|h| h.name == LATENCY_OPT_OUT_HEADER),
            "a sharing user must send no opt-out header, got {:?}",
            req.headers
        );
    }

    /// The routed siblings (Azure MAI, Google Chirp) reach the wire through
    /// this same builder. If the header ever moves up into
    /// `build_transcribe_request`, this is the test that catches the resulting
    /// privacy regression on those two providers.
    #[test]
    fn routed_requests_carry_the_opt_out_too() {
        let mut p = base_params();
        p.license_key = Some("L".to_string());
        p.routed_provider = Some("azure-mai".to_string());
        p.share_anonymous_speed_data = false;
        let req = build_routed_request(&p).unwrap();
        assert!(
            req.headers
                .contains(&Header::new("X-STT-Provider", "azure-mai")),
            "fixture should be a routed request"
        );
        assert!(has_opt_out(&req), "got {:?}", req.headers);
    }

    /// The structural guarantee that replaced the host-side hostname gate: a
    /// direct-vendor builder never calls `build_routed_request`, so an opted-out
    /// user's choice cannot leak their preference to a third-party vendor.
    #[test]
    fn direct_vendor_requests_never_carry_the_opt_out() {
        let mut p = base_params();
        p.api_key = "sk-test".to_string();
        p.model = "whisper-1".to_string();
        p.share_anonymous_speed_data = false;

        let req = crate::providers::openai::build_transcribe_request(&p).unwrap();
        assert!(
            !req.headers
                .iter()
                .any(|h| h.name == LATENCY_OPT_OUT_HEADER),
            "the opt-out must not reach a direct vendor, got {:?}",
            req.headers
        );
    }

    #[test]
    fn language_auto_is_omitted() {
        let mut p = base_params();
        p.device_id = Some("d".to_string());
        p.language = Some("auto".to_string());
        let req = build_transcribe_request(&p).unwrap();
        assert_eq!(
            req.url,
            "https://transcribe-prod-v2.hyperwhisper.com/transcribe?device_id=d"
        );
    }

    #[test]
    fn license_key_wins_over_device_id() {
        let mut p = base_params();
        p.license_key = Some("L".to_string());
        p.device_id = Some("D".to_string());
        let req = build_transcribe_request(&p).unwrap();
        assert!(req.headers.contains(&Header::new("Authorization", "Bearer L")));
        assert!(!req.url.contains("device_id"));
    }

    #[test]
    fn a_device_id_caller_sends_no_authorization_header() {
        let mut p = base_params();
        p.device_id = Some("D".to_string());
        let req = build_transcribe_request(&p).unwrap();
        assert!(req.url.ends_with("/transcribe?device_id=D"), "{}", req.url);
        assert!(!req.headers.iter().any(|h| h.name == "Authorization"));
    }

    #[test]
    fn a_pasted_key_is_trimmed() {
        let mut p = base_params();
        p.license_key = Some("  LIC-123\r\n".to_string());
        let req = build_transcribe_request(&p).unwrap();
        assert!(req
            .headers
            .contains(&Header::new("Authorization", "Bearer LIC-123")));
    }

    /// The answer the server gives an unknown key, and never the device id.
    #[test]
    fn text_that_is_not_a_legal_header_value_is_an_unauthorized_key() {
        for bad in ["A\r\nX-Evil: 1", "A B", "A\0B", "A\u{7f}", "cl\u{e9}", "\u{1F511}", "  "] {
            let mut p = base_params();
            p.license_key = Some(bad.to_string());
            p.device_id = Some("D".to_string());
            assert_eq!(
                build_transcribe_request(&p),
                Err(TranscriptionError::Unauthorized),
                "{bad:?}"
            );
        }
    }

    #[test]
    fn a_direct_vendor_request_never_carries_the_account_key() {
        let mut p = base_params();
        p.api_key = "vendor-key".to_string();
        p.license_key = Some("LIC-123".to_string());
        for req in [
            crate::providers::openai::build_transcribe_request(&p).unwrap(),
            crate::providers::deepgram::build_transcribe_request(&p).unwrap(),
            crate::providers::elevenlabs::build_transcribe_request(&p).unwrap(),
        ] {
            assert!(!format!("{req:?}").contains("LIC-123"), "{}", req.url);
        }
    }

    #[test]
    fn missing_identifier_errors() {
        let p = base_params();
        let err = build_transcribe_request(&p).unwrap_err();
        assert!(matches!(err, TranscriptionError::BadRequest { .. }));
    }

    #[test]
    fn missing_base_url_errors() {
        let mut p = base_params();
        p.base_url = None;
        p.device_id = Some("d".to_string());
        let err = build_transcribe_request(&p).unwrap_err();
        assert!(matches!(err, TranscriptionError::BadRequest { status: 0, .. }));
    }

    #[test]
    fn audio_mime_override_is_used() {
        let mut p = base_params();
        p.device_id = Some("d".to_string());
        p.audio_mime = Some("audio/x-custom".to_string());
        let req = build_transcribe_request(&p).unwrap();
        assert_eq!(req.headers[0], Header::new("Content-Type", "audio/x-custom"));
    }

    // ---- golden response parse ----

    #[test]
    fn parses_success_response() {
        let body = r#"{
            "text": "Hello world",
            "language": "en",
            "duration": 1.23,
            "cost": { "usd": 0.0007, "credits": 4.3 },
            "no_speech_detected": false
        }"#;
        let t = parse_transcribe_response(&resp(200, body)).unwrap();
        assert_eq!(t.text, "Hello world");
        assert_eq!(t.cost, Some(4.3));
        assert_eq!(t.credits_remaining, None);
    }

    #[test]
    fn prefers_corrected_then_text_then_original() {
        let body = r#"{"corrected":"C","text":"T","original":"O"}"#;
        assert_eq!(parse_transcribe_response(&resp(200, body)).unwrap().text, "C");
        let body = r#"{"corrected":"","text":"T","original":"O"}"#;
        assert_eq!(parse_transcribe_response(&resp(200, body)).unwrap().text, "T");
        let body = r#"{"original":"O"}"#;
        assert_eq!(parse_transcribe_response(&resp(200, body)).unwrap().text, "O");
    }

    #[test]
    fn parses_credits_remaining_from_body() {
        let body = r#"{"text":"hi","cost":{"credits":2.0},"credits_remaining":146.0}"#;
        let t = parse_transcribe_response(&resp(200, body)).unwrap();
        assert_eq!(t.credits_remaining, Some(146.0));
    }

    #[test]
    fn no_speech_maps_to_nospeech_error() {
        let body = r#"{"no_speech_detected": true}"#;
        let err = parse_transcribe_response(&resp(200, body)).unwrap_err();
        assert_eq!(err, TranscriptionError::NoSpeech);
    }

    #[test]
    fn no_speech_preserves_only_a_positive_charge() {
        let body = r#"{"no_speech_detected":true,"cost":{"credits":9.1}}"#;
        let err = parse_transcribe_response(&resp(200, body)).unwrap_err();
        assert_eq!(err, TranscriptionError::ChargedNoSpeech { credits: 9.1 });
        assert!(!crate::retry::is_retryable(&err));

        let body = r#"{"no_speech_detected":true,"cost":{"credits":0}}"#;
        assert_eq!(
            parse_transcribe_response(&resp(200, body)),
            Err(TranscriptionError::NoSpeech)
        );
    }

    #[test]
    fn http_402_maps_to_quota_exceeded() {
        let body = r#"{"error":"Insufficient credits","credits_remaining":0}"#;
        let err = parse_transcribe_response(&resp(402, body)).unwrap_err();
        assert_eq!(err, TranscriptionError::QuotaExceeded);
    }

    #[test]
    fn http_401_maps_to_unauthorized() {
        let err = parse_transcribe_response(&resp(401, r#"{"error":"bad key"}"#)).unwrap_err();
        assert_eq!(err, TranscriptionError::Unauthorized);
    }

    #[test]
    fn http_429_maps_to_rate_limited() {
        let err = parse_transcribe_response(&resp(429, r#"{"error":"slow down"}"#)).unwrap_err();
        assert_eq!(
            err,
            TranscriptionError::RateLimited {
                retry_after_secs: None
            }
        );
    }

    #[test]
    fn http_5xx_maps_to_provider_unavailable() {
        let err = parse_transcribe_response(&resp(503, "upstream down")).unwrap_err();
        assert_eq!(
            err,
            TranscriptionError::ProviderUnavailable { status: 503 }
        );
    }

    #[test]
    fn http_400_non_json_maps_to_bad_request() {
        let err = parse_transcribe_response(&resp(400, "nope")).unwrap_err();
        assert!(matches!(err, TranscriptionError::BadRequest { status: 400, .. }));
    }

    #[test]
    fn credits_remaining_from_header() {
        let r = HttpResponse {
            status: 200,
            headers: vec![Header::new("X-Device-Credits-Remaining", "142")],
            body: br#"{"text":"hi"}"#.to_vec(),
        };
        assert_eq!(parse_credits_remaining(&r), Some(142.0));
        assert_eq!(parse_credits_used(&r), None);
    }

    #[test]
    fn percent_encoding_unreserved_passthrough() {
        assert_eq!(percent_encode("Aa0-_.~"), "Aa0-_.~");
        assert_eq!(percent_encode("a b&c=d"), "a%20b%26c%3Dd");
    }

    /// Golden parity: byte-for-byte against what macOS `URLComponents` produces
    /// for a query VALUE (captured by running Swift `percentEncodedQuery`).
    /// macOS keeps `! $ ' ( ) * + , - . / : ; ? @ _ ~` and alphanumerics literal,
    /// and escapes only space/`&`/`=`/`#`/`%`/`"` (anything outside that set).
    #[test]
    fn percent_encode_matches_macos_url_query_value() {
        // Comma stays LITERAL (the headline fix) — macOS does not escape it.
        assert_eq!(percent_encode("Rust,UniFFI"), "Rust,UniFFI");
        // Full character sweep, identical to the Swift URLComponents output.
        let input = "Rust,UniFFI a&b=c+d?e/f:g@h!i$j(k)l*m;n'o~p-q_r.s#t%u\"v";
        let expected =
            "Rust,UniFFI%20a%26b%3Dc+d?e/f:g@h!i$j(k)l*m;n'o~p-q_r.s%23t%25u%22v";
        assert_eq!(percent_encode(input), expected);
    }

    #[test]
    fn vocab_comma_is_literal_in_url() {
        let mut p = base_params();
        p.device_id = Some("d".to_string());
        p.vocabulary = vec!["Rust".to_string(), "UniFFI".to_string(), "C#".to_string()];
        let req = build_transcribe_request(&p).unwrap();
        // Bare comma between terms (literal); `#` in "C#" still escapes to %23.
        assert!(req.url.ends_with("initial_prompt=Rust,UniFFI,C%23"), "{}", req.url);
    }
}
