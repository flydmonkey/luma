#ifndef NOMINMAX
#define NOMINMAX
#endif
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif

#include "obs_session.h"
#include "gdi_capture.h"
#include "obs_encoders.h"
#include "obs_inputs.h"
#include "m4a_output.h"
#include "win_strings.h"
#include "recording_health.h"
#include "segment_guard.h"

#include <obs.h>
#include <util/base.h>

#include <windows.h>
#include <d3d11.h>
#include <dxgi1_5.h>
#include <wincodec.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <fstream>
#include <thread>
#include <mutex>
#include <sstream>
#include <vector>

namespace
{
std::mutex g_mutex;
std::atomic<bool> g_stopRunning{false};
std::thread g_stopThread;
bool g_ready = false;
bool g_videoReady = false;
int g_canvasW = 0;
int g_canvasH = 0;
int g_fps = 30;
bool g_audioFile = false;
std::vector<CompletedSegment> g_readySegments;

obs_scene_t* g_scene = nullptr;
obs_source_t* g_videoSource = nullptr;
obs_source_t* g_systemAudio = nullptr;
obs_source_t* g_mic = nullptr;
std::vector<obs_source_t*> g_extra;
obs_source_t* g_stamp = nullptr;
std::atomic<bool> g_stampRun{false};
std::thread g_stampThread;
obs_encoder_t* g_venc = nullptr;
obs_encoder_t* g_aenc = nullptr;
std::vector<obs_encoder_t*> g_trackEncoders;
obs_output_t* g_output = nullptr;

// Set before a requested stop so the output's own "stop" signal is not mistaken for a failure.
std::atomic<bool> g_expectStop{false};
std::atomic<bool> g_outputLost{false};
std::atomic<long long> g_lostCode{0};

SessionStatus g_status{};
ULONGLONG g_startTick = 0;
uint32_t g_laggedAtStart = 0;
uint32_t g_skippedAtStart = 0;
double g_pauseAccum = 0;
ULONGLONG g_pauseTick = 0;

std::ofstream g_log;

std::string HostDirUtf8()
{
    wchar_t path[MAX_PATH]{};
    GetModuleFileNameW(nullptr, path, MAX_PATH);
    if (wchar_t* slash = wcsrchr(path, L'\\'))
    {
        *slash = 0;
    }
    return WideToUtf8(path);
}

void LogLine(const char* fmt, ...)
{
    char buf[2048];
    va_list args;
    va_start(args, fmt);
    vsprintf_s(buf, fmt, args);
    va_end(args);
    if (g_log)
    {
        g_log << buf << std::endl;
        g_log.flush();
    }
}

void ObsLogHandler(int level, const char* format, va_list args, void*)
{
    char buf[4096];
    vsnprintf(buf, sizeof(buf), format, args);
    const char* tag = level >= LOG_ERROR ? "E" : level >= LOG_WARNING ? "W" : "I";
    LogLine("[obs %s] %s", tag, buf);
}

void OpenLog()
{
    wchar_t appdata[MAX_PATH]{};
    if (GetEnvironmentVariableW(L"LOCALAPPDATA", appdata, MAX_PATH) == 0)
    {
        return;
    }
    std::wstring dir = std::wstring(appdata) + L"\\Luma";
    CreateDirectoryW(dir.c_str(), nullptr);
    g_log.open((dir + L"\\obs-host.log").c_str(), std::ios::out | std::ios::trunc);
}

int Even(int value)
{
    return value < 2 ? 2 : (value & ~1);
}

// duplicator-monitor-capture: 1 = DXGI, 2 = WGC. Luma adds GDI as a third way.
constexpr int kCaptureDxgi = 1;
constexpr int kCaptureWgc = 2;
constexpr int kCaptureGdi = 3;

DWORD WindowsBuild()
{
    using RtlGetVersionFn = LONG(WINAPI*)(OSVERSIONINFOW*);
    static DWORD build = 0;
    if (build != 0)
    {
        return build;
    }
    OSVERSIONINFOW info{};
    info.dwOSVersionInfoSize = sizeof(info);
    if (HMODULE ntdll = GetModuleHandleW(L"ntdll.dll"))
    {
        if (auto get = reinterpret_cast<RtlGetVersionFn>(GetProcAddress(ntdll, "RtlGetVersion")))
        {
            if (get(&info) == 0)
            {
                build = info.dwBuildNumber;
            }
        }
    }
    return build;
}

// win-capture only offers WGC from Windows 10 1903; below that it silently
// switches a WGC request to DXGI.
bool WgcAvailable()
{
    return WindowsBuild() >= 18362;
}

// Returns S_OK when desktop duplication works on the default adapter.
HRESULT ProbeDesktopDuplication()
{
    static bool probed = false;
    static HRESULT cached = S_OK;
    if (probed)
    {
        return cached;
    }
    probed = true;

    const HRESULT unsupported = static_cast<HRESULT>(0x887A0004);
    ID3D11Device* device = nullptr;
    ID3D11DeviceContext* context = nullptr;
    D3D_FEATURE_LEVEL level{};
    const HRESULT created = D3D11CreateDevice(
        nullptr,
        D3D_DRIVER_TYPE_HARDWARE,
        nullptr,
        D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        nullptr,
        0,
        D3D11_SDK_VERSION,
        &device,
        &level,
        &context);
    if (FAILED(created) || device == nullptr)
    {
        cached = FAILED(created) ? created : unsupported;
        return cached;
    }

    IDXGIDevice* dxgiDevice = nullptr;
    IDXGIAdapter* adapter = nullptr;
    device->QueryInterface(__uuidof(IDXGIDevice), reinterpret_cast<void**>(&dxgiDevice));
    if (dxgiDevice != nullptr)
    {
        dxgiDevice->GetAdapter(&adapter);
    }

    HRESULT duplication = unsupported;
    bool dxgiOk = false;
    if (adapter != nullptr)
    {
        for (UINT index = 0;; index++)
        {
            IDXGIOutput* output = nullptr;
            if (adapter->EnumOutputs(index, &output) == DXGI_ERROR_NOT_FOUND)
            {
                break;
            }

            IDXGIOutput5* output5 = nullptr;
            if (SUCCEEDED(output->QueryInterface(__uuidof(IDXGIOutput5), reinterpret_cast<void**>(&output5)))
                && output5 != nullptr)
            {
                const DXGI_FORMAT format = DXGI_FORMAT_B8G8R8A8_UNORM;
                IDXGIOutputDuplication* dup = nullptr;
                duplication = output5->DuplicateOutput1(device, 0, 1, &format, &dup);
                if (SUCCEEDED(duplication) && dup != nullptr)
                {
                    dxgiOk = true;
                    dup->Release();
                }

                output5->Release();
            }

            output->Release();
            if (dxgiOk)
            {
                break;
            }
        }
    }

    if (adapter != nullptr)
    {
        adapter->Release();
    }
    if (dxgiDevice != nullptr)
    {
        dxgiDevice->Release();
    }
    context->Release();
    device->Release();

    cached = dxgiOk ? S_OK : (FAILED(duplication) ? duplication : unsupported);
    return cached;
}

const char* CaptureMethodName(int method)
{
    return method == kCaptureDxgi ? "DXGI" : method == kCaptureWgc ? "WGC" : "GDI";
}

// DuplicateOutput1 is unsupported on some AMD drivers and the picture is black.
// Forcing WGC on every machine blacks out Intel, where DXGI already works.
// With neither (pre-1903 Windows, no GPU, Remote Desktop) only GDI sees the screen.
int ChooseDisplayCaptureMethod(const std::string& requested)
{
    const HRESULT duplication = ProbeDesktopDuplication();
    const bool wgc = WgcAvailable();
    int method = kCaptureGdi;
    const char* why = "auto";
    if (requested == "dxgi")
    {
        method = kCaptureDxgi;
        why = "requested";
    }
    else if (requested == "wgc")
    {
        method = kCaptureWgc;
        why = wgc ? "requested" : "requested; win-capture will fall back to DXGI";
    }
    else if (requested == "gdi")
    {
        why = "requested";
    }
    else if (SUCCEEDED(duplication))
    {
        method = kCaptureDxgi;
    }
    else if (wgc)
    {
        method = kCaptureWgc;
    }

    LogLine("display capture %s (%s; Windows build %lu, WGC %s, DuplicateOutput1 0x%08lX)",
        CaptureMethodName(method), why, WindowsBuild(), wgc ? "available" : "unavailable", duplication);
    return method;
}

void StopStamp();

struct PosterGrab
{
    std::mutex mutex;
    std::condition_variable ready;
    std::wstring path;
    int sourceW = 0;
    int sourceH = 0;
    uint64_t firstTs = 0;
    bool captured = false;
    bool cancel = false;
    std::vector<uint8_t> bgr;
    int width = 0;
    int height = 0;
};

PosterGrab g_poster;
std::thread g_posterThread;

constexpr uint64_t kPosterEarliestNs = 1000000000ULL;
constexpr uint64_t kPosterLatestNs = 3000000000ULL;
constexpr int kPosterWidth = 480;

// Converts one NV12 output frame (BT.709, partial range) to a small BGR image.
// Called on the OBS video thread, so it stays cheap and never takes g_mutex.
void GrabPosterFrame(void*, video_data* frame)
{
    std::lock_guard lock(g_poster.mutex);
    if (g_poster.captured || g_poster.sourceW <= 0 || g_poster.sourceH <= 0)
    {
        return;
    }
    if (g_poster.firstTs == 0)
    {
        g_poster.firstTs = frame->timestamp;
    }
    const uint64_t age = frame->timestamp - g_poster.firstTs;
    if (!g_poster.cancel && age < kPosterEarliestNs)
    {
        return;
    }

    const int srcW = g_poster.sourceW;
    const int srcH = g_poster.sourceH;
    const int dstW = srcW < kPosterWidth ? srcW : kPosterWidth;
    const int dstH = std::max(2, static_cast<int>(static_cast<long long>(srcH) * dstW / srcW));
    std::vector<uint8_t> bgr(static_cast<size_t>(dstW) * dstH * 3);
    size_t lit = 0;
    for (int y = 0; y < dstH; y++)
    {
        const int sy = static_cast<int>(static_cast<long long>(y) * srcH / dstH);
        const uint8_t* yRow = frame->data[0] + static_cast<size_t>(sy) * frame->linesize[0];
        const uint8_t* uvRow = frame->data[1] + static_cast<size_t>(sy / 2) * frame->linesize[1];
        uint8_t* out = bgr.data() + static_cast<size_t>(y) * dstW * 3;
        for (int x = 0; x < dstW; x++)
        {
            const int sx = static_cast<int>(static_cast<long long>(x) * srcW / dstW);
            const float luma = (yRow[sx] - 16) * 1.164f;
            const float u = uvRow[(sx / 2) * 2] - 128.0f;
            const float v = uvRow[(sx / 2) * 2 + 1] - 128.0f;
            const auto clamp = [](float value) { return static_cast<uint8_t>(value < 0 ? 0 : value > 255 ? 255 : value); };
            out[x * 3 + 0] = clamp(luma + 2.112f * u);
            out[x * 3 + 1] = clamp(luma - 0.213f * u - 0.533f * v);
            out[x * 3 + 2] = clamp(luma + 1.793f * v);
            if (yRow[sx] > 32)
            {
                lit++;
            }
        }
    }

    // A capture that has not delivered its first picture yet renders black.
    // Wait up to kPosterLatestNs for something visible unless the recording stops.
    const bool dark = lit * 50 < static_cast<size_t>(dstW) * dstH;
    if (dark && !g_poster.cancel && age < kPosterLatestNs)
    {
        return;
    }

    g_poster.bgr = std::move(bgr);
    g_poster.width = dstW;
    g_poster.height = dstH;
    g_poster.captured = true;
    g_poster.ready.notify_all();
}

bool WritePosterJpeg(const std::wstring& path, const std::vector<uint8_t>& bgr, int width, int height)
{
    using Microsoft::WRL::ComPtr;
    const HRESULT init = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    bool ok = false;
    {
        ComPtr<IWICImagingFactory> factory;
        ComPtr<IWICStream> stream;
        ComPtr<IWICBitmapEncoder> encoder;
        ComPtr<IWICBitmapFrameEncode> frame;
        ComPtr<IPropertyBag2> props;
        WICPixelFormatGUID format = GUID_WICPixelFormat24bppBGR;
        ok = SUCCEEDED(CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory)))
            && SUCCEEDED(factory->CreateStream(&stream))
            && SUCCEEDED(stream->InitializeFromFilename(path.c_str(), GENERIC_WRITE))
            && SUCCEEDED(factory->CreateEncoder(GUID_ContainerFormatJpeg, nullptr, &encoder))
            && SUCCEEDED(encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache))
            && SUCCEEDED(encoder->CreateNewFrame(&frame, &props))
            && SUCCEEDED(frame->Initialize(props.Get()))
            && SUCCEEDED(frame->SetSize(static_cast<UINT>(width), static_cast<UINT>(height)))
            && SUCCEEDED(frame->SetPixelFormat(&format))
            && IsEqualGUID(format, GUID_WICPixelFormat24bppBGR)
            && SUCCEEDED(frame->WritePixels(static_cast<UINT>(height), static_cast<UINT>(width * 3),
                static_cast<UINT>(bgr.size()), const_cast<BYTE*>(bgr.data())))
            && SUCCEEDED(frame->Commit())
            && SUCCEEDED(encoder->Commit());
    }
    if (SUCCEEDED(init))
    {
        CoUninitialize();
    }
    if (!ok)
    {
        DeleteFileW(path.c_str());
    }
    return ok;
}

