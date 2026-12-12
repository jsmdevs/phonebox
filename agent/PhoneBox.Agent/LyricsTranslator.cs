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
public sealed record LyricsTranslation(string Status, string? Lang = null, string? Target = null, Dictionary<string, string>? Lines = null);

/// <summary>
/// Fork patch: translates the lyrics the agent found (<see cref="LyricsService"/>) with Google Translate's free web
/// endpoint (translate.googleapis.com, client "gtx": no account and no key; it is not an official API, so Google may
/// slow it down or change it). Only for a Synced lyrics widget whose "Translate the lyrics" is on (off by default); it
/// sends the song's lines and the target language, nothing else. A song is translated once: the answer is kept in memory
/// and on disk (<see cref="CacheDir"/>, at most <see cref="DiskFiles"/> songs), so playing it again asks nobody. After a
/// failure nothing is asked for a while, longer after each failure in a row.
/// </summary>
public sealed partial class LyricsTranslator : IDisposable
{
    public const string Host = "https://translate.googleapis.com";
    public const string DefaultTarget = "es";
    internal const int MemorySongs = 100, DiskFiles = 500, BatchChars = 1500;
    internal const long FirstBackoffMs = 60_000, MaxBackoffMs = 30 * 60_000, GoogleRestMs = 30 * 60_000;
    public const string MyMemoryHost = "https://api.mymemory.translated.net";
    internal const int MyMemoryBytes = 450;

    private readonly ILogger<LyricsTranslator> _log;
    private readonly HttpClient _http;
    private readonly Func<long> _clock;
    private readonly string? _cacheDir;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (LyricsTranslation Result, long Until)> _memory = [];
    private readonly Dictionary<string, Task<LyricsTranslation>> _pending = [];
    private int _failures;
    private long _quietUntil;
    private int _googleRefusals;
    private long _googleQuietUntil; // Google refused a moment ago: MyMemory only until then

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
            Timeout = TimeSpan.FromSeconds(15),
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
    public async Task<LyricsTranslation> TranslateAsync(IReadOnlyList<string> lines, string target, CancellationToken ct, string? email = null)
    {
        target = NormalizeTarget(target);
        if (lines.Count == 0) return new LyricsTranslation("none", Target: target);
        var key = KeyOf(lines, target);
        Task<LyricsTranslation> task;
        lock (_gate)
        {
            var now = _clock();
            if (_memory.TryGetValue(key, out var hit) && hit.Until > now) return hit.Result;
            if (!_pending.TryGetValue(key, out var running) || running.IsCompleted)
            {
                running = Task.Run(() => Load(key, lines, target, email));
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

    private async Task<LyricsTranslation> Load(string key, IReadOnlyList<string> lines, string target, string? email)
    {
        if (ReadDisk(key) is { } saved) return Remember(key, saved, 24 * 3600_000L);
        long quiet;
        lock (_gate) quiet = Math.Max(0, _quietUntil - _clock());
        if (quiet > 0) return Remember(key, new LyricsTranslation("error", Target: target), quiet);
        try
        {
            var result = await Translate(lines, target, email);
            lock (_gate) _failures = 0;
            WriteDisk(key, result);
            return Remember(key, result, 24 * 3600_000L);
        }
        catch (Exception ex)
        {
            // no lyrics in the log: only why it failed
            _log.LogWarning("lyrics translation failed: {Msg} ({Cause})", ex.Message, ex.GetBaseException().Message);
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

    /// <summary>
    /// Google first; when it refuses (it answers 429 to some networks) or fails, MyMemory (api.mymemory.translated.net,
    /// free and keyless: about 5,000 characters a day, 50,000 with an email address). Google is then left alone for a
    /// while (<see cref="GoogleRestMs"/>, longer after each refusal in a row) and songs go straight to MyMemory.
    /// </summary>
    private async Task<LyricsTranslation> Translate(IReadOnlyList<string> lines, string target, string? email)
    {
        bool tryGoogle;
        lock (_gate) tryGoogle = _clock() >= _googleQuietUntil;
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
                lock (_gate)
                {
                    _googleRefusals = Math.Min(_googleRefusals + 1, 4);
                    _googleQuietUntil = _clock() + (GoogleRestMs << (_googleRefusals - 1));
                }
            }
        }
        return await TranslateMyMemory(lines, target, email);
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
        return Finish(lines, translated, langWeight, target);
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
        return Finish(lines, translated, langWeight, target);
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

    private static LyricsTranslation Finish(IReadOnlyList<string> lines, string?[] translated, Dictionary<string, int> langWeight, string target)
    {
        var songLang = langWeight.OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
        if (songLang is not null && SameLanguage(songLang, target)) return new LyricsTranslation("same", songLang, target);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Count; i++)
            if (translated[i] is { Length: > 0 } t && !SameLine(lines[i], t)) map[lines[i]] = t;
        // nothing changed anywhere: the song is in the target language even if the detection said otherwise
        return map.Count == 0 ? new LyricsTranslation("same", songLang, target) : new LyricsTranslation("ok", songLang, target, map);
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
            var files = new DirectoryInfo(_cacheDir).GetFiles("*.json");
            if (files.Length > DiskFiles)
                foreach (var old in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - DiskFiles)) old.Delete();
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

    public void Dispose() => _http.Dispose();
}
