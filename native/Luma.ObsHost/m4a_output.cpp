#include "m4a_output.h"
#include "win_strings.h"

#include <obs.h>
#include <util/platform.h>

#include <atomic>
#include <mutex>

namespace
{
// libobs' bundled AV outputs require a video encoder, including ffmpeg_muxer.
// This audio-only output writes AAC-LC packets directly to fragmented ISO BMFF.
// Each complete fragment is playable even if the final duration update fails.
constexpr uint32_t rate = 48000;
constexpr uint32_t samplesPerPacket = 1024;
std::atomic<uint64_t> samplesWritten{0};
std::atomic<bool> paused{false};

struct Boxes
{
    std::vector<uint8_t> bytes;
    std::vector<size_t> durationOffsets;
    void U16(uint16_t n) { bytes.push_back(n >> 8); bytes.push_back(n & 255); }
    void U32(uint32_t n) { U16(n >> 16); U16(n & 65535); }
    void U64(uint64_t n) { U32(static_cast<uint32_t>(n >> 32)); U32(static_cast<uint32_t>(n)); }
    void Duration() { durationOffsets.push_back(bytes.size()); U64(0); }
    void Tag(const char* text) { bytes.insert(bytes.end(), text, text + 4); }
    void Zero(size_t n) { bytes.resize(bytes.size() + n); }
    void Patch(size_t offset, uint32_t n)
    {
        for (int i = 0; i < 4; ++i) bytes[offset + i] = static_cast<uint8_t>(n >> (24 - i * 8));
    }
    template<typename F> void Box(const char* tag, F write)
    {
        const size_t start = bytes.size();
        U32(0);
        Tag(tag);
        write();
        Patch(start, static_cast<uint32_t>(bytes.size() - start));
    }
    void Identity()
    {
        U32(0x10000); Zero(12); U32(0x10000); Zero(12); U32(0x40000000);
    }
};

void WriteDescription(Boxes& b, const uint8_t* config, uint8_t size)
{
    b.U32(0); b.U32(1);
    b.Box("mp4a", [&] {
        b.Zero(6); b.U16(1); b.Zero(8);
        b.U16(2); b.U16(16); b.Zero(4); b.U32(rate << 16);
        b.Box("esds", [&] {
            b.U32(0);
            // ES_Descriptor, DecoderConfigDescriptor and AudioSpecificConfig.
            b.bytes.insert(b.bytes.end(), {3, uint8_t(23 + size), 0, 1, 0,
                4, uint8_t(15 + size), 0x40, 0x15, 0, 0, 0});
            b.U32(160000); b.U32(160000);
            b.bytes.insert(b.bytes.end(), {5, size});
            b.bytes.insert(b.bytes.end(), config, config + size);
            b.bytes.insert(b.bytes.end(), {6, 1, 2});
        });
    });
}

Boxes Header(const uint8_t* config, uint8_t size)
{
    Boxes b;
    b.Box("ftyp", [&] {
        b.Tag("M4A "); b.U32(0x200); b.Tag("isom"); b.Tag("iso6"); b.Tag("mp42");
    });
    b.Box("moov", [&] {
        b.Box("mvhd", [&] {
            b.U32(0x01000000); b.Zero(16); b.U32(rate); b.Duration(); b.U32(0x10000); b.U16(0x100);
            b.Zero(10); b.Identity(); b.Zero(24); b.U32(2);
        });
        b.Box("trak", [&] {
            b.Box("tkhd", [&] {
                b.U32(0x01000003); b.Zero(16); b.U32(1); b.U32(0); b.Duration(); b.Zero(12); b.U16(0x100);
                b.U16(0); b.Identity(); b.Zero(8);
            });
            b.Box("mdia", [&] {
                b.Box("mdhd", [&] { b.U32(0x01000000); b.Zero(16); b.U32(rate); b.Duration(); b.U16(0x55c4); b.U16(0); });
                b.Box("hdlr", [&] { b.Zero(8); b.Tag("soun"); b.Zero(13); });
                b.Box("minf", [&] {
                    b.Box("smhd", [&] { b.Zero(8); });
                    b.Box("dinf", [&] {
                        b.Box("dref", [&] {
                            b.U32(0); b.U32(1); b.Box("url ", [&] { b.U32(1); });
                        });
                    });
                    b.Box("stbl", [&] {
                        b.Box("stsd", [&] { WriteDescription(b, config, size); });
                        b.Box("stts", [&] { b.Zero(8); });
                        b.Box("stsc", [&] { b.Zero(8); });
                        b.Box("stsz", [&] { b.Zero(12); });
                        b.Box("stco", [&] { b.Zero(8); });
                    });
                });
            });
        });
        b.Box("mvex", [&] {
            b.Box("trex", [&] {
                b.U32(0); b.U32(1); b.U32(1); b.U32(samplesPerPacket); b.Zero(8);
            });
        });
    });
    return b;
}

struct Writer
{
    obs_output_t* output = nullptr;
    std::string path;
    uint64_t maxSamples = 0;
    uint64_t maxBytes = 0;
    std::mutex mutex;
    HANDLE file = INVALID_HANDLE_VALUE;
    Boxes header;
    std::vector<uint8_t> data;
    std::vector<uint32_t> sizes;
    uint64_t bytes = 0;
    uint64_t samples = 0;
    uint32_t sequence = 0;