void RunPoster()
{
    std::unique_lock lock(g_poster.mutex);
    g_poster.ready.wait(lock, [] { return g_poster.captured || g_poster.cancel; });
    if (!g_poster.captured)
    {
        g_poster.ready.wait_for(lock, std::chrono::seconds(1), [] { return g_poster.captured; });
    }
    lock.unlock();

    // The raw callback makes OBS read every frame back from the GPU, so it is
    // removed as soon as one frame is kept. Removing it from inside the callback
    // would deadlock on the video output's input mutex.
    obs_remove_raw_video_callback(GrabPosterFrame, nullptr);

    lock.lock();
    if (g_poster.captured)
    {
        const bool ok = WritePosterJpeg(g_poster.path, g_poster.bgr, g_poster.width, g_poster.height);
        LogLine("poster %s %dx%d", ok ? "saved" : "failed", g_poster.width, g_poster.height);
    }
    else
    {
        LogLine("poster skipped: no frame");
    }
    g_poster.bgr.clear();
}

void StopPoster()
{
    {
        std::lock_guard lock(g_poster.mutex);
        g_poster.cancel = true;
        g_poster.ready.notify_all();
    }
    if (g_posterThread.joinable())
    {
        g_posterThread.join();
    }
}

void StartPoster(const std::string& path)
{
    StopPoster();
    obs_video_info ovi{};
    if (path.empty() || !obs_get_video_info(&ovi) || ovi.output_format != VIDEO_FORMAT_NV12)
    {
        return;
    }
    {
        std::lock_guard lock(g_poster.mutex);
        g_poster.path = Utf8ToWide(path);
        g_poster.sourceW = static_cast<int>(ovi.output_width);
        g_poster.sourceH = static_cast<int>(ovi.output_height);
        g_poster.firstTs = 0;
        g_poster.captured = false;
        g_poster.cancel = false;
        g_poster.bgr.clear();
    }
    obs_add_raw_video_callback(nullptr, GrabPosterFrame, nullptr);
    g_posterThread = std::thread(RunPoster);
}

extern "C" static void OutputLostSignal(void*, calldata_t* params)
{
    if (!g_expectStop.load())
    {
        g_lostCode.store(calldata_int(params, "code"));
        g_outputLost.store(true);
    }
}

