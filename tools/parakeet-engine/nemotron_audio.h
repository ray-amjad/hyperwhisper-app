#pragma once

#include <cstdint>
#include <string>
#include <vector>

template <typename Feed>
void feed_nemotron_audio(const float* samples, int32_t n, Feed feed) {
    if (n <= 0) return;

    // Warm the fresh stream with one second of silence before the first
    // word, just as if the recording had started a second earlier.
    constexpr int32_t kChunksPerSecond = 5;
    constexpr int32_t kChunk = 16000 / kChunksPerSecond;
    static constexpr float silence[kChunk] = {};
    for (int32_t i = 0; i < kChunksPerSecond; ++i) feed(silence, kChunk);

    for (int32_t off = 0; off < n; ) {
        const int32_t len = n - off < kChunk ? n - off : kChunk;
        feed(samples + off, len);
        off += len;
    }
}

// Stream one buffer of samples through a fresh online stream and return the
// final text. `language` is an ISO code ("en"/"ja") or "auto"/""; it is applied
// ONLY via the per-stream "language" option (sherpa maps it to prompt_index;
// the English-only export ignores it).
template <typename Recognizer>
std::string decode_online_segment(
        const Recognizer* rec,
        const std::string& language,
        int32_t sample_rate,
        const float* samples, int32_t n) {
    if (!rec || !samples || n <= 0) return "";

    const auto* stream = SherpaOnnxCreateOnlineStream(rec);
    if (!stream) return "";

    if (!language.empty()) {
        SherpaOnnxOnlineStreamSetOption(stream, "language", language.c_str());
    }

    feed_nemotron_audio(samples, n, [&](const float* chunk, int32_t len) {
        SherpaOnnxOnlineStreamAcceptWaveform(stream, sample_rate, chunk, len);
        while (SherpaOnnxIsOnlineStreamReady(rec, stream)) {
            SherpaOnnxDecodeOnlineStream(rec, stream);
        }
    });

    // A cache-aware model needs trailing lookahead to flush the final sub-chunk;
    // without it the last word of a short (< chunk) segment is dropped. Feed
    // 0.5s of silence before signalling end-of-input.
    std::vector<float> tail(sample_rate / 2, 0.0f);
    SherpaOnnxOnlineStreamAcceptWaveform(stream, sample_rate, tail.data(),
                                         static_cast<int32_t>(tail.size()));
    SherpaOnnxOnlineStreamInputFinished(stream);
    while (SherpaOnnxIsOnlineStreamReady(rec, stream)) {
        SherpaOnnxDecodeOnlineStream(rec, stream);
    }

    std::string text;
    const auto* r = SherpaOnnxGetOnlineStreamResult(rec, stream);
    if (r && r->text) text = r->text;
    SherpaOnnxDestroyOnlineRecognizerResult(r);
    SherpaOnnxDestroyOnlineStream(stream);
    return text;
}
