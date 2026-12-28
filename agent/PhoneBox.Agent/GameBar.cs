namespace PhoneBox.Agent;

/// <summary>
/// Fork patch, "Game Bar" widget: presses the Xbox Game Bar's own shortcuts on this computer (record, screenshot, record
/// what happened) and reads the Game Bar's captures folder for the time of the last capture and whether a recording is
/// being written. Windows only. Only a Game Bar widget on an enabled page of the asking phone may use it, and its
/// "allow" option must be on.
///
/// The Game Bar tells no other program whether it is recording, so <see cref="Recording"/> is read from the folder: a
/// video that keeps growing (written in the last few seconds, and for longer than a clip takes to save).
/// </summary>
public sealed class GameBar(ConfigStore config, ILogger<GameBar> log)
{
    public const string WidgetType = "gamebar";

    /// <summary>The Game Bar's default shortcuts (Settings › Gaming › Captures / Xbox Game Bar).</summary>
    internal static readonly IReadOnlyDictionary<string, string> Keys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["record"] = "win+alt+r",
        ["screenshot"] = "win+alt+printscreen",
        ["clip"] = "win+alt+g",
    };

    private static readonly string[] Videos = [".mp4", ".mkv"];
    private static readonly string[] Pictures = [".png", ".jpg", ".jpeg", ".jxr"];

    /// <summary>A video last written this recently and for longer than <see cref="MinGrowSec"/> is still being recorded.</summary>
    internal const double FreshSec = 6, MinGrowSec = 4;

    internal Func<string?> FolderOverride { get; init; } = () => null;
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
    internal Action<string> Send { get; init; } = keys => KeySender.SendKeys(keys);

    /// <summary>Settings › Gaming › Captures folder: the "Captures" known folder, else Videos\Captures.</summary>
    internal string Folder()
    {
        if (FolderOverride() is { } over) return over;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
                if (key?.GetValue("{EDC0FE71-98D8-4F4A-B920-C8DC133CB165}") is string path && path.Length > 0)
                    return Environment.ExpandEnvironmentVariables(path);
            }
            catch { }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Captures");
    }

    public (int Status, object Body) State(string? deviceId, string? widget)
    {
        if (PanelWidgets.Find(config.Get(), deviceId, widget, WidgetType) is not { } w)
            return (404, new { error = "this Game Bar widget isn't on an enabled page of this phone" });
        if (!OperatingSystem.IsWindows() && FolderOverride() is null) return (200, new { supported = false });
        var (last, recording) = Scan(Folder());
        return (200, new
        {
            supported = true,
            allowed = w.Bool("allow") != false,
            last = last is { } l ? new { kind = l.Kind, at = new DateTimeOffset(l.At).ToUnixTimeMilliseconds() } : null,
            // elapsed: by this computer's clock, as the phone's may be some seconds off
            recording = recording is { } r ? new { since = new DateTimeOffset(r).ToUnixTimeMilliseconds(), elapsed = Math.Max(0, (long)(UtcNow() - r).TotalMilliseconds) } : null,
        });
    }

    public (int Status, object Body) Act(string? deviceId, string? widget, string? action)
    {
        if (action is null || !Keys.TryGetValue(action, out var keys)) return (400, new { error = "unknown Game Bar action" });
        if (PanelWidgets.Find(config.Get(), deviceId, widget, WidgetType) is not { } w)
            return (404, new { error = "this Game Bar widget isn't on an enabled page of this phone" });
        if (w.Bool("allow") == false) return (403, new { error = "turn on \"Let the phone press the Game Bar keys\" in this widget's settings" });
        if (!OperatingSystem.IsWindows() && FolderOverride() is null) return (400, new { error = "the Game Bar is only on Windows" });
        try { Send(keys); }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Game Bar keys failed");
            return (500, new { error = "the keys could not be pressed" });
        }
        return (200, new { ok = true });
    }

    internal sealed record Capture(string Kind, DateTime At);

    /// <summary>The newest capture (video or photo) and, if a video is still growing, when it was started.</summary>
    internal (Capture? Last, DateTime? Recording) Scan(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return (null, null);
            var now = UtcNow();
            FileInfo? newest = null;
            DateTime? recording = null;
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                var ext = Path.GetExtension(path).ToLowerInvariant();
                var video = Videos.Contains(ext);
                if (!video && !Pictures.Contains(ext)) continue;
                var f = new FileInfo(path);
                if (newest is null || f.CreationTimeUtc > newest.CreationTimeUtc) newest = f;
                if (video && (now - f.LastWriteTimeUtc).TotalSeconds is >= -2 and <= FreshSec
                    && (f.LastWriteTimeUtc - f.CreationTimeUtc).TotalSeconds >= MinGrowSec
                    && (recording is null || f.CreationTimeUtc > recording)) recording = f.CreationTimeUtc;
            }
            var last = newest is null ? null
                : new Capture(Videos.Contains(newest.Extension.ToLowerInvariant()) ? "video" : "photo", newest.CreationTimeUtc);
            return (last, recording);
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Game Bar captures folder could not be read");
            return (null, null);
        }
    }
}