// The muxer can switch files while draining the encoder. Its callbacks run
// on the output thread and must never wait for the graph lock (g_mutex).
struct SegmentState
{
    std::mutex mutex;
    int keyframe = 0;
    double firstSecond = 0;
    std::string path;
    std::vector<CompletedSegment> completed;
} g_segment;

extern "C" static void TrackKeyframe(obs_output_t* output, encoder_packet* packet, encoder_packet_time*, void*)
{
    if (packet->type == OBS_ENCODER_VIDEO && packet->keyframe)
    {
        // libobs increments total_frames before it hands us the video packet.
        std::lock_guard lock(g_segment.mutex);
        g_segment.keyframe = std::max(0, obs_output_get_total_frames(output) - 1);
    }
}

extern "C" static void FileChanged(void*, calldata_t* params)
{
    const char* next = calldata_string(params, "next_file");
    if (!next || !*next)
    {
        return;
    }
    std::lock_guard lock(g_segment.mutex);
    const auto samples = calldata_int(params, "audio_samples");
    const double boundary = samples > 0 ? samples / 48000.0 : static_cast<double>(g_segment.keyframe) / g_fps;
    if (boundary <= g_segment.firstSecond) return;
    g_segment.completed.push_back({g_segment.path, boundary - g_segment.firstSecond});
    g_segment.path = next;
    std::replace(g_segment.path.begin(), g_segment.path.end(), '/', '\\');
    // The signal follows the keyframe by several packets when audio is interleaved.
    g_segment.firstSecond = boundary;
}

bool EmptyMuxTail(const std::string& path)
{
    const auto name = Utf8ToWide(path);
    std::ifstream stream(name.c_str(), std::ios::binary | std::ios::ate);
    const auto length = stream.tellg();
    if (length < 0 || length > 8192) return false;
    if (length == 0) return true;
    uint8_t data[8192];
    stream.seekg(0);
    return stream.read(reinterpret_cast<char*>(data), length) && EmptyMuxHeader(data, static_cast<size_t>(length));
}

void RefreshSegmentLocked(bool final = false)
{
    g_status.segmentDurationSeconds = g_status.encodedDurationSeconds;
    if (g_status.nativeSegments)
    {
        std::lock_guard lock(g_segment.mutex);
        if (!g_audioFile && !g_segment.completed.empty() &&
            g_status.encodedDurationSeconds - g_segment.firstSecond < 0.25)
        {
            // Keep a very recent switch private until enough frames arrive.
            // Otherwise the desktop could have remuxed the preceding MOV already.
            if (!final)
            {
                g_status.segmentDurationSeconds = std::max(0.0,
                    g_status.encodedDurationSeconds - g_segment.firstSecond + g_segment.completed.back().durationSeconds);
                return;
            }
            if (EmptyMuxTail(g_segment.path))
            {
                LogLine("ignoring empty muxer tail %s", g_segment.path.c_str());
                g_status.encodedDurationSeconds = g_segment.firstSecond;
                g_segment.firstSecond -= g_segment.completed.back().durationSeconds;
                g_segment.path = g_segment.completed.back().path;
                g_segment.completed.pop_back();
            }
        }
        g_status.outputPath = g_segment.path;
        g_status.segmentDurationSeconds = std::max(0.0, g_status.encodedDurationSeconds - g_segment.firstSecond);
        g_readySegments.insert(g_readySegments.end(), g_segment.completed.begin(), g_segment.completed.end());
        g_segment.completed.clear();
    }
}

SessionStatus ReplyLocked(bool takeSegments)
{
    SessionStatus reply = g_status;
    if (takeSegments) reply.completedSegments.swap(g_readySegments);
    return reply;
}

void ReleaseGraph(bool drain = true)
{
    StopPoster();
    StopStamp();
    EndHealthMonitoring(g_status);
    if (g_output)
    {
        if (signal_handler_t* handler = obs_output_get_signal_handler(g_output))
        {
            signal_handler_disconnect(handler, "stop", OutputLostSignal, nullptr);
            if (g_status.nativeSegments)
            {
                signal_handler_disconnect(handler, "file_changed", FileChanged, nullptr);
                if (!g_audioFile) obs_output_remove_packet_callback(g_output, TrackKeyframe, nullptr);
            }
        }
        if (obs_output_active(g_output))
        {
            obs_output_stop(g_output);
            if (drain)
            {
                for (int i = 0; i < 50 && obs_output_active(g_output); i++)
                {
                    Sleep(100);
                }
            }
            if (obs_output_active(g_output))
            {
                obs_output_force_stop(g_output);
            }
        }
        obs_output_release(g_output);
        g_output = nullptr;
    }
    if (g_venc)
    {
        obs_encoder_release(g_venc);
        g_venc = nullptr;
    }
    if (g_aenc)
    {
        obs_encoder_release(g_aenc);
        g_aenc = nullptr;
    }
    for (obs_encoder_t* encoder : g_trackEncoders)
    {
        obs_encoder_release(encoder);
    }
    g_trackEncoders.clear();
    obs_set_output_source(0, nullptr);
    if (g_scene)
    {
        // The program canvas keeps its own scene reference (SCENE_REF).
        // Detach it so the old inputs cannot survive into a new session.
        obs_source_remove(obs_scene_get_source(g_scene));
        obs_scene_release(g_scene);
        g_scene = nullptr;
    }
    if (g_videoSource)
    {
        obs_source_release(g_videoSource);
        g_videoSource = nullptr;
    }
    if (g_systemAudio)
    {
        obs_source_release(g_systemAudio);
        g_systemAudio = nullptr;
    }
    if (g_mic)
    {
        obs_source_release(g_mic);
        g_mic = nullptr;
    }
    g_status.microphoneAvailable = false;
    for (obs_source_t* source : g_extra)
    {
        obs_source_release(source);
    }
    g_extra.clear();
}

void StopStamp()
{
    g_stampRun = false;
    if (g_stampThread.joinable())
    {
        g_stampThread.join();
    }
    g_stamp = nullptr;
}

bool ResetVideoAudio(int canvasW, int canvasH, int outW, int outH, int fps, std::string& error)
{
    canvasW = Even(canvasW);
    canvasH = Even(canvasH);
    outW = Even(outW);
    outH = Even(outH);
    if (fps < 1)
    {
        fps = 30;
    }

    obs_video_info ovi{};
    ovi.graphics_module = "libobs-d3d11";
    ovi.fps_num = static_cast<uint32_t>(fps);
    ovi.fps_den = 1;
    ovi.base_width = static_cast<uint32_t>(canvasW);
    ovi.base_height = static_cast<uint32_t>(canvasH);
    ovi.output_width = static_cast<uint32_t>(outW);
    ovi.output_height = static_cast<uint32_t>(outH);
    ovi.output_format = VIDEO_FORMAT_NV12;
    ovi.adapter = 0;
    ovi.gpu_conversion = true;
    ovi.colorspace = VIDEO_CS_709;
    ovi.range = VIDEO_RANGE_PARTIAL;
    ovi.scale_type = OBS_SCALE_BICUBIC;

    const int vr = obs_reset_video(&ovi);
    if (vr != OBS_VIDEO_SUCCESS)
    {
        std::ostringstream oss;
        oss << "obs_reset_video 失败，代码 " << vr;
        error = oss.str();
        LogLine("%s", error.c_str());
        return false;
    }

    obs_audio_info oai{};
    oai.samples_per_sec = 48000;
    oai.speakers = SPEAKERS_STEREO;
    if (!obs_reset_audio(&oai))
    {
        error = "obs_reset_audio 失败。";
        LogLine("%s", error.c_str());
        return false;
    }

    g_canvasW = canvasW;
    g_canvasH = canvasH;
    g_fps = fps;
    g_videoReady = true;
    return true;
}

void Warn(const std::string& text)
{
    if (g_status.warning.empty())
    {
        g_status.warning = text;
    }
    else
    {
        g_status.warning += " ";
        g_status.warning += text;
    }
}

