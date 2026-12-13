namespace PhoneBox.Agent;

/// <summary>
/// Fork: which music streaming service a player is, for the logo Now playing shows in its corner. Plain text rules,
/// kept apart from the Windows MediaMonitor so they compile, and are tested, on every platform. An unknown player is
/// null: the widget then shows no logo.
/// </summary>
internal static class MediaService
{
    // what to look for in a squeezed (lowercase, letters and digits only) app id, app name or browser tab name
    private static readonly (string Needle, string Service)[] Names =
    [
        ("youtubemusic", "youtubemusic"),
        ("ytmusic", "youtubemusic"),
        ("cinhimbnkkaeohfgghhklpknlkffjgod", "youtubemusic"), // Chrome's id of the YouTube Music web app
        ("spotify", "spotify"),
        ("tidal", "tidal"),
        ("applemusic", "applemusic"),
        ("deezer", "deezer"),
        ("qobuz", "qobuz"),
        ("amazonmusic", "amazonmusic"),
        ("soundcloud", "soundcloud"),
        ("pandora", "pandora"),
        ("napster", "napster"),
        ("audiomack", "audiomack"),
        ("bandcamp", "bandcamp"),
        ("iheartradio", "iheartradio"),
    ];

    private static string Squeeze(string s)
    {
        var b = new System.Text.StringBuilder(s.Length);
        foreach (var c in s.ToLowerInvariant()) if (char.IsAsciiLetterOrDigit(c)) b.Append(c);
        return b.ToString();
    }

    /// <summary>The service an app id or app name names ("SpotifyAB.SpotifyMusic_…!Spotify", "TIDAL", "YouTube Music"), else null.</summary>
    internal static string? FromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var s = Squeeze(name);
        foreach (var (needle, service) in Names) if (s.Contains(needle)) return service;
        return null;
    }

    /// <summary>Fork: whether what plays comes from a known music streaming service (the agent's lookup, else the player's
    /// name). Plain YouTube, local players and games are not: the lyrics and About the song widgets ask nobody for them
    /// while their "Only for music streaming services" option is on (the default).</summary>
    internal static bool IsStreaming(MediaSnapshot? media) => media is not null && (media.Service is { Length: > 0 } || FromName(media.App) is not null);

    /// <summary>True when the widget's "Only for music streaming services" (on by default) keeps this track from being looked up.</summary>
    internal static bool Skips(WidgetConfig? w, MediaSnapshot? media) => w?.Bool("streamingOnly") != false && !IsStreaming(media);

    /// <summary>True for a player id that is a web browser: Windows names the browser, not the site that plays.</summary>
    internal static bool IsBrowser(string? sourceId, string? app)
    {
        var l = (sourceId ?? "").ToLowerInvariant();
        if (l.Contains("_crx_")) return false; // an installed web app has its own id (handled by its name)
        return app is "Chrome" or "Edge" or "Firefox"
            || l.Contains("brave") || l.Contains("opera") || l.Contains("vivaldi") || l.Contains("chromium") || l.Contains("thorium");
    }

    // how browsers mark a tab that plays sound in its accessible name ("Title - Audio playing", "Title: Reproducción de audio")
    private static readonly string[] AudioMarks =
    [
        "audio playing", "playing audio", "reproducción de audio", "reproduciendo audio", "reproduzindo áudio",
        "áudio em reprodução", "a reproduzir áudio", "lecture audio", "audiowiedergabe", "audio wird wiedergegeben",
        "riproduzione audio", "audio in riproduzione",
    ];

    internal static bool PlaysAudio(string tabName)
    {
        var l = tabName.ToLowerInvariant();
        foreach (var m in AudioMarks) if (l.Contains(m)) return true;
        return false;
    }

    /// <summary>The service a browser tab is, from its name: the site's name in it, or Spotify's "Song • Artist" title.</summary>
    internal static string? FromTab(string tabName, string? title)
    {
        if (FromName(tabName) is { } s) return s;
        // Spotify's web player titles a playing tab "Song • Artist" and leaves its own name out
        var t = (title ?? "").Trim();
        if (t.Length > 0 && tabName.StartsWith(t + " • ", StringComparison.OrdinalIgnoreCase)) return "spotify";
        return null;
    }

    /// <summary>
    /// Which service a browser plays, from the names of its open tabs. Tried in order: tabs that play sound and carry
    /// the song's title, tabs that play sound, then any tab that carries the title. The first group that names one
    /// service (and has no tab that names none or another) wins; anything unclear is null, so no logo is better than a
    /// wrong one.
    /// </summary>
    internal static string? FromTabs(IReadOnlyList<string> tabNames, string? title)
    {
        var t = (title ?? "").Trim();
        bool HasTitle(string n) => t.Length >= 2 && n.Contains(t, StringComparison.OrdinalIgnoreCase);
        var audible = tabNames.Where(PlaysAudio).ToList();
        var groups = new[]
        {
            audible.Where(HasTitle).ToList(),
            audible,
            tabNames.Where(HasTitle).Where(n => FromTab(n, t) is not null).ToList(), // a tab that mentions the song but is no player (a search) says nothing
        };
        foreach (var g in groups)
        {
            if (g.Count == 0) continue;
            var found = g.Select(n => FromTab(n, t)).Distinct().ToList();
            return found.Count == 1 ? found[0] : null;
        }
        return null;
    }
}
