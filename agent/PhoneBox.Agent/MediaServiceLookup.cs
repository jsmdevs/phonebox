using System.Diagnostics;
using System.Windows.Automation;

namespace PhoneBox.Agent;

/// <summary>
/// Fork (Windows): the music service behind the player Now playing shows, for the logo in the widget's corner. A
/// desktop app or an installed web app names itself; a browser tab does not (Windows only says "Chrome"), so the
/// browser's tab names are read through UI Automation (a few tens of ms) once per song, off the media poll, and again a
/// few times while nothing is found (a site renames its tab a moment after the song starts).
/// </summary>
internal sealed class MediaServiceLookup(ILogger log)
{
    private readonly object _gate = new();
    private string _key = "";
    private string? _found;
    private int _tries;
    private long _nextAt;
    private bool _running;
    private readonly Dictionary<string, string?> _webApps = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The service for this player and song, or null (unknown, or still being looked up).</summary>
    public string? For(string sourceId, string app, string title, string artist)
    {
        if (MediaService.FromName(sourceId) is { } direct) return direct;
        if (sourceId.Contains("_crx_", StringComparison.OrdinalIgnoreCase)) return WebApp(sourceId);
        if (!MediaService.IsBrowser(sourceId, app)) return null;

        var key = $"{sourceId}\n{title}\n{artist}";
        lock (_gate)
        {
            if (key != _key) { _key = key; _found = null; _tries = 0; _nextAt = 0; }
            if (_found is not null || _running || _tries >= 4 || Environment.TickCount64 < _nextAt) return _found;
            _tries++;
            _nextAt = Environment.TickCount64 + 2500L * _tries;
            _running = true;
        }
        _ = Task.Run(() =>
        {
            string? found = null;
            try { found = MediaService.FromTabs(BrowserTabNames(), title); }
            catch (Exception ex) { log.LogDebug("browser tabs: {Msg}", ex.Message); }
            lock (_gate)
            {
                _running = false;
                if (_key == key && found is not null) _found = found;
            }
        });
        return null;
    }

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
        { "chrome", "msedge", "brave", "opera", "opera_gx", "vivaldi", "chromium", "thorium", "firefox", "floorp", "librewolf", "zen" };

    /// <summary>The names of the tabs of every browser window ("Song • Artist: Audio playing", …).</summary>
    private static List<string> BrowserTabNames()
    {
        var names = new List<string>();
        var tabCondition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem);
        var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition);
        foreach (AutomationElement w in windows)
        {
            try
            {
                var cls = w.Current.ClassName;
                if (cls is not ("Chrome_WidgetWin_1" or "MozillaWindowClass")) continue;
                using (var p = Process.GetProcessById(w.Current.ProcessId))
                    if (!BrowserProcesses.Contains(p.ProcessName)) continue; // Electron apps share the window class
                foreach (AutomationElement tab in w.FindAll(TreeScope.Descendants, tabCondition))
                    if (tab.Current.Name is { Length: > 0 } n) names.Add(n);
            }
            catch (Exception) { } // a window closed meanwhile
        }
        return names;
    }

    /// <summary>
    /// An installed web app ("Chrome._crx_&lt;id&gt;"): its id is a hash, but the browser keeps the app's icon under its
    /// name ("…\Web Applications\_crx_&lt;id&gt;\YouTube Music.ico").
    /// </summary>
    private string? WebApp(string sourceId)
    {
        lock (_gate) if (_webApps.TryGetValue(sourceId, out var known)) return known;
        string? found = null;
        try
        {
            var m = System.Text.RegularExpressions.Regex.Match(sourceId, @"_crx_([a-p]{32})", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success)
            {
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string[] roots = [@"Google\Chrome\User Data", @"Microsoft\Edge\User Data", @"BraveSoftware\Brave-Browser\User Data", @"Chromium\User Data", @"Vivaldi\User Data"];
                foreach (var root in roots)
                {
                    var dir = Path.Combine(local, root);
                    if (!Directory.Exists(dir)) continue;
                    foreach (var profile in Directory.EnumerateDirectories(dir))
                    {
                        var app = Path.Combine(profile, "Web Applications", "_crx_" + m.Groups[1].Value);
                        if (!Directory.Exists(app)) continue;
                        foreach (var ico in Directory.EnumerateFiles(app, "*.ico"))
                            if ((found = MediaService.FromName(Path.GetFileNameWithoutExtension(ico))) is not null) break;
                        if (found is not null) break;
                    }
                    if (found is not null) break;
                }
            }
        }
        catch (Exception ex) { log.LogDebug("web app name: {Msg}", ex.Message); }
        lock (_gate) _webApps[sourceId] = found;
        return found;
    }
}
