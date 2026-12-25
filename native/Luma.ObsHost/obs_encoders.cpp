#include "obs_encoders.h"
#include "m4a_output.h"

#include <windows.h>
#include <cstring>
#include <memory>

static void ApplyCommonEncoderSettings(obs_data_t* settings, const StartRequest& request, bool software)
{
    // Quality mode spends bits where the picture changes, so a still desktop stays small and motion stays sharp.
    // x264 calls it CRF; NVENC, AMF and QSV call it CQP with a "cqp" value.
    if (request.quality > 0)
    {
        obs_data_set_string(settings, "rate_control", software ? "CRF" : "CQP");
        obs_data_set_int(settings, software ? "crf" : "cqp", request.quality);
    }
    else
    {
        obs_data_set_string(settings, "rate_control", "CBR");
    }
    obs_data_set_int(settings, "bitrate", request.bitrateKbps);
    obs_data_set_int(settings, "max_bitrate", request.bitrateKbps);
    obs_data_set_int(settings, "keyint_sec", 2);
    obs_data_set_string(settings, "preset", software ? "veryfast" : "p5");
    obs_data_set_string(settings, "profile", "high");
    obs_data_set_string(settings, "tune", software ? "" : "hq");
    obs_data_set_bool(settings, "psycho_aq", false);
}

obs_encoder_t* CreateVideoEncoderById(const char* id, const StartRequest& request)
{
    obs_data_t* settings = obs_data_create();
    ApplyCommonEncoderSettings(settings, request, strcmp(id, "obs_x264") == 0);
    obs_encoder_t* enc = obs_video_encoder_create(id, "luma-video", settings, nullptr);
    obs_data_release(settings);
    return enc;
}

bool EncoderRegistered(const char* wanted)
{
    const char* id = nullptr;
    for (size_t index = 0; obs_enum_encoder_types(index, &id); ++index)
    {
        if (!id || strcmp(id, wanted) != 0)
        {
            continue;
        }
        const uint32_t caps = obs_get_encoder_caps(id);
        const char* codec = obs_get_encoder_codec(id);
        return obs_get_encoder_type(id) == OBS_ENCODER_VIDEO
            && codec
            && strcmp(codec, "h264") == 0
            && (caps & (OBS_ENCODER_CAP_DEPRECATED | OBS_ENCODER_CAP_INTERNAL)) == 0;
    }
    return false;
}

std::string EncoderUnavailableReason(const char* wanted)
{
    if (strcmp(wanted, "obs_qsv11") == 0)
    {
        return "OBS encoder id obs_qsv11 is deprecated; use obs_qsv11_v2";
    }
    if (strncmp(wanted, "obs_qsv11", 9) == 0)
    {
        return "Intel QSV H.264 was not registered; verify an enabled Intel GPU and its media driver";
    }
    if (strcmp(wanted, "jim_nvenc") == 0 || strcmp(wanted, "ffmpeg_nvenc") == 0)
    {
        HMODULE nvenc = LoadLibraryA("nvEncodeAPI64.dll");
        if (!nvenc)
        {
            return "NVIDIA NVENC driver API nvEncodeAPI64.dll is unavailable";
        }
        FreeLibrary(nvenc);
        return "NVIDIA driver API loaded but OBS registered no compatible H.264 NVENC encoder";
    }
    if (strcmp(wanted, "h264_texture_amf") == 0)
    {
        HMODULE amf = LoadLibraryA("amfrt64.dll");
        if (!amf)
        {
            return "AMD AMF driver runtime amfrt64.dll is unavailable";
        }
        FreeLibrary(amf);
        return "AMD AMF runtime loaded but OBS registered no compatible H.264 AMF encoder";
    }
    return std::string("OBS encoder ") + wanted + " was not registered for H.264 on this system";
}

std::vector<const char*> EncoderCandidates(bool hardware, std::string* hardwareFailure)
{
    std::vector<const char*> encoderIds;
    if (hardware)
    {
        const char* hardwareIds[] = {"h264_texture_amf", "jim_nvenc", "ffmpeg_nvenc", "obs_qsv11_v2"};
        for (const char* id : hardwareIds)
        {
            if (EncoderRegistered(id))
            {
                encoderIds.push_back(id);
            }
            else if (hardwareFailure)
            {
                if (!hardwareFailure->empty())
                {
                    *hardwareFailure += " ";
                }
                *hardwareFailure += std::string(id) + ": " + EncoderUnavailableReason(id);
            }
        }
    }
    encoderIds.push_back("obs_x264");
    return encoderIds;
}

obs_encoder_t* CreateAacEncoder(size_t track)
{
    static const char* names[] = {"luma-audio", "luma-audio-system", "luma-audio-mic"};
    obs_data_t* settings = obs_data_create();
    obs_data_set_int(settings, "bitrate", 160);
    obs_encoder_t* encoder = obs_audio_encoder_create("ffmpeg_aac", names[track], settings, track, nullptr);
    obs_data_release(settings);
    if (encoder)
    {
        obs_encoder_set_audio(encoder, obs_get_audio());
    }
    return encoder;
}

static bool TryInitialize(const StartRequest& request, const char* id)
{
    // Registration alone does not guarantee driver support at this resolution.
    // The temporary output owns the encoder references. Never start it or attach any sources.
    const char* mux = !id ? M4aOutputId : obs_get_output_flags("mp4_output") ? "mp4_output" : "ffmpeg_muxer";
    std::unique_ptr<obs_output_t, decltype(&obs_output_release)> output(
        obs_output_create(mux, "luma-preflight", nullptr, nullptr), obs_output_release);
    if (!output)
    {
        return false;
    }

    if (id)
    {
        obs_encoder_t* video = CreateVideoEncoderById(id, request);
        if (!video) return false;
        obs_encoder_set_video(video, obs_get_video());
        obs_output_set_video_encoder(output.get(), video);
        obs_encoder_release(video);
    }

    const bool split = request.separateTracks && request.systemAudio && request.microphone && request.mode != "AudioOnly";
    for (size_t track = 0; track < (split ? 3u : 1u); ++track)
    {
        obs_encoder_t* audio = CreateAacEncoder(track);
        if (!audio)
        {
            return false;
        }
        obs_output_set_audio_encoder(output.get(), audio, track);
        obs_encoder_release(audio);
    }
    return obs_output_initialize_encoders(output.get(), 0);
}

void ProbeEncoders(const StartRequest& request, SessionStatus& result)
{
    if (IsAudioFile(request))
    {
        if (TryInitialize(request, nullptr)) result.encoderName = "ffmpeg_aac";
        return;
    }
    for (const char* id : EncoderCandidates(request.hardware))
    {
        if (EncoderRegistered(id) && TryInitialize(request, id))
        {
            result.encoderName = id;
            result.usedHardware = result.encoderName != "obs_x264";
            break;
        }
    }
}
