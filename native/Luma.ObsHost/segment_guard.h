#pragma once

#include <algorithm>
#include <cstdint>
#include <cstring>

// OBS' FFmpeg muxer can announce a new file while draining the final keyframe,
// then close it without a media packet. Treat unfamiliar or incomplete data
// as a real recording and let the normal finalizer decide.
inline bool EmptyMuxHeader(const uint8_t* data, size_t size)
{
    if (size < 13) return false;
    if (std::memcmp(data, "\x1a\x45\xdf\xa3", 4) == 0)
    {
        const uint8_t cluster[] = {0x1f, 0x43, 0xb6, 0x75};
        return std::search(data, data + size, cluster, cluster + 4) == data + size;
    }
    if (std::memcmp(data, "FLV\x01", 4) != 0 || data[8] != 9) return false;
    size_t pos = 13;
    while (pos + 15 <= size)
    {
        const uint8_t type = data[pos];
        const size_t length = (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3];
        if (type != 18)
        {
            if ((type != 8 && type != 9) || length < 2) return false;
            const uint8_t packetType = data[pos + 12];
            if (packetType != 0 && !(type == 9 && packetType == 2)) return false;
        }
        pos += 15 + length;
    }
    return pos == size;
}
