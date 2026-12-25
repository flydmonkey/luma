#include "obs_inputs.h"
#include "m4a_output.h"
#include "gdi_capture.h"
#include "win_strings.h"

#include <util/base.h>
#include <mmdeviceapi.h>
#include <wrl/client.h>

#include <algorithm>

namespace
{
struct MonitorPick
{
    int wanted = 0;
    int seen = 0;
    bool found = false;
    std::wstring device;
};

BOOL CALLBACK PickMonitor(HMONITOR monitor, HDC, LPRECT, LPARAM data)
{
    auto* pick = reinterpret_cast<MonitorPick*>(data);
    if (pick->seen++ != pick->wanted)
    {
        return TRUE;
    }

    MONITORINFOEXW info{};
    info.cbSize = sizeof(info);
    if (GetMonitorInfoW(monitor, &info))
    {
        pick->device = info.szDevice;
        pick->found = true;
    }
    return FALSE;
}

// Index must follow EnumDisplayMonitors, the order the app lists displays in.
// EnumDisplayDevices also counts detached outputs, so index 0 can be a
// \\.\DISPLAY1 with no screen while the real monitor is \\.\DISPLAY2.
bool GetMonitorSize(int index, int& width, int& height, std::string& monitorId)
{
    width = GetSystemMetrics(SM_CXSCREEN);
    height = GetSystemMetrics(SM_CYSCREEN);
    MonitorPick pick;
    pick.wanted = index < 0 ? 0 : index;
    EnumDisplayMonitors(nullptr, nullptr, PickMonitor, reinterpret_cast<LPARAM>(&pick));
    const bool exactMatch = index >= 0 && pick.found;
    if (!pick.found && pick.wanted != 0)
    {
        pick = {};
        EnumDisplayMonitors(nullptr, nullptr, PickMonitor, reinterpret_cast<LPARAM>(&pick));
    }
    if (!pick.found)
    {
        return false;
    }

    monitorId = WideToUtf8(pick.device.c_str());
    DEVMODEW mode{};
    mode.dmSize = sizeof(mode);
    if (EnumDisplaySettingsW(pick.device.c_str(), ENUM_CURRENT_SETTINGS, &mode))
    {
        width = static_cast<int>(mode.dmPelsWidth);
        height = static_cast<int>(mode.dmPelsHeight);
    }
    return exactMatch;
}

std::string AsciiLower(std::string value)
{
    for (char& ch : value)
    {
        if (ch >= 'A' && ch <= 'Z')
        {
            ch = static_cast<char>(ch - 'A' + 'a');
        }
    }
    return value;
}

bool EqualsIgnoreCase(const char* left, const std::string& right)
{
    return left && AsciiLower(left) == AsciiLower(right);
}

std::string CameraInstanceKey(const std::string& id)
{
    const std::string lower = AsciiLower(id);
    const auto vid = lower.find("vid_");
    if (vid == std::string::npos)
    {
        return {};
    }
    const auto end = lower.find("#{", vid);
    return lower.substr(vid, end == std::string::npos ? std::string::npos : end - vid);
}

const char* InputId(const char* unversionedId)
{
    const char* id = obs_get_latest_input_type_id(unversionedId);
    return id && id[0] ? id : unversionedId;
}

bool HasInput(const char* id)
{
    return obs_source_get_display_name(InputId(id)) != nullptr;
}

bool ActiveEndpoint(EDataFlow flow, const std::string& id)
{
    using Microsoft::WRL::ComPtr;
    ComPtr<IMMDeviceEnumerator> enumerator;
    if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&enumerator))))
    {
        return false;
    }
    ComPtr<IMMDevice> device;
    const HRESULT found = id.empty() || id == "default"
        ? enumerator->GetDefaultAudioEndpoint(flow, flow == eCapture ? eCommunications : eConsole, &device)
        : enumerator->GetDevice(Utf8ToWide(id).c_str(), &device);
    ComPtr<IMMEndpoint> endpoint;
    EDataFlow actual{};
    DWORD state = 0;
    return SUCCEEDED(found) && device && SUCCEEDED(device->GetState(&state)) && (state & DEVICE_STATE_ACTIVE)
        && SUCCEEDED(device.As(&endpoint)) && SUCCEEDED(endpoint->GetDataFlow(&actual)) && actual == flow;
}