void PlaceItem(obs_source_t* source, int canvasW, int canvasH, double nx, double ny, double nw, double nh)
{
    if (!source || !g_scene)
    {
        return;
    }
    obs_sceneitem_t* item = obs_scene_add(g_scene, source);
    if (!item)
    {
        return;
    }
    struct vec2 bounds{};
    bounds.x = static_cast<float>(canvasW * nw < 32 ? 32 : canvasW * nw);
    bounds.y = static_cast<float>(canvasH * nh < 32 ? 32 : canvasH * nh);
    if (bounds.x > canvasW)
    {
        bounds.x = static_cast<float>(canvasW);
    }
    if (bounds.y > canvasH)
    {
        bounds.y = static_cast<float>(canvasH);
    }
    // Sliders are a fraction of the free space, so 1 means flush to the far edge.
    const float roomX = static_cast<float>(canvasW) - bounds.x;
    const float roomY = static_cast<float>(canvasH) - bounds.y;
    struct vec2 pos{};
    pos.x = roomX > 0 ? static_cast<float>(roomX * nx) : 0;
    pos.y = roomY > 0 ? static_cast<float>(roomY * ny) : 0;
    obs_sceneitem_set_pos(item, &pos);
    obs_sceneitem_set_bounds_type(item, OBS_BOUNDS_SCALE_INNER);
    obs_sceneitem_set_bounds_alignment(item, OBS_ALIGN_CENTER);
    obs_sceneitem_set_bounds(item, &bounds);
}

obs_source_t* MakeText(const char* name, const char* text)
{
    obs_data_t* settings = obs_data_create();
    obs_data_set_string(settings, "text", text);
    obs_data_set_int(settings, "color", 0xFFFFFFFF);
    obs_data_t* font = obs_data_create();
    obs_data_set_string(font, "face", "Segoe UI");
    obs_data_set_int(font, "size", 36);
    obs_data_set_obj(settings, "font", font);
    obs_data_release(font);
    obs_source_t* source = CreateInput("text_gdiplus", name, settings);
    if (!source)
    {
        source = CreateInput("text_gdiplus_v2", name, settings);
    }
    if (!source)
    {
        source = CreateInput("text_ft2_source", name, settings);
    }
    obs_data_release(settings);
    if (source)
    {
        g_extra.push_back(source);
    }
    return source;
}

void ApplyOpacity(obs_source_t* source, double opacity)
{
    if (!source || opacity >= 1)
    {
        return;
    }
    if (opacity < 0)
    {
        opacity = 0;
    }

    // obs_source_create returns a placeholder for unknown ids, so probe the type first.
    const bool v2 = obs_source_get_display_name("color_filter_v2") != nullptr;
    const char* id = v2 ? "color_filter_v2" : "color_filter";
    if (!obs_source_get_display_name(id))
    {
        LogLine("opacity filter unavailable");
        Warn("水印透明度不可用。");
        return;
    }

    obs_data_t* settings = obs_data_create();
    if (v2)
    {
        obs_data_set_double(settings, "opacity", opacity);
    }
    else
    {
        obs_data_set_int(settings, "opacity", static_cast<long long>(opacity * 100 + 0.5));
    }
    obs_source_t* filter = obs_source_create_private(id, "luma-opacity", settings);
    obs_data_release(settings);
    if (!filter)
    {
        Warn("水印透明度不可用。");
        return;
    }
    obs_source_filter_add(source, filter);
    obs_source_release(filter);
}

void StampLoop()
{
    while (g_stampRun)
    {
        Sleep(1000);
        if (!g_stampRun || !g_stamp)
        {
            continue;
        }
        std::time_t now = std::time(nullptr);
        std::tm local{};
        localtime_s(&local, &now);
        char text[32]{};
        std::strftime(text, sizeof(text), "%Y-%m-%d %H:%M:%S", &local);
        obs_data_t* settings = obs_data_create();
        obs_data_set_string(settings, "text", text);
        obs_source_update(g_stamp, settings);
        obs_data_release(settings);
    }
}

void AddOverlays(const StartRequest& request, int canvasW, int canvasH)
{
    if (request.camera)
    {
        const std::string deviceId = ResolveCameraDeviceId(request.cameraId, request.cameraName);
        if (deviceId.empty())
        {
            LogLine("camera not matched id='%s' name='%s'", request.cameraId.c_str(), request.cameraName.c_str());
            Warn("摄像头不可用。");
        }
        else
        {
            LogLine("camera device %s", deviceId.c_str());
            obs_data_t* settings = obs_data_create();
            obs_data_set_string(settings, "video_device_id", deviceId.c_str());
            // Preferred mode on this USB capture card is 1080p60 MJPEG, and
            // IMediaControl::Run then fails with ERROR_NO_SYSTEM_RESOURCES.
            // 720p30 fits the overlay and the device actually starts.
            obs_data_set_int(settings, "res_type", 1);
            obs_data_set_string(settings, "resolution", "1280x720");
            obs_data_set_int(settings, "frame_interval", 333333);
            obs_source_t* source = CreateInput("dshow_input", "luma-camera", settings);
            obs_data_release(settings);
            if (source)
            {
                g_extra.push_back(source);
                PlaceItem(source, canvasW, canvasH, request.cameraX, request.cameraY, request.cameraW, request.cameraH);
            }
            else
            {
                Warn("摄像头不可用。");
            }
        }
    }

    if (!request.textMark.empty())
    {
        obs_source_t* source = MakeText("luma-text", request.textMark.c_str());
        if (source)
        {
            ApplyOpacity(source, request.textOpacity);
            PlaceItem(source, canvasW, canvasH, request.markX, request.markY, request.markW, request.markH);
        }
        else
        {
            Warn("文字水印不可用。");
        }
    }

    if (!request.imagePath.empty())
    {
        obs_data_t* settings = obs_data_create();
        obs_data_set_string(settings, "file", request.imagePath.c_str());
        obs_source_t* source = CreateInput("image_source", "luma-image", settings);
        obs_data_release(settings);
        if (source)
        {
            g_extra.push_back(source);
            ApplyOpacity(source, request.imageOpacity);
            PlaceItem(source, canvasW, canvasH, request.markX, request.markY, request.markW, request.markH);
        }
        else
        {
            Warn("图片水印不可用。");
        }
    }

    if (request.timestamp)
    {
        obs_source_t* source = MakeText("luma-stamp", "--");
        if (source)
        {
            g_stamp = source;
            PlaceItem(source, canvasW, canvasH, request.markX, request.markY + 0.08, 0.28, 0.06);
            g_stampRun = true;
            g_stampThread = std::thread(StampLoop);
        }
        else
        {
            Warn("时间戳不可用。");
        }
    }
}

void FitItem(obs_sceneitem_t* item, int width, int height)
{
    if (!item)
    {
        return;
    }
    struct vec2 bounds{};
    bounds.x = static_cast<float>(width);
    bounds.y = static_cast<float>(height);
    obs_sceneitem_set_bounds_type(item, OBS_BOUNDS_SCALE_INNER);
    obs_sceneitem_set_bounds_alignment(item, OBS_ALIGN_CENTER);
    obs_sceneitem_set_bounds(item, &bounds);
}

double ActiveSecondsLocked()
{
    if (g_startTick == 0)
    {
        return 0;
    }
    const ULONGLONG now = GetTickCount64();
    double live = (now - g_startTick) / 1000.0 - g_pauseAccum;
    if (g_status.phase == 3 && g_pauseTick != 0)
    {
        live -= (now - g_pauseTick) / 1000.0;
    }
    return live < 0 ? 0 : live;
}

