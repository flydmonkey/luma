#include "../obs_session.h"
#include "../segment_guard.h"

#include <array>
#include <cstdio>

#define CHECK(test) do { if (!(test)) { std::fprintf(stderr, "line %d: %s\n", __LINE__, #test); return 1; } } while (0)

int main()
{
    const auto request = ParseStartRequest(R"({"mode":"AudioOnly","extension":".m4a","microphone":true,"micMuted":true})");
    CHECK(request.mode == "AudioOnly" && request.extension == ".m4a");
    CHECK(request.microphone && request.micMuted);
    CHECK(!ParseStartRequest("{}").micMuted);

    SessionStatus status;
    CHECK(StatusToJson(status).find(R"("completedSegments":[])") != std::string::npos);
    status.microphoneAvailable = true;
    status.completedSegments = {{"C:\\first.mkv", 2.0}, {"C:\\second.mkv", 1.5}};
    const auto wire = StatusToJson(status);
    CHECK(wire.find(R"("microphoneAvailable":true)") != std::string::npos);
    CHECK(wire.find(R"("completedSegments":[{"path":"C:\\first.mkv","durationSeconds":2},{"path":"C:\\second.mkv","durationSeconds":1.5}])") != std::string::npos);

    std::array<uint8_t, 30> flv{'F','L','V',1,5,0,0,0,9,0,0,0,0,9,0,0,2};
    CHECK(EmptyMuxHeader(flv.data(), flv.size()));
    flv[25] = 1; // AVC data, not a sequence header
    CHECK(!EmptyMuxHeader(flv.data(), flv.size()));
    std::array<uint8_t, 20> mkv{0x1a, 0x45, 0xdf, 0xa3};
    CHECK(EmptyMuxHeader(mkv.data(), mkv.size()));
    mkv[16] = 0x1f; mkv[17] = 0x43; mkv[18] = 0xb6; mkv[19] = 0x75;
    CHECK(!EmptyMuxHeader(mkv.data(), mkv.size()));
    CHECK(!EmptyMuxHeader(mkv.data(), 3));
    return 0;
}