bool TargetAvailable(const StartRequest& request, const CaptureLayout& layout)
{
    if (request.mode == "AudioOnly")
    {
        return IsAudioFile(request) || HasInput("color_source");
    }
    if (request.mode == "Window")
    {
        // The desktop app checks window liveness against its own current list.
        return !request.windowId.empty() && request.windowId != "pending" && HasInput("window_capture");
    }
    if (!layout.monitorFound || request.mode == "Game")
    {
        return false;
    }
    if (request.mode == "Region" && (request.cropWidth <= 0 || request.cropHeight <= 0
        || request.cropX < 0 || request.cropY < 0 || request.cropWidth > layout.monitorW - request.cropX
        || request.cropHeight > layout.monitorH - request.cropY))
    {
        return false;
    }
    // Never probe desktop duplication or construct a capture source here.
    const bool gdi = request.captureMethod == "gdi";
    const bool automatic = request.captureMethod == "auto" || request.captureMethod.empty();
    return (!gdi && HasInput("monitor_capture")) || ((gdi || automatic) && HasInput(kGdiDisplayCaptureId));
}
} // namespace

CaptureLayout ResolveCaptureLayout(const StartRequest& request)
{
    CaptureLayout layout;
    layout.monitorFound = GetMonitorSize(request.monitorIndex, layout.monitorW, layout.monitorH, layout.monitorId);
    const bool region = request.mode == "Region" && request.cropWidth > 0 && request.cropHeight > 0;
    layout.canvasW = request.mode == "AudioOnly" ? 1280 : region ? request.cropWidth : layout.monitorW;
    layout.canvasH = request.mode == "AudioOnly" ? 720 : region ? request.cropHeight : layout.monitorH;
    layout.encW = request.width > 0 ? std::min(request.width, layout.canvasW) : layout.canvasW;
    layout.encH = request.height > 0 ? std::min(request.height, layout.canvasH) : layout.canvasH;
    return layout;
}

void ProbeInputs(const StartRequest& request, const CaptureLayout& layout, SessionStatus& result)
{
    result.targetAvailable = TargetAvailable(request, layout);
    result.systemAudioAvailable = !request.systemAudio || (HasInput("wasapi_output_capture") && ActiveEndpoint(eRender, {}));
    result.microphoneAvailable = !request.microphone || (HasInput("wasapi_input_capture") && ActiveEndpoint(eCapture, request.micId));
    result.cameraAvailable = !request.camera || (HasInput("dshow_input")
        && !ResolveCameraDeviceId(request.cameraId, request.cameraName).empty());
}

std::string ResolveCameraDeviceId(const std::string& requestedId, const std::string& requestedName)
{
    obs_properties_t* props = obs_get_source_properties(InputId("dshow_input"));
    if (!props)
    {
        blog(LOG_INFO, "camera device list unavailable");
        return {};
    }

    obs_property_t* prop = obs_properties_get(props, "video_device_id");
    const size_t count = prop ? obs_property_list_item_count(prop) : 0;
    blog(LOG_INFO, "camera devices %llu", static_cast<unsigned long long>(count));
    const bool useDefault = requestedId.empty() || requestedId == "default";
    const std::string wantedKey = CameraInstanceKey(requestedId);
    std::string name = requestedName;
    if (name.empty() && requestedId.find('\\') == std::string::npos && requestedId.find("vid_") == std::string::npos)
    {
        name = requestedId;
    }

    std::string first;
    std::string byValue;
    std::string byKey;
    std::string byName;
    for (size_t i = 0; i < count; i++)
    {
        if (obs_property_list_item_disabled(prop, i))
        {
            continue;
        }
        const char* itemName = obs_property_list_item_name(prop, i);
        const char* itemValue = obs_property_list_item_string(prop, i);
        if (!itemValue || !itemValue[0])
        {
            continue;
        }
        if (first.empty())
        {
            first = itemValue;
        }
        if (!useDefault && EqualsIgnoreCase(itemValue, requestedId))
        {
            byValue = itemValue;
            break;
        }
        if (byKey.empty() && !wantedKey.empty() && CameraInstanceKey(itemValue) == wantedKey)
        {
            byKey = itemValue;
        }
        if (byName.empty() && !useDefault && !name.empty() && EqualsIgnoreCase(itemName, name))
        {
            byName = itemValue;
        }
    }
    obs_properties_destroy(props);

    if (!byValue.empty())
    {
        return byValue;
    }
    if (!byKey.empty())
    {
        return byKey;
    }
    if (!byName.empty())
    {
        return byName;
    }
    return useDefault ? first : std::string{};
}

obs_source_t* CreateInput(const char* unversionedId, const char* name, obs_data_t* settings)
{
    const char* id = InputId(unversionedId);
    // Unknown IDs otherwise produce a placeholder that cannot provide media.
    if (!obs_source_get_display_name(id))
    {
        return nullptr;
    }
    blog(LOG_INFO, "create source %s (%s)", id, name);
    return obs_source_create(id, name, settings, nullptr);
}