void RefreshDurationLocked()
{
    if (g_status.phase == 0 || g_status.phase == 4)
    {
        return;
    }
    if (g_audioFile)
    {
        g_status.encodedDurationSeconds = M4aDuration();
        RefreshSegmentLocked();
        return;
    }
    const double active = ActiveSecondsLocked();
    if (g_output)
    {
        const int frames = obs_output_get_total_frames(g_output);
        const int dropped = obs_output_get_frames_dropped(g_output);
        if (g_fps > 0 && frames > 0)
        {
            g_status.encodedDurationSeconds = static_cast<double>(frames) / static_cast<double>(g_fps);
        }
        // Frames lost to render lag or an overloaded encoder lower the rate; encoder start-up latency does not,
        // so the ratio is taken against frames OBS failed to produce rather than wall-clock time.
        const uint32_t lagged = obs_get_lagged_frames() - g_laggedAtStart;
        const uint32_t skipped = video_output_get_skipped_frames(obs_get_video()) - g_skippedAtStart;
        const long long missed = static_cast<long long>(lagged) + skipped + (dropped > 0 ? dropped : 0);
        const long long written = static_cast<long long>(frames) - (dropped > 0 ? dropped : 0);
        g_status.skippedFrames = missed;
        if (g_fps > 0 && written > 0)
        {
            g_status.effectiveFps = static_cast<double>(g_fps) * written / static_cast<double>(written + missed);
        }
        else
        {
            g_status.effectiveFps = static_cast<double>(g_fps);
        }
    }
    if (g_status.encodedDurationSeconds <= 0)
    {
        g_status.encodedDurationSeconds = active;
    }
    RefreshSegmentLocked();
}

SessionStatus Fail(const std::string& error)
{
    ReleaseGraph();
    g_status = {};
    g_status.ok = false;
    g_status.error = error;
    LogLine("session failed: %s", error.c_str());
    return g_status;
}

struct OutputStopSignal
{
    HANDLE event = nullptr;
    volatile LONG code = 0;
};

struct StopWatchdog
{
    obs_output_t* output = nullptr;
    HANDLE stopReturned = nullptr;
    bool forceRequested = false;
};

extern "C" static void OutputStopped(void* data, calldata_t* params)
{
    auto* signal = static_cast<OutputStopSignal*>(data);
    InterlockedExchange(&signal->code, static_cast<LONG>(calldata_int(params, "code")));
    if (signal->event)
    {
        SetEvent(signal->event);
    }
}

bool WaitForOutputStop(obs_output_t* output, HANDLE event, DWORD timeoutMs)
{
    const ULONGLONG started = GetTickCount64();
    while (GetTickCount64() - started < timeoutMs)
    {
        if (!obs_output_active(output))
        {
            return true;
        }
        if (event && WaitForSingleObject(event, 100) == WAIT_OBJECT_0)
        {
            return true;
        }
        if (!event)
        {
            Sleep(100);
        }
    }
    return !obs_output_active(output) || (event && WaitForSingleObject(event, 0) == WAIT_OBJECT_0);
}

DWORD WINAPI ForceStopWatchdog(LPVOID data)
{
    auto* watchdog = static_cast<StopWatchdog*>(data);
    if (WaitForSingleObject(watchdog->stopReturned, 15000) != WAIT_TIMEOUT)
    {
        return 0;
    }
    LogLine("stop watchdog: obs_output_stop blocked for 15s; requesting force stop");
    watchdog->forceRequested = true;
    obs_output_force_stop(watchdog->output);
    LogLine("stop watchdog: force stop call returned");
    return 0;
}

bool DrainOutput(obs_output_t* output, bool* forced)
{
    OutputStopSignal signal{};
    signal.event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    signal_handler_t* handler = obs_output_get_signal_handler(output);
    if (signal.event && handler)
    {
        signal_handler_connect(handler, "stop", OutputStopped, &signal);
    }
    else
    {
        LogLine("stop signal event unavailable; falling back to active polling");
    }

    StopWatchdog watchdog{output, CreateEventW(nullptr, TRUE, FALSE, nullptr)};
    const HANDLE thread = watchdog.stopReturned
        ? CreateThread(nullptr, 0, ForceStopWatchdog, &watchdog, 0, nullptr) : nullptr;
    if (!thread)
    {
        LogLine("stop watchdog: failed to create thread (%lu)", GetLastError());
    }

    const ULONGLONG started = GetTickCount64();
    LogLine("stop: calling obs_output_stop");
    obs_output_stop(output);
    LogLine("stop: obs_output_stop returned after %llu ms", static_cast<unsigned long long>(GetTickCount64() - started));
    if (thread)
    {
        // A force-stop already in progress may still use the output. Join it
        // before disconnecting callbacks or releasing any part of the graph.
        SetEvent(watchdog.stopReturned);
        WaitForSingleObject(thread, INFINITE);
        CloseHandle(thread);
        if (watchdog.forceRequested && forced)
        {
            *forced = true;
        }
    }
    if (watchdog.stopReturned) CloseHandle(watchdog.stopReturned);

    bool stopped = WaitForOutputStop(output, signal.event, 45000);
    if (!stopped)
    {
        LogLine("stop: no stop signal and output remained active for 45s; forcing stop");
        if (forced)
        {
            *forced = true;
        }
        obs_output_force_stop(output);
        const ULONGLONG forceStarted = GetTickCount64();
        stopped = WaitForOutputStop(output, signal.event, 15000);
        LogLine("stop: force-stop wait finished after %llu ms (stopped=%s)",
            static_cast<unsigned long long>(GetTickCount64() - forceStarted), stopped ? "true" : "false");
    }

    if (handler && signal.event)
    {
        signal_handler_disconnect(handler, "stop", OutputStopped, &signal);
    }
    if (signal.event)
    {
        CloseHandle(signal.event);
    }

    const char* lastError = obs_output_get_last_error(output);
    if (lastError && lastError[0])
    {
        LogLine("stop: output reported '%s'; deferring final success to file validation (forced=%s)",
            lastError, forced && *forced ? "true" : "false");
    }
    return stopped;
}

void FinishStop()
{
    StopPoster();
    obs_output_t* output = nullptr;
    {
        std::lock_guard lock(g_mutex);
        output = g_output;
    }

    bool forced = false;
    const bool stopped = output && DrainOutput(output, &forced);
    if (output)
    {
        Sleep(500);
    }

    std::lock_guard lock(g_mutex);
    if (g_audioFile)
    {
        g_status.encodedDurationSeconds = M4aDuration();
    }
    else if (g_output && g_fps > 0)
    {
        const int frames = obs_output_get_total_frames(g_output);
        if (frames > 0)
        {
            g_status.encodedDurationSeconds = static_cast<double>(frames) / static_cast<double>(g_fps);
        }
    }
    RefreshSegmentLocked(true);
    if (g_output && obs_output_active(g_output))
    {
        forced = true;
    }
    ReleaseGraph(false);
    // Do not reset libobs' video device while the previous scene is being destroyed.
    obs_wait_for_destroy_queue();
    g_startTick = 0;
    g_pauseTick = 0;
    g_status.phase = 0;
    g_status.stopForced = forced;
    g_status.outputLost = false;
    g_status.lostReason.clear();
    g_status.systemLevel = 0;
    g_status.micLevel = 0;
    if (!stopped)
    {
        g_status.ok = false;
        g_status.error = "OBS output remained active after 45s graceful stop and 15s force-stop wait";
        g_status.warning.clear();
        LogLine("stop failed: output remained active");
    }
    else
    {
        g_status.ok = true;
        g_status.error.clear();
        g_status.warning = forced ? "OBS 正常停止超时，已强制结束；成片已通过校验" : "";
        LogLine("recording stopped seconds=%.2f forced=%s path=%s",
            g_status.encodedDurationSeconds, forced ? "true" : "false", g_status.outputPath.c_str());
    }
    g_stopRunning.store(false);
}

void LogHardwareEncoders()
{
    const char* ids[] = {"obs_qsv11_v2", "h264_texture_amf", "jim_nvenc", "ffmpeg_nvenc", "obs_qsv11"};
    for (const char* id : ids)
    {
        if (EncoderRegistered(id))
        {
            LogLine("encoder %s available", id);
        }
        else
        {
            LogLine("encoder %s unavailable: %s", id, EncoderUnavailableReason(id).c_str());
        }
    }
}
} // namespace

