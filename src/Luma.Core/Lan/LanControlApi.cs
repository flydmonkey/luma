using System.Collections.Specialized;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Luma.Core.Library;
using Luma.Core.Localization;
using Luma.Core.Session;
using Luma.Core.Settings;

namespace Luma.Core.Lan;

public sealed class MediaFileBusyException() : InvalidOperationException("文件正在录制或处理，请稍后再试。");

public static class LanControlApi
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "theme", "saveFolder", "showRecordingBar", "silentMode", "closeToTray", "launchToTray",
        "hideTrayIcon", "monitorIndex", "lastMode", "quality", "audio", "overlay", "screenAids", "hotkeys",
        "automation", "uiLanguage", "recordingFormat", "displayCapture"
    };

    public static string Ok(object? data) => JsonSerializer.Serialize(new { ok = true, data, error = (string?)null }, Json);

    public static string Fail(string error) => JsonSerializer.Serialize(new { ok = false, data = (object?)null, error }, Json);

    public static object LibraryList(string folder, Func<string, bool>? exclude = null)
    {
        return MediaIndex(folder, refresh: true).Where(item => exclude?.Invoke(item.Path) != true).Select(LibraryDto).ToArray();
    }

    internal static object LibraryList(string folder, NameValueCollection query, Func<string, bool>? exclude)
    {
        if (query["page"] is null && query["pageSize"] is null && query["search"] is null
            && query["since"] is null && query["sort"] is null)
            return LibraryList(folder, exclude);

        var page = PositiveInt(query["page"], 1);
        var size = PositiveInt(query["pageSize"], 40);
        if (size > 100) throw new ArgumentException("pageSize must be between 1 and 100.");
        var sort = query["sort"]?.ToLowerInvariant() switch
        {
            null or "newest" => LibrarySort.Newest,
            "name" => LibrarySort.Name,
            "largest" => LibrarySort.Largest,
            _ => throw new ArgumentException("sort must be newest, name or largest.")
        };
        DateOnly? since = null;
        if (query["since"] is { Length: > 0 } date)
        {
            if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
                throw new ArgumentException("since must be a date in yyyy-MM-dd format.");
            since = day;
        }
        var catalog = MediaIndex(folder, refresh: query["refresh"] == "true");
        if (exclude is not null) catalog = catalog.Where(item => !exclude(item.Path)).ToArray();
        var filtered = LibraryQuery.Apply(catalog, query["search"] ?? "", since, sort);
        page = Math.Min(page, Math.Max(0, filtered.Count - 1) / size + 1);
        var items = filtered.Skip((page - 1) * size).Take(size).Select(LibraryDto).ToArray();
        return new { items, page, pageSize = size, total = filtered.Count };

        static int PositiveInt(string? text, int fallback) => text is null ? fallback
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
                ? value : throw new ArgumentException("Expected a positive integer.");
    }

    public static LibraryItem? Find(string folder, string id) => Match(MediaIndex(folder, refresh: true), id);

    private static readonly object MediaGate = new();
    private static (string Folder, DateTime At, IReadOnlyList<LibraryItem> Items)? _mediaItems;
    private static readonly TimeSpan MediaLookupLifetime = TimeSpan.FromSeconds(5);

    // Keep pages, poster lookups and player range requests on the same short-lived catalog.
    private static IReadOnlyList<LibraryItem> MediaIndex(string folder, bool refresh)
    {
        lock (MediaGate)
        {
            if (!refresh && _mediaItems is { } cached
                && string.Equals(cached.Folder, folder, StringComparison.OrdinalIgnoreCase)
                && DateTime.UtcNow - cached.At < MediaLookupLifetime)
                return cached.Items;
            var items = new LibraryCatalog().List(folder);
            _mediaItems = (folder, DateTime.UtcNow, items);
            return items;
        }
    }

    public static LibraryItem? FindMedia(string folder, string id)
    {
        var hit = Match(MediaIndex(folder, refresh: false), id);
        if (hit is not null && new FileInfo(hit.Path) is { Exists: true } file
            && hit.Stamp == LibraryFileStamp.From(file)) return hit;
        return Find(folder, id);
    }

    private static LibraryItem? Match(IReadOnlyList<LibraryItem> items, string id) =>
        items.FirstOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? items.FirstOrDefault(item => string.Equals(Path.GetFileName(item.Path), id, StringComparison.OrdinalIgnoreCase))
        ?? items.FirstOrDefault(item => string.Equals(item.Name, id, StringComparison.OrdinalIgnoreCase));

    internal static object LibraryDto(LibraryItem item) => new
    {
        id = item.Id,
        name = item.Name,
        length = item.SizeBytes,
        duration = item.Missing ? "" : item.Duration.ToString(),
        date = item.Missing ? (DateTimeOffset?)null : item.Created,
        isAudio = item.IsAudio,
        missing = item.Missing
    };

    public static object Rename(string folder, string id, string name, Func<string, bool>? isBusy = null)
    {
        var item = Find(folder, id) ?? throw new InvalidOperationException("未找到这个文件。");
        if (item.Missing || !File.Exists(item.Path))
        {
            throw new InvalidOperationException("文件已删除。");
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("名称不能为空。");
        }

        var destination = Path.Combine(folder, name.Trim() + Path.GetExtension(item.Path));
        if (isBusy?.Invoke(item.Path) == true || isBusy?.Invoke(destination) == true)
        {
            throw new MediaFileBusyException();
        }

        var dest = new LibraryCatalog().Rename(item.Path, name.Trim());
        var updated = Find(folder, LibraryCatalog.IdFor(Path.GetFullPath(dest)))
            ?? throw new InvalidOperationException("重命名后未能读取记录。");
        return LibraryDto(updated);
    }

    public static void Delete(string folder, string id, bool confirm, Func<string, bool>? isBusy = null)
    {
        if (!confirm)
        {
            throw new InvalidOperationException("删除需要 confirm=true。");
        }

        var item = Find(folder, id) ?? throw new InvalidOperationException("未找到这个文件。");
        if (isBusy?.Invoke(item.Path) == true) throw new MediaFileBusyException();
        new LibraryCatalog().Delete(item.Path, item.Missing);
        lock (MediaGate) _mediaItems = null;
    }

    public static JsonObject SettingsForClient(AppSettings settings)
    {
        var node = JsonSerializer.SerializeToNode(settings, Json)!.AsObject();
        if (node["lan"] is JsonObject lan)
        {
            lan["accessKey"] = string.IsNullOrEmpty(settings.Lan.AccessKey) ? "" : "***";
        }

        node.Remove("checkForUpdates");
        node.Remove("lastUpdateCheck");
        node["resolvedLanguage"] = UiLanguages.ResolveEffective(settings.UiLanguage);
        return node;
    }

    public static AppSettings ApplySettings(AppSettings source, JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("设置必须是对象。");
        }

        foreach (var prop in patch.EnumerateObject())
        {
            if (prop.NameEquals("lan") || prop.NameEquals("lanPort") || prop.NameEquals("port") || prop.NameEquals("lanPlayback"))
            {
                throw new InvalidOperationException("不能从网页修改局域网端口或开关。");
            }

            if (!Allowed.Contains(prop.Name))
            {
                throw new InvalidOperationException($"不能修改字段 {prop.Name}。");
            }
        }

        var node = JsonSerializer.SerializeToNode(source, Json)!.AsObject();
        if (patch.TryGetProperty("theme", out var theme))
        {
            node["theme"] = ReadTheme(theme);
        }

        foreach (var prop in patch.EnumerateObject())
        {
            if (prop.NameEquals("theme"))
            {
                continue;
            }

            if (prop.Name.Equals("hotkeys", StringComparison.OrdinalIgnoreCase))
            {
                // A one-key edit must keep the other bindings and the global enable switch.
                var keys = node["hotkeys"]!.AsObject();
                foreach (var key in prop.Value.EnumerateObject())
                    keys[JsonNamingPolicy.CamelCase.ConvertName(key.Name)] = JsonNode.Parse(key.Value.GetRawText());
                continue;
            }

            node[JsonNamingPolicy.CamelCase.ConvertName(prop.Name)] = JsonNode.Parse(prop.Value.GetRawText());
        }

        var updated = node.Deserialize<AppSettings>(Json) ?? throw new InvalidOperationException("无法应用设置。");
        updated.Lan = source.Lan;
        updated.UiLanguage = UiLanguages.Normalize(updated.UiLanguage);
        updated.DisplayCapture = DisplayCaptureMethods.Normalize(updated.DisplayCapture);
        if (string.IsNullOrWhiteSpace(updated.SaveFolder))
        {
            throw new InvalidOperationException("保存目录不能为空。");
        }

        updated.Automation ??= new AutomationSettings();
        updated.Automation.StartAtLogon = false;
        updated.Automation.Schedules = [];
        return updated;
    }

    public static AppSettings Reset(AppSettings source)
    {
        var reset = new AppSettings { Lan = source.Lan, SaveFolder = source.SaveFolder,
            CheckForUpdates = source.CheckForUpdates, LastUpdateCheck = source.LastUpdateCheck };
        return reset;
    }

    public static object Targets(object listed)
    {
        var node = JsonSerializer.SerializeToNode(listed, Json);
        if (node is not JsonArray array)
        {
            return Array.Empty<object>();
        }

        return array.Select(item =>
        {
            var obj = item as JsonObject;
            var id = obj?["id"]?.ToString() ?? "";
            var title = obj?["title"]?.ToString() ?? obj?["label"]?.ToString() ?? id;
            string? preview = null;
            if (obj?["preview"] is JsonValue previewValue && previewValue.TryGetValue<string>(out var previewText))
            {
                preview = previewText;
            }

            return new { id, title, detail = obj?["detail"]?.ToString() ?? "", preview, previewMissing = string.IsNullOrEmpty(preview) };
        }).ToArray();
    }

    private static int ReadTheme(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number is 1 or 2)
        {
            return number;
        }

        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return text?.Equals("Light", StringComparison.OrdinalIgnoreCase) == true ? 1 : 2;
    }
}