    ~Writer() { Close(); }

    bool Write(const std::vector<uint8_t>& buffer)
    {
        DWORD written = 0;
        if (!WriteFile(file, buffer.data(), static_cast<DWORD>(buffer.size()), &written, nullptr)
            || written != buffer.size()) return false;
        bytes += written;
        return true;
    }

    bool Flush()
    {
        if (sizes.empty()) return true;
        Boxes b;
        size_t offset = 0;
        b.Box("moof", [&] {
            b.Box("mfhd", [&] { b.U32(0); b.U32(++sequence); });
            b.Box("traf", [&] {
                b.Box("tfhd", [&] { b.U32(0x020000); b.U32(1); });
                b.Box("tfdt", [&] { b.U32(0x01000000); b.U64(samples - sizes.size() * samplesPerPacket); });
                b.Box("trun", [&] {
                    b.U32(0x201); b.U32(static_cast<uint32_t>(sizes.size()));
                    offset = b.bytes.size(); b.U32(0);
                    for (auto size : sizes) b.U32(size);
                });
            });
        });
        b.Patch(offset, static_cast<uint32_t>(b.bytes.size() + 8));
        b.U32(static_cast<uint32_t>(data.size() + 8)); b.Tag("mdat");
        const bool ok = Write(b.bytes) && Write(data);
        sizes.clear();
        data.clear();
        return ok;
    }

    bool Close()
    {
        if (file == INVALID_HANDLE_VALUE) return true;
        bool ok = Flush();
        // Windows' media property reader needs explicit movie and track durations.
        // Version 1 keeps the sample count valid for sessions longer than 24 hours.
        Boxes duration;
        duration.U64(samples);
        for (size_t offset : header.durationOffsets)
        {
            LARGE_INTEGER position{};
            position.QuadPart = offset;
            if (!ok || !SetFilePointerEx(file, position, nullptr, FILE_BEGIN) || !Write(duration.bytes))
            {
                ok = false;
                break;
            }
        }
        CloseHandle(file);
        file = INVALID_HANDLE_VALUE;
        return ok;
    }