bool ObsInit(std::string& error)
{
    std::lock_guard lock(g_mutex);
    if (g_ready)
    {
        return true;
    }

    OpenLog();
    const std::string host = HostDirUtf8();
    LogLine("host dir %s", host.c_str());

    const std::wstring hostW = Utf8ToWide(host);
    SetCurrentDirectoryW(hostW.c_str());
    SetDllDirectoryW(hostW.c_str());

    base_set_log_handler(ObsLogHandler, nullptr);

    wchar_t appdata[MAX_PATH]{};
    GetEnvironmentVariableW(L"LOCALAPPDATA", appdata, MAX_PATH);
    std::string config = WideToUtf8(appdata) + "/Luma/obs-config";
    CreateDirectoryW((std::wstring(appdata) + L"\\Luma\\obs-config").c_str(), nullptr);

    if (!obs_startup("en-US", config.c_str(), nullptr))
    {
        error = "obs_startup 失败。";
        LogLine("%s", error.c_str());
        return false;
    }

    const std::string pluginBin = host + "/obs-plugins/64bit";
    const std::string pluginData = host + "/data/obs-plugins/%module%/";
    const std::string libobsData = host + "/data/libobs/";
    LogLine("data path %s", libobsData.c_str());
    obs_add_data_path(libobsData.c_str());
    obs_add_module_path((pluginBin + "/").c_str(), pluginData.c_str());

    // win-capture reads gs_get_device_type() while it loads. Without a D3D11
    // device it marks WGC unsupported and window capture falls back to BitBlt,
    // which only keeps the cursor on GPU-composited windows.
    if (!ResetVideoAudio(1920, 1080, 1920, 1080, 30, error))
    {
        obs_shutdown();
        return false;
    }

    obs_load_all_modules();
    obs_log_loaded_modules();
    obs_post_load_modules();
    RegisterGdiDisplayCapture();
    RegisterM4aOutput();
    LogHardwareEncoders();

    g_ready = true;
    g_status.encoderName = "idle";
    LogLine("libobs ready");
    return true;
}

void ObsShutdown()
{
    ObsJoinStop();
    std::lock_guard lock(g_mutex);
    ReleaseGraph();
    if (g_ready)
    {
        obs_shutdown();
        g_ready = false;
        g_videoReady = false;
    }
    g_log.close();
}

static bool HasContainerExtension(std::string path, const std::string& extension)
{
    for (char& ch : path)
    {
        if (ch >= 'A' && ch <= 'Z')
        {
            ch = static_cast<char>(ch - 'A' + 'a');
        }
    }

    return path.size() >= extension.size()
        && path.compare(path.size() - extension.size(), extension.size(), extension) == 0;
}

bool ObsReady()
{
    std::lock_guard lock(g_mutex);
    return g_ready;
}

SessionStatus ObsPreflight(const StartRequest& request)
{
    std::lock_guard lock(g_mutex);
    SessionStatus result;
    if (!g_ready || g_output || g_status.phase != 0)
    {
        result.ok = false;
        result.error = g_ready ? "录制中无法进行预检。" : "libobs 尚未初始化。";
        return result;
    }

    const auto layout = ResolveCaptureLayout(request);
    ProbeInputs(request, layout, result);
    if (IsAudioFile(request))
    {
        ProbeEncoders(request, result);
        return result;
    }
    if (!ResetVideoAudio(layout.canvasW, layout.canvasH, layout.encW, layout.encH, request.fps, result.error))
    {
        result.ok = false;
        return result;
    }
    result.width = video_output_get_width(obs_get_video());
    result.height = video_output_get_height(obs_get_video());
    ProbeEncoders(request, result);
    return result;
}

