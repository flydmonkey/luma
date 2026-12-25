using Luma.Core.Settings;

namespace Luma.Core.Tests;

public sealed class HotkeyRegistryTests
{
    [Fact]
    public void A_conflict_or_save_failure_rolls_back_only_new_reservations()
    {
        var keys = new Dictionary<int, HotkeyGesture>();
        using var registry = new HotkeyRegistry((id, key) => key.Key != 'Z' && keys.TryAdd(id, key), id => keys.Remove(id));
        var original = new HotkeySettings();
        Assert.Empty(registry.Apply(original));
        var before = keys.ToArray();
        var saves = 0;
        var rejected = registry.Apply(original with { Start = "Ctrl+K", Stop = "Alt+Z" }, () => saves++);
        Assert.Equal("Alt+Z", Assert.Single(rejected));
        Assert.Equal(0, saves);
        Assert.Equal(before, keys.ToArray());
        Assert.Throws<IOException>(() =>
            registry.Apply(original with { Pause = "F9" }, () => throw new IOException("blocked settings file")));
        Assert.Equal(before, keys.ToArray());
        Assert.Equal(HotkeyAction.Stop, registry.Resolve(before[2].Key));
        Assert.Empty(registry.Apply(original with { Enabled = false }));
        Assert.Empty(keys);
    }

    [Fact]
    public void Swapping_keys_reuses_registered_gestures_and_never_drops_the_stop_binding()
    {
        var ids = new List<int>();
        using var registry = new HotkeyRegistry((id, _) => { ids.Add(id); return true; }, id => ids.Remove(id));
        var original = new HotkeySettings();
        registry.Apply(original);
        var before = ids.ToArray();
        Assert.Empty(registry.Apply(original with { Start = original.Stop, Stop = original.Start }));
        Assert.Equal(before, ids);
        Assert.Equal(HotkeyAction.Start, registry.Resolve(before[2]));
        Assert.Equal(HotkeyAction.Stop, registry.Resolve(before[0]));
        Assert.NotEmpty(registry.Apply(original with { Pause = "alt+Control+S" }));
        Assert.Equal(HotkeyAction.Stop, registry.Resolve(before[0]));
    }

    [Theory]
    [InlineData("ctrl+")]
    [InlineData("Win+Shift+S")]
    [InlineData("Shift+Win+s")]
    [InlineData("Alt+Unknown")]
    [InlineData("K+M")]
    public void Invalid_or_reserved_keys_do_not_replace_the_previous_gesture(string value) =>
        Assert.False(HotkeyGesture.TryParse(value, out _));

    [Fact]
    public void Desktop_and_web_key_names_map_to_the_same_key()
    {
        Assert.True(HotkeyGesture.TryParse("Control+Number2", out var desktop));
        Assert.True(HotkeyGesture.TryParse("Ctrl+2", out var web));
        Assert.Equal(desktop, web);
        Assert.Equal((uint)'2', web.Key);
    }
}
