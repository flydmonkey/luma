#include "recording_health.h"
#include "health_rules.h"

#include <obs-audio-controls.h>
#include <windows.h>

#include <atomic>

namespace
{
struct Meter
{
    obs_volmeter_t* meter = nullptr;
    obs_source_t* source = nullptr;
    std::atomic<float> peak{-100.0f};
    std::atomic<uint64_t> lastSignal{0};

    static void Updated(void* data, const float*, const float* peaks, const float*)
    {
        auto& self = *static_cast<Meter*>(data);
        float loudest = -100.0f;
        for (int channel = 0; channel < MAX_AUDIO_CHANNELS; ++channel)
        {
            loudest = std::max(loudest, peaks[channel]);
        }
        self.peak = loudest;
        // Remember short signals even when they fall between two status polls.
        if (loudest > -60.0f)
        {
            self.lastSignal = GetTickCount64();
        }
    }

    void Attach(obs_source_t* input)
    {
        if (input)
        {
            meter = obs_volmeter_create(OBS_FADER_LOG);
            if (meter && obs_volmeter_attach_source(meter, input))
            {
                source = input;
                obs_volmeter_add_callback(meter, Updated, this);
            }
        }
    }

    void Detach()
    {
        if (meter)
        {
            obs_volmeter_remove_callback(meter, Updated, this);
            obs_volmeter_destroy(meter);
            meter = nullptr;
        }
        source = nullptr;
        peak = -100.0f;
        lastSignal = 0;
    }

    bool Enabled() const
    {
        return source && !obs_source_muted(source) && obs_source_get_volume(source) > 0;
    }

    double Level() const
    {
        return Enabled() ? std::clamp((peak.load() + 60.0) / 60.0, 0.0, 1.0) : 0;
    }
};

// All graphics state belongs to the render callback while registered. Only the
// timestamp of a confirmed black frame is read concurrently by the pipe thread.
struct VideoProbe
{
    gs_texrender_t* target = nullptr;
    gs_stagesurf_t* stage = nullptr;
    bool registered = false;
    bool pending = false;
    uint64_t sampleAt = 0;
    health::BlackFrames frames;
    std::atomic<uint64_t> confirmedAt{0};

    static void Rendered(void* data)
    {
        static_cast<VideoProbe*>(data)->Sample(GetTickCount64());
    }

    void Sample(uint64_t now)
    {
        // Delay mapping so the GPU can complete the copy without stalling the render thread.
        if (pending && now - sampleAt >= 100)
        {
            pending = false;
            uint8_t* data = nullptr;
            uint32_t pitch = 0;
            if (gs_stagesurface_map(stage, &data, &pitch))
            {
                const bool black = health::IsBlack(data, pitch);
                gs_stagesurface_unmap(stage);
                confirmedAt = frames.Observe(now, black) ? now : 0;
            }
        }
        if (now - sampleAt < 1000)
        {
            return;
        }
        sampleAt = now;
        gs_texture_t* texture = obs_get_main_texture();
        gs_texrender_reset(target);
        if (texture && gs_texrender_begin(target, health::sampleWidth, health::sampleHeight))
        {
            gs_ortho(0, static_cast<float>(gs_texture_get_width(texture)), 0,
                static_cast<float>(gs_texture_get_height(texture)), -100, 100);
            obs_render_main_texture_src_color_only();
            gs_texrender_end(target);
            gs_stage_texture(stage, gs_texrender_get_texture(target));
            pending = true;
        }
    }

    void Pause(bool pause)
    {
        if (registered)
        {
            obs_remove_main_rendered_callback(Rendered, this);
            registered = false;
        }
        pending = false;
        sampleAt = 0;
        frames = {};
        confirmedAt = 0;
        if (!pause && stage && target)
        {
            obs_add_main_rendered_callback(Rendered, this);
            registered = true;
        }
    }
};

Meter systemMeter, micMeter;
VideoProbe videoProbe;
health::Silence silence;
health::FrameDrops drops;
bool monitorVideo = false;
} // namespace

void BeginHealthMonitoring(bool video, obs_source_t* system, obs_source_t* mic)
{
    systemMeter.Attach(system);
    micMeter.Attach(mic);
    monitorVideo = video;
    if (monitorVideo)
    {
        // A raw video callback forces a full-frame download on every GPU-encoded
        // frame. Downscale on the GPU and read only 9 KiB once per second instead.
        obs_enter_graphics();
        videoProbe.target = gs_texrender_create(GS_RGBA, GS_ZS_NONE);
        videoProbe.stage = gs_stagesurface_create(health::sampleWidth, health::sampleHeight, GS_RGBA);
        obs_leave_graphics();
        videoProbe.Pause(false);
    }
}

void PauseHealthMonitoring(SessionStatus& status, bool pause)
{
    videoProbe.Pause(pause);
    drops = {};
    silence = {};
    status.blackScreen = false;
    status.sustainedFrameDrops = false;
    status.audioSilent = false;
}

void EndHealthMonitoring(SessionStatus& status)
{
    PauseHealthMonitoring(status, true);
    if (monitorVideo)
    {
        obs_enter_graphics();
        gs_stagesurface_destroy(videoProbe.stage);
        gs_texrender_destroy(videoProbe.target);
        videoProbe.stage = nullptr;
        videoProbe.target = nullptr;
        obs_leave_graphics();
        monitorVideo = false;
    }
    systemMeter.Detach();
    micMeter.Detach();
}

void UpdateAudioHealth(SessionStatus& status)
{
    status.systemLevel = systemMeter.Level();
    status.micLevel = micMeter.Level();
    const bool system = systemMeter.Enabled();
    const bool mic = micMeter.Enabled();
    const unsigned mask = (system ? 1u : 0u) | (mic ? 2u : 0u);
    const auto last = std::max(system ? systemMeter.lastSignal.load() : 0, mic ? micMeter.lastSignal.load() : 0);
    status.audioSilent = status.phase == 2 && !status.outputLost && silence.Observe(GetTickCount64(), mask, last);
}

void UpdateRecordingHealth(SessionStatus& status, int fps)
{
    UpdateAudioHealth(status);
    const bool active = monitorVideo && status.phase == 2 && !status.outputLost;
    const auto confirmed = videoProbe.confirmedAt.load();
    const auto now = GetTickCount64();
    status.blackScreen = active && confirmed && now - confirmed <= 2500;
    status.sustainedFrameDrops = active && drops.Observe(now, status.skippedFrames, fps);
}