SessionStatus ObsStart(const StartRequest& request)
{
    std::lock_guard lock(g_mutex);
    if (!g_ready)
    {
        return Fail("libobs 尚未初始化。");
    }
    if (g_status.phase == 4)
    {
        SessionStatus denied = g_status;
        denied.ok = false;
        denied.error = "录制正在结束。";
        return denied;
    }
    if (g_output && obs_output_active(g_output))
    {
        return Fail("已有录制正在进行。");
    }

    ReleaseGraph();
    g_status = {};
    g_status.ok = true;
    g_readySegments.clear();
    g_audioFile = IsAudioFile(request);
    g_pauseAccum = 0;
    g_pauseTick = 0;
    g_expectStop.store(false);
    g_outputLost.store(false);
    g_lostCode.store(0);

    if (request.outputPath.empty())
    {
        return Fail("缺少输出路径。");
    }

    // mp4_output writes a fragmented MP4 that stays playable if the host dies and
    // finalises in place on stop, so no ffmpeg remux is needed afterwards. The
    // installer ships without ffmpeg.exe.
    std::string livePath = request.outputPath;
    const bool hybridMp4 = HasContainerExtension(livePath, ".mp4");
    const auto slash = livePath.find_last_of("/\\");
    const bool mov = HasContainerExtension(livePath, ".mov");
    const bool flv = HasContainerExtension(livePath, ".flv");
    const bool nativeSegments = (hybridMp4 || g_audioFile || mov || flv || HasContainerExtension(livePath, ".mkv"))
        && slash != std::string::npos
        && (request.segmentMinutes > 0 || request.segmentMaxMegabytes > 0);
    if (mov)
    {
        livePath += ".partial.mkv";
    }
    const std::wstring outputWide = Utf8ToWide(livePath);
    if (const wchar_t* slash = wcsrchr(outputWide.c_str(), L'\\'))
    {
        std::wstring dir(outputWide.c_str(), slash);
        CreateDirectoryW(dir.c_str(), nullptr);
    }

    const auto layout = ResolveCaptureLayout(request);
    std::string error;
    if (!g_audioFile && !ResetVideoAudio(layout.canvasW, layout.canvasH, layout.encW, layout.encH, request.fps, error))
    {
        return Fail(error);
    }

    g_scene = obs_scene_create("luma");
    if (!g_scene)
    {
        return Fail("无法创建内部 scene。");
    }

    const std::string mode = request.mode.empty() ? "Display" : request.mode;
    if (mode == "AudioOnly" && !g_audioFile)
    {
        obs_data_t* color = obs_data_create();
        obs_data_set_int(color, "width", layout.canvasW);
        obs_data_set_int(color, "height", layout.canvasH);
        obs_data_set_int(color, "color", 0xFF101010);
        g_videoSource = CreateInput("color_source", "luma-color", color);
        obs_data_release(color);
    }
    else if (mode == "Game")
    {
        return Fail("游戏录制已关闭。");
    }
    else if (mode == "Window")
    {
        if (request.windowId.empty() || request.windowId == "pending")
        {
            return Fail("请先选择窗口。");
        }
        obs_data_t* settings = obs_data_create();
        obs_data_set_string(settings, "window", request.windowId.c_str());
        obs_data_set_bool(settings, "capture_cursor", request.showCursor);
        obs_data_set_int(settings, "priority", 2);
        obs_data_set_int(settings, "method", 2);
        obs_data_set_int(settings, "capture_mode", 0);
        g_videoSource = CreateInput("window_capture", "luma-video", settings);
        obs_data_release(settings);
    }
    else if (!g_audioFile)
    {
        const int method = ChooseDisplayCaptureMethod(request.captureMethod);
        obs_data_t* settings = obs_data_create();
        if (method == kCaptureGdi)
        {
            obs_data_set_string(settings, "device", layout.monitorId.c_str());
            obs_data_set_int(settings, "fps", request.fps);
            obs_data_set_bool(settings, "capture_cursor", request.showCursor);
            g_videoSource = CreateInput(kGdiDisplayCaptureId, "luma-display", settings);
        }
        else
        {
            obs_data_set_int(settings, "monitor", request.monitorIndex);
            if (!layout.monitorId.empty())
            {
                obs_data_set_string(settings, "monitor_id", layout.monitorId.c_str());
            }
            obs_data_set_bool(settings, "capture_cursor", request.showCursor);
            obs_data_set_int(settings, "method", method);
            obs_data_set_bool(settings, "force_sdr", true);
            g_videoSource = CreateInput("monitor_capture", "luma-display", settings);
        }
        obs_data_release(settings);
        if (mode == "Region" && request.cropWidth > 0 && request.cropHeight > 0)
        {
            // Crop is applied after the item exists.
        }
    }

    if (!g_audioFile && !g_videoSource)
    {
        return Fail("无法创建采集源。");
    }

    obs_sceneitem_t* item = g_videoSource ? obs_scene_add(g_scene, g_videoSource) : nullptr;
    if (item) FitItem(item, layout.canvasW, layout.canvasH);
    if (mode == "Region" && request.cropWidth > 0 && request.cropHeight > 0 && item)
    {
        obs_sceneitem_crop crop{};
        crop.left = request.cropX;
        crop.top = request.cropY;
        crop.right = (layout.monitorW - request.cropX - request.cropWidth);
        crop.bottom = (layout.monitorH - request.cropY - request.cropHeight);
        if (crop.right < 0)
        {
            crop.right = 0;
        }
        if (crop.bottom < 0)
        {
            crop.bottom = 0;
        }
        obs_sceneitem_set_crop(item, &crop);
    }

    if (request.systemAudio)
    {
        obs_data_t* settings = obs_data_create();
        obs_data_set_string(settings, "device_id", "default");
        g_systemAudio = CreateInput("wasapi_output_capture", "luma-system-audio", settings);
        obs_data_release(settings);
        if (g_systemAudio)
        {
            obs_source_set_volume(g_systemAudio, static_cast<float>(std::clamp(request.systemVolume, 0.0, 2.0)));
            obs_scene_add(g_scene, g_systemAudio);
        }
        else
        {
            g_status.warning = "系统声采集不可用。";
        }
    }

    if (request.microphone)
    {
        obs_data_t* settings = obs_data_create();
        obs_data_set_string(settings, "device_id", request.micId.empty() ? "default" : request.micId.c_str());
        g_mic = CreateInput("wasapi_input_capture", "luma-mic", settings);
        obs_data_release(settings);
        if (g_mic)
        {
            obs_source_set_muted(g_mic, request.micMuted);
            obs_source_set_volume(g_mic, static_cast<float>(std::clamp(request.micVolume, 0.0, 2.0)));
            if (request.noiseSuppression)
            {
                obs_data_t* denoise = obs_data_create();
                obs_data_set_string(denoise, "method", "rnnoise");
                obs_source_t* filter = obs_source_create_private("noise_suppress_filter_v2", "luma-denoise", denoise);
                if (!filter)
                {
                    filter = obs_source_create_private("noise_suppress_filter", "luma-denoise", denoise);
                }
                obs_data_release(denoise);
                if (filter)
                {
                    obs_source_filter_add(g_mic, filter);
                    obs_source_release(filter);
                }
                else
                {
                    Warn("麦克风降噪不可用。");
                }
            }
            obs_scene_add(g_scene, g_mic);
        }
        else if (g_status.warning.empty())
        {
            g_status.warning = "麦克风不可用。";
        }
        else
        {
            g_status.warning += " 麦克风不可用。";
        }
    }

    if (mode == "Game")
    {
        uint32_t captured = 0;
        for (int i = 0; i < 12 && captured == 0; i++)
        {
            Sleep(200);
            captured = obs_source_get_width(g_videoSource);
        }
        if (captured == 0)
        {
            return Fail("游戏采集没有画面。若游戏是独占全屏，请改成无边框窗口后再试。");
        }
    }

    if (!g_audioFile) AddOverlays(request, layout.canvasW, layout.canvasH);

    // Track 1 keeps the mix every player expects; tracks 2 and 3 carry system sound and the microphone alone for editing.
    const bool splitTracks = request.separateTracks && g_systemAudio && g_mic && mode != "AudioOnly";
    if (splitTracks)
    {
        obs_source_set_audio_mixers(g_systemAudio, 1 | 2);
        obs_source_set_audio_mixers(g_mic, 1 | 4);
        for (obs_source_t* source : g_extra)
        {
            obs_source_set_audio_mixers(source, 1);
        }
    }

    obs_source_t* sceneSource = obs_scene_get_source(g_scene);
    obs_set_output_source(0, sceneSource);

    std::string encoderId;
    bool usedHardware = false;
    std::string hardwareFailure;
    const auto encoderIds = g_audioFile ? std::vector<const char*>{""} : EncoderCandidates(request.hardware, &hardwareFailure);

    auto tryStart = [&](const char* id) -> bool {
        if (g_venc)
        {
            obs_encoder_release(g_venc);
            g_venc = nullptr;
        }
        if (g_aenc)
        {
            obs_encoder_release(g_aenc);
            g_aenc = nullptr;
        }
        for (obs_encoder_t* encoder : g_trackEncoders)
        {
            obs_encoder_release(encoder);
        }
        g_trackEncoders.clear();
        if (g_output)
        {
            obs_output_release(g_output);
            g_output = nullptr;
        }

        if (id && id[0])
        {
            g_venc = CreateVideoEncoderById(id, request);
            if (!g_venc)
            {
                error = std::string("无法创建编码器 ") + id;
                LogLine("%s", error.c_str());
                return false;
            }
            encoderId = id;
            usedHardware = strcmp(id, "obs_x264") != 0;
            obs_encoder_set_video(g_venc, obs_get_video());
        }
        else
        {
            encoderId = "ffmpeg_aac";
            usedHardware = false;
        }

        g_aenc = CreateAacEncoder(0);
        if (!g_aenc)
        {
            error = "无法创建 AAC 编码器。";
            return false;
        }
        if (splitTracks)
        {
            for (size_t track = 1; track <= 2; ++track)
            {
                obs_encoder_t* encoder = CreateAacEncoder(track);
                if (!encoder)
                {
                    error = "无法创建 AAC 编码器。";
                    return false;
                }
                g_trackEncoders.push_back(encoder);
            }
        }

        obs_data_t* mux = obs_data_create();
        obs_data_set_string(mux, "path", livePath.c_str());
        obs_data_set_string(mux, "directory", "");
        if (nativeSegments)
        {
            obs_data_set_bool(mux, "split_file", true);
            obs_data_set_int(mux, "max_time_sec", 60LL * request.segmentMinutes);
            obs_data_set_int(mux, "max_size_mb", request.segmentMaxMegabytes);
            obs_data_set_string(mux, "directory", livePath.substr(0, slash).c_str());
            obs_data_set_string(mux, "format", "Luma-%CCYY%MM%DD-%hh%mm%ss");
            obs_data_set_string(mux, "extension", hybridMp4 ? "mp4" : flv ? "flv" : mov ? "mov.partial.mkv" : "mkv");
            obs_data_set_bool(mux, "allow_overwrite", false);
        }
        const char* outputType = g_audioFile ? M4aOutputId : hybridMp4 ? "mp4_output" : "ffmpeg_muxer";
        g_output = obs_output_create(outputType, "luma-file", mux, nullptr);
        if (!g_output && hybridMp4)
            g_output = obs_output_create("ffmpeg_muxer", "luma-file", mux, nullptr);
        obs_data_release(mux);
        if (!g_output)
        {
            error = "无法创建 ffmpeg_muxer / mp4_output。";
            return false;
        }

        if (g_venc)
        {
            obs_output_set_video_encoder(g_output, g_venc);
        }
        obs_output_set_audio_encoder(g_output, g_aenc, 0);
        for (size_t track = 0; track < g_trackEncoders.size(); ++track)
        {
            obs_output_set_audio_encoder(g_output, g_trackEncoders[track], track + 1);
        }
        const char* label = id && id[0] ? id : "aac";
        if (!obs_output_start(g_output))
        {
            const char* last = obs_output_get_last_error(g_output);
            error = last && last[0] ? last : (std::string(label) + " 启动失败");
            LogLine("output start failed (%s): %s", label, error.c_str());
            return false;
        }

        for (int i = 0; i < 40 && !obs_output_active(g_output); i++)
        {
            Sleep(50);
        }
        if (!obs_output_active(g_output))
        {
            const char* last = obs_output_get_last_error(g_output);
            error = last && last[0] ? last : "输出没有进入活动状态。";
            return false;
        }
        LogLine("using encoder %s", encoderId.c_str());
        return true;
    };

    bool started = false;
    for (const char* id : encoderIds)
    {
        if (tryStart(id))
        {
            started = true;
            if (strcmp(id, "obs_x264") == 0 && request.hardware)
            {
                if (hardwareFailure.empty())
                {
                    hardwareFailure = "no hardware encoder produced an active output";
                }
                Warn("硬件编码不可用，已回退 obs_x264。");
                LogLine("encoder fallback obs_x264: %s", hardwareFailure.c_str());
            }
            break;
        }
        if (strcmp(id, "obs_x264") != 0)
        {
            const std::string failed = std::string(id) + " failed: " + error;
            hardwareFailure = hardwareFailure.empty() ? failed : failed + " " + hardwareFailure;
            LogLine("encoder %s failed: %s", id, error.c_str());
        }
    }
    if (!started)
    {
        return Fail(error.empty() ? "无法开始输出。" : error);
    }

    if (signal_handler_t* handler = obs_output_get_signal_handler(g_output))
    {
        signal_handler_connect(handler, "stop", OutputLostSignal, nullptr);
        if (nativeSegments)
        {
            g_segment.keyframe = 0;
            g_segment.firstSecond = 0;
            g_segment.completed.clear();
            g_segment.path = livePath;
            if (!g_audioFile) obs_output_add_packet_callback(g_output, TrackKeyframe, nullptr);
            signal_handler_connect(handler, "file_changed", FileChanged, nullptr);
            g_status.nativeSegments = true;
        }
    }

    if (request.mode != "AudioOnly")
    {
        StartPoster(request.posterPath);
    }

    g_startTick = GetTickCount64();
    g_laggedAtStart = obs_get_lagged_frames();
    g_skippedAtStart = video_output_get_skipped_frames(obs_get_video());
    g_status.ok = true;
    g_status.phase = 2;
    g_status.microphoneAvailable = g_mic != nullptr;
    g_status.encoderName = encoderId;
    const char* displayName = obs_encoder_get_display_name(encoderId.c_str());
    g_status.usedHardware = usedHardware && encoderId != "obs_x264";
    g_status.width = g_audioFile ? 0 : video_output_get_width(obs_get_video());
    g_status.height = g_audioFile ? 0 : video_output_get_height(obs_get_video());
    g_status.effectiveFps = g_audioFile ? 0 : request.fps;
    g_status.outputPath = livePath;
    g_status.encodedDurationSeconds = 0;
    BeginHealthMonitoring(mode != "AudioOnly", g_systemAudio, g_mic);
    LogLine("recording started encoder=%s display=%s hardware=%s path=%s",
        encoderId.c_str(),
        displayName && displayName[0] ? displayName : encoderId.c_str(),
        g_status.usedHardware ? "true" : "false",
        request.outputPath.c_str());
    return g_status;
}

