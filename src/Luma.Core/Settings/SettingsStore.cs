using System.Text.Json;
using Luma.Core.Localization;
using Luma.Core.Session;

namespace Luma.Core.Settings;

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;
    private readonly object _gate = new();

    public SettingsStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Luma",
            "settings.json");
    }

    public string FilePath => _filePath;

    // Preset names stay local and survive both a LAN reset and a desktop settings reset.
    private string PresetPath => Path.ChangeExtension(_filePath, "presets.json");

    public IReadOnlyList<RecordingPreset> LoadPresets()
    {
        lock (_gate)
        {
            if (!File.Exists(PresetPath)) return [];
            var presets = JsonSerializer.Deserialize<RecordingPreset[]>(File.ReadAllText(PresetPath), JsonOptions) ?? [];
            return presets.Where(p => !string.IsNullOrWhiteSpace(p?.Name) && p.Name.Length <= RecordingPreset.MaxNameLength)
                .Select(p => p with { Name = p.Name.Trim() })
                .DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public void SavePresets(IReadOnlyList<RecordingPreset> presets)
    {
        lock (_gate)
        {
            WriteAtomic(PresetPath, JsonSerializer.Serialize(presets, JsonOptions));
        }
    }

    public AppSettings Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_filePath))
            {
                return new AppSettings();
            }

            AppSettings loaded;
            try
            {
                var json = File.ReadAllText(_filePath);
                loaded = string.IsNullOrWhiteSpace(json)
                    ? throw new JsonException("设置文件为空。")
                    : JsonSerializer.Deserialize<AppSettings>(json, JsonOptions)
                      ?? throw new JsonException("设置文件没有有效内容。");
            }
            catch (JsonException)
            {
                return RecoverDefaults();
            }

            loaded.Lan ??= new LanSettings();
            if (!LanPort.IsValid(loaded.Lan.Port))
            {
                loaded.Lan.Port = LanPort.Default;
            }

            loaded.Lan.AccessKey ??= "";
            loaded.UiLanguage = UiLanguages.Normalize(loaded.UiLanguage);
            loaded.SaveFolder = AppSettings.ResolveSaveFolder(loaded.SaveFolder);
            loaded.Quality ??= QualitySettings.FromLevel(QualityLevel.Hd, 30);
            loaded.RecordingFormat = RecordingContainers.Normalize(loaded.RecordingFormat);
            loaded.DisplayCapture = DisplayCaptureMethods.Normalize(loaded.DisplayCapture);
            loaded.Audio ??= new AudioSettings();
            loaded.ScreenAids ??= new ScreenAidSettings();
            loaded.Overlay ??= new OverlaySettings();
            loaded.Hotkeys ??= new HotkeySettings();
            loaded.Hotkeys.Screenshot = Capture.StillShot.NormalizeHotkey(loaded.Hotkeys.Screenshot);
            loaded.Automation ??= new AutomationSettings();
            loaded.Automation.StartAtLogon = false;
            loaded.Automation.Schedules = [];
            loaded.LastMode = CaptureMode.Display;
            loaded.MonitorIndex = 0;
            loaded.Audio.AudioOnly = false;

            return loaded;
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            SaveCore(settings);
        }
    }

    public AppSettings Reset()
    {
        var settings = new AppSettings();
        Save(settings);
        return settings;
    }

    private AppSettings RecoverDefaults()
    {
        var backup = $"{_filePath}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        try
        {
            File.Copy(_filePath, backup, overwrite: false);
        }
        catch
        {
            // Recreating a usable settings file takes priority over preserving the damaged copy.
        }

        var settings = new AppSettings();
        SaveCore(settings);
        return settings;
    }

    private void SaveCore(AppSettings settings)
    {
        // Saving preferences must still work if the selected recording drive is offline.
        WriteAtomic(_filePath, JsonSerializer.Serialize(settings, JsonOptions));
    }

    private static void WriteAtomic(string path, string json)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, json);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); } catch { /* best-effort temporary-file cleanup */ }
            }
        }
    }
}
