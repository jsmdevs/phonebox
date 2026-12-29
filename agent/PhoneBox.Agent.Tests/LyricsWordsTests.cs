using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Fork patch: when each word is sung, from LyricsPlus first and from LRCLIB's lyricsfile when it has none.</summary>
public sealed class LyricsWordsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-lyricwords-" + Guid.NewGuid().ToString("N"));
    public LyricsWordsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private ConfigStore Config(string options = "\"style\":\"sing\"", string lyrics = "{}")
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, $$$"""{"lyrics":{{{lyrics}}},"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"w","type":"lyrics","x":0,"y":0,"w":6,"h":4,"options":{"lookup":true,"streamingOnly":false,{{{options}}}}}]}]}""");
        return new ConfigStore(path);
    }

    private sealed class Site(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Asked) Asked.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static MediaSnapshot Track(long durMs = 200_000) => new("Spotify", "Song", "Artist", "", true, 1000, durMs, 0, true);
    private static Task<LyricsResult> Ask(LyricsService l, MediaSnapshot? m = null) => l.ForAsync(m ?? Track(), null, "p/w", CancellationToken.None);
    private static LyricsService Service(ConfigStore c, Site lrclib, Site plus, Func<long>? clock = null) => new(c, NullLogger<LyricsService>.Instance, lrclib, clock, plus);

    private const string File1 = "version: '1.0'\nmetadata:\n  title: Song\nlines:\n- text: Oh, it's you\n  start_ms: 10004\n  end_ms: 12000\n  words:\n  - text: 'Oh, '\n    start_ms: 10004\n  - text: 'it''s '\n    start_ms: 10500\n  - text: you\n    start_ms: 11000\n- text: \"(Say hi)\"\n  start_ms: 13000\n  words:\n  - text: \"(Say \"\n    start_ms: 13000\n  - text: hi)\n    start_ms: 13400\nplain: |-\n  Oh, it's you\n";
    private static string Lrclib(string synced = "[00:10.00] Oh, it's you\n[00:13.00] (Say hi)", string file = File1) =>
        JsonSerializer.Serialize(new[] { new { trackName = "Song", artistName = "Artist", duration = 200.0, instrumental = false, syncedLyrics = synced, plainLyrics = "x", lyricsfile = file } });
    private static string Plus(string type = "Word", string? length = "3:20.1", string lead = "") =>
        $$"""{"type":"{{type}}","metadata":{"source":"Apple"{{(length is null ? "" : $",\"totalDuration\":\"{length}\"")}}},"lyrics":[{{lead}}{"time":10100,"duration":1900,"text":"Oh, it's you","syllabus":[{"time":10100,"duration":300,"text":"Oh, "},{"time":10600,"duration":300,"text":"it's "},{"time":11100,"duration":900,"text":"you"}]},{"time":20000,"duration":1000,"text":"Say hi","syllabus":[{"time":20000,"duration":400,"text":"Say "},{"time":20400,"duration":600,"text":"hi"}]}]}""";

    [Fact]
    public async Task LyricsPlusComesFirstWithItsWordsAndGaps()
    {
        var plus = new Site(_ => Json(Plus()));
        using var l = Service(Config(), new Site(_ => Json(Lrclib())), plus);
        var r = await Ask(l);
        Assert.Equal(("ok", "lyricsplus"), (r.Status, r.Source));
        Assert.Equal("[00:10.100]Oh, it's you\n[00:12.000]\n[00:20.000]Say hi\n[00:21.000]\n", r.Synced);
        Assert.Equal([10100L, 10600, 11100, 12000], r.Words![0].Pieces.Select(p => p.At));
        await Ask(l);
        Assert.Equal(["/v2/lyrics/get?title=Song&artist=Artist&duration=200"], plus.Asked); // once per song
    }

    [Theory]
    [InlineData("\"style\":\"list\"", "{}")]
    [InlineData("\"plain\":true", "{}")]
    [InlineData("\"style\":\"sing\",\"translate\":\"only\"", "{}")]
    [InlineData("\"style\":\"sing\"", "{\"plus\":false}")]
    [InlineData("\"style\":\"sing\"", "{\"server\":\"https://lyrics.example.com\"}")]
    public async Task LyricsPlusIsOnlyAskedWhereItsWordsWouldShow(string options, string lyrics)
    {
        var plus = new Site(_ => Json(Plus()));
        using var l = Service(Config(options, lyrics), new Site(_ => Json(Lrclib())), plus);
        Assert.Equal("ok", (await Ask(l)).Status);
        Assert.Empty(plus.Asked);
    }

    [Fact]
    public async Task ATranslationBelowTheOriginalStillAsksLyricsPlus()
    {
        var plus = new Site(_ => Json(Plus()));
        using var l = Service(Config("\"style\":\"sing\",\"translate\":\"both\""), new Site(_ => Json(Lrclib())), plus);
        Assert.Equal("lyricsplus", (await Ask(l)).Source);
    }

    [Theory]
    [InlineData(true, "ok")]
    [InlineData(false, "notfound")]
    public async Task TraditionalChineseIsTriedOnLrclibBesideLyricsPlusToo(bool on, string status)
    {
        var lrclib = new Site(req => Json(Uri.UnescapeDataString(req.RequestUri!.Query).Contains("track_name=頭髮", StringComparison.Ordinal) ? Lrclib() : "[]"));
        var plus = new Site(_ => Json("{}", HttpStatusCode.NotFound));
        using var l = Service(Config($"\"style\":\"sing\",\"traditional\":{(on ? "true" : "false")}"), lrclib, plus);
        Assert.Equal(status, (await Ask(l, new("Spotify", "头发", "周杰伦", "", true, 1000, 200_000, 0, true))).Status);
        Assert.Single(plus.Asked);
    }

    [Theory]
    [InlineData(404)]
    [InlineData(500)]
    public async Task WithoutLyricsPlusTheWordsOfLrclibAreUsed(int status)
    {
        using var l = Service(Config(), new Site(_ => Json(Lrclib())), new Site(_ => Json("{}", (HttpStatusCode)status)));
        var r = await Ask(l);
        Assert.Null(r.Source);
        Assert.Equal(["Oh, ", "it's ", "you", ""], r.Words![0].Pieces.Select(p => p.Text));
        Assert.Equal((10000L, 13000L), (r.Words[0].At, r.Words[1].At)); // the LRC's own time, by which the phone finds the line
        Assert.Equal(["(Say ", "hi)"], r.Words[1].Pieces.Select(p => p.Text));
    }

    [Fact]
    public async Task AFailureOfLyricsPlusIsNotRepeatedForEachSong()
    {
        long now = 0;
        var plus = new Site(_ => Json("{}", HttpStatusCode.TooManyRequests));
        using var l = Service(Config(), new Site(_ => Json(Lrclib())), plus, () => now);
        await Ask(l);
        await Ask(l, Track(201_000));
        Assert.Single(plus.Asked);
        now += 11 * 60_000;
        await Ask(l);
        Assert.Equal(2, plus.Asked.Count);
    }

    [Fact]
    public async Task LyricsPlusStandsInWhenLrclibFails()
    {
        using var l = Service(Config(), new Site(_ => Json("{}", HttpStatusCode.InternalServerError)), new Site(_ => Json(Plus())));
        Assert.Equal("lyricsplus", (await Ask(l)).Source);
    }

    [Theory]
    [InlineData("4:10.0", "Word")] // another cut
    [InlineData("3:20.0", "Line")] // no word times, and LRCLIB has the lines too
    public async Task LrclibIsKeptWhenLyricsPlusDoesNotFit(string length, string type)
    {
        using var l = Service(Config(), new Site(_ => Json(Lrclib())), new Site(_ => Json(Plus(type, length))));
        Assert.Null((await Ask(l)).Source);
    }

    [Fact]
    public async Task ItsTimedLinesAreUsedWhenLrclibHasNone()
    {
        using var l = Service(Config(), new Site(_ => Json("[]")), new Site(_ => Json(Plus("Line"))));
        var r = await Ask(l);
        Assert.Equal("lyricsplus", r.Source);
        Assert.Null(r.Words);
    }

    [Fact]
    public async Task AnotherSongIsNotTakenAndAWritersNameIsNotSung()
    {
        var name = """{"time":4000,"duration":10,"text":"Noel Gallagher","syllabus":[{"time":4000,"duration":10,"text":"Noel Gallagher"}]},""";
        using var a = Service(Config(), new Site(_ => Json(Lrclib())), new Site(_ => Json(Plus(length: null, lead: name))));
        Assert.StartsWith("[00:10.100]Oh", (await Ask(a)).Synced);
        using var b = Service(Config(), new Site(_ => Json(Lrclib("[00:10.00] Something else entirely\n[00:15.00] with other words", ""))), new Site(_ => Json(Plus())));
        Assert.Null((await Ask(b)).Source);
    }

    [Fact]
    public void BrokenAnswersGiveNothing()
    {
        foreach (var bad in new[] { "[]", "{}", "{\"type\":\"Word\",\"lyrics\":[1,{\"time\":-5,\"text\":\"a\"},{\"time\":\"x\"}]}", "{\"type\":5,\"lyrics\":[]}" })
            using (var doc = JsonDocument.Parse(bad)) Assert.Null(LyricsService.ReadPlus(doc.RootElement));
        Assert.Null(LyricsService.FileWords("lines:\n- text: a\n  start_ms: x\n  words:\n  - text: |-\n", "[00:01.00]a"));
        Assert.Equal(10600, LyricsService.FileWords(File1, "[00:10.60]Oh, it's you")![0].At); // the lines timed apart from the words
        Assert.Null(LyricsService.FileWords(File1, "[00:50.00]Oh, it's you")); // the times of another line
    }
}
