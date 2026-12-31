//! #2060: a non-200 reply is a server verdict about the key only when the site
//! says so with `reason: "not_entitled"`. A `bad_request` 400, a proxy's 403
//! page, or any other 4xx without that reason must not overwrite the stored
//! key's cached Active status with Invalid.
//!
//! As in `captive_portal_2916.rs`, these run the flow every head follows: build
//! the outcome, persist only a verdict, else serve the offline fallback.

use hw_license::cache::{
    cached_status_within_grace, offline_fallback_outcome, persist_validation_verdict,
    should_revalidate, stored_license_key,
};
use hw_license::validate::{http_error_outcome, ValidationOutcome};
use hw_license::{LicenseStatus, MemoryStore};

const T0: i64 = 1_800_000_000;
/// Past the 24 h validation cache, inside the 7-day grace.
const T1: i64 = T0 + 86_400 + 60;
const KEY: &str = "KEY-A";

/// What each head does with a terminal non-200 reply.
fn head_handles_error(
    s: &MemoryStore,
    code: u16,
    body: &[u8],
    key: &str,
    now: i64,
) -> ValidationOutcome {
    let outcome = http_error_outcome(code, body);
    if outcome.is_verdict {
        persist_validation_verdict(s, outcome.status, key, now);
        outcome
    } else {
        offline_fallback_outcome(s, now)
    }
}

fn active_store() -> MemoryStore {
    let s = MemoryStore::new();
    persist_validation_verdict(&s, LicenseStatus::Active, KEY, T0);
    assert!(should_revalidate(&s, T1));
    s
}

fn keeps_the_cached_active(code: u16, body: &[u8]) {
    let s = active_store();
    let shown = format!("HTTP {code} {:?}", String::from_utf8_lossy(body));

    let outcome = head_handles_error(&s, code, body, KEY, T1);
    assert_eq!(outcome.status, LicenseStatus::Active, "{shown}");
    assert!(outcome.is_valid, "{shown}");

    // The cache is untouched: still Active, still due a re-check.
    assert_eq!(
        cached_status_within_grace(&s, T1 + 60),
        Some(LicenseStatus::Active),
        "{shown} was cached as a verdict"
    );
    assert!(should_revalidate(&s, T1 + 60), "{shown}");
    assert_eq!(stored_license_key(&s).as_deref(), Some(KEY), "{shown}");
}

#[test]
fn bad_request_400_is_not_a_verdict() {
    keeps_the_cached_active(
        400,
        br#"{"valid":false,"error":"Invalid request body","reason":"bad_request"}"#,
    );
}

#[test]
fn proxy_403_page_is_not_a_verdict() {
    keeps_the_cached_active(403, b"<html><body>Access denied by proxy</body></html>");
}

#[test]
fn other_4xx_replies_without_the_reason_are_not_verdicts() {
    keeps_the_cached_active(401, br#"{"error":"Unauthorized"}"#);
    keeps_the_cached_active(404, b"<html>Not Found</html>");
    keeps_the_cached_active(407, b"");
    keeps_the_cached_active(400, br#"{"valid":false,"error":"License is revoked"}"#);
    keeps_the_cached_active(
        400,
        br#"{"valid":false,"error":"x","reason":"lookup_failed"}"#,
    );
}

/// Guard against over-fixing: a real rejection of the stored key is a verdict,
/// cached as Invalid and trusted for the cache window. The body is the one
/// `invalidLicenseResponse` sends today, with its `code` and `docs` fields.
#[test]
fn not_entitled_400_still_caches_invalid() {
    let s = active_store();
    let outcome = head_handles_error(
        &s,
        400,
        br#"{"valid":false,"error":"License is revoked","reason":"not_entitled","code":"license_not_active","docs":"https://example.com/docs"}"#,
        KEY,
        T1,
    );
    assert!(outcome.is_verdict);
    assert_eq!(outcome.status, LicenseStatus::Invalid);
    assert_eq!(outcome.error_message.as_deref(), Some("License is revoked"));
    assert_eq!(
        cached_status_within_grace(&s, T1 + 60),
        Some(LicenseStatus::Invalid)
    );
    assert!(!should_revalidate(&s, T1 + 60));
}
