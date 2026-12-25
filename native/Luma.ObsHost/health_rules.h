#pragma once

#include <algorithm>
#include <cstdint>

namespace health
{
constexpr uint32_t sampleWidth = 64;
constexpr uint32_t sampleHeight = 36;

inline bool IsBlack(const uint8_t* rgba, uint32_t pitch)
{
    // Allow tiny cursor highlights. A dim desktop or a visible scene should reset the streak.
    unsigned bright = 0;
    for (uint32_t y = 0; y < sampleHeight; ++y)
    {
        const uint8_t* pixel = rgba + y * pitch;
        for (uint32_t x = 0; x < sampleWidth; ++x, pixel += 4)
        {
            if ((pixel[0] > 4 || pixel[1] > 4 || pixel[2] > 4) && ++bright > 6)
            {
                return false;
            }
        }
    }
    return true;
}

struct BlackFrames
{
    uint64_t since = 0;
    uint64_t last = 0;

    bool Observe(uint64_t now, bool black)
    {
        if (!black || now - last > 2500)
        {
            since = 0;
        }
        if (black && !since)
        {
            since = now;
        }
        last = now;
        return since && now - since >= 8000;
    }
};

struct FrameDrops
{
    uint64_t baseline = 0;
    long long missed = 0;
    unsigned consecutive = 0;

    bool Observe(uint64_t now, long long totalMissed, int fps)
    {
        const auto elapsed = now - baseline;
        if (!baseline || elapsed > 4000 || totalMissed < missed)
        {
            consecutive = 0;
        }
        else if (elapsed < 2000)
        {
            return consecutive >= 3;
        }
        else
        {
            // Require >= 10% loss for three consecutive intervals. Ignore one-off stalls.
            const double expected = fps * (elapsed / 1000.0);
            consecutive = expected > 0 && (totalMissed - missed) * 10 >= expected ? consecutive + 1 : 0;
        }
        baseline = now;
        missed = totalMissed;
        return consecutive >= 3;
    }
};

struct Silence
{
    unsigned active = 0;
    uint64_t since = 0;

    bool Observe(uint64_t now, unsigned channels, uint64_t lastSignal)
    {
        if (active != channels)
        {
            active = channels;
            since = now;
        }
        const auto last = std::max(lastSignal, since);
        return active && now >= last && now - last >= 20000;
    }
};
} // namespace health
