using System.Globalization;

namespace Luma.Core.Library;

/// <summary>One half-open trim range. Inputs and drag positions resolve to milliseconds.</summary>
public sealed class TrimSelection
{
    public TimeSpan Duration { get; }
    public TimeSpan Start { get; private set; }
    public TimeSpan End { get; private set; }
    public TimeSpan Length => End - Start;
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(1);

    public TrimSelection(TimeSpan duration)
    {
        if (duration < Step) throw new ArgumentOutOfRangeException(nameof(duration));
        End = Duration = WholeMilliseconds(duration);
    }

    private static TimeSpan WholeMilliseconds(TimeSpan value) =>
        TimeSpan.FromTicks(value.Ticks - value.Ticks % TimeSpan.TicksPerMillisecond);

    public bool TrySet(TimeSpan start, TimeSpan end)
    {
        if (start < TimeSpan.Zero || end > Duration) return false;
        start = WholeMilliseconds(start);
        end = WholeMilliseconds(end);
        if (end <= start) return false;
        Start = start;
        End = end;
        return true;
    }

    public TimeSpan Position(double fraction)
    {
        if (!double.IsFinite(fraction) || fraction <= 0) return TimeSpan.Zero;
        if (fraction >= 1) return Duration;
        return TimeSpan.FromMilliseconds(Math.Round(fraction * Duration.TotalMilliseconds));
    }

    public TimeSpan Drag(bool start, double fraction)
    {
        var time = Position(fraction);
        if (start) return Start = time < End ? time : End - Step;
        return End = time > Start ? time : Start + Step;
    }

    public static string Format(TimeSpan time) => FormattableString.Invariant(
        $"{time.Ticks / TimeSpan.TicksPerHour:00}:{time.Minutes:00}:{time.Seconds:00}.{time.Milliseconds:000}");

    // Accept total seconds or [hours:]minutes:seconds, with either decimal separator.
    public static bool TryParse(string input, out TimeSpan result)
    {
        result = default;
        var fields = input.Trim().Replace(',', '.').Split(':');
        if (fields.Length > 3) return false;
        var seconds = fields[^1].Split('.');
        if (seconds.Length > 2 || seconds.Length == 2 && seconds[1].Length is < 1 or > 3) return false;
        if (!Number(seconds[0], out var s) || fields.Length > 1 && s >= 60) return false;
        if (!Number(fields.Length > 1 ? fields[^2] : "0", out var m) || fields.Length == 3 && m >= 60) return false;
        if (!Number(fields.Length == 3 ? fields[0] : "0", out var h)) return false;
        if (!Number(seconds.Length == 2 ? seconds[1].PadRight(3, '0') : "0", out var ms)) return false;
        var total = (((long)h * 60 + m) * 60 + s) * 1000 + ms;
        if (total > TimeSpan.MaxValue.Ticks / TimeSpan.TicksPerMillisecond) return false;
        result = TimeSpan.FromTicks(total * TimeSpan.TicksPerMillisecond);
        return true;

        static bool Number(string value, out int parsed) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out parsed);
    }

    public static RecordingBookmark[] ClipBookmarks(IEnumerable<RecordingBookmark> bookmarks, TimeSpan start, TimeSpan end) =>
        bookmarks.Where(mark => mark.Position >= start && mark.Position < end)
            .Select(mark => mark with { Position = mark.Position - start }).ToArray();
}
