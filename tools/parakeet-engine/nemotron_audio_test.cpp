// Standalone C++17 test. No sherpa runtime or model required.
#include "nemotron_audio.h"
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <vector>

static void check(bool ok, const char* message) {
    if (!ok) {
        std::fprintf(stderr, "FAIL: %s\n", message);
        std::exit(EXIT_FAILURE);
    }
}

int main() {
    feed_nemotron_audio(nullptr, 0, [](const float*, int32_t) {
        check(false, "empty input produced audio");
    });
    for (int32_t n : {1, 3200, 6401}) {
        std::vector<float> samples(n);
        for (int32_t i = 0; i < n; ++i) samples[i] = (i + 1) / 8192.0f;

        std::vector<float> received;
        feed_nemotron_audio(samples.data(), n, [&](const float* chunk, int32_t len) {
            const auto remaining = 16000 + samples.size() - received.size();
            check(len > 0 && len == std::min<int32_t>(3200, static_cast<int32_t>(remaining)),
                  "unexpected chunk length");
            received.insert(received.end(), chunk, chunk + len);
        });

        check(received.size() == 16000 + samples.size(), "wrong total sample count");
        check(std::all_of(received.begin(), received.begin() + 16000, [](float s) { return s == 0; }),
              "expected one second of silence");
        check(std::equal(samples.begin(), samples.end(), received.begin() + 16000),
              "speech samples changed");
    }
}
