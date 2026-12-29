using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// Fork patch: when each word of a song is sung, from the internet. Two sources: LyricsPlus (community run, no key), asked
/// before anything else for a Synced lyrics widget that would show it (<see cref="LyricsService.WantsPlus"/>), and the
/// "lyricsfile" LRCLIB sends with its lyrics. Where neither knows, the phone estimates the words as it did before.
/// </summary>
public sealed partial class LyricsService
{
    public const string PlusHost = "https://lyricsplus.binimum.org";
    /// <summary>LyricsPlus is a bonus: LRCLIB's lyrics do not wait longer than this for it.</summary>
    internal static readonly TimeSpan PlusTimeout = TimeSpan.FromSeconds(6);
    private const int MaxLines = 1000, MaxPieces = 200;
    private const long MaxSongMs = 4 * 3600_000L;
    /// <summary>A line sung this long before the next one is followed by an empty line, a music gap, as LRCLIB writes it.</summary>
    private const long GapMs = 6000;

    private readonly HttpClient? _plus; // null: never asked (the tests of the LRCLIB lookup)

    /// <summary>What LyricsPlus knows: its lyrics (null for none) and whether their words are timed.</summary>
    internal sealed record PlusLyrics(IReadOnlyList<PlusLine> Lines, bool Words, int? Seconds);
    internal sealed record PlusLine(long At, long End, string Text, IReadOnlyList<LyricPiece> Pieces);

    /// <summary>
    /// Whether LyricsPlus is asked for this widget: a Synced lyrics widget with its lookup on and a Lyric style that lights the
    /// words, not one that shows only the translation (a list); never with a lyrics server of the user's own, nor with the
    /// switch in Settings off.
    /// </summary>
    internal bool WantsPlus(string? deviceId, string? widget, string server)
    {
        var cfg = _config.Get();
        return _plus is not null && server == Host && cfg.Lyrics.Plus
            && PanelWidgets.Find(cfg, deviceId, widget, "lyrics") is { } w && w.Bool("lookup") == true
            && w.Str("style") is { Length: > 0 } style && style != "list" && w.Str("translate") != "only";
    }

    /// <summary>Asks LyricsPlus and LRCLIB at once and keeps the better answer; each stands in when the other fails.</summary>
    private async Task<LyricsResult> LookUpWithPlus(string key, string server, string title, string artist, string album, int seconds, string? combined, bool traditional)
    {
        var asked = AskPlus(title, artist, seconds);
        var lrclibKey = KeyOf(server, title, artist, album, seconds, combined, traditional);
        LyricsResult? lrclib = null;
        lock (_gate) if (_cache.TryGetValue(lrclibKey, out var hit) && hit.Until > _clock()) lrclib = hit.Result;
        lrclib ??= await LookUp(server, title, artist, album, seconds, combined, traditional);
        var (plus, failed) = await asked;
        var result = Merge(plus, lrclib, title, seconds);
        long keep;
        lock (_gate)
        {
            var now = _clock();
            var left = _cache.TryGetValue(lrclibKey, out var listed) ? Math.Max(0, listed.Until - now) : 0;
            // LyricsPlus's own lyrics stay as long as a found song; LRCLIB's as long as they would, but when LyricsPlus could
            // not be asked the song is tried again sooner
            keep = result.Source == "lyricsplus" ? 6 * 3600_000L : failed ? Math.Min(left, 10 * 60_000L) : left;
        }
        if (result.Status != "off") Store(key, result, keep);
        return result;
    }

