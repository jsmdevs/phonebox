using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Fork patch, the rules' "a game opens" condition: tells a game being opened from what the PhoneBox Games Tab collector
/// pushes every second under <see cref="Key"/> (the same value the Games widget shows, so the rule and the widget always
/// agree on what a game is). A game counts once, when it first comes to the front: coming back to one that was already
/// open, or one that restarts itself within <see cref="ReopenMs"/>, is not an opening; closing it and opening it again
/// later is. Without the collector the condition never holds.
/// </summary>
internal sealed class GameOpenings
{
    internal const string Key = "game";
    /// <summary>The collector pushes every second while a game runs; an older value is what it left behind when it stopped.</summary>
    internal const long FreshMs = 15_000;
    /// <summary>A game seen this recently is the same one still (many restart themselves while they start).</summary>
    internal const long ReopenMs = 60_000;
    /// <summary>A game that has been in front for longer was already open when the agent, or its rules, started to look.</summary>
    internal const double JustOpenedSec = 60;

    internal sealed record Opened(string Name, string Exe);

    private readonly Dictionary<string, long> _known = new(StringComparer.OrdinalIgnoreCase); // program -> last seen running

    /// <summary>The game that opened since the last look, or null. <paramref name="nowMs"/> is a clock that only goes forward.</summary>
    public Opened? Observe(PushItem? item, long unixMs, long nowMs)
    {
        if (item is null || Math.Abs(unixMs - item.At) > FreshMs) return null;
        var d = item.Data;
        if (d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("on", out var on) || on.ValueKind != JsonValueKind.True
            || Game(d) is not { } front) return null;

        foreach (var old in _known.Where(kv => nowMs - kv.Value > ReopenMs).Select(kv => kv.Key).ToList()) _known.Remove(old);

        // the games open behind the one shown stay known, so going back to one of them is not an opening
        if (d.TryGetProperty("background", out var background) && background.ValueKind == JsonValueKind.Array)
            foreach (var b in background.EnumerateArray())
                if (Game(b) is { } behind && _known.ContainsKey(behind.Exe)) _known[behind.Exe] = nowMs;

        var known = _known.ContainsKey(front.Exe);
        // no seconds: it only runs behind and has not been in front yet
        if (!d.TryGetProperty("sec", out var s) || s.ValueKind != JsonValueKind.Number)
        {
            if (known) _known[front.Exe] = nowMs;
            return null;
        }
        _known[front.Exe] = nowMs;
        return known || s.GetDouble() > JustOpenedSec ? null : front;
    }

    private static Opened? Game(JsonElement d)
    {
        if (d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("g", out var g) || g.ValueKind != JsonValueKind.Object) return null;
        var name = Text(g, "n");
        var exe = Text(g, "exe") is { Length: > 0 } e ? e : name;
        return exe.Length == 0 ? null : new(name.Length > 0 ? name : exe, exe);
    }

    private static string Text(JsonElement d, string key) =>
        d.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
}
