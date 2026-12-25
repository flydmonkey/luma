#include "../health_rules.h"

#include <array>
#include <cstdio>

#define CHECK(test) do { if (!(test)) { std::fprintf(stderr, "line %d: %s\n", __LINE__, #test); return 1; } } while (0)

int main()
{
    // Synthetic RGBA with opaque alpha, padded rows and a small cursor highlight.
    constexpr auto pitch = 4 * health::sampleWidth + 24;
    std::array<uint8_t, pitch * health::sampleHeight> pixels;
    pixels.fill(255);
    for (uint32_t y = 0; y < health::sampleHeight; ++y)
    {
        for (uint32_t x = 0; x < health::sampleWidth; ++x)
        {
            std::fill_n(pixels.data() + y * pitch + x * 4, 3, 0);
        }
    }
    pixels[0] = 255;
    CHECK(health::IsBlack(pixels.data(), pitch));
    pixels.fill(16);
    CHECK(!health::IsBlack(pixels.data(), pitch));

    health::BlackFrames frames;
    for (uint64_t t = 1000; t < 9000; t += 1000)
    {
        CHECK(!frames.Observe(t, true));
    }
    CHECK(frames.Observe(9000, true));
    CHECK(!frames.Observe(10000, false));
    CHECK(!frames.Observe(11000, true));
    CHECK(!frames.Observe(21000, true)); // no samples during a long stall

    health::FrameDrops drops;
    CHECK(!drops.Observe(1000, 0, 30));
    CHECK(!drops.Observe(3000, 60, 30)); // a single long stall
    CHECK(!drops.Observe(5000, 60, 30));
    CHECK(!drops.Observe(7000, 66, 30));
    CHECK(!drops.Observe(9000, 72, 30));
    CHECK(drops.Observe(11000, 78, 30));
    CHECK(drops.Observe(11500, 78, 30));
    CHECK(!drops.Observe(13000, 80, 30));
    CHECK(!drops.Observe(21000, 160, 30)); // polling gap

    health::Silence silence;
    CHECK(!silence.Observe(30000, 0, 0));
    CHECK(!silence.Observe(31000, 1, 0));
    CHECK(!silence.Observe(50999, 1, 0));
    CHECK(silence.Observe(51000, 1, 0));
    CHECK(!silence.Observe(52000, 1, 51500)); // sound between polls
    CHECK(!silence.Observe(71000, 1, 51500));
    CHECK(!silence.Observe(72000, 3, 51500)); // another source enabled
    CHECK(silence.Observe(92000, 3, 51500));
    CHECK(!silence.Observe(93000, 0, 51500)); // intentionally muted
    CHECK(!silence.Observe(120000, 2, 51500));
    return 0;
}
