using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// Fork patch: what the About the song widget shows. <paramref name="Status"/>: ok (<paramref name="Text"/>), none (Genius
/// has no description and Gemini none to give, or nothing is set up to ask), idle (nothing playing), off (the asking
/// widget's lookup is off) or error. <paramref name="Source"/>: genius or gemini (who wrote it); <paramref name="TranslatedBy"/>:
/// gemini, google or mymemory, null when it was not translated. <paramref name="Setup"/>: no Genius token (and no Gemini key).
/// </summary>
/// <summary>Fork: a description kept on disk, as Settings lists it.</summary>
public sealed record SavedSongInfo(string Key, string? Title, string? Artist, string? Source, string? TranslatedBy, string Preview, long SavedAt);

public sealed record SongInfoResult(string Status, string? Title = null, string? Artist = null, string? Text = null,
    string? Source = null, string? TranslatedBy = null, bool Setup = false)
{
    /// <summary>Fork: why each service asked gave nothing (shown under the widget's message).</summary>
    public IReadOnlyList<SongReason>? Reasons { get; init; }
    /// <summary>Fork: when the widget asks again by itself, for an error.</summary>
    public int? RetryInSec { get; init; }
    /// <summary>Fork: the short Genius description shown because Gemini could not write a fuller one.</summary>
    public bool ShortFallback { get; init; }
}

/// <summary>Genius's answer for one song: its page and its description (null when Genius has none: "?" or empty).</summary>
public sealed record GeniusSong(long Id, string Title, string Artist, string? Url, string? Description);

/// <summary>
/// Fork patch: the About the song widget. The agent finds the song playing on the computer on Genius (api.genius.com,
/// with the user's own Client Access Token from Settings › Genius; it never goes to the phone) and reads its description
/// (description.plain). Genius shows "?" for a song without one: then, with "When Genius has no description, ask Gemini"
/// on, Gemini writes one. The description is translated in the same Gemini request as the song's lyrics when a Synced
/// lyrics widget on the same phone still needs them translated into the same language, so a song costs one request; else
/// in a request of its own (Google or MyMemory when Gemini is not set up or refuses). Answers are kept in memory and on
/// disk (<see cref="CacheDir"/>), so a song is described once. Only for an About the song widget on an enabled page.
/// </summary>
public sealed partial class SongInfoService : IDisposable
{
    public const string Host = "https://api.genius.com";
    internal const int MemorySongs = 100;
    internal const long FirstBackoffMs = 60_000, MaxBackoffMs = 30 * 60_000;

    private readonly ConfigStore _config;
    private readonly LyricsService _lyrics;
    private readonly LyricsTranslator _translator;
    private readonly ILogger<SongInfoService> _log;
    private readonly HttpClient _http;
    private readonly Func<long> _clock;
    private readonly string? _cacheDir;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (SongInfoResult Result, long Until)> _memory = [];
    private readonly Dictionary<string, Task<SongInfoResult>> _pending = [];
    private readonly Dictionary<string, (GeniusSong? Song, long Until)> _genius = [];
    // fork: each service rests on its own: Genius here after its own failures (Gemini, Google and MyMemory rest in the
    // translator), so one service down never stops the others being asked for the next song
    private int _geniusFailures;
    private long _geniusQuietUntil;
    private int _failures; // description failures in a row (any song): how long the failed song waits before it is asked again

    public static string CacheDir => Path.Combine(AppPaths.LocalDir, "song-info");

