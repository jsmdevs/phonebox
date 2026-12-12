using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Fork patch: the Synced lyrics widget's translation. A song is translated once (memory and disk), lines already in the
/// target language are left out, a song in the target language is "same", and a failure waits before asking again.
/// </summary>
public sealed class LyricsTranslatorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-lyrics-tr-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private sealed class Google(Func<string, string, (string Text, string Lang)> translate, HttpStatusCode code = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public List<string> MyMemoryAsked { get; } = [];
        public HttpStatusCode GoogleCode { get; set; } = HttpStatusCode.OK;
        public Func<string, string, (string Text, string Lang)>? MyMemory { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var q = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            lock (Asked) Asked.Add(q["q"]!);
            if (code != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(code));
            if (request.RequestUri.Host.Contains("mymemory"))
            {
                MyMemoryAsked.Add(request.RequestUri.Query);
                var target = q["langpair"]!.Split('|')[1];
                var (mt, ml) = (MyMemory ?? translate)(q["q"]!, target);
                var mm = ml == target
                    ? new { responseData = new { translatedText = "PLEASE SELECT TWO DISTINCT LANGUAGES", detectedLanguage = (string?)null }, responseStatus = "403", quotaFinished = false }
                    : new { responseData = new { translatedText = mt, detectedLanguage = (string?)ml }, responseStatus = "200", quotaFinished = false };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(mm), Encoding.UTF8, "application/json") });
            }
            if (GoogleCode != HttpStatusCode.OK) return Task.FromResult(new HttpResponseMessage(GoogleCode));
            var (text, lang) = translate(q["q"]!, q["tl"]!);
            // like the real answer: one segment per sentence, the newlines kept inside them
            var parts = text.Split('\n');
            var json = JsonSerializer.Serialize(new object?[]
            {
                parts.Select((p, i) => new object?[] { i < parts.Length - 1 ? p + "\n" : p, "orig", null, null, 10 }).ToArray(),
                null, lang,
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static readonly Dictionary<string, string> EnEs = new()
    {
        ["I see the light"] = "Veo la luz",
        ["Dance all night"] = "Baila toda la noche",
        ["Oh oh oh"] = "Oh oh oh",
        ["Te quiero mucho"] = "Te quiero mucho",
    };

    private static (string, string) FakeEnglish(string q, string tl) =>
        (string.Join('\n', q.Split('\n').Select(l => EnEs.GetValueOrDefault(l, l))), "en");

    [Fact]
    public async Task TranslatesOnceAndLeavesOutLinesThatSayNothingNew()
    {
        var google = new Google(FakeEnglish);
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google, cacheDir: _dir);
        string[] lines = ["I see the light", "Oh oh oh", "Te quiero mucho", "Dance all night"];
        var a = await tr.TranslateAsync(lines, "es", CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("en", a.Lang);
        Assert.Equal(new Dictionary<string, string> { ["I see the light"] = "Veo la luz", ["Dance all night"] = "Baila toda la noche" }, a.Lines);
        await tr.TranslateAsync(lines, "es", CancellationToken.None);
        Assert.Single(google.Asked);

        // another run of the agent finds it on disk
        var again = new Google(FakeEnglish);
        using var tr2 = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, again, cacheDir: _dir);
        Assert.Equal("Veo la luz", (await tr2.TranslateAsync(lines, "es", CancellationToken.None)).Lines!["I see the light"]);
        Assert.Empty(again.Asked);
    }

    [Fact]
    public async Task WhenGoogleRefusesMyMemoryTranslatesAndGoogleRests()
    {
        long now = 0;
        var google = new Google(FakeEnglish) { GoogleCode = HttpStatusCode.TooManyRequests };
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google, () => now);
        var a = await tr.TranslateAsync(["I see the light", "Te quiero mucho"], "es", CancellationToken.None, "me@example.com");
        Assert.Equal("ok", a.Status);
        Assert.Equal(new Dictionary<string, string> { ["I see the light"] = "Veo la luz" }, a.Lines);
        Assert.Contains("de=me%40example.com", google.MyMemoryAsked[0]);
        // the next song goes straight to MyMemory while Google rests
        await tr.TranslateAsync(["Dance all night"], "es", CancellationToken.None);
        Assert.Equal(1, google.Asked.Count - google.MyMemoryAsked.Count); // Google was asked once only
        Assert.Equal(2, google.MyMemoryAsked.Count);
    }

    [Fact]
    public async Task MyMemoryRefusingTheSameLanguageMeansTheLinesStay()
    {
        var google = new Google((q, _) => (q, "es")) { GoogleCode = HttpStatusCode.TooManyRequests };
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google);
        Assert.Equal("same", (await tr.TranslateAsync(["Te quiero mucho", "Mi amor"], "es", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task ASongInTheTargetLanguageIsSame()
    {
        var google = new Google((q, _) => (q, "es"));
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google);
        var a = await tr.TranslateAsync(["Te quiero mucho", "Mi amor"], "es", CancellationToken.None);
        Assert.Equal("same", a.Status);
        Assert.Null(a.Lines);
    }

    [Fact]
    public async Task LinesTheTranslatorJoinedAreAskedOneByOne()
    {
        var google = new Google((q, _) => (q.Contains('\n') ? "una sola línea" : "t:" + q, "en"));
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google);
        var a = await tr.TranslateAsync(["one", "two"], "es", CancellationToken.None);
        Assert.Equal("t:one", a.Lines!["one"]);
        Assert.Equal("t:two", a.Lines!["two"]);
        Assert.Equal(3, google.Asked.Count);
    }

    [Fact]
    public async Task AFailureWaitsBeforeAskingAgain()
    {
        long now = 0;
        // Google and MyMemory both refuse
        var google = new Google(FakeEnglish, HttpStatusCode.TooManyRequests);
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google, () => now);
        Assert.Equal("error", (await tr.TranslateAsync(["I see the light"], "es", CancellationToken.None)).Status);
        Assert.Equal("error", (await tr.TranslateAsync(["Dance all night"], "es", CancellationToken.None)).Status);
        Assert.Equal(2, google.Asked.Count); // Google, then MyMemory, once
        now += LyricsTranslator.FirstBackoffMs + 1;
        await tr.TranslateAsync(["Dance all night"], "es", CancellationToken.None);
        Assert.Equal(3, google.Asked.Count); // MyMemory only: Google still rests
    }

    [Fact]
    public void LinesOfTimedLyricsLeaveOutTagsAndRepeats()
    {
        var lines = LyricsTranslator.LinesOf(new LyricsResult("ok", Synced: "[ar: X]\n[00:01.00] Hello\n[00:02.00]\n[00:03.00][00:09.00] Hello\n[00:04.00] World", Plain: "Hello\nWorld\nExtra"));
        Assert.Equal(["Hello", "World", "Extra"], lines);
    }

    [Theory]
    [InlineData("Te quiero mucho", "Te quiero mucho.", true)]
    [InlineData("Corazón, no me dejes", "Corazon no me dejes", true)]
    [InlineData("I see the light", "Veo la luz", false)]
    public void SameLine(string a, string b, bool same) => Assert.Equal(same, LyricsTranslator.SameLine(a, b));

    [Theory]
    [InlineData(null, "es")]
    [InlineData("pt", "pt")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("es&x=1", "es")]
    public void Target(string? tag, string expected) => Assert.Equal(expected, LyricsTranslator.NormalizeTarget(tag));
}
