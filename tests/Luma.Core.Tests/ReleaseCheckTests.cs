using System.Text.Json;
using Luma.Core.Lan;
using Luma.Core.Settings;

namespace Luma.Core.Tests;

public sealed class ReleaseCheckTests
{
    [Fact]
    public void Checks_require_local_opt_in_and_respect_the_daily_limit()
    {
        var now = DateTimeOffset.UtcNow;
        var settings = new AppSettings();
        Assert.False(ReleaseCheck.Due(settings, now));
        settings.CheckForUpdates = true;
        Assert.True(ReleaseCheck.Due(settings, now));
        settings.LastUpdateCheck = now;
        Assert.False(ReleaseCheck.Due(settings, now.AddHours(23)));
        Assert.True(ReleaseCheck.Due(settings, now.AddDays(1)));
        Assert.True(LanControlApi.Reset(settings).CheckForUpdates);
        using var body = JsonDocument.Parse("{\"checkForUpdates\":true}");
        Assert.Throws<InvalidOperationException>(() => LanControlApi.ApplySettings(settings, body.RootElement));
        Assert.False(LanControlApi.SettingsForClient(settings).ContainsKey("lastUpdateCheck"));
    }

    [Theory]
    [InlineData("v1.6.2", false, false, true)]
    [InlineData("v1.6.1-rc", false, false, false)]
    [InlineData("v1.6.3", true, false, false)]
    [InlineData("v1.6.3", false, true, false)]
    [InlineData("v1.6", false, false, false)]
    [InlineData("https://example.invalid", false, false, false)]
    public void Only_stable_version_tags_are_accepted(string tag, bool draft, bool prerelease, bool valid)
    {
        var data = JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease });
        if (valid) Assert.Equal(new Version(1, 6, 2), ReleaseCheck.ReadLatest(data));
        else Assert.Throws<InvalidDataException>(() => ReleaseCheck.ReadLatest(data));
    }
}