    public SongInfoService(ConfigStore config, LyricsService lyrics, LyricsTranslator translator, ILogger<SongInfoService> log,
        HttpMessageHandler? handler = null, Func<long>? clock = null, string? cacheDir = null)
    {
        _config = config;
        _lyrics = lyrics;
        _translator = translator;
        _log = log;
        _clock = clock ?? (() => Environment.TickCount64);
        _cacheDir = cacheDir ?? (handler is null ? CacheDir : null);
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10), AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"PhoneBox/{AppPaths.Version}");
    }

    /// <summary>The widget's language: the lyrics translator's language tags; Spanish when unset.</summary>
    public static string TargetOf(WidgetConfig? w) => LyricsTranslator.NormalizeTarget(w?.Str("translateTo"));

    /// <summary>For the About the song widget the phone names ("pageId/widgetId"): the playing song's description.</summary>
    /// <param name="prefetch">Fork: the widget's page is not on screen (a neighbour the panel keeps ready): Genius is asked
    /// (free), Gemini is not; a song that needs Gemini answers "deferred" and the widget asks again once it is in view.</param>
    public async Task<SongInfoResult> ForAsync(MediaSnapshot? media, string? deviceId, string? widget, CancellationToken ct, bool prefetch = false)
    {
        var w = PanelWidgets.Find(_config.Get(), deviceId, widget, "songinfo");
        if (w is null || w.Bool("lookup") == false) return new SongInfoResult("off");
        if (media is null || string.IsNullOrWhiteSpace(media.Title)) return new SongInfoResult("idle");
        if (MediaService.Skips(w, media)) return new SongInfoResult("notstreaming");
        var (title, artist) = LyricsService.CleanQuery(media.Title, media.Artist);
        if (title.Length == 0) return new SongInfoResult("idle");
        var result = await Bundle(media, title, artist, deviceId, TargetOf(w), w.Bool("aiFallback") != false, MinGeniusChars(w), WriteInstructionsOf(w), ct, prefetch);
        return result with { Title = title, Artist = artist };
    }

    /// <summary>
    /// Called by the Synced lyrics translation before it translates: when this phone also shows an About the song widget
    /// in the same language, the song's description and its lyrics go to Gemini together, and the lyrics translation then
    /// finds its answer kept. Never throws: the lyrics are translated on their own if this fails.
    /// </summary>
    public async Task PrepareForLyricsAsync(MediaSnapshot? media, string? deviceId, string lyricsTarget, CancellationToken ct)
    {
        try
        {
            if (media is null || string.IsNullOrWhiteSpace(media.Title)) return;
            var cfg = _config.Get();
            var w = PanelWidgets.OnPagesFor(cfg, deviceId, "songinfo").FirstOrDefault(x => x.Bool("lookup") != false && TargetOf(x) == lyricsTarget);
            if (w is null || MediaService.Skips(w, media)) return;
            var (title, artist) = LyricsService.CleanQuery(media.Title, media.Artist);
            if (title.Length == 0) return;
            await Bundle(media, title, artist, deviceId, lyricsTarget, w.Bool("aiFallback") != false, MinGeniusChars(w), WriteInstructionsOf(w), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogInformation("song description: {Msg}", ex.Message);
        }
    }

    /// <summary>Fork: the widget's "Shortest Genius description shown" (characters, spaces and line breaks counted; 250 by
    /// default, 0 = any): a shorter one is left for Gemini to write a fuller one from.</summary>
    public const int DefaultMinGeniusChars = 250;
    public static int MinGeniusChars(WidgetConfig? w) => Math.Clamp(w?.Int("minGeniusChars") ?? DefaultMinGeniusChars, 0, 5000);

    /// <summary>Fork: the widget's "Extra instructions for Gemini" (used only when Gemini writes the description).</summary>
    public static string WriteInstructionsOf(WidgetConfig? w)
    {
        var s = (w?.Str("aiInstructions") ?? "").Trim();
        return s.Length > LyricsTranslator.MaxInstructions ? s[..LyricsTranslator.MaxInstructions] : s;
    }

    // one answer per song, language and fallback choice, however many widgets or endpoints ask at once
    private async Task<SongInfoResult> Bundle(MediaSnapshot media, string title, string artist, string? deviceId, string target, bool ai, int minChars, string asked, CancellationToken ct, bool prefetch = false)
    {
        var key = string.Join('\n', artist, title, target, ai, minChars).ToLowerInvariant() + "\n" + asked + (prefetch ? "\nprefetch" : "");
        Task<SongInfoResult> task;
        lock (_gate)
        {
            var now = _clock();
            if (_memory.TryGetValue(key, out var hit) && hit.Until > now) return hit.Result;
            if (!_pending.TryGetValue(key, out var running) || running.IsCompleted)
            {
                running = Task.Run(() => Load(key, media, title, artist, deviceId, target, ai, minChars, asked, prefetch));
                _pending[key] = running;
                _ = running.ContinueWith(done =>
                {
                    lock (_gate)
                        if (_pending.TryGetValue(key, out var listed) && listed == done) _pending.Remove(key);
                }, TaskScheduler.Default);
            }
            task = running;
        }
        return await task.WaitAsync(ct);
    }

    private async Task<SongInfoResult> Load(string key, MediaSnapshot media, string title, string artist, string? deviceId, string target, bool ai, int minChars = 0, string asked = "", bool prefetch = false)
    {
        var cfg = _config.Get();
        var token = cfg.Genius?.Token?.Trim();
        var tc = cfg.Translation;
        var hasGemini = !string.IsNullOrWhiteSpace(tc?.GeminiKey);
        if (string.IsNullOrEmpty(token) && !(ai && hasGemini)) return Remember(key, new SongInfoResult("none", Setup: true), 60_000);
        // fork: why each service gave nothing, for the widget to say (no song names, keys or tokens)
        var reasons = new List<SongReason>();
        try
        {
            GeniusSong? song = null;
            if (!string.IsNullOrEmpty(token))
            {
                long geniusQuiet;
                lock (_gate) geniusQuiet = Math.Max(0, _geniusQuietUntil - _clock());
                if (geniusQuiet > 0)
                {
                    // Genius failed a moment ago: this song waits for it (its answer decides what to show)
                    reasons.Add(new("genius", "resting"));
                    return Remember(key, new SongInfoResult("error") { Reasons = reasons, RetryInSec = Sec(geniusQuiet) }, geniusQuiet);
                }
                try
                {
                    song = await Genius(title, artist, token);
                    lock (_gate) _geniusFailures = 0;
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
                {
                    reasons.Add(SongReason.Of("genius", ex));
                    long rest;
                    lock (_gate)
                    {
                        _geniusFailures = Math.Min(_geniusFailures + 1, 16);
                        rest = Math.Min(FirstBackoffMs << (_geniusFailures - 1), MaxBackoffMs);
                        _geniusQuietUntil = Math.Max(_geniusQuietUntil, _clock() + rest);
                    }
                    return Fail(key, $"Genius: {ex.Message} ({ex.GetBaseException().Message})", reasons);
                }
                if (song is null) reasons.Add(new("genius", "notfound"));
                else if (song.Description is null) reasons.Add(new("genius", "nodesc"));
            }
            var text = song?.Description;
            // fork: a Genius description shorter than the widget's minimum says little: Gemini writes one instead, with it
            // as a note (and it is still shown, translated, when Gemini cannot)
            string? note = null;
            if (text is not null && minChars > 0 && text.Length < minChars && ai && hasGemini)
            {
                (note, text) = (text, null);
                reasons.Add(new("genius", "short"));
            }
            if (text is null && !(ai && hasGemini)) return Remember(key, new SongInfoResult("none", Source: "genius") { Reasons = reasons }, 6 * 3600_000L);
            // a description Gemini writes depends on the widget's extra instructions: other instructions, another answer
            var diskKey = DiskKey(target, text ?? (note is null ? "" : "short\n") + "ai\n" + artist + "\n" + title + (asked.Length > 0 ? "\n" + asked : ""));
            if (ReadDisk(diskKey) is { } saved) return Remember(key, saved, 24 * 3600_000L);
            // fork: off screen, Gemini waits until the widget is in view (a Genius description already in the language needs
            // nobody; with no Gemini key the free translators go on as usual). Not remembered: the real ask comes later
            if (prefetch && hasGemini && (text is null ? ai : !LyricsTranslator.LooksLike(text, target)))
                return new SongInfoResult("deferred");

            var lines = new List<string>();
            var access = new TranslatorAccess(null, tc?.GeminiKey, tc?.GeminiModel, GeminiBackupModel: tc?.GeminiBackupModel);
            // the lyrics go along when a Synced lyrics widget on this phone translates into the same language; a lyrics
            // widget that only looks them up gives them as context for a description Gemini writes
            var lyricWidgets = PanelWidgets.KeyedFor(cfg, deviceId, "lyrics").Where(x => x.W.Bool("lookup") == true).ToList();
            var lw = lyricWidgets.FirstOrDefault(x => LyricsTranslator.ModeOf(x.W) is not null && LyricsTranslator.TargetOf(x.W) == target);
            List<string>? context = null;
            if (lw.W is not null)
            {
                var found = await _lyrics.ForAsync(media, deviceId, lw.Key, CancellationToken.None);
                if (found.Status == "ok") lines = LyricsTranslator.LinesOf(found);
                access = new TranslatorAccess(lw.W.Str("translateEmail")?.Trim(), tc?.GeminiKey, tc?.GeminiModel, lw.W.Str("translateStyle"), tc?.GeminiBackupModel);
            }
            else if (text is null && lyricWidgets.Count > 0)
            {
                var found = await _lyrics.ForAsync(media, deviceId, lyricWidgets[0].Key, CancellationToken.None);
                if (found.Status == "ok") context = LyricsTranslator.LinesOf(found);
            }
            var ask = new DescriptionAsk(text, song?.Title ?? title, song?.Artist ?? artist, string.IsNullOrWhiteSpace(media.Album) ? null : media.Album.Trim()) { Lyrics = context, GeniusNote = note, Instructions = asked.Length > 0 ? asked : null };
            var desc = await _translator.DescribeAsync(lines, target, access, ask, CancellationToken.None);
            if (desc.Reasons is { } r1) reasons.AddRange(r1);
            var shortFallback = false;
            if (note is not null && desc.Status != "ok")
            {
                // Gemini could not write one: the short Genius description, translated as usual, with a note saying so
                shortFallback = true;
                text = note;
                desc = await _translator.DescribeAsync(lines, target, access, ask with { Text = text, GeniusNote = null }, CancellationToken.None);
                if (desc.Reasons is { } r2) reasons.AddRange(r2.Where(x => x.Source != "gemini" || !reasons.Any(y => y.Source == "gemini")));
            }
            if (desc.Status == "none") return Remember(key, new SongInfoResult("none", Source: "gemini") { Reasons = reasons }, 6 * 3600_000L);
            if (desc.Status != "ok") return Fail(key, "the description could not be translated or written", reasons);
            lock (_gate) _failures = 0;
            var result = new SongInfoResult("ok", Text: desc.Text, Source: text is null ? "gemini" : "genius", TranslatedBy: text is null ? null : desc.TranslatedBy);
            if (shortFallback)
            {
                // not kept on disk: Gemini is asked again later (soon when it failed, in 6 h when it knew nothing)
                var knewNothing = reasons.Any(x => x is { Source: "gemini", Code: "unknown" });
                return Remember(key, result with { ShortFallback = true, Reasons = reasons }, knewNothing ? 6 * 3600_000L : 30 * 60_000L);
            }
            // a Genius description translated by a backup is asked again (of Gemini) after an hour
            if (text is null || desc.TranslatedBy is null or "gemini" || !hasGemini) WriteDisk(diskKey, result with { Title = song?.Title ?? title, Artist = song?.Artist ?? artist });
            return Remember(key, result, desc.TranslatedBy is "google" or "mymemory" && hasGemini ? 3600_000L : 24 * 3600_000L);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException or KeyNotFoundException)
        {
            // no song names in the log: only why it failed
            return Fail(key, $"{ex.Message} ({ex.GetBaseException().Message})", reasons);
        }
    }

    private static int Sec(long ms) => (int)Math.Max(1, (ms + 999) / 1000);

    /// <summary>
    /// This song could not be described: it alone waits (1, 2, 4… minutes after failures in a row, at most 30) before it
    /// is asked again; another song is asked at once. Each service's own rest (Genius here, Gemini, Google and MyMemory in
    /// the translator) keeps a failing service from being asked meanwhile.
    /// </summary>
    private SongInfoResult Fail(string key, string why, IReadOnlyList<SongReason>? reasons = null)
    {
        _log.LogWarning("song description failed: {Msg}", why);
        long keep;
        lock (_gate)
        {
            _failures = Math.Min(_failures + 1, 6);
            keep = Math.Min(FirstBackoffMs << (_failures - 1), MaxBackoffMs);
        }
        return Remember(key, new SongInfoResult("error") { Reasons = reasons is { Count: > 0 } ? [.. reasons] : null, RetryInSec = Sec(keep) }, keep);
    }

    /// <summary>The song on Genius: a search by title and artist, the best hit, then the song's own page for its description.</summary>
    internal async Task<GeniusSong?> Genius(string title, string artist, string token)
    {
        var key = (artist + "\n" + title).ToLowerInvariant();
        lock (_gate)
            if (_genius.TryGetValue(key, out var hit) && hit.Until > _clock()) return hit.Song;
        // Genius's search finds nothing for "Song (feat. A, B) [From X: Original Score]": the bare title first, then the
        // whole one when that finds nothing
        long? id = null;
        foreach (var query in SearchTitles(title))
        {
            using var search = new HttpRequestMessage(HttpMethod.Get, $"{Host}/search?q={Uri.EscapeDataString((query + " " + artist).Trim())}");
            search.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res = await _http.SendAsync(search);
            if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Genius answered {(int)res.StatusCode}");
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            if ((id = BestHit(doc.RootElement, query, artist)) is not null) break;
        }
        GeniusSong? song = null;
        if (id is { } songId)
        {
            using var page = new HttpRequestMessage(HttpMethod.Get, $"{Host}/songs/{songId}?text_format=plain");
            page.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var res2 = await _http.SendAsync(page);
            if (!res2.IsSuccessStatusCode) throw new HttpRequestException($"Genius answered {(int)res2.StatusCode}");
            using var doc2 = JsonDocument.Parse(await res2.Content.ReadAsStringAsync());
            song = ParseSong(doc2.RootElement);
        }
        lock (_gate)
        {
            if (_genius.Count >= MemorySongs) _genius.Clear();
            _genius[key] = (song, _clock() + (song is null ? 30 * 60_000L : 6 * 3600_000L));
        }
        return song;
    }

    /// <summary>The titles to search Genius with: without bracketed extras ("(feat. …)", "[From …]", "(Remastered 2011)")
    /// and a " - Remastered…" or " - Live…" tail first, then the title as the player gave it.</summary>
    internal static List<string> SearchTitles(string title)
    {
        var bare = Regex.Replace(title, @"\s*[\(\[（【][^\)\]）】]*[\)\]）】]", " ");
        bare = Regex.Replace(bare, @"\s+-\s+.*\b(?:remaster(?:ed)?|live|version|mix|edit|mono|stereo|acoustic|demo|feat|ft|with)\b.*$", "", RegexOptions.IgnoreCase);
        bare = Regex.Replace(bare, @"\s+", " ").Trim();
        var list = new List<string>();
        if (bare.Length > 0) list.Add(bare);
        if (!string.Equals(bare, title.Trim(), StringComparison.OrdinalIgnoreCase)) list.Add(title.Trim());
        return list;
    }

    /// <summary>The id of the search hit that is this song: a song whose artist matches, the title matching best.</summary>
    internal static long? BestHit(JsonElement root, string title, string artist)
    {
        if (!root.TryGetProperty("response", out var r) || !r.TryGetProperty("hits", out var hits) || hits.ValueKind != JsonValueKind.Array) return null;
        var wantT = Fold(title);
        var wantA = Fold(artist);
        long? best = null;
        var bestScore = 0;
        foreach (var h in hits.EnumerateArray())
        {
            if (h.TryGetProperty("type", out var type) && type.GetString() != "song") continue;
            if (!h.TryGetProperty("result", out var s) || !s.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out var id)) continue;
            var t = Fold(s.TryGetProperty("title", out var te) ? te.GetString() : null);
            var a = Fold(s.TryGetProperty("artist_names", out var an) ? an.GetString()
                : s.TryGetProperty("primary_artist", out var pa) && pa.TryGetProperty("name", out var pn) ? pn.GetString() : null);
            var artistOk = wantA.Length == 0 || a.Contains(wantA) || (a.Length > 0 && wantA.Contains(a));
            if (!artistOk) continue;
            // the same title with its brackets too ("(Remix)", "(Live)") beats one that only matches without them
            var exact = FoldAll(s.TryGetProperty("title", out var raw) ? raw.GetString() : null) == FoldAll(title);
            var score = exact ? 4 : t == wantT ? 3 : t.StartsWith(wantT) || wantT.StartsWith(t) ? 2 : t.Contains(wantT) || wantT.Contains(t) ? 1 : 0;
            if (score > bestScore) { best = id; bestScore = score; }
        }
        return best;
    }

    /// <summary>The song from GET /songs/{id}?text_format=plain; "?" or an empty description counts as none.</summary>
    internal static GeniusSong? ParseSong(JsonElement root)
    {
        if (!root.TryGetProperty("response", out var r) || !r.TryGetProperty("song", out var s) || s.ValueKind != JsonValueKind.Object) return null;
        var plain = s.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty("plain", out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()?.Trim() : null;
        if (plain is null || plain.Trim('?', ' ', '.', '\n').Length == 0) plain = null;
        var artist = s.TryGetProperty("artist_names", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString()
            : s.TryGetProperty("primary_artist", out var pa) && pa.TryGetProperty("name", out var pn) ? pn.GetString() : null;
        return new GeniusSong(s.TryGetProperty("id", out var id) && id.TryGetInt64(out var n) ? n : 0,
            s.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "", artist ?? "",
            s.TryGetProperty("url", out var u) ? u.GetString() : null, plain);
    }

    // lower case, no accents, letters and digits only; "(feat. X)" and such dropped
    private static string Fold(string? s) => FoldAll(System.Text.RegularExpressions.Regex.Replace(s ?? "", @"\s*[\(\[][^\)\]]*[\)\]]", ""));

    private static string FoldAll(string? text)
    {
        text ??= "";
        var sb = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    private SongInfoResult Remember(string key, SongInfoResult result, long keep)
    {
        lock (_gate)
        {
            var now = _clock();
            foreach (var gone in _memory.Where(kv => kv.Value.Until <= now).Select(kv => kv.Key).ToList()) _memory.Remove(gone);
            if (_memory.Count >= MemorySongs && !_memory.ContainsKey(key))
                foreach (var old in _memory.OrderBy(kv => kv.Value.Until).Take(_memory.Count - MemorySongs + 1).Select(kv => kv.Key).ToList())
                    _memory.Remove(old);
            _memory[key] = (result, now + keep);
        }
        return result;
    }

    private static string DiskKey(string target, string source) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToLowerInvariant() + "\n" + source)))[..32].ToLowerInvariant();

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private SongInfoResult? ReadDisk(string key)
    {
        if (_cacheDir is null) return null;
        try
        {
            var file = Path.Combine(_cacheDir, key + ".json");
            if (!File.Exists(file)) return null;
            return JsonSerializer.Deserialize<SongInfoResult>(File.ReadAllText(file), JsonOpts) is { Status: "ok" } saved ? saved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void WriteDisk(string key, SongInfoResult result)
    {
        if (_cacheDir is null) return;
        try
        {
            Directory.CreateDirectory(_cacheDir);
            var tmp = Path.Combine(_cacheDir, key + ".tmp");
            File.WriteAllText(tmp, JsonSerializer.Serialize(result, JsonOpts)); // fork: with the song's name, for Settings' list
            File.Move(tmp, Path.Combine(_cacheDir, key + ".json"), overwrite: true);
            // fork: every song is kept (the user's choice): a few KB each
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogInformation("song description: could not keep it on disk ({Msg})", ex.Message);
        }
    }

    /// <summary>Fork: Settings › Saved lyrics and descriptions: the descriptions kept on disk, newest first (a file written
    /// before the song's name was kept has none: its text's start stands in).</summary>
    public List<SavedSongInfo> Saved()
    {
        var list = new List<SavedSongInfo>();
        if (_cacheDir is null || !Directory.Exists(_cacheDir)) return list;
        foreach (var f in new DirectoryInfo(_cacheDir).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc))
        {
            SongInfoResult? r = null;
            try { r = JsonSerializer.Deserialize<SongInfoResult>(File.ReadAllText(f.FullName), JsonOpts); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            var text = r?.Text ?? "";
            list.Add(new SavedSongInfo(Path.GetFileNameWithoutExtension(f.Name), r?.Title, r?.Artist, r?.Source, r?.TranslatedBy,
                text.Length > 90 ? text[..90].TrimEnd() + "…" : text, new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
        }
        return list;
    }

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex SavedKey();

    /// <summary>Fork: forgets descriptions (all, one by its key, or every one of a song) on disk and in memory, so the next
    /// play looks the song up again. Returns how many files went.</summary>
    public int Forget(string? key = null, string? title = null, string? artist = null)
    {
        lock (_gate) { _memory.Clear(); _genius.Clear(); }
        if (_cacheDir is null || !Directory.Exists(_cacheDir)) return 0;
        if (key is not null && !SavedKey().IsMatch(key)) return 0;
        var n = 0;
        foreach (var f in new DirectoryInfo(_cacheDir).GetFiles(key is null ? "*.json" : key + ".json"))
        {
            if (title is not null)
            {
                SongInfoResult? r = null;
                try { r = JsonSerializer.Deserialize<SongInfoResult>(File.ReadAllText(f.FullName), JsonOpts); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
                if (r is null || !SameSong(r.Title, r.Artist, title, artist)) continue;
            }
            try { f.Delete(); n++; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return n;
    }

    private static bool SameSong(string? savedTitle, string? savedArtist, string title, string? artist)
    {
        var st = FoldAll(savedTitle);
        var t = FoldAll(title);
        if (st.Length == 0 || t.Length == 0 || !(st == t || st.StartsWith(t) || t.StartsWith(st))) return false;
        var sa = FoldAll(savedArtist);
        var a = FoldAll(artist);
        return sa.Length == 0 || a.Length == 0 || sa.Contains(a) || a.Contains(sa);
    }

    public void Dispose() => _http.Dispose();
}
