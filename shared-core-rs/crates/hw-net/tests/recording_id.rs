//! `X-HyperWhisper-Recording-Id` goes to the hosted `/transcribe` and
//! `/post-process` routes only, and only for a lower-case UUID v4.

use hw_net::providers::gemini::GeminiFile;
use hw_net::providers::hyperwhisper_cloud::RECORDING_ID_HEADER;
use hw_net::providers::llm::{build_llm_request, LlmParams, LlmProvider};
use hw_net::providers::{
    assemblyai, azure_mai, deepgram, elevenlabs, gemini, gemini_transcribe, google_chirp, grok,
    groq, hyperwhisper_cloud, meta, mistral, openai, soniox,
};
use hw_net::{Header, HttpRequest, TranscribeParams};

const ID: &str = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";

const REJECTED: &[&str] = &[
    "",
    "not-a-uuid",
    "3F2504E0-4F89-41D3-9A0C-0305E82C3301",
    "3f2504e0-4f89-41d3-9a0c-0305e82c330A",
    // Version 1 and 7, then variants 7 and c.
    "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
    "3f2504e0-4f89-71d3-9a0c-0305e82c3301",
    "3f2504e0-4f89-41d3-7a0c-0305e82c3301",
    "3f2504e0-4f89-41d3-ca0c-0305e82c3301",
    "00000000-0000-0000-0000-000000000000",
    // Shape: undashed, braced, short, long, padded, moved dash, non-hex.
    "3f2504e04f8941d39a0c0305e82c3301",
    "{3f2504e0-4f89-41d3-9a0c-0305e82c3301}",
    "3f2504e0-4f89-41d3-9a0c-0305e82c330",
    "3f2504e0-4f89-41d3-9a0c-0305e82c33011",
    " 3f2504e0-4f89-41d3-9a0c-0305e82c3301",
    "3f2504e0-4f89-41d3-9a0c-0305e82c3301\n",
    "3f2504e04-f89-41d3-9a0c-0305e82c3301",
    "3f2504e0-4f89-41d3-9a0c-0305e82c330g",
    // 36 bytes, but not ASCII.
    "3f2504e0-4f89-41d3-9a0c-0305e82c33é",
];

fn stt(recording_id: Option<&str>) -> TranscribeParams {
    TranscribeParams {
        api_key: "sk-test".into(),
        language: Some("en".into()),
        vocabulary: vec!["Rust".into()],
        audio_path: "/tmp/rec.wav".into(),
        license_key: Some("LIC-1".into()),
        recording_id: recording_id.map(Into::into),
        ..Default::default()
    }
}

fn llm(provider: LlmProvider, recording_id: Option<&str>) -> LlmParams {
    LlmParams {
        provider,
        model: "test-model".into(),
        api_key: "sk-test".into(),
        system_prompt: "Clean up.".into(),
        transcript: "hello".into(),
        custom_endpoint: Some("https://llm.example.com/v1/chat/completions".into()),
        license_key: Some("LIC-1".into()),
        recording_id: recording_id.map(Into::into),
        ..Default::default()
    }
}

/// Every hosted request, in a fixed order.
fn hosted(recording_id: Option<&str>) -> Vec<HttpRequest> {
    let p = TranscribeParams {
        base_url: Some("https://cloud.example.test".into()),
        ..stt(recording_id)
    };
    vec![
        hyperwhisper_cloud::build_transcribe_request(&p).unwrap(),
        azure_mai::build_transcribe_request(&p).unwrap(),
        google_chirp::build_transcribe_request(&p).unwrap(),
        build_llm_request(&llm(LlmProvider::HyperWhisperCloud, recording_id)).unwrap(),
    ]
}

/// Every request a direct vendor receives, multi-step flows included.
fn direct_stt(recording_id: Option<&str>) -> Vec<HttpRequest> {
    let p = stt(recording_id);
    let dictation = TranscribeParams {
        model: "dictation".into(),
        ..p.clone()
    };
    let file = GeminiFile {
        uri: Some("https://files.example.test/f1".into()),
        name: Some("files/f1".into()),
        ..Default::default()
    };
    vec![
        openai::build_transcribe_request(&p).unwrap(),
        groq::build_transcribe_request(&p).unwrap(),
        mistral::build_transcribe_request(&p).unwrap(),
        grok::build_transcribe_request(&p).unwrap(),
        deepgram::build_transcribe_request(&p).unwrap(),
        elevenlabs::build_transcribe_request(&p).unwrap(),
        meta::build_transcribe_request(&p).unwrap(),
        gemini_transcribe::build_transcribe_request(&p).unwrap(),
        gemini::build_upload_start_request(&p).unwrap(),
        gemini::build_upload_bytes_request(&p, "https://upload.example.test/u1").unwrap(),
        gemini::build_poll_request(&p, "files/f1").unwrap(),
        gemini::build_generate_request(&p, &file).unwrap(),
        gemini::build_delete_request(&p, "files/f1").unwrap(),
        soniox::build_transcribe_request(&p).unwrap(),
        soniox::build_upload_request(&p).unwrap(),
        soniox::build_create_request(&p, "f1").unwrap(),
        soniox::build_status_request(&p, "t1").unwrap(),
        soniox::build_transcript_request(&p, "t1").unwrap(),
        soniox::build_delete_transcription_request(&p, "t1"),
        soniox::build_delete_file_request(&p, "f1"),
        assemblyai::build_upload_request(&p).unwrap(),
        assemblyai::build_create_request(&p, "https://audio.example.test/a1").unwrap(),
        assemblyai::build_poll_request(&p, "t1").unwrap(),
        assemblyai::build_sync_request(&p).unwrap(),
        assemblyai::build_dictation_request(&dictation).unwrap(),
    ]
}

fn direct_llm(recording_id: Option<&str>) -> Vec<HttpRequest> {
    [
        LlmProvider::OpenAi,
        LlmProvider::Anthropic,
        LlmProvider::Gemini,
        LlmProvider::Groq,
        LlmProvider::Grok,
        LlmProvider::Cerebras,
        LlmProvider::Mistral,
        LlmProvider::LocalLlama,
        LlmProvider::Custom,
    ]
    .map(|provider| build_llm_request(&llm(provider, recording_id)).unwrap())
    .to_vec()
}

#[test]
fn hosted_requests_gain_exactly_one_header() {
    for (mut with, without) in hosted(Some(ID)).into_iter().zip(hosted(None)) {
        assert_eq!(with.headers.pop(), Some(Header::new(RECORDING_ID_HEADER, ID)));
        assert_eq!(with, without);
    }
}

#[test]
fn a_bad_id_sends_the_request_unchanged() {
    let without = hosted(None);
    for id in REJECTED {
        assert_eq!(hosted(Some(id)), without, "id={id:?}");
    }
}

#[test]
fn every_version_4_variant_is_accepted() {
    for variant in ["8", "9", "a", "b"] {
        let id = format!("3f2504e0-4f89-41d3-{variant}a0c-0305e82c3301");
        for request in hosted(Some(&id)) {
            assert!(request
                .headers
                .contains(&Header::new(RECORDING_ID_HEADER, id.as_str())));
        }
    }
}

/// Equal requests, so the id is in no header, URL or body.
#[test]
fn direct_and_custom_requests_never_carry_the_id() {
    assert_eq!(direct_stt(Some(ID)), direct_stt(None));
    assert_eq!(direct_llm(Some(ID)), direct_llm(None));
}