    bool Open(const std::string& name)
    {
        file = CreateFileW(Utf8ToWide(name).c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr,
            CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (file == INVALID_HANDLE_VALUE) return false;
        path = name;
        sequence = 0;
        samples = bytes = 0;
        return Write(header.bytes);
    }

    bool Split()
    {
        if (!Close()) return false;
        char* stamp = os_generate_formatted_filename("", false, "Luma-%CCYY%MM%DD-%hh%mm%ss");
        if (!stamp) return false;
        const auto base = path.substr(0, path.find_last_of("/\\") + 1) + stamp;
        bfree(stamp);
        for (int i = 0; i < 10000; ++i)
        {
            const std::string name = base + (i ? "-" + std::to_string(i) : "") + ".m4a";
            if (Open(name))
            {
                calldata_t params{};
                calldata_set_string(&params, "next_file", path.c_str());
                calldata_set_int(&params, "audio_samples", samplesWritten.load());
                signal_handler_signal(obs_output_get_signal_handler(output), "file_changed", &params);
                calldata_free(&params);
                return true;
            }
            if (GetLastError() != ERROR_FILE_EXISTS) break;
        }
        return false;
    }

    bool Start()
    {
        if (!obs_output_can_begin_data_capture(output, 0) || !obs_output_initialize_encoders(output, 0)) return false;
        obs_encoder_t* audio = obs_output_get_audio_encoder(output, 0);
        uint8_t* config = nullptr;
        size_t size = 0;
        if (!obs_encoder_get_extra_data(audio, &config, &size) || !config || size < 2 || size > 100
            || obs_encoder_get_sample_rate(audio) != rate || obs_encoder_get_frame_size(audio) != samplesPerPacket)
        {
            obs_output_set_last_error(output, "AAC 编码配置不可用。");
            return false;
        }
        header = Header(config, static_cast<uint8_t>(size));
        if (!Open(path))
        {
            obs_output_set_last_error(output, "无法新建 M4A 文件。");
            return false;
        }
        paused = false;
        samplesWritten = 0;
        return obs_output_begin_data_capture(output, 0);
    }

    void Packet(encoder_packet* packet)
    {
        std::unique_lock lock(mutex);
        if (file == INVALID_HANDLE_VALUE || paused.load()) return;
        // Roll only on receipt of the first packet for the new file.
        const bool due = (maxSamples && samples >= maxSamples) || (maxBytes && bytes + data.size() >= maxBytes);
        if (packet && (!due || Split()))
        {
            data.insert(data.end(), packet->data, packet->data + packet->size);
            sizes.push_back(static_cast<uint32_t>(packet->size));
            samples += samplesPerPacket;
            samplesWritten += samplesPerPacket;
            if (sizes.size() < 47 || Flush()) return;
        }
        const DWORD error = GetLastError();
        Close();
        lock.unlock();
        obs_output_signal_stop(output, !packet ? OBS_OUTPUT_ENCODE_ERROR :
            error == ERROR_DISK_FULL ? OBS_OUTPUT_NO_SPACE : OBS_OUTPUT_ERROR);
    }

    void Stop()
    {
        std::unique_lock lock(mutex);
        const bool ok = Close();
        lock.unlock();
        if (ok) obs_output_end_data_capture(output);
        else obs_output_signal_stop(output, OBS_OUTPUT_ERROR);
    }
};
} // namespace

bool IsAudioFile(const StartRequest& request)
{
    const auto& name = request.outputPath.empty() ? request.extension : request.outputPath;
    return request.mode == "AudioOnly" && name.size() >= 4 && _stricmp(name.c_str() + name.size() - 4, ".m4a") == 0;
}

void RegisterM4aOutput()
{
    obs_output_info info{};
    info.id = M4aOutputId;
    info.flags = OBS_OUTPUT_AUDIO | OBS_OUTPUT_ENCODED;
    info.encoded_audio_codecs = "aac";
    info.get_name = [](void*) { return "Luma AAC"; };
    info.create = [](obs_data_t* settings, obs_output_t* output) -> void* {
        auto* writer = new Writer;
        writer->output = output;
        writer->path = obs_data_get_string(settings, "path");
        writer->maxSamples = obs_data_get_int(settings, "max_time_sec") * rate;
        writer->maxBytes = obs_data_get_int(settings, "max_size_mb") * 1024ULL * 1024;
        signal_handler_add(obs_output_get_signal_handler(output), "void file_changed(string next_file, int audio_samples)");
        return writer;
    };
    info.destroy = [](void* data) { delete static_cast<Writer*>(data); };
    info.start = [](void* data) { return static_cast<Writer*>(data)->Start(); };
    info.stop = [](void* data, uint64_t) { static_cast<Writer*>(data)->Stop(); };
    info.encoded_packet = [](void* data, encoder_packet* packet) { static_cast<Writer*>(data)->Packet(packet); };
    obs_register_output(&info);
}

void PauseM4a(bool pause) { paused = pause; }
double M4aDuration() { return static_cast<double>(samplesWritten.load()) / rate; }
