// Exercise the daemon's decode loop with a recording stand-in for sherpa's C API.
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

struct SherpaOnnxOnlineStream {
    mutable std::vector<float> audio;
    mutable std::vector<int32_t> lengths;
    mutable bool ready = false;
    mutable bool finished = false;
};
struct SherpaOnnxOnlineRecognizer { SherpaOnnxOnlineStream stream; };
struct SherpaOnnxOnlineRecognizerResult { const char* text; };

const auto* SherpaOnnxCreateOnlineStream(const SherpaOnnxOnlineRecognizer* rec) {
    return &rec->stream;
}
void SherpaOnnxOnlineStreamSetOption(const SherpaOnnxOnlineStream*, const char*, const char*) {}
void SherpaOnnxOnlineStreamAcceptWaveform(const SherpaOnnxOnlineStream* s, int32_t rate,
                                        const float* samples, int32_t n) {
    check(rate == 16000 && !s->ready && !s->finished, "unexpected feed");
    s->audio.insert(s->audio.end(), samples, samples + n);
    s->lengths.push_back(n);
    s->ready = true;
}
bool SherpaOnnxIsOnlineStreamReady(const SherpaOnnxOnlineRecognizer*, const SherpaOnnxOnlineStream* s) {
    return s->ready;
}
void SherpaOnnxDecodeOnlineStream(const SherpaOnnxOnlineRecognizer*, const SherpaOnnxOnlineStream* s) {
    check(s->ready && s->finished == (s->lengths.back() == 8000), "unexpected decode");
    s->ready = false;
}
void SherpaOnnxOnlineStreamInputFinished(const SherpaOnnxOnlineStream* s) {
    check(!s->finished, "duplicate finish");
    s->finished = true;
}
const auto* SherpaOnnxGetOnlineStreamResult(const SherpaOnnxOnlineRecognizer*, const SherpaOnnxOnlineStream* s) {
    check(s->finished && !s->ready, "result before final drain");
    static const SherpaOnnxOnlineRecognizerResult result{"done"};
    return &result;
}
void SherpaOnnxDestroyOnlineRecognizerResult(const SherpaOnnxOnlineRecognizerResult*) {}
void SherpaOnnxDestroyOnlineStream(const SherpaOnnxOnlineStream*) {}

int main() {
    SherpaOnnxOnlineRecognizer empty;
    check(decode_online_segment(&empty, "en", 16000, nullptr, 0).empty() &&
          empty.stream.audio.empty(), "empty input produced audio");

    for (int32_t n : {1, 3200, 6401}) {
        std::vector<float> samples(n);
        for (int32_t i = 0; i < n; ++i) samples[i] = (i + 1) / 8192.0f;

        SherpaOnnxOnlineRecognizer rec;
        check(decode_online_segment(&rec, "en", 16000, samples.data(), n) == "done", "missing result");

        // The pre-fix daemon given an externally padded recording feeds 200 ms
        // chunks of that recording, then one 500 ms lookahead buffer.
        std::vector<float> control(16000, 0.0f);
        control.insert(control.end(), samples.begin(), samples.end());
        std::vector<int32_t> lengths;
        for (int32_t left = 16000 + n; left > 0; left -= 3200)
            lengths.push_back(std::min(3200, left));
        control.resize(control.size() + 8000, 0.0f);
        lengths.push_back(8000);
        check(rec.stream.audio == control, "input differs from the one-second padded control");
        check(rec.stream.lengths == lengths, "chunking differs from the padded control");
    }
}
