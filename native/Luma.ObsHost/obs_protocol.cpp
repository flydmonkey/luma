#include "obs_session.h"
#include "json_util.h"

#include <algorithm>
#include <climits>
#include <sstream>

std::string StatusToJson(const SessionStatus& status)
{
    std::ostringstream oss;
    oss << "{\"ok\":" << (status.ok ? "true" : "false")
        << ",\"phase\":" << status.phase
        << ",\"encoderName\":\"" << JsonEscape(status.encoderName) << "\""
        << ",\"usedHardware\":" << (status.usedHardware ? "true" : "false")
        << ",\"width\":" << status.width
        << ",\"height\":" << status.height
        << ",\"effectiveFps\":" << status.effectiveFps
        << ",\"skippedFrames\":" << status.skippedFrames
        << ",\"encodedDurationSeconds\":" << status.encodedDurationSeconds
        << ",\"nativeSegments\":" << (status.nativeSegments ? "true" : "false")
        << ",\"segmentDurationSeconds\":" << status.segmentDurationSeconds
        << ",\"outputPath\":\"" << JsonEscape(status.outputPath) << "\""
        << ",\"error\":\"" << JsonEscape(status.error) << "\""
        << ",\"warning\":\"" << JsonEscape(status.warning) << "\""
        << ",\"stopForced\":" << (status.stopForced ? "true" : "false")
        << ",\"outputLost\":" << (status.outputLost ? "true" : "false")
        << ",\"lostReason\":\"" << JsonEscape(status.lostReason) << "\""
        << ",\"systemLevel\":" << status.systemLevel
        << ",\"micLevel\":" << status.micLevel
        << ",\"blackScreen\":" << (status.blackScreen ? "true" : "false")
        << ",\"sustainedFrameDrops\":" << (status.sustainedFrameDrops ? "true" : "false")
        << ",\"audioSilent\":" << (status.audioSilent ? "true" : "false")
        << ",\"targetAvailable\":" << (status.targetAvailable ? "true" : "false")
        << ",\"systemAudioAvailable\":" << (status.systemAudioAvailable ? "true" : "false")
        << ",\"microphoneAvailable\":" << (status.microphoneAvailable ? "true" : "false")
        << ",\"cameraAvailable\":" << (status.cameraAvailable ? "true" : "false")
        << ",\"completedSegments\":[";
    bool first = true;
    for (const auto& segment : status.completedSegments)
    {
        if (!first) oss << ",";
        first = false;
        oss << "{\"path\":\"" << JsonEscape(segment.path) << "\",\"durationSeconds\":" << segment.durationSeconds << "}";
    }
    oss << "]}";
    return oss.str();
}

StartRequest ParseStartRequest(const std::string& json)
{
    StartRequest request;
    request.outputPath = JsonString(json, "outputPath");
    request.extension = JsonString(json, "extension");
    request.posterPath = JsonString(json, "posterPath");
    request.mode = JsonString(json, "mode", "Display");
    request.monitorIndex = static_cast<int>(JsonInt(json, "monitorIndex", 0));
    request.windowId = JsonString(json, "windowId");
    request.cropX = static_cast<int>(JsonInt(json, "cropX", 0));
    request.cropY = static_cast<int>(JsonInt(json, "cropY", 0));
    request.cropWidth = static_cast<int>(JsonInt(json, "cropWidth", 0));
    request.cropHeight = static_cast<int>(JsonInt(json, "cropHeight", 0));
    request.width = static_cast<int>(JsonInt(json, "width", 1920));
    request.height = static_cast<int>(JsonInt(json, "height", 1080));
    request.fps = static_cast<int>(JsonInt(json, "fps", 30));
    request.bitrateKbps = static_cast<int>(JsonInt(json, "bitrateKbps", 8000));
    request.quality = static_cast<int>(JsonInt(json, "quality", 0));
    request.segmentMinutes = static_cast<int>(std::clamp<int64_t>(JsonInt(json, "segmentMinutes"), 0, INT_MAX / 60));
    request.segmentMaxMegabytes = static_cast<int>(std::clamp<int64_t>(JsonInt(json, "segmentMaxMegabytes"), 0, INT_MAX));
    request.hardware = JsonBool(json, "hardware", true);
    request.systemAudio = JsonBool(json, "systemAudio", true);
    request.microphone = JsonBool(json, "microphone", false);
    request.micMuted = JsonBool(json, "micMuted", false);
    request.micId = JsonString(json, "micId");
    request.systemVolume = JsonDouble(json, "systemVolume", 1);
    request.micVolume = JsonDouble(json, "micVolume", 1);
    request.noiseSuppression = JsonBool(json, "noiseSuppression", false);
    request.separateTracks = JsonBool(json, "separateTracks", true);
    request.showCursor = JsonBool(json, "showCursor", true);
    request.captureMethod = JsonString(json, "captureMethod", "auto");
    request.camera = JsonBool(json, "camera", false);
    request.cameraId = JsonString(json, "cameraId");
    request.cameraName = JsonString(json, "cameraName");
    request.cameraX = JsonDouble(json, "cameraX", 0.5);
    request.cameraY = JsonDouble(json, "cameraY", 0.5);
    request.cameraW = JsonDouble(json, "cameraW", 0.24);
    request.cameraH = JsonDouble(json, "cameraH", 0.24);
    request.textMark = JsonString(json, "textMark");
    request.textOpacity = JsonDouble(json, "textOpacity", 1);
    request.imagePath = JsonString(json, "imagePath");
    request.imageOpacity = JsonDouble(json, "imageOpacity", 0.9);
    request.timestamp = JsonBool(json, "timestamp", false);
    request.markX = JsonDouble(json, "markX", 0.02);
    request.markY = JsonDouble(json, "markY", 0.02);
    request.markW = JsonDouble(json, "markW", 0.2);
    request.markH = JsonDouble(json, "markH", 0.08);
    return request;
}
