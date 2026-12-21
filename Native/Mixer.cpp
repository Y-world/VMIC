#include "Mixer.h"
#include <algorithm>
#include <cmath>

bool vmic::Mixer::Process(SharedAudio& shared, const float* input, float* output,
                          int frames, int channels, bool silent) noexcept
{
    std::atomic_ref(shared.heartbeat).fetch_add(1, std::memory_order_relaxed);
    const auto generation = load(shared.generation);
    const auto start = load(shared.start);
    const auto written = load(shared.written);
    const auto writerHeartbeat = load(shared.writerHeartbeat);
    const float gain = static_cast<float>(std::clamp(load(shared.gainPercent), 0, 100)) * 0.01f;

    if (writerHeartbeat_ != writerHeartbeat)
    {
        writerHeartbeat_ = writerHeartbeat;
        idleFrames_ = 0;
    }
    // A stalled or crashed writer can leave a short buffer behind.
    idleFrames_ = std::min(idleFrames_ + frames, 384000);
    if ((generation & 1) != 0 || generation != load(shared.generation) ||
        start < 0 || written < start || idleFrames_ >= 1.5 * sampleRate / step_)
        return false;

    if (generation_ != generation)
    {
        generation_ = generation;
        cursor_ = start;
        fraction_ = 0;
    }
    if (cursor_ < written - capacity)
    {
        cursor_ = written;
        fraction_ = 0;
    }
    if (cursor_ >= written)
        return false;

    for (int frame = 0; frame < frames; ++frame)
    {
        StereoFrame effect{};
        if (cursor_ < written)
        {
            const auto sample = shared.samples[cursor_ % capacity];
            const auto next = shared.samples[std::min(cursor_ + 1, written - 1) % capacity];
            effect.left = std::lerp(sample.left, next.left, static_cast<float>(fraction_));
            effect.right = std::lerp(sample.right, next.right, static_cast<float>(fraction_));
            fraction_ += step_;
            const auto advance = static_cast<std::int64_t>(fraction_);
            cursor_ = std::min(cursor_ + advance, written);
            fraction_ -= static_cast<double>(advance);
        }

        if (!std::isfinite(effect.left)) effect.left = 0;
        if (!std::isfinite(effect.right)) effect.right = 0;
        const float mono = (effect.left + effect.right) * 0.5f;
        for (int channel = 0; channel < channels; ++channel)
        {
            const int index = frame * channels + channel;
            const float source = silent ? 0 : input[index];
            const float overlay = channels == 1 || channel >= 2 ? mono :
                (channel == 0 ? effect.left : effect.right);
            output[index] = std::clamp(source + overlay * gain, -1.0f, 1.0f);
        }
    }

    std::atomic_ref consumed(shared.consumed);
    auto previous = consumed.load(std::memory_order_relaxed);
    while (previous < cursor_ &&
           !consumed.compare_exchange_strong(previous, cursor_, std::memory_order_release,
                                             std::memory_order_relaxed)) {}
    return true;
}
