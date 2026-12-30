// Standalone C++17 test. No sherpa runtime or model required.
#include "nemotron_audio.h"
#include <algorithm>
#include <cassert>
#include <vector>

int main() {
    feed_nemotron_audio(nullptr, 0, [](const float*, int32_t) { assert(false); });
    for (int32_t n : {1, 3200, 6401}) {
        std::vector<float> samples(n);
        for (int32_t i = 0; i < n; ++i) samples[i] = (i + 1) / 8192.0f;

        std::vector<float> received;
        feed_nemotron_audio(samples.data(), n, [&](const float* chunk, int32_t len) {
            const auto remaining = 16000 + samples.size() - received.size();
            assert(len == std::min<int32_t>(3200, static_cast<int32_t>(remaining)));
            received.insert(received.end(), chunk, chunk + len);
        });

        assert(received.size() == 16000 + samples.size());
        assert(std::all_of(received.begin(), received.begin() + 16000, [](float s) { return s == 0; }));
        assert(std::equal(samples.begin(), samples.end(), received.begin() + 16000));
    }
}
