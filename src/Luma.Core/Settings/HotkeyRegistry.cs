using Windows.System;

namespace Luma.Core.Settings;

public enum HotkeyAction { Start, Pause, Stop, Screenshot }

public readonly record struct HotkeyGesture(uint Modifiers, uint Key)
{
    public static bool TryParse(string? value, out HotkeyGesture gesture)
    {
        gesture = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        uint modifiers = 0, key = 0;
        foreach (var raw in value.Split('+', StringSplitOptions.TrimEntries))
        {
            var part = raw.ToUpperInvariant();
            switch (part)
            {
                case "CTRL" or "CONTROL": modifiers |= 2; break;
                case "ALT": modifiers |= 1; break;
                case "SHIFT": modifiers |= 4; break;
                case "WIN": modifiers |= 8; break;
                default:
                    if (key != 0) return false;
                    if (part.Length == 1 && char.IsAsciiLetterOrDigit(part[0])) key = part[0];
                    else if (!uint.TryParse(part, out _) && Enum.TryParse<VirtualKey>(part, true, out var vk)
                        && Enum.IsDefined(vk) && vk is not (VirtualKey.Control or VirtualKey.Menu or VirtualKey.Shift
                            or VirtualKey.LeftWindows or VirtualKey.RightWindows))
                        key = (uint)vk;
                    else return false;
                    break;
            }
        }
        if (key == 0 || (modifiers == 12 && key == 'S')) return false;
        gesture = new(modifiers, key);
        return true;
    }
}

/// <summary>Reserve new gestures before releasing old ones. Keep the OS ids when actions swap.</summary>
public sealed class HotkeyRegistry(Func<int, HotkeyGesture, bool> register, Action<int> release) : IDisposable
{
    private sealed record Binding(int Id, HotkeyAction Action);
    private Dictionary<HotkeyGesture, Binding> _active = new();
    private int _nextId;

    public HotkeyAction? Resolve(int id) => _active.Values.FirstOrDefault(binding => binding.Id == id)?.Action;

    public IReadOnlyList<string> Apply(HotkeySettings settings, Action? commit = null, bool startup = false)
    {
        var next = new Dictionary<HotkeyGesture, Binding>();
        var added = new List<int>();
        var failures = new List<string>();
        try
        {
            if (settings.Enabled)
            {
                Reserve(HotkeyAction.Start, settings.Start);
                Reserve(HotkeyAction.Pause, settings.Pause);
                Reserve(HotkeyAction.Stop, settings.Stop);
                Reserve(HotkeyAction.Screenshot, settings.Screenshot);
            }
            // At startup unrelated commands remain usable if a different app holds one key.
            if (failures.Count != 0 && !startup) return failures;
            commit?.Invoke();
            var old = _active;
            _active = next;
            added.Clear();
            foreach (var (key, binding) in old)
                if (!next.ContainsKey(key)) release(binding.Id);
            return failures;
        }
        finally
        {
            foreach (var id in added) release(id);
        }

        void Reserve(HotkeyAction action, string? text)
        {
            if (!HotkeyGesture.TryParse(text, out var key) || next.ContainsKey(key))
            {
                failures.Add(string.IsNullOrWhiteSpace(text) ? action.ToString() : text);
                return;
            }
            if (_active.TryGetValue(key, out var existing))
            {
                next.Add(key, existing with { Action = action });
                return;
            }
            do { _nextId = _nextId % 0xbfff + 1; } while (Resolve(_nextId) is not null || added.Contains(_nextId));
            if (!register(_nextId, key))
            {
                failures.Add(text!);
                return;
            }
            added.Add(_nextId);
            next.Add(key, new(_nextId, action));
        }
    }

    public void Dispose()
    {
        foreach (var binding in _active.Values) release(binding.Id);
        _active.Clear();
    }
}
