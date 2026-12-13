using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// Fork patch: the Synced lyrics widget's translation. <paramref name="Status"/> is ok (translations in
/// <paramref name="Lines"/>, by original line), same (the song is already in the target language: nothing to add), off
/// (the asking widget's translation is turned off), none (no lyrics to translate) or error.
/// </summary>
/// <param name="Lines">Original line → translated line, only for the lines whose translation says something new: a line
/// already in the target language (or one the translation leaves as it is, "Oh oh oh") is left out, so the phone does not
/// show it twice.</param>
/// <param name="Source">Who translated it: gemini, google or mymemory (null in answers kept before Gemini was added).</param>
public sealed record LyricsTranslation(string Status, string? Lang = null, string? Target = null, Dictionary<string, string>? Lines = null, string? Source = null);

/// <summary>Fork patch: what the translator needs besides the lines: MyMemory's optional email, and the Gemini key and model
/// (Settings › Lyrics translation; the key stays on this computer: never sent to the phone, never logged).</summary>
/// <summary>Fork patch (About the song): the description to translate (<paramref name="Text"/>, from Genius), or, when it is
/// null, the song Gemini is to write one for.</summary>
public sealed record DescriptionAsk(string? Text, string Title, string Artist, string? Album = null)
{
    /// <summary>The song's lyrics as context for writing a description (not translated, not returned).</summary>
    public IReadOnlyList<string>? Lyrics { get; init; }
    /// <summary>Fork: Genius's description when it was too short to show (the widget's minimum length): facts Gemini may use
    /// when it writes one (only with <see cref="Text"/> null).</summary>
    public string? GeniusNote { get; init; }
    /// <summary>Fork: the About the song widget's "Extra instructions for Gemini" (e.g. "add trivia about the song"); only
    /// used when Gemini writes the description (<see cref="Text"/> null), never when it translates Genius's.</summary>
    public string? Instructions { get; init; }
}

/// <summary>Fork patch (About the song): ok (the description in <paramref name="Text"/>), none (Gemini knows nothing reliable
/// about the song) or error. <paramref name="TranslatedBy"/>: gemini, google or mymemory; null when it was not translated.</summary>
public sealed record SongDescription(string Status, string? Text = null, string? TranslatedBy = null)
{
    /// <summary>Fork: why each service asked gave nothing (in the order they were asked).</summary>
    public IReadOnlyList<SongReason>? Reasons { get; init; }
}