    private async Task<(PlusLyrics? Lyrics, bool Failed)> AskPlus(string title, string artist, int seconds)
    {
        if (artist.Length == 0) return (null, false); // the title alone finds any song of that name
        if (PausedFor(PlusHost) > 0) return (null, true);
        var url = $"{PlusHost}/v2/lyrics/get?title={Uri.EscapeDataString(title)}&artist={Uri.EscapeDataString(artist)}"
            + (seconds > 0 ? $"&duration={seconds}" : "");
        try
        {
            using var res = await _plus!.GetAsync(url);
            if (res.StatusCode == HttpStatusCode.NotFound)
            {
                Answered();
                return (null, false);
            }
            if (!res.IsSuccessStatusCode) throw Refused(res);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Answered();
            return (ReadPlus(doc.RootElement), false);
        }
        catch (Exception ex)
        {
            _log.LogInformation("lyrics: LyricsPlus lookup failed: {Msg} ({Cause})", ex.Message, ex.GetBaseException().Message);
            BackOff(PlusHost, ex);
            return (null, true);
        }

        void Answered() { lock (_gate) if (_pauses.TryGetValue(PlusHost, out var p)) _pauses[PlusHost] = (0, p.QuietUntil); }
    }

    /// <summary>LyricsPlus's answer as lines in time order, or null when it holds none that can be used.</summary>
    internal static PlusLyrics? ReadPlus(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("lyrics", out var rows) || rows.ValueKind != JsonValueKind.Array) return null;
        var words = e.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() is "Word" or "Syllable";
        if (!words && !(type.ValueKind == JsonValueKind.String && type.GetString() == "Line")) return null;
        var lines = new List<PlusLine>();
        foreach (var row in rows.EnumerateArray().Take(MaxLines))
        {
            if (row.ValueKind != JsonValueKind.Object || Ms(row, "time") is not { } at) continue;
            var text = OneLine(Str(row, "text")).Trim();
            if (text.Length is 0 or > 1000) continue;
            var end = Math.Min(MaxSongMs, at + (Ms(row, "duration") ?? 0));
            var pieces = new List<LyricPiece>();
            if (words && row.TryGetProperty("syllabus", out var parts) && parts.ValueKind == JsonValueKind.Array && parts.GetArrayLength() <= MaxPieces)
            {
                var last = at;
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object || Ms(part, "time") is not { } start) { pieces.Clear(); break; }
                    var sung = OneLine(Str(part, "text"));
                    if (sung.Length == 0) continue;
                    last = Math.Max(last, start); // a voice behind may start before the word in front of it
                    pieces.Add(new LyricPiece(last, sung));
                    end = Math.Max(end, last);
                }
                if (string.Concat(pieces.Select(p => p.Text)).Trim() != text) pieces.Clear();
                if (pieces.Count > 0 && end > last) pieces.Add(new LyricPiece(end, ""));
            }
            lines.Add(new PlusLine(at, end, text, pieces));
        }
        if (lines.Count == 0) return null;
        return new PlusLyrics([.. lines.OrderBy(l => l.At)], words && lines.Any(l => l.Pieces.Count > 0), Length(e));

        static long? Ms(JsonElement o, string name) =>
            o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var ms) && ms is >= 0 and <= MaxSongMs ? (long)Math.Round(ms) : null;
        static string Str(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        // "3:48.467" (or "1:02:03.4") in the metadata of songs that come from Apple Music; others tell no length
        static int? Length(JsonElement o)
        {
            if (!o.TryGetProperty("metadata", out var m) || m.ValueKind != JsonValueKind.Object) return null;
            double total = 0;
            var parts = Str(m, "totalDuration").Split(':');
            if (parts.Length is < 2 or > 3) return null;
            foreach (var p in parts)
            {
                if (!double.TryParse(p, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)) return null;
                total = total * 60 + n;
            }
            return total is > 0 and < 4 * 3600 ? (int)Math.Round(total) : null;
        }
    }

    private static string OneLine(string s) => s.IndexOfAny(['\r', '\n']) < 0 ? s : s.Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>
    /// The answer of the two: LyricsPlus's when its words are timed and it is this recording; else LRCLIB's; and LyricsPlus's
    /// timed lines when LRCLIB has no timed ones.
    /// </summary>
    internal static LyricsResult Merge(PlusLyrics? plus, LyricsResult lrclib, string title, int seconds)
    {
        if (plus is null || lrclib.Status == "off" || lrclib is { Instrumental: true, Synced: null }) return lrclib;
        if (!plus.Words && lrclib.Synced is not null) return lrclib;
        // another recording (live, a remix, a longer cut) has its words at other times
        if (seconds > 0 && plus.Seconds is { } length && Math.Abs(length - seconds) > 5) return lrclib;
        if (seconds > 0 && plus.Lines[^1].At > seconds * 1000L) return lrclib;
        var timed = Lrc(lrclib.Synced);
        var known = Terms(lrclib.Synced is null ? lrclib.Plain ?? "" : string.Join('\n', timed.Select(l => l.Text)));
        IReadOnlyList<PlusLine> lines = plus.Lines;
        if (known.Count > 0)
        {
            // the same song: most of its words are in LRCLIB's lyrics too
            var own = Terms(string.Join('\n', lines.Select(l => l.Text)));
            if (own.Count == 0 || own.Count(known.Contains) * 2 < own.Count) return lrclib;
            // some songs begin with who wrote them, as if it were sung
            var skip = 0;
            while (skip < Math.Min(8, lines.Count - 1) && Terms(lines[skip].Text) is var first && first.Count(known.Contains) * 2 < first.Count) skip++;
            lines = [.. lines.Skip(skip)];
        }
        else
        {
            var skip = 0;
            while (skip < Math.Min(8, lines.Count - 1) && (Credit().IsMatch(lines[skip].Text) || lines[skip].Text.StartsWith(title + " - ", StringComparison.OrdinalIgnoreCase))) skip++;
            lines = [.. lines.Skip(skip)];
        }
        // no length told: the lines both have must start at about the same time
        if (plus.Seconds is null && timed.Count > 0)
        {
            var starts = new Dictionary<string, long>();
            foreach (var l in timed) starts.TryAdd(Plain(l.Text), l.At);
            var seen = new HashSet<string>();
            var off = lines.Where(l => seen.Add(Plain(l.Text)) && starts.ContainsKey(Plain(l.Text))).Select(l => Math.Abs(l.At - starts[Plain(l.Text)])).Order().ToList();
            if (off.Count >= 3 && off[off.Count / 2] > 2500) return lrclib;
        }
        var synced = new StringBuilder();
        var times = new List<LyricWords>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            synced.Append(Stamp(l.At)).Append(l.Text).Append('\n');
            if (l.Pieces.Count > 0) times.Add(new LyricWords(l.At, l.Pieces));
            if (l.End > l.At && (i == lines.Count - 1 || lines[i + 1].At - l.End >= GapMs)) synced.Append(Stamp(l.End)).Append('\n');
        }
        return new LyricsResult("ok", Synced: synced.ToString(), Source: "lyricsplus", Words: times.Count > 0 ? times : null);
    }

    private static string Stamp(long ms) => string.Create(CultureInfo.InvariantCulture, $"[{ms / 60_000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}]");

    /// <summary>The timed lines of an LRC text, each with its start as the phone reads it.</summary>
    private static List<(long At, string Text)> Lrc(string? synced)
    {
        var lines = new List<(long, string)>();
        foreach (var raw in (synced ?? "").Split('\n'))
        {
            if (LrcLine().Match(raw) is not { Success: true } m) continue;
            var sec = double.Parse(m.Groups[2].Value.Replace(':', '.'), CultureInfo.InvariantCulture);
            lines.Add(((long)Math.Round((int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60 + sec) * 1000), m.Groups[3].Value.Trim()));
        }
        return lines;
    }

    /// <summary>The different words of a text, without case, accents or punctuation (a script without spaces: its letters).</summary>
    private static HashSet<string> Terms(string text)
    {
        var found = new HashSet<string>();
        foreach (Match m in Term().Matches(Fold(text))) found.Add(m.Value);
        return found;
    }

    private static string Plain(string text) => string.Concat(Term().Matches(Fold(text)).Select(m => m.Value));

    private static string Fold(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Replace("'", "").Replace("\u2019", "").Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>
    /// The word times in LRCLIB's "lyricsfile" (its own YAML: lines, each with words that have a start_ms), for the lines of
    /// <paramref name="synced"/> they belong to; null when it has none. Only the few forms LRCLIB writes are read: a line in any
    /// other form is left to the estimate.
    /// </summary>
    internal static IReadOnlyList<LyricWords>? FileWords(string? file, string? synced)
    {
        if (file is null || synced is null || !file.Contains("words:", StringComparison.Ordinal)) return null;
        var rows = new List<(long At, long? End, List<LyricPiece> Pieces)>();
        long? at = null, end = null;
        string? piece = null;
        List<LyricPiece>? pieces = null;
        var inside = false;
        void Close()
        {
            if (at is { } start && pieces is { Count: > 0 } && piece is null) rows.Add((start, end, pieces));
            at = end = null; pieces = null; piece = null;
        }
        foreach (var raw in file.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length > 0 && line[0] is not (' ' or '-' or '#')) { Close(); inside = line == "lines:"; continue; }
            if (!inside || rows.Count >= MaxLines) continue;
            if (line.StartsWith("- ", StringComparison.Ordinal)) { Close(); pieces = []; continue; }
            if (pieces is null) continue;
            if (line.StartsWith("  start_ms: ", StringComparison.Ordinal)) at = Number(line[12..]);
            else if (line.StartsWith("  end_ms: ", StringComparison.Ordinal)) end = Number(line[10..]);
            else if (line.StartsWith("  - text: ", StringComparison.Ordinal))
            {
                if (piece is not null || pieces.Count >= MaxPieces || Scalar(line[10..]) is not { } text) { pieces = null; continue; }
                piece = text;
            }
            else if (line.StartsWith("    start_ms: ", StringComparison.Ordinal) && piece is not null)
            {
                if (Number(line[14..]) is not { } start) { pieces = null; continue; }
                pieces.Add(new LyricPiece(pieces.Count > 0 ? Math.Max(pieces[^1].At, start) : start, piece));
                piece = null;
            }
        }
        Close();
        if (rows.Count == 0) return null;
        // the phone finds the words of a line by its start and text in the LRC, which was often timed apart from the
        // words: the same line may start a few tenths of a second earlier or later there
        var byText = rows.ToLookup(r => string.Concat(r.Pieces.Select(p => p.Text)).Trim());
        var found = new List<LyricWords>();
        foreach (var (start, text) in Lrc(synced))
        {
            if (text.Length == 0) continue;
            var row = byText[text].Where(r => Math.Abs(r.At - start) <= 1000).OrderBy(r => Math.Abs(r.At - start)).FirstOrDefault();
            if (row.Pieces is not { } own) continue;
            var last = own[^1].At;
            found.Add(new LyricWords(start, row.End is { } till && till > last ? [.. own, new LyricPiece(till, "")] : own));
        }
        return found.Count > 0 ? found : null;

        static long? Number(string s) => long.TryParse(s.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n <= MaxSongMs ? n : null;
    }

    /// <summary>A YAML text on one line: plain, 'single quoted' or "double quoted"; null for any other form.</summary>
    private static string? Scalar(string s)
    {
        s = s.Trim();
        if (s.Length == 0 || s is "|" or ">" || s.StartsWith("|-", StringComparison.Ordinal) || s.StartsWith(">-", StringComparison.Ordinal)) return null;
        if (s[0] == '\'') return s.Length >= 2 && s[^1] == '\'' ? s[1..^1].Replace("''", "'") : null;
        if (s[0] != '"') return s;
        try { return JsonSerializer.Deserialize<string>(s); }
        catch (JsonException) { return null; } // an escape JSON does not have
    }

    [GeneratedRegex(@"^\s*\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\](?!\s*\[\d)(.*)$")]
    private static partial Regex LrcLine();

    [GeneratedRegex(@"[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]|[\p{L}\p{N}-[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]]+")]
    private static partial Regex Term();

    [GeneratedRegex(@"^\s*(?:lyrics|composed|written|music|produced|arranged)\s+by\b|^\s*(?:词|曲|作词|作曲|编曲|制作人)\s*[:：]", RegexOptions.IgnoreCase)]
    private static partial Regex Credit();
}
