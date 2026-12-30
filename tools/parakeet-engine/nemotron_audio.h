#pragma once

#include <cstdint>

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