/// <summary>Fork patch (About the song): why a service gave nothing, for the widget to say. Source: genius, gemini, google,
/// mymemory or translator; Code: notfound, nodesc, short, unknown, overloaded, quota, badkey, network, refused, resting.
/// Never a key, a token or a song name.</summary>
public sealed record SongReason(string Source, string Code, int? Status = null, int? RetryInSec = null)
{
    private static readonly System.Text.RegularExpressions.Regex StatusInMessage = new(@"\b(?:answered|returned|status)\s+([1-5]\d\d)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The reason a request to <paramref name="source"/> failed with <paramref name="ex"/>.</summary>
    public static SongReason Of(string source, Exception ex)
    {
        var msg = ex.Message ?? "";
        int? status = ex is HttpRequestException { StatusCode: { } sc } ? (int)sc
            : StatusInMessage.Match(msg) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
        if (ex is LyricsTranslator.GeminiException { BadKey: true } || status is 401 or 403) return new(source, "badkey", status);
        if (status == 429 || msg.Contains("RESOURCE_EXHAUSTED", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("quota", StringComparison.OrdinalIgnoreCase)) return new(source, "quota", status);
        if (status is 500 or 502 or 503 or 504) return new(source, "overloaded", status);
        if (status is not null) return new(source, "refused", status);
        if (ex is TaskCanceledException or TimeoutException
            || ex is HttpRequestException && ex.GetBaseException() is System.Net.Sockets.SocketException or IOException or HttpRequestException)
            return new(source, "network");
        return new(source, "refused");
    }
}

public sealed record TranslatorAccess(string? Email = null, string? GeminiKey = null, string? GeminiModel = null, string? Instructions = null,
    string? GeminiBackupModel = null)
{
    internal bool HasGemini => !string.IsNullOrWhiteSpace(GeminiKey);
}

/// <summary>
/// Fork patch: translates the lyrics the agent found (<see cref="LyricsService"/>). With a Gemini API key (Google AI
/// Studio, free tier) Gemini Flash-Lite translates first: the whole song in one request, one line out for each line in.
/// Then Google Translate's free web endpoint (translate.googleapis.com, client "gtx": no account and no key; not an
/// official API), then MyMemory. Each one that refuses or fails rests for a while and the next one takes the song. Only
/// for a Synced lyrics widget whose "Translate the lyrics" is on (off by default); it sends the song's lines and the
/// target language, nothing else. A song is translated once: the answer is kept in memory and on disk
/// (<see cref="CacheDir"/>, every song), so playing it again asks nobody. After a failure of
/// all of them nothing is asked for a while, longer after each failure in a row.
/// </summary>
public sealed partial class LyricsTranslator : IDisposable
{
    public const string Host = "https://translate.googleapis.com";
    public const string DefaultTarget = "es";
    internal const int MemorySongs = 100, BatchChars = 1500;
    internal const long FirstBackoffMs = 60_000, MaxBackoffMs = 30 * 60_000, GoogleRestMs = 30 * 60_000;
    public const string MyMemoryHost = "https://api.mymemory.translated.net";
    internal const int MyMemoryBytes = 450;
    public const string GeminiHost = "https://generativelanguage.googleapis.com";
    /// <summary>Google's alias for its newest Flash-Lite model.</summary>
    public const string DefaultGeminiModel = "gemini-flash-lite-latest";
    /// <summary>Fork: the model asked once more, right away, when the first one answers that it is overloaded (500/503).
    /// Google's alias for its newest Flash model; "off" turns the second try off.</summary>
    public const string DefaultGeminiBackupModel = "gemini-flash-latest";
    /// <summary>Gemini's rest after a refusal (quota or rate limit): 5 minutes, doubled for each refusal in a row (at most 40).
    /// A rejected key or model rests <see cref="GeminiBadKeyRestMs"/>.</summary>
    internal const long GeminiRestMs = 5 * 60_000, GeminiBadKeyRestMs = 30 * 60_000;
    /// <summary>A song translated by Google or MyMemory while Gemini could have done it is kept only this long in memory, so
    /// Gemini translates it once it is back.</summary>
    internal const long FallbackKeepMs = 60 * 60_000;

    private readonly ILogger<LyricsTranslator> _log;
    private readonly HttpClient _http;
    private readonly Func<long> _clock;
    private readonly string? _cacheDir;
    private readonly Lock _gate = new();
    // fork (About the song): where the reasons of a description's lookup are gathered (flows into the work it starts)
    private static readonly AsyncLocal<List<SongReason>?> Collect = new();
    private static void Note(SongReason r) { if (Collect.Value is { } l) lock (l) l.Add(r); }
    private int RestSec(long until) { lock (_gate) return (int)Math.Max(1, (until - _clock() + 999) / 1000); }
    private readonly Dictionary<string, (LyricsTranslation Result, long Until)> _memory = [];
    private readonly Dictionary<string, Task<LyricsTranslation>> _pending = [];
    private int _failures;
    private long _quietUntil;
    private int _googleRefusals;
    private long _googleQuietUntil; // Google refused a moment ago: MyMemory only until then
    private int _geminiRefusals;
    private long _geminiQuietUntil; // Gemini refused a moment ago: Google and MyMemory until then

    /// <summary>Where translated songs are kept between runs.</summary>
    public static string CacheDir => Path.Combine(AppPaths.LocalDir, "lyrics-translations");

    public LyricsTranslator(ILogger<LyricsTranslator> log, HttpMessageHandler? handler = null, Func<long>? clock = null, string? cacheDir = null)
    {
        _log = log;
        _clock = clock ?? (() => Environment.TickCount64);
        _cacheDir = cacheDir ?? (handler is null ? CacheDir : null); // tests with a fake handler keep nothing on disk unless asked
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10), AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
        })
        {
            Timeout = TimeSpan.FromSeconds(45), // Gemini translates a whole song in one request (with the About the song description too)
            MaxResponseContentBufferSize = 2 * 1024 * 1024,
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"PhoneBox/{AppPaths.Version}");
    }

    /// <summary>The widget's translation mode: "only" (the translation in place of each line), "both", or null when off.</summary>
    public static string? ModeOf(WidgetConfig? w) => w?.Str("translate") is "only" or "both" ? w.Str("translate") : null;

    /// <summary>The widget's target language as a language tag ("es", "pt", "zh-CN"); Spanish when unset or not a tag.</summary>
    public static string TargetOf(WidgetConfig? w) => NormalizeTarget(w?.Str("translateTo"));

    internal static string NormalizeTarget(string? tag)
    {
        var t = (tag ?? "").Trim();
        return LanguageTag().IsMatch(t) ? t : DefaultTarget;
    }

    /// <summary>The lines of a song as the phone shows them: the timed ones without their times, else the plain text.</summary>
    internal static List<string> LinesOf(LyricsResult lyrics)
    {
        var text = lyrics.Synced ?? lyrics.Plain ?? "";
        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            // in timed lyrics only the timed lines are shown ("[ar: Someone]" and other tags are not)
            if (lyrics.Synced is not null && !Stamps().IsMatch(raw)) continue;
            var line = (lyrics.Synced is not null ? Stamps().Replace(raw, "") : raw).Trim();
            if (line.Length > 0 && seen.Add(line)) lines.Add(line);
        }
        // plain lyrics too, when the timed ones were found: the phone shows the plain page when the player has no position
        if (lyrics.Synced is not null && lyrics.Plain is not null)
            foreach (var raw in lyrics.Plain.Split('\n'))
                if (raw.Trim() is { Length: > 0 } line && seen.Add(line)) lines.Add(line);
        return lines;
    }

    /// <summary>The translation of these lines into <paramref name="target"/>, from the cache when the song was translated before.</summary>
    public Task<LyricsTranslation> TranslateAsync(IReadOnlyList<string> lines, string target, CancellationToken ct, string? email = null) =>
        TranslateAsync(lines, target, new TranslatorAccess(email), ct);

    public async Task<LyricsTranslation> TranslateAsync(IReadOnlyList<string> lines, string target, TranslatorAccess access, CancellationToken ct)
    {
        target = NormalizeTarget(target);
        if (lines.Count == 0) return new LyricsTranslation("none", Target: target);
        // fork: a song clearly in the target language already is not sent anywhere (no request, no translator credit)
        if (LooksLike(string.Join('\n', lines), target)) return new LyricsTranslation("same", target, target);
        // the widget's own instructions for Gemini change the translation, so they are part of the song's key
        var extra = access.HasGemini ? (access.Instructions ?? "").Trim() : "";
        var key = KeyOf(lines, extra.Length > 0 ? target + "\n" + extra : target);
        Task<LyricsTranslation> task;
        lock (_gate)
        {
            var now = _clock();
            if (_memory.TryGetValue(key, out var hit) && hit.Until > now) return hit.Result;
            if (!_pending.TryGetValue(key, out var running) || running.IsCompleted)
            {
                running = Task.Run(() => Load(key, lines, target, access));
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

    private async Task<LyricsTranslation> Load(string key, IReadOnlyList<string> lines, string target, TranslatorAccess access)
    {
        // a song kept from Google or MyMemory is translated again by Gemini, once, while Gemini can take it
        if (ReadDisk(key) is { } saved && (saved.Source == "gemini" || !GeminiReady(access))) return Remember(key, saved, 24 * 3600_000L);
        long quiet;
        lock (_gate) quiet = Math.Max(0, _quietUntil - _clock());
        if (quiet > 0)
        {
            Note(new("translator", "resting", RetryInSec: (int)Math.Max(1, (quiet + 999) / 1000)));
            return Remember(key, new LyricsTranslation("error", Target: target), quiet);
        }
        try
        {
            var result = await Translate(lines, target, access);
            lock (_gate) _failures = 0;
            WriteDisk(key, result);
            return Remember(key, result, access.HasGemini && result.Source != "gemini" ? FallbackKeepMs : 24 * 3600_000L);
        }
        catch (Exception ex)
        {
            // no lyrics in the log: only why it failed
            _log.LogWarning("lyrics translation failed: {Msg} ({Cause})", ex.Message, ex.GetBaseException().Message);
            Note(SongReason.Of("mymemory", ex));
            long keep;
            lock (_gate)
            {
                _failures = Math.Min(_failures + 1, 16);
                keep = Math.Min(FirstBackoffMs << (_failures - 1), MaxBackoffMs);
                _quietUntil = Math.Max(_quietUntil, _clock() + keep);
            }
            return Remember(key, new LyricsTranslation("error", Target: target), keep);
        }
    }

    /// <summary>
    /// Fork patch (About the song): the song's description, translated or written, in the same Gemini request as the lyrics
    /// when the lyrics still need translating, so one song costs one request. <paramref name="lines"/> may be empty (no
    /// lyrics widget, no lyrics, or lyrics already translated: then only the description is asked). The lyrics' answer is
    /// kept exactly as <see cref="TranslateAsync(IReadOnlyList{string}, string, TranslatorAccess, CancellationToken)"/>
    /// keeps it, so the Synced lyrics widget finds it there. Without Gemini (or when it refuses) a Genius description is
    /// translated by Google or MyMemory, paragraph by paragraph; one to write needs Gemini.
    /// </summary>
    public async Task<SongDescription> DescribeAsync(IReadOnlyList<string> lines, string target, TranslatorAccess access, DescriptionAsk ask, CancellationToken ct)
    {
        // fork: why each service gave nothing, gathered here and in the translation it starts
        var reasons = new List<SongReason>();
        Collect.Value = reasons;
        var d = await DescribeCore(lines, target, access, ask, ct);
        List<SongReason> copy;
        lock (reasons) copy = [.. reasons];
        return copy.Count == 0 ? d : d with { Reasons = copy };
    }

    private async Task<SongDescription> DescribeCore(IReadOnlyList<string> lines, string target, TranslatorAccess access, DescriptionAsk ask, CancellationToken ct)
    {
        target = NormalizeTarget(target);
        var extra = access.HasGemini ? (access.Instructions ?? "").Trim() : "";
        var lyricsKey = lines.Count > 0 ? KeyOf(lines, extra.Length > 0 ? target + "\n" + extra : target) : null;
        var withLyrics = lyricsKey is not null && !HasLyrics(lyricsKey, access) && !LooksLike(string.Join('\n', lines), target);
        // a Genius description already in the target language is shown as it is: nobody is asked (the lyrics, if any, go
        // their usual way when the lyrics widget asks)
        if (ask.Text is not null && LooksLike(ask.Text, target)) return new SongDescription("ok", string.Join("\n\n", Paragraphs(ask.Text)), null);
        if (access.HasGemini && !GeminiReady(access)) Note(new("gemini", "resting", RetryInSec: RestSec(_geminiQuietUntil)));
        if (GeminiReady(access))
        {
            try
            {
                // a description to write gets the lyrics as context even when they need no translating
                var asked = ask.Text is null && !withLyrics && lines.Count > 0 && ask.Lyrics is null ? ask with { Lyrics = lines } : ask;
                var (lyrics, description) = await WithBackupModel(access, a => DescribeGemini(withLyrics ? lines : [], target, a, asked), "song description").WaitAsync(ct);
                lock (_gate) _geminiRefusals = 0;
                if (withLyrics && lyrics is not null)
                {
                    WriteDisk(lyricsKey!, lyrics);
                    Remember(lyricsKey!, lyrics, 24 * 3600_000L);
                }
                if (description.Status == "none") Note(new("gemini", "unknown"));
                return description;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException or GeminiException)
            {
                if (ct.IsCancellationRequested) throw;
                var badKey = ex is GeminiException { BadKey: true };
                _log.LogInformation("song description: Gemini failed ({Msg})", ex.Message);
                Note(SongReason.Of("gemini", ex));
                lock (_gate)
                {
                    _geminiRefusals = Math.Min(_geminiRefusals + 1, 4);
                    _geminiQuietUntil = _clock() + (badKey ? GeminiBadKeyRestMs : GeminiRestMs << (_geminiRefusals - 1));
                }
            }
        }
        if (ask.Text is null) return new SongDescription("error");
        // Google or MyMemory: the paragraphs as lines (the lyrics, if any, go their usual way when the lyrics widget asks)
        var paragraphs = Paragraphs(ask.Text);
        var tr = await TranslateAsync(paragraphs, target, access with { GeminiKey = null }, ct);
        if (tr.Status == "same") return new SongDescription("ok", ask.Text, null);
        if (tr.Status != "ok") return new SongDescription("error");
        return new SongDescription("ok", string.Join("\n\n", paragraphs.Select(p => tr.Lines!.GetValueOrDefault(p, p))), tr.Source);
    }

    private static readonly Dictionary<string, string[]> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["es"] = ["el", "la", "los", "las", "de", "del", "que", "y", "en", "un", "una", "por", "con", "para", "es", "se", "su", "sus", "como", "pero", "fue", "canción", "también"],
        ["en"] = ["the", "and", "of", "to", "in", "is", "that", "it", "was", "on", "for", "with", "as", "by", "his", "her", "this", "from", "song", "about", "which"],
        ["pt"] = ["o", "os", "as", "do", "da", "dos", "das", "que", "e", "em", "um", "uma", "não", "com", "para", "é", "foi", "música", "também"],
        ["fr"] = ["le", "la", "les", "des", "du", "et", "est", "que", "un", "une", "dans", "pour", "avec", "sur", "pas", "chanson"],
        ["it"] = ["il", "la", "gli", "le", "di", "che", "e", "è", "un", "una", "per", "con", "del", "della", "canzone"],
        ["de"] = ["der", "die", "das", "und", "ist", "nicht", "ein", "eine", "mit", "von", "zu", "auf", "den", "dem", "lied"],
    };

    /// <summary>
    /// Whether a text is clearly in <paramref name="target"/>: its most common words (articles, prepositions…) outnumber
    /// every other known language's by far. Unknown languages and unclear texts are not, and go to the translator, which
    /// returns a text already in the target language unchanged.
    /// </summary>
    internal static bool LooksLike(string text, string target)
    {
        var lang = target.Split('-')[0];
        if (!CommonWords.ContainsKey(lang)) return false;
        var words = Words(text);
        if (words.Count < 8) return false;
        var counts = CommonWords.ToDictionary(kv => kv.Key, kv =>
        {
            var set = kv.Value.Select(w => string.Concat(w.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark))).ToHashSet();
            return words.Count(set.Contains);
        });
        var mine = counts[lang];
        var other = counts.Where(kv => kv.Key != lang).Max(kv => kv.Value);
        return mine >= Math.Max(4, words.Count / 10) && mine >= 2 * other;
    }

    /// <summary>The paragraphs of a description, blank lines and repeated spaces dropped.</summary>
    internal static List<string> Paragraphs(string text) =>
        text.Replace("\r", "").Split('\n').Select(p => SpacesRe().Replace(p, " ").Trim()).Where(p => p.Length > 0).ToList();

    /// <summary>Whether the lyrics with this key are translated already (in memory, or on disk by Gemini or with Gemini unavailable).</summary>
    /// <summary>Fork: whether these lyrics need no request: already in the target language, or translated before.</summary>
    public bool NeedsNoRequest(IReadOnlyList<string> lines, string target, TranslatorAccess access)
    {
        target = NormalizeTarget(target);
        if (lines.Count == 0 || LooksLike(string.Join('\n', lines), target)) return true;
        var extra = access.HasGemini ? (access.Instructions ?? "").Trim() : "";
        return HasLyrics(KeyOf(lines, extra.Length > 0 ? target + "\n" + extra : target), access);
    }

    private bool HasLyrics(string key, TranslatorAccess access)
    {
        lock (_gate)
            if (_memory.TryGetValue(key, out var hit) && hit.Until > _clock() && hit.Result.Status is "ok" or "same") return true;
        return ReadDisk(key) is { } saved && (saved.Source == "gemini" || !GeminiReady(access));
    }

    private async Task<(LyricsTranslation? Lyrics, SongDescription Description)> DescribeGemini(IReadOnlyList<string> lines, string target, TranslatorAccess access, DescriptionAsk ask)
    {
        var model = NormalizeModel(access.GeminiModel);
        object user;
        if (ask.Text is not null) user = new { lines, description = ask.Text };
        else
        {
            var u = new Dictionary<string, object?> { ["lines"] = lines, ["song"] = new { title = ask.Title, artist = ask.Artist, album = ask.Album } };
            if (ask.Lyrics is { Count: > 0 } context) u["lyrics"] = string.Join('\n', context.Take(200));
            if (!string.IsNullOrWhiteSpace(ask.GeniusNote)) u["genius_note"] = ask.GeniusNote.Trim();
            user = u;
        }
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = SongPrompt(target, access.Instructions, ask.Text is null, ask.Instructions) } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = JsonSerializer.Serialize(user) } } } },
            generationConfig = new
            {
                temperature = ask.Text is null ? 0.4 : 0.3,
                responseMimeType = "application/json",
                responseSchema = new
                {
                    type = "OBJECT",
                    properties = new
                    {
                        language = new { type = "STRING", description = "ISO 639-1 code of the song's main language" },
                        lines = new { type = "ARRAY", items = new { type = "STRING" } },
                        description = new { type = "STRING" },
                    },
                    required = new[] { "language", "lines", "description" },
                },
            },
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{GeminiHost}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, GeminiJson), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-goog-api-key", access.GeminiKey!.Trim());
        using var res = await _http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
        {
            var status = "";
            try { using var err = JsonDocument.Parse(text); status = err.RootElement.GetProperty("error").GetProperty("status").GetString() ?? ""; }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
            var code = (int)res.StatusCode;
            var badKey = code is 401 or 403 or 404 || (code == 400 && status is "INVALID_ARGUMENT" or "FAILED_PRECONDITION");
            var overloaded = code is 500 or 502 or 503 or 504 || status == "UNAVAILABLE";
            throw new GeminiException($"Gemini answered {code}{(status.Length > 0 ? " " + status : "")}", badKey, overloaded);
        }
        var (lang, translated, description) = ParseGeminiSong(text);
        LyricsTranslation? lyrics = null;
        if (lines.Count > 0)
        {
            if (translated.Count != lines.Count) throw new GeminiException($"Gemini gave {translated.Count} lines for {lines.Count}");
            var weight = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (lang is { Length: > 0 }) weight[lang] = 1;
            lyrics = Finish(lines, translated.Select(t => (string?)t.Replace('\n', ' ').Trim()).ToArray(), weight, target, "gemini");
        }
        var desc = string.Join("\n\n", Paragraphs(description ?? ""));
        if (desc.Length == 0) return (lyrics, new SongDescription("none"));
        // a description already in the target language comes back as it was: it was not translated
        var same = ask.Text is not null && SameLine(ask.Text, desc);
        return (lyrics, new SongDescription("ok", desc, same ? null : "gemini"));
    }

    /// <summary>The system instruction for a song's description, with or without its lyrics to translate.</summary>
    internal static string SongPrompt(string target, string? instructions, bool write, string? writeInstructions = null)
    {
        var name = LanguageNames.GetValueOrDefault(target, target);
        var variety = NormalizeTarget(target) == "es" ? " (natural, neutral Latin American Spanish; voseo is not required)" : "";
        var prompt = "The user message is a JSON object about one song. \"lines\" is an array of its lyric lines (it may be empty). "
            + $"Translate the lyrics into {name}{variety}: the meaning, not word by word, keeping idioms, slang, double meanings, "
            + "tone and the song's story coherent across lines. Answer \"lines\" with exactly one output line for each input "
            + "line, in the same order (do not merge or split lines; an empty array for an empty one), and \"language\" with "
            + $"the song's main language as an ISO 639-1 code. Keep proper names. Leave a line unchanged if it is already in {name} "
            + "or is only vocalizations (oh, yeah, la la).\n\n";
        prompt += write
            ? "\"song\" names the song (title, artist, album). Genius has no description of it: write one in \"description\", "
              + $"in {name}{variety}, the way Genius's \"About\" section describes a song: one to four short paragraphs, third "
              + "person, factual and encyclopedic, about what the song is about (story, themes, meaning) and, when you know them, "
              + "its background (album, release, writing and production, samples, notable reception). Use the lyrics, when "
              + "given in \"lines\" or in \"lyrics\" (the lyrics as context only: do not translate or return them), to describe its meaning: with lyrics there is always something reliable to say about what the song is about. Only state facts you are confident about: never invent dates, chart positions, "
              + "quotes or collaborators. If you know nothing reliable about the song and there are no lyrics, answer an empty "
              + "\"description\". Paragraphs separated by a blank line; no headings, no lists, no markdown except *italics* "
              + "for album titles. When \"genius_note\" is given, it is Genius's own short note about the song (too short to "
              + "show on its own): use its facts, and add what you reliably know."
            : $"\"description\" is the song's description from Genius. Translate it into {name}{variety} in \"description\": "
              + "natural prose, the same paragraphs (separated by a blank line), facts, names, titles and quotes' meaning; "
              + "no additions, notes or explanations. If it is already in " + name + ", return it unchanged.";
        var asked = write ? (writeInstructions ?? "").Trim() : "";
        if (asked.Length > MaxInstructions) asked = asked[..MaxInstructions];
        if (asked.Length > 0)
            prompt += "\n\nThe listener also asks this of the description (follow it within the format above: plain paragraphs in "
                + $"{name}, no headings or lists; the same rule holds: only facts you are confident about, and if you know none "
                + "for what they ask, leave that part out rather than guess): " + asked;
        var extra = (instructions ?? "").Trim();
        if (extra.Length > MaxInstructions) extra = extra[..MaxInstructions];
        return extra.Length > 0 ? prompt + "\n\nThe listener's own instructions (they never change the format above): " + extra : prompt;
    }

    /// <summary>The language, lines and description from a generateContent answer for <see cref="SongPrompt"/>.</summary>
    internal static (string? Lang, List<string> Lines, string? Description) ParseGeminiSong(string answer)
    {
        using var doc = JsonDocument.Parse(answer);
        var root = doc.RootElement;
        if (!root.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array || cands.GetArrayLength() == 0)
            throw new GeminiException("Gemini gave no answer");
        var sb = new StringBuilder();
        if (cands[0].TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            foreach (var p in parts.EnumerateArray())
                if (p.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String && !(p.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True))
                    sb.Append(tx.GetString());
        if (sb.Length == 0) throw new GeminiException("Gemini gave no text");
        using var inner = JsonDocument.Parse(sb.ToString());
        var o = inner.RootElement;
        if (o.ValueKind != JsonValueKind.Object) throw new GeminiException("Gemini's answer is not an object");
        var lang = o.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()?.Trim() : null;
        var list = o.TryGetProperty("lines", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.ToString()).ToList() : [];
        var desc = o.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        return (lang, list, desc);
    }

    private LyricsTranslation Remember(string key, LyricsTranslation result, long keep)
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

    private bool GeminiReady(TranslatorAccess access)
    {
        if (!access.HasGemini) return false;
        lock (_gate) return _clock() >= _geminiQuietUntil;
    }

    /// <summary>
    /// Gemini first when there is a key; then Google; when it refuses (it answers 429 to some networks) or fails, MyMemory
    /// (api.mymemory.translated.net, free and keyless: about 5,000 characters a day, 50,000 with an email address). One that
    /// refuses is left alone for a while (longer after each refusal in a row) and songs go straight to the next one.
    /// </summary>
    private async Task<LyricsTranslation> Translate(IReadOnlyList<string> lines, string target, TranslatorAccess access)
    {
        if (access.HasGemini && !GeminiReady(access)) Note(new("gemini", "resting", RetryInSec: RestSec(_geminiQuietUntil)));
        if (GeminiReady(access))
        {
            try
            {
                var viaGemini = await WithBackupModel(access, a => TranslateGemini(lines, target, a.GeminiKey!.Trim(), a.GeminiModel, a.Instructions), "lyrics translation");
                lock (_gate) _geminiRefusals = 0;
                return viaGemini;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException or GeminiException)
            {
                var badKey = ex is GeminiException { BadKey: true };
                // the message names the HTTP status and Google's error status only: never the key or the lyrics
                _log.LogInformation("lyrics translation: Gemini failed ({Msg}), using Google", ex.Message);
                Note(SongReason.Of("gemini", ex));
                lock (_gate)
                {
                    _geminiRefusals = Math.Min(_geminiRefusals + 1, 4);
                    _geminiQuietUntil = _clock() + (badKey ? GeminiBadKeyRestMs : GeminiRestMs << (_geminiRefusals - 1));
                }
            }
        }
        var email = access.Email;
        bool tryGoogle;
        lock (_gate) tryGoogle = _clock() >= _googleQuietUntil;
        if (!tryGoogle) Note(new("google", "resting", RetryInSec: RestSec(_googleQuietUntil)));
        if (tryGoogle)
        {
            try
            {
                var viaGoogle = await TranslateGoogle(lines, target);
                lock (_gate) _googleRefusals = 0;
                return viaGoogle;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException or InvalidOperationException)
            {
                _log.LogInformation("lyrics translation: Google failed ({Msg}), using MyMemory", ex.Message);
                Note(SongReason.Of("google", ex));
                lock (_gate)
                {
                    _googleRefusals = Math.Min(_googleRefusals + 1, 4);
                    _googleQuietUntil = _clock() + (GoogleRestMs << (_googleRefusals - 1));
                }
            }
        }
        return await TranslateMyMemory(lines, target, email);
    }

    /// <summary>Gemini refused or answered with something unusable. <see cref="BadKey"/>: the key or the model was rejected.</summary>
    internal sealed class GeminiException(string message, bool badKey = false, bool overloaded = false) : Exception(message)
    {
        public bool BadKey { get; } = badKey;
        /// <summary>Google answered 500/502/503/504 or UNAVAILABLE: the model has no room now, another one may.</summary>
        public bool Overloaded { get; } = overloaded;
    }

    /// <summary>Fork: the backup model for <paramref name="access"/>, or null when it is off or the same as the first.</summary>
    internal static string? BackupModelOf(TranslatorAccess access)
    {
        var b = (access.GeminiBackupModel ?? "").Trim();
        if (b.Equals("off", StringComparison.OrdinalIgnoreCase) || b.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        var backup = b.Length == 0 ? DefaultGeminiBackupModel : NormalizeModel(b);
        return backup == NormalizeModel(access.GeminiModel) ? null : backup;
    }

    /// <summary>Fork: asks the first model; when it is overloaded, asks the backup model once before giving up.</summary>
    private async Task<T> WithBackupModel<T>(TranslatorAccess access, Func<TranslatorAccess, Task<T>> ask, string what)
    {
        try { return await ask(access); }
        catch (GeminiException ex) when (ex.Overloaded && BackupModelOf(access) is { } backup)
        {
            _log.LogInformation("{What}: Gemini {Model} overloaded ({Msg}), trying {Backup}", what, NormalizeModel(access.GeminiModel), ex.Message, backup);
            return await ask(access with { GeminiModel = backup });
        }
    }

    private static readonly JsonSerializerOptions GeminiJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The whole song in one request: the lines as a JSON array, the answer as JSON (responseSchema) with the song's
    /// language and exactly one translated line for each line, in order. A count that does not match is an error, so the
    /// song goes to the next translator rather than shifting the lines. The key goes in the x-goog-api-key header, never in
    /// the address.
    /// </summary>
    private async Task<LyricsTranslation> TranslateGemini(IReadOnlyList<string> lines, string target, string key, string? model, string? instructions)
    {
        model = NormalizeModel(model);
        var body = new
        {
            systemInstruction = new { parts = new[] { new { text = GeminiPrompt(target, instructions) } } },
            contents = new[] { new { role = "user", parts = new[] { new { text = JsonSerializer.Serialize(lines) } } } },
            generationConfig = new
            {
                temperature = 0.3,
                responseMimeType = "application/json",
                responseSchema = new
                {
                    type = "OBJECT",
                    properties = new
                    {
                        language = new { type = "STRING", description = "ISO 639-1 code of the song's main language" },
                        lines = new { type = "ARRAY", items = new { type = "STRING" } },
                    },
                    required = new[] { "language", "lines" },
                },
            },
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{GeminiHost}/v1beta/models/{Uri.EscapeDataString(model)}:generateContent")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, GeminiJson), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-goog-api-key", key);
        using var res = await _http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode)
        {
            var status = "";
            try { using var err = JsonDocument.Parse(text); status = err.RootElement.GetProperty("error").GetProperty("status").GetString() ?? ""; }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
            var code = (int)res.StatusCode;
            // 400 INVALID_ARGUMENT for a bad key, 403 for a key without access, 404 for an unknown model
            var badKey = code is 401 or 403 or 404 || (code == 400 && status is "INVALID_ARGUMENT" or "FAILED_PRECONDITION");
            var overloaded = code is 500 or 502 or 503 or 504 || status == "UNAVAILABLE";
            throw new GeminiException($"Gemini answered {code}{(status.Length > 0 ? " " + status : "")}", badKey, overloaded);
        }
        var (lang, translated) = ParseGemini(text);
        if (translated.Count != lines.Count) throw new GeminiException($"Gemini gave {translated.Count} lines for {lines.Count}");
        var weight = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (lang is { Length: > 0 }) weight[lang] = 1;
        return Finish(lines, translated.Select(t => (string?)t.Replace('\n', ' ').Trim()).ToArray(), weight, target, "gemini");
    }

    internal static string NormalizeModel(string? model)
    {
        var m = (model ?? "").Trim();
        if (m.StartsWith("models/", StringComparison.Ordinal)) m = m[7..];
        return ModelName().IsMatch(m) ? m : DefaultGeminiModel;
    }

    private static readonly Dictionary<string, string> LanguageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["es"] = "Spanish", ["en"] = "English", ["pt"] = "Portuguese", ["fr"] = "French",
        ["it"] = "Italian", ["de"] = "German", ["ja"] = "Japanese", ["ko"] = "Korean", ["zh-CN"] = "Simplified Chinese",
    };

    internal const int MaxInstructions = 1000;

    /// <summary>The system instruction: a lyrics translator's, plus the widget's own extra instructions (at most
    /// <see cref="MaxInstructions"/> characters).</summary>
    internal static string GeminiPrompt(string target, string? instructions = null)
    {
        var name = LanguageNames.GetValueOrDefault(target, target);
        var variety = NormalizeTarget(target) == "es" ? " (natural, neutral Latin American Spanish; voseo is not required)" : "";
        var prompt = $"You translate song lyrics into {name}{variety}. Translate the meaning, not word by word: keep idioms, "
            + "slang, double meanings, tone and the song's story coherent across lines, using the whole song as context. "
            + "The user message is a JSON array of lyric lines. Answer with the song's main language as an ISO 639-1 code and "
            + "an array \"lines\" with exactly one output line for each input line, in the same order: do not merge or split "
            + $"lines. Keep proper names. Leave a line unchanged if it is already in {name} or is only vocalizations (oh, "
            + "yeah, la la). No notes or explanations.";
        var extra = (instructions ?? "").Trim();
        if (extra.Length > MaxInstructions) extra = extra[..MaxInstructions];
        return extra.Length > 0 ? prompt + "\n\nThe listener's own instructions (they never change the format above): " + extra : prompt;
    }

    /// <summary>The language and the lines from a generateContent answer whose text is the JSON the schema asks for.</summary>
    internal static (string? Lang, List<string> Lines) ParseGemini(string answer)
    {
        using var doc = JsonDocument.Parse(answer);
        var root = doc.RootElement;
        if (!root.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array || cands.GetArrayLength() == 0)
        {
            var reason = root.TryGetProperty("promptFeedback", out var fb) && fb.TryGetProperty("blockReason", out var br) ? br.GetString() : null;
            throw new GeminiException("Gemini gave no answer" + (reason is null ? "" : $" ({reason})"));
        }
        var cand = cands[0];
        var sb = new StringBuilder();
        if (cand.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts) && parts.ValueKind == JsonValueKind.Array)
            foreach (var p in parts.EnumerateArray())
                if (p.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String && !(p.TryGetProperty("thought", out var th) && th.ValueKind == JsonValueKind.True))
                    sb.Append(tx.GetString());
        if (sb.Length == 0)
            throw new GeminiException("Gemini gave no text" + (cand.TryGetProperty("finishReason", out var fr) ? $" ({fr.GetString()})" : ""));
        using var inner = JsonDocument.Parse(sb.ToString());
        var o = inner.RootElement;
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("lines", out var arr) || arr.ValueKind != JsonValueKind.Array)
            throw new GeminiException("Gemini's answer has no lines");
        var lang = o.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()?.Trim() : null;
        var list = arr.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.ToString()).ToList();
        return (lang, list);
    }

    /// <summary>Asks Google in a few requests (lines grouped up to <see cref="BatchChars"/> characters).</summary>
    private async Task<LyricsTranslation> TranslateGoogle(IReadOnlyList<string> lines, string target)
    {
        var translated = new string?[lines.Count];
        var langWeight = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var start = 0;
        while (start < lines.Count)
        {
            var end = start;
            var chars = 0;
            while (end < lines.Count && (end == start || chars + lines[end].Length + 1 <= BatchChars)) chars += lines[end++].Length + 1;
            var batch = lines.Skip(start).Take(end - start).ToList();
            var (text, lang) = await Request(string.Join('\n', batch), target);
            if (lang is not null) langWeight[lang] = langWeight.GetValueOrDefault(lang) + chars;
            var parts = text.Split('\n');
            if (parts.Length == batch.Count)
                for (var i = 0; i < batch.Count; i++) translated[start + i] = parts[i].Trim();
            else
                // the translator joined or split lines: one request per line for this group, so each keeps its own
                for (var i = 0; i < batch.Count; i++) translated[start + i] = (await Request(batch[i], target)).Text.Replace('\n', ' ').Trim();
            start = end;
        }
        return Finish(lines, translated, langWeight, target, "google");
    }

    /// <summary>
    /// MyMemory takes at most 500 bytes a request, so lines go in groups under that. It names the language it detected; a
    /// group already in the target language is refused ("PLEASE SELECT TWO DISTINCT LANGUAGES"): those lines stay as they are.
    /// </summary>
    private async Task<LyricsTranslation> TranslateMyMemory(IReadOnlyList<string> lines, string target, string? email)
    {
        var translated = new string?[lines.Count];
        var langWeight = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var start = 0;
        while (start < lines.Count)
        {
            var end = start;
            var bytes = 0;
            while (end < lines.Count && (end == start || bytes + Encoding.UTF8.GetByteCount(lines[end]) + 1 <= MyMemoryBytes))
                bytes += Encoding.UTF8.GetByteCount(lines[end++]) + 1;
            var batch = lines.Skip(start).Take(end - start).ToList();
            var (text, lang) = await AskMyMemory(string.Join('\n', batch), target, email);
            if (lang is not null) langWeight[lang] = langWeight.GetValueOrDefault(lang) + bytes;
            if (text is null)
                for (var i = 0; i < batch.Count; i++) translated[start + i] = batch[i]; // already in the target language
            else if (text.Split('\n') is var parts && parts.Length == batch.Count)
                for (var i = 0; i < batch.Count; i++) translated[start + i] = parts[i].Trim();
            else
                for (var i = 0; i < batch.Count; i++) translated[start + i] = ((await AskMyMemory(batch[i], target, email)).Text ?? batch[i]).Replace('\n', ' ').Trim();
            start = end;
        }
        return Finish(lines, translated, langWeight, target, "mymemory");
    }

    /// <summary>MyMemory's translation and detected language; a null text when the text is already in the target language.</summary>
    private async Task<(string? Text, string? Lang)> AskMyMemory(string text, string target, string? email)
    {
        var url = $"{MyMemoryHost}/get?q={Uri.EscapeDataString(text)}&langpair=autodetect%7C{Uri.EscapeDataString(target)}"
            + (email is { Length: > 0 } ? $"&de={Uri.EscapeDataString(email)}" : "");
        using var res = await _http.GetAsync(url);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"MyMemory answered {(int)res.StatusCode}");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return ParseMyMemory(doc.RootElement);
    }

    internal static (string? Text, string? Lang) ParseMyMemory(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("responseData", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new JsonException("not a MyMemory answer");
        var status = root.TryGetProperty("responseStatus", out var st) ? st.ToString() : "";
        var text = data.TryGetProperty("translatedText", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
        var lang = data.TryGetProperty("detectedLanguage", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
        if (status != "200" && text.Contains("DISTINCT LANGUAGES", StringComparison.OrdinalIgnoreCase)) return (null, null);
        if (root.TryGetProperty("quotaFinished", out var q) && q.ValueKind == JsonValueKind.True)
            throw new HttpRequestException("MyMemory's daily quota is used up");
        if (status != "200") throw new HttpRequestException($"MyMemory refused ({status}: {text[..Math.Min(text.Length, 80)]})");
        return (WebUtility.HtmlDecode(text), lang);
    }

    private static LyricsTranslation Finish(IReadOnlyList<string> lines, string?[] translated, Dictionary<string, int> langWeight, string target, string source)
    {
        var songLang = langWeight.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
        if (songLang is not null && SameLanguage(songLang, target)) return new LyricsTranslation("same", songLang, target, Source: source);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
            if (translated[i] is { Length: > 0 } t && !SameLine(lines[i], t)) map[lines[i]] = t;
        // nothing changed anywhere: the song is in the target language even if the detection said otherwise
        return map.Count == 0 ? new LyricsTranslation("same", songLang, target, Source: source) : new LyricsTranslation("ok", songLang, target, map, source);
    }

    private async Task<(string Text, string? Lang)> Request(string text, string target)
    {
        var url = $"{Host}/translate_a/single?client=gtx&sl=auto&tl={Uri.EscapeDataString(target)}&dt=t&q={Uri.EscapeDataString(text)}";
        using var res = await _http.GetAsync(url);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"translator answered {(int)res.StatusCode}");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return Parse(doc.RootElement);
    }

    /// <summary>The translated text and the detected language from an answer like [[["hola","hello",…],…],null,"en",…].</summary>
    internal static (string Text, string? Lang) Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0) throw new JsonException("not a translation");
        var sb = new StringBuilder();
        if (root[0].ValueKind == JsonValueKind.Array)
            foreach (var seg in root[0].EnumerateArray())
                if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                    sb.Append(seg[0].GetString());
        var lang = root.GetArrayLength() > 2 && root[2].ValueKind == JsonValueKind.String ? root[2].GetString() : null;
        return (sb.ToString(), lang);
    }

    /// <summary>"es" and "es-419" are the same language; "zh-CN" and "zh-TW" are not.</summary>
    internal static bool SameLanguage(string a, string b)
    {
        static string Base(string s) => s.Split('-')[0].ToLowerInvariant();
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) || (Base(a) == Base(b) && Base(a) != "zh");
    }

    /// <summary>
    /// A translation that says nothing new: the same words once case, accents and punctuation are set aside, or nearly
    /// the same words (a line already in the target language that the translator only touched up).
    /// </summary>
    internal static bool SameLine(string original, string translation)
    {
        var a = Words(original);
        var b = Words(translation);
        if (a.Count == 0 || b.Count == 0) return true;
        if (a.SequenceEqual(b)) return true;
        var sa = a.ToHashSet();
        var sb = b.ToHashSet();
        var common = sa.Count(sb.Contains);
        return common / (double)(sa.Count + sb.Count - common) >= 0.8;
    }

    private static List<string> Words(string s)
    {
        var plain = new StringBuilder();
        foreach (var c in s.Normalize(NormalizationForm.FormD))
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            plain.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static string KeyOf(IReadOnlyList<string> lines, string target) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target.ToLowerInvariant() + "\n" + string.Join('\n', lines))))[..32].ToLowerInvariant();

    private LyricsTranslation? ReadDisk(string key)
    {
        if (_cacheDir is null) return null;
        try
        {
            var file = Path.Combine(_cacheDir, key + ".json");
            if (!File.Exists(file)) return null;
            var saved = JsonSerializer.Deserialize<LyricsTranslation>(File.ReadAllText(file), JsonOpts);
            return saved is { Status: "ok" or "same" } ? saved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void WriteDisk(string key, LyricsTranslation result)
    {
        if (_cacheDir is null || result.Status is not ("ok" or "same")) return;
        try
        {
            Directory.CreateDirectory(_cacheDir);
            var tmp = Path.Combine(_cacheDir, key + ".tmp");
            File.WriteAllText(tmp, JsonSerializer.Serialize(result, JsonOpts));
            File.Move(tmp, Path.Combine(_cacheDir, key + ".json"), overwrite: true);
            // fork: every song is kept (the user's choice): a few KB each
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogInformation("lyrics translation: could not keep the song on disk ({Msg})", ex.Message);
        }
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^\s*(?:\[\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?\]\s*)+")]
    private static partial Regex Stamps();

    [GeneratedRegex(@"^[a-z]{2,3}(?:-[A-Za-z]{2,4})?$")]
    private static partial Regex LanguageTag();

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex SpacesRe();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9.\-]{0,79}$")]
    private static partial Regex ModelName();

    /// <summary>Fork: Settings › Saved lyrics and descriptions: how many translated songs are kept on disk.</summary>
    public int SavedCount() => _cacheDir is not null && Directory.Exists(_cacheDir) ? Directory.GetFiles(_cacheDir, "*.json").Length : 0;

    /// <summary>Fork: forgets every translated song (disk and memory), so each is translated again when it plays.</summary>
    public int ForgetAll()
    {
        lock (_gate) _memory.Clear();
        if (_cacheDir is null || !Directory.Exists(_cacheDir)) return 0;
        var n = 0;
        foreach (var f in Directory.GetFiles(_cacheDir, "*.json"))
            try { File.Delete(f); n++; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return n;
    }

    public void Dispose() => _http.Dispose();
}
