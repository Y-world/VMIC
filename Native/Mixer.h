#pragma once
#include <atomic>
#include <cstddef>
#include <cstdint>

namespace vmic
{
    constexpr int sampleRate = 48000;
    constexpr int capacity = 8192;
    constexpr int signature = 0x31434D56;
    constexpr wchar_t classId[] = L"{5D171204-D7B1-4C6D-9980-31C8BCD96497}";
    constexpr wchar_t mappingPrefix[] = L"Global\\VMIC.Audio.v1.";

    struct StereoFrame { float left; float right; };

    // The desktop and the APO share this layout. Keep the offsets in ApoTransport.cs in sync.
    struct SharedAudio
    {
        std::int32_t magic;
        std::int32_t gainPercent;
        std::int64_t written;
        std::int64_t consumed;
        std::int64_t start;
        std::int64_t generation;
        std::int64_t heartbeat;
        std::int64_t writerHeartbeat;
        std::int64_t reserved;
        StereoFrame samples[capacity];
    };

    static_assert(offsetof(SharedAudio, samples) == 64);
    static_assert(sizeof(SharedAudio) == 64 + capacity * 8);
    static_assert(std::atomic_ref<std::int64_t>::is_always_lock_free);

    template<class T>
    T load(T& value) noexcept
    {
        return std::atomic_ref<T>(value).load(std::memory_order_acquire);
    }

    class Mixer
    {
    public:
        void SetRate(double rate) noexcept { step_ = sampleRate / rate; }
        void Reset() noexcept { generation_ = -1; cursor_ = 0; fraction_ = 0; idleFrames_ = 0; writerHeartbeat_ = -1; }

        // Runs inside the Windows audio engine's real-time callback.
        bool Process(SharedAudio& shared, const float* input, float* output,
                     int frames, int channels, bool silent) noexcept;

    private:
        std::int64_t generation_ = -1;
        std::int64_t cursor_ = 0;
        std::int64_t writerHeartbeat_ = -1;
        int idleFrames_ = 0;
        double fraction_ = 0;
        double step_ = 1;
    };
}
