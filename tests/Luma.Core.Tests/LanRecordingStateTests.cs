using System.Text.Json;
using Luma.Core.Lan;
using Luma.Core.Library;
using Luma.Core.Session;

namespace Luma.Core.Tests;

public sealed class LanRecordingStateTests
{
    [Theory]
    [InlineData(true, false, "verified")]
    [InlineData(false, false, "unverified")]
    [InlineData(true, true, "movFallback")]
    [InlineData(false, true, "movFallback")]
    public void Stop_publishes_the_actual_file_and_preserves_independent_verification(bool verified, bool fallback, string expected)
    {
        var tracking = new LanRecordingState();
        tracking.Begin();
        var id = tracking.RecordingId;
        var name = fallback ? "capture.mov.partial.mkv" : "capture.mov";
        var path = Path.GetFullPath(Path.Combine("private-folder", name));
        tracking.Complete(new RecordingResult
        {
            OutputPath = path, Duration = TimeSpan.FromSeconds(4), Status = new EngineStatus { Warning = "notice" },
            Verified = verified, MovFallback = fallback
        });
        tracking.Fail(); // A failed preview cannot undo a successful save.
        var data = JsonSerializer.SerializeToElement(tracking, LanControlApi.Json);
        Assert.Equal(id, data.GetProperty("recordingId").GetString());
        Assert.Equal(expected, data.GetProperty("saveState").GetString());
        var saved = data.GetProperty("lastSaved");
        Assert.Equal(name, saved.GetProperty("name").GetString());
        Assert.Equal(LibraryCatalog.IdFor(path), saved.GetProperty("id").GetString());
        Assert.Equal(verified, saved.GetProperty("verified").GetBoolean());
        Assert.Equal("notice", saved.GetProperty("warning").GetString());
        Assert.DoesNotContain("private-folder", data.GetRawText());
    }

    [Fact]
    public void Segment_warnings_apply_to_one_recording_without_publishing_an_intermediate_file()
    {
        var tracking = new LanRecordingState();
        var final = new RecordingResult { OutputPath = "last.mov", Duration = TimeSpan.FromSeconds(2), Status = new() };
        tracking.Begin();
        tracking.ObserveSegment(new RecordingResult
        {
            OutputPath = "first.mov.partial.mkv", Duration = TimeSpan.FromSeconds(3),
            Status = new(), MovFallback = true, Verified = false
        });
        Assert.Null(tracking.SaveState);
        Assert.Null(tracking.LastSaved);
        tracking.Complete(final);
        Assert.Equal("movFallback", tracking.SaveState);
        Assert.Equal("last.mov", tracking.LastSaved?.Name);
        Assert.False(tracking.LastSaved?.Verified);
        Assert.False(string.IsNullOrWhiteSpace(tracking.LastSaved?.Warning));
        tracking.Begin();
        tracking.Complete(final);
        Assert.Equal("verified", tracking.SaveState);
        Assert.True(tracking.LastSaved?.Verified);
        Assert.Null(tracking.LastSaved?.Warning);
    }

    [Fact]
    public void A_second_recording_cannot_show_the_previous_file_or_accept_a_delayed_stop_for_it()
    {
        var tracking = new LanRecordingState();
        tracking.Begin();
        var stop = JsonSerializer.SerializeToElement(new { recordingId = tracking.RecordingId });
        Assert.True(tracking.MatchesStop(stop));
        tracking.Complete(new RecordingResult
        {
            OutputPath = "first.mp4", Duration = TimeSpan.FromSeconds(4), Status = new EngineStatus()
        });
        tracking.Begin();
        Assert.True(tracking.MatchesStop(JsonSerializer.SerializeToElement(new { })));
        Assert.False(tracking.MatchesStop(stop));
        Assert.False(tracking.MatchesStop(JsonSerializer.SerializeToElement(new { recordingId = 42 })));
        Assert.Null(tracking.LastSaved);
        Assert.Null(tracking.SaveState);
        tracking.Fail();
        Assert.Null(tracking.LastSaved);
        Assert.Equal("failed", tracking.SaveState);
    }
}