SessionStatus ObsPause(bool pause)
{
    std::lock_guard lock(g_mutex);
    if (g_status.phase == 4)
    {
        SessionStatus denied = g_status;
        denied.ok = false;
        denied.error = "录制正在结束。";
        return denied;
    }
    if (!g_output || !obs_output_active(g_output))
    {
        g_status.ok = false;
        g_status.error = "当前没有正在进行的录制。";
        return g_status;
    }
    if (!g_audioFile && !obs_output_can_pause(g_output))
    {
        g_status.ok = false;
        g_status.error = "当前输出不支持暂停。";
        return g_status;
    }
    // libobs' encoded pause API requires a video clock. AAC uses its own sample clock.
    if (g_audioFile)
    {
        PauseM4a(pause);
    }
    else if (!obs_output_pause(g_output, pause))
    {
        g_status.ok = false;
        g_status.error = pause ? "暂停失败。" : "恢复失败。";
        return g_status;
    }
    if (pause)
    {
        g_pauseTick = GetTickCount64();
        g_status.phase = 3;
    }
    else
    {
        if (g_pauseTick != 0)
        {
            g_pauseAccum += (GetTickCount64() - g_pauseTick) / 1000.0;
            g_pauseTick = 0;
        }
        g_status.phase = 2;
    }
    g_status.ok = true;
    g_status.error.clear();
    RefreshDurationLocked();
    PauseHealthMonitoring(g_status, pause);
    return g_status;
}

SessionStatus ObsMute(bool muted)
{
    std::lock_guard lock(g_mutex);
    if (g_status.phase == 4)
    {
        SessionStatus denied = g_status;
        denied.ok = false;
        denied.error = "录制正在结束。";
        return denied;
    }
    if (!g_mic)
    {
        SessionStatus denied = g_status;
        denied.ok = false;
        denied.error = "当前没有麦克风轨道。";
        return denied;
    }
    obs_source_set_muted(g_mic, muted);
    UpdateAudioHealth(g_status);
    g_status.ok = true;
    g_status.error.clear();
    return g_status;
}

SessionStatus ObsStop(bool takeSegments)
{
    bool spawn = false;
    SessionStatus snapshot;
    {
        std::lock_guard lock(g_mutex);
        if (g_status.phase == 4)
        {
            g_status.ok = true;
            return ReplyLocked(takeSegments);
        }
        if (!g_output)
        {
            g_status.ok = false;
            g_status.error = "当前没有正在进行的录制。";
            g_status.phase = 0;
            return g_status;
        }

        RefreshDurationLocked();
        g_expectStop.store(true);
        g_status.phase = 4;
        PauseHealthMonitoring(g_status, true);
        g_status.ok = true;
        g_status.error.clear();
        g_status.stopForced = false;
        g_status.warning = "正在结束 OBS 输出并校验文件…";
        spawn = !g_stopRunning.exchange(true);
        snapshot = ReplyLocked(takeSegments);
    }
    if (spawn)
    {
        if (g_stopThread.joinable())
        {
            g_stopThread.join();
        }
        g_stopThread = std::thread(FinishStop);
    }
    return snapshot;
}

bool ObsWaitStop(unsigned long timeoutMs)
{
    // The worker may hold g_mutex while a driver blocks. Waiting for the
    // thread itself keeps the disconnect timeout independent of that lock.
    return !g_stopThread.joinable()
        || WaitForSingleObject(g_stopThread.native_handle(), timeoutMs) == WAIT_OBJECT_0;
}

bool ObsDrainForShutdown(unsigned long timeoutMs)
{
    if (!g_stopRunning.load() && ObsStatus().phase != 0)
    {
        ObsStop();
    }
    return ObsWaitStop(timeoutMs);
}

void ObsJoinStop()
{
    if (g_stopThread.joinable())
    {
        g_stopThread.join();
    }
}

SessionStatus ObsStatus(bool takeSegments)
{
    std::lock_guard lock(g_mutex);
    if (g_status.phase == 4)
    {
        g_status.ok = true;
        return ReplyLocked(takeSegments);
    }
    RefreshDurationLocked();
    if (g_status.phase != 0)
    {
        g_status.ok = true;
    }
    if (g_output && obs_output_active(g_output) && g_status.phase == 0)
    {
        g_status.phase = obs_output_paused(g_output) ? 3 : 2;
        g_status.ok = true;
    }
    if ((g_status.phase == 2 || g_status.phase == 3) && g_output
        && (g_outputLost.load() || !obs_output_active(g_output)) && !g_status.outputLost)
    {
        const long long code = g_lostCode.load();
        g_status.outputLost = true;
        g_status.lostReason = code == OBS_OUTPUT_NO_SPACE ? "disk" : code == OBS_OUTPUT_ENCODE_ERROR ? "encoder" : "other";
        const char* last = obs_output_get_last_error(g_output);
        LogLine("output stopped on its own (code %lld): %s", code, last && last[0] ? last : "");
    }
    if (g_status.phase == 2 || g_status.phase == 3)
    {
        UpdateRecordingHealth(g_status, g_fps);
    }
    return ReplyLocked(takeSegments);
}

SessionStatus ObsVolume(double system, double mic)
{
    std::lock_guard lock(g_mutex);
    if (g_systemAudio)
    {
        obs_source_set_volume(g_systemAudio, static_cast<float>(std::clamp(system, 0.0, 2.0)));
    }
    if (g_mic)
    {
        obs_source_set_volume(g_mic, static_cast<float>(std::clamp(mic, 0.0, 2.0)));
    }
    UpdateAudioHealth(g_status);
    g_status.ok = true;
    return g_status;
}
