using Luma.Core.Library;
using Luma.Core.Session;
using Luma.Core.Settings;

namespace Luma.Core.Tests;

public sealed class TrialRecordingTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("luma-trial-");

    private TrialRecording Make(string extension = ".mp4")
    {
        var take = new TrialRecording(new RecordingRequest
        {
            OutputPath = Path.Combine(_folder.FullName, "requested" + extension),
            Target = new CaptureTarget { Mode = extension == ".m4a" ? CaptureMode.AudioOnly : CaptureMode.Display },
            Quality = QualitySettings.FromLevel(QualityLevel.Sd, 30),
            CaptureMicrophone = false, CaptureSystemAudio = false, SegmentMinutes = 1, SegmentMaxMegabytes = 1
        });
        RecordingChecks.VerifyDestination(take.Folder);
        return take;
    }

    [Theory]
    [InlineData(".mp4")]
    [InlineData(".m4a")]
    public void Trial_is_private_until_kept_and_cannot_overwrite_another_file(string extension)
    {
        var take = Make(extension);
        Assert.Equal(TimeSpan.FromSeconds(5), TrialRecording.Length);
        Assert.Equal(0, take.Request.SegmentMinutes);
        Assert.Equal(0, take.Request.SegmentMaxMegabytes);
        var path = take.Request.OutputPath;
        File.WriteAllText(path, "sample");
        take.Open(path);
        Assert.Empty(new LibraryCatalog().List(_folder.FullName));
        var other = Path.Combine(_folder.FullName, "requested-trial" + extension);
        File.WriteAllText(other, "other");
        var saved = take.Finish(true);
        Assert.NotNull(saved);
        Assert.NotEqual(other, saved);
        Assert.Equal("other", File.ReadAllText(other));
        Assert.Equal("sample", File.ReadAllText(saved));
        Assert.False(File.Exists(path));
        Assert.Throws<InvalidOperationException>(() => take.Finish(false));
    }

    [Fact]
    public void Discard_only_removes_the_specific_unchanged_test_take()
    {
        var take = Make();
        var unrelated = Make().Request.OutputPath;
        File.WriteAllText(unrelated, "other");
        Assert.Throws<IOException>(() => take.Open(unrelated));
        File.WriteAllText(take.Request.OutputPath, "first");
        take.Open(take.Request.OutputPath);
        File.WriteAllText(take.Request.OutputPath, "now a different file");
        Assert.Throws<IOException>(() => take.Finish(false));
        Assert.True(File.Exists(take.Request.OutputPath));
        var another = Make();
        File.WriteAllText(another.Request.OutputPath, "sample");
        another.Open(another.Request.OutputPath);
        Assert.Null(another.Finish(false));
        Assert.False(File.Exists(another.Request.OutputPath));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void Keeping_an_unconverted_mov_preserves_the_recovery_marker()
    {
        var take = Make(".mov");
        var path = take.Request.OutputPath + ".partial.mkv";
        File.WriteAllText(path, "partial");
        RecordingJournal.Begin(path);
        take.Open(path);
        var saved = take.Finish(true);
        Assert.EndsWith(".mov.partial.mkv", saved);
        Assert.Contains(Path.GetFileName(saved)!, RecordingJournal.Pending(_folder.FullName));
        Assert.Empty(RecordingJournal.Pending(take.Folder));
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
