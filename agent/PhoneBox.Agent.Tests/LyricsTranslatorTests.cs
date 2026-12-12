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
        public List<(string Url, string? Key, string Body)> GeminiAsked { get; } = [];
        public HttpStatusCode GeminiCode { get; set; } = HttpStatusCode.OK;
        public string GeminiError { get; set; } = "RESOURCE_EXHAUSTED";
        /// <summary>The lines in → the song's language and the lines out (null: Gemini's answer for <see cref="translate"/>).</summary>
        public Func<List<string>, (string Lang, List<string> Lines)>? Gemini { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host.Contains("generativelanguage"))
            {
                var body = await request.Content!.ReadAsStringAsync(ct);
                GeminiAsked.Add((request.RequestUri.ToString(), request.Headers.TryGetValues("x-goog-api-key", out var k) ? k.Single() : null, body));
                if (GeminiCode != HttpStatusCode.OK)
                    return new HttpResponseMessage(GeminiCode) { Content = new StringContent(JsonSerializer.Serialize(new { error = new { code = (int)GeminiCode, status = GeminiError } })) };
                using var doc = JsonDocument.Parse(body);
                var asked = JsonSerializer.Deserialize<List<string>>(doc.RootElement.GetProperty("contents")[0].GetProperty("parts")[0].GetProperty("text").GetString()!)!;
                var (lang, outLines) = Gemini is not null ? Gemini(asked)
                    : ("en", asked.Select(l => translate(l, "es").Text).ToList());
                var inner = JsonSerializer.Serialize(new { language = lang, lines = outLines });
                var answer = JsonSerializer.Serialize(new { candidates = new[] { new { content = new { parts = new[] { new { text = inner } }, role = "model" }, finishReason = "STOP" } } });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
            }
            return await Other(request);
        }

        private Task<HttpResponseMessage> Other(HttpRequestMessage request)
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

    private static readonly TranslatorAccess WithGemini = new(GeminiKey: "test-key-123");

    [Fact]
    public async Task GeminiTranslatesFirstWithTheKeyInAHeader()
    {
        var google = new Google(FakeEnglish);
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google);
        string[] lines = ["I see the light", "Oh oh oh", "Te quiero mucho", "Dance all night"];
        var a = await tr.TranslateAsync(lines, "es", WithGemini, CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("gemini", a.Source);
        Assert.Equal("en", a.Lang);
        Assert.Equal(new Dictionary<string, string> { ["I see the light"] = "Veo la luz", ["Dance all night"] = "Baila toda la noche" }, a.Lines);
        var (url, key, body) = Assert.Single(google.GeminiAsked);
        Assert.Equal("test-key-123", key);
        Assert.DoesNotContain("test-key", url);
        Assert.DoesNotContain("test-key", body);
        Assert.EndsWith("/v1beta/models/" + LyricsTranslator.DefaultGeminiModel + ":generateContent", url);
        Assert.Contains("Spanish", body);
        Assert.Empty(google.Asked); // neither Google nor MyMemory
    }

    [Fact]
    public async Task WithoutAKeyGeminiIsNotAsked()
    {
        var google = new Google(FakeEnglish);
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google);
        var a = await tr.TranslateAsync(["I see the light"], "es", new TranslatorAccess(GeminiKey: "  "), CancellationToken.None);
        Assert.Equal("google", a.Source);
        Assert.Empty(google.GeminiAsked);
    }

    [Fact]
    public async Task WhenGeminiRefusesGoogleTranslatesAndGeminiRests()
    {
        long now = 0;
        var google = new Google(FakeEnglish) { GeminiCode = HttpStatusCode.TooManyRequests };
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google, () => now);
        var a = await tr.TranslateAsync(["I see the light"], "es", WithGemini, CancellationToken.None);
        Assert.Equal("google", a.Source);
        Assert.Equal("Veo la luz", a.Lines!["I see the light"]);
        await tr.TranslateAsync(["Dance all night"], "es", WithGemini, CancellationToken.None);
        Assert.Single(google.GeminiAsked); // resting
        now += LyricsTranslator.GeminiRestMs + 1;
        google.GeminiCode = HttpStatusCode.OK;
        var c = await tr.TranslateAsync(["Oh oh oh", "I see the light", "Dance all night"], "es", WithGemini, CancellationToken.None);
        Assert.Equal("gemini", c.Source);
        Assert.Equal(2, google.GeminiAsked.Count);
    }

    [Fact]
    public async Task ARejectedKeyRestsLonger()
    {
        long now = 0;
        var google = new Google(FakeEnglish) { GeminiCode = HttpStatusCode.BadRequest, GeminiError = "INVALID_ARGUMENT" };
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google, () => now);
        await tr.TranslateAsync(["I see the light"], "es", WithGemini, CancellationToken.None);
        now += LyricsTranslator.GeminiRestMs + 1;
        await tr.TranslateAsync(["Dance all night"], "es", WithGemini, CancellationToken.None);
        Assert.Single(google.GeminiAsked);
        now += LyricsTranslator.GeminiBadKeyRestMs;
        await tr.TranslateAsync(["Oh oh oh", "Dance all night"], "es", WithGemini, CancellationToken.None);
        Assert.Equal(2, google.GeminiAsked.Count);
    }

    [Fact]
    public async Task GeminiGivingAnotherNumberOfLinesFallsBackToGoogle()
    {
        var google = new Google(FakeEnglish) { Gemini = _ => ("en", ["Veo la luz y bailo toda la noche"]) };
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google);
        var a = await tr.TranslateAsync(["I see the light", "Dance all night"], "es", WithGemini, CancellationToken.None);
        Assert.Equal("google", a.Source);
        Assert.Equal("Baila toda la noche", a.Lines!["Dance all night"]);
    }

    [Fact]
    public async Task ASongGeminiSaysIsInTheTargetLanguageIsSame()
    {
        var google = new Google(FakeEnglish) { Gemini = l => ("es", l) };
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google);
        var a = await tr.TranslateAsync(["Te quiero mucho", "Mi amor"], "es", WithGemini, CancellationToken.None);
        Assert.Equal("same", a.Status);
        Assert.Equal("gemini", a.Source);
    }

    [Fact]
    public async Task ASongKeptFromGoogleIsTranslatedAgainByGeminiOnce()
    {
        string[] lines = ["I see the light", "Dance all night"];
        var first = new Google(FakeEnglish);
        using (var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, first, cacheDir: _dir))
            Assert.Equal("google", (await tr.TranslateAsync(lines, "es", CancellationToken.None)).Source);
        var second = new Google(FakeEnglish);
        using (var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, second, cacheDir: _dir))
            Assert.Equal("gemini", (await tr.TranslateAsync(lines, "es", WithGemini, CancellationToken.None)).Source);
        var third = new Google(FakeEnglish);
        using (var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, third, cacheDir: _dir))
            Assert.Equal("gemini", (await tr.TranslateAsync(lines, "es", WithGemini, CancellationToken.None)).Source);
        Assert.Single(second.GeminiAsked);
        Assert.Empty(third.GeminiAsked);
    }

    [Fact]
    public async Task TheWidgetsInstructionsGoToGeminiAndMakeAnotherTranslation()
    {
        var google = new Google(FakeEnglish);
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, google);
        string[] lines = ["I see the light"];
        await tr.TranslateAsync(lines, "es", WithGemini, CancellationToken.None);
        await tr.TranslateAsync(lines, "es", WithGemini with { Instructions = "Usá voseo" }, CancellationToken.None);
        Assert.Equal(2, google.GeminiAsked.Count);
        Assert.DoesNotContain("Usá voseo", google.GeminiAsked[0].Body);
        Assert.Contains("Usá voseo", JsonDocument.Parse(google.GeminiAsked[1].Body).RootElement.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        await tr.TranslateAsync(lines, "es", WithGemini with { Instructions = "Usá voseo" }, CancellationToken.None);
        Assert.Equal(2, google.GeminiAsked.Count);
    }

    [Fact]
    public void ParseGeminiReadsTheJsonText()
    {
        var answer = """{"candidates":[{"content":{"parts":[{"text":"{\"language\":\"en\",\"lines\":[\"Veo la luz\",\"Oh oh\"]}"}]},"finishReason":"STOP"}]}""";
        var (lang, lines) = LyricsTranslator.ParseGemini(answer);
        Assert.Equal("en", lang);
        Assert.Equal(["Veo la luz", "Oh oh"], lines);
        Assert.Throws<LyricsTranslator.GeminiException>(() => LyricsTranslator.ParseGemini("""{"promptFeedback":{"blockReason":"OTHER"}}"""));
    }

    [Theory]
    [InlineData(null, LyricsTranslator.DefaultGeminiModel)]
    [InlineData("models/gemini-2.5-flash-lite", "gemini-2.5-flash-lite")]
    [InlineData("gemini/../x?key=1", LyricsTranslator.DefaultGeminiModel)]
    public void Model(string? given, string expected) => Assert.Equal(expected, LyricsTranslator.NormalizeModel(given));

    [Fact]
    public void TheGeminiKeyIsNotInPlainSettingsReadsNorSentToThePhone()
    {
        var cfg = new AgentConfig { Translation = new TranslationConfig { GeminiKey = "secret-gemini-key" } };
        var json = JsonSerializer.SerializeToNode(cfg, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        Assert.Contains("secret-gemini-key", json.ToJsonString());
        SettingsSecrets.Redact(json);
        Assert.DoesNotContain("secret-gemini-key", json.ToJsonString());
        Assert.DoesNotContain("secret-gemini-key", JsonSerializer.Serialize(cfg.ToPublic()));
        // a save without the key keeps the stored one
        var proposed = new AgentConfig { Translation = new TranslationConfig() };
        SettingsSecrets.Keep(proposed, cfg, "{}");
        Assert.Equal("secret-gemini-key", proposed.Translation.GeminiKey);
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
