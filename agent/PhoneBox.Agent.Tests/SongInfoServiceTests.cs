using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Fork patch: the About the song widget. Genius's description, "?" taken as none (then Gemini writes one), the
/// description and the lyrics translated in one Gemini request, and the Genius token kept off the phone.
/// </summary>
public sealed class SongInfoServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-songinfo-" + Guid.NewGuid().ToString("N"));
    public SongInfoServiceTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private const string Desc = "\"Midnight Circuit\" is the lead single.\n\nThe narrator drives at night.";

    /// <summary>Genius, LRCLIB and Gemini in one fake network.</summary>
    private sealed class Net : HttpMessageHandler
    {
        public string? Description { get; set; } = Desc;
        public bool LyricsFound { get; set; } = true;
        public List<string> Genius { get; } = [];
        public List<JsonObject> Gemini { get; } = [];
        public string? GeniusAuth { get; private set; }
        public HttpStatusCode GeminiCode { get; set; } = HttpStatusCode.OK;
        /// <summary>Models that answer 503 UNAVAILABLE; every model asked, in order.</summary>
        public HashSet<string> BusyModels { get; } = [];
        public List<string> Models { get; } = [];
        public int Google { get; private set; }
        public string GeminiDescription { get; set; } = "«Midnight Circuit» es el sencillo principal.\n\nEl narrador maneja de noche.";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.Host == "api.genius.com")
            {
                lock (Genius) Genius.Add(uri.PathAndQuery);
                GeniusAuth = request.Headers.Authorization?.ToString();
                if (uri.AbsolutePath == "/search")
                    return Json(new { response = new { hits = new object[] {
                        new { type = "song", result = new { id = 1, title = "Other Song", artist_names = "Neon Harbor" } },
                        new { type = "song", result = new { id = 2, title = "Midnight Circuit", artist_names = "Someone Else" } },
                        new { type = "song", result = new { id = 3, title = "Midnight Circuit", artist_names = "Neon Harbor" } } } } });
                return Json(new { response = new { song = new { id = 3, title = "Midnight Circuit", artist_names = "Neon Harbor", url = "https://genius.com/x",
                    description = new { plain = Description } } } });
            }
            if (uri.Host == "lrclib.net")
                return LyricsFound
                    ? Json(new[] { new { trackName = "Midnight Circuit", artistName = "Neon Harbor", albumName = "", duration = 200, instrumental = false, plainLyrics = "Hold the current\nDon't let go", syncedLyrics = (string?)null } })
                    : Json(Array.Empty<object>());
            if (uri.Host == "translate.googleapis.com")
            {
                Google++;
                var q = System.Web.HttpUtility.ParseQueryString(uri.Query)["q"]!;
                return Json(new object[] { new object[] { new object[] { "ES " + q, q } }, null!, "en" });
            }
            if (uri.Host.Contains("generativelanguage"))
            {
                var model = uri.AbsolutePath.Split('/').Last().Split(':')[0];
                lock (Models) Models.Add(model);
                if (BusyModels.Contains(model))
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("""{"error":{"code":503,"status":"UNAVAILABLE"}}""") };
            }
            if (uri.Host.Contains("generativelanguage") && GeminiCode != HttpStatusCode.OK)
                return new HttpResponseMessage(GeminiCode) { Content = new StringContent(GeminiCode == HttpStatusCode.TooManyRequests
                    ? """{"error":{"code":429,"status":"RESOURCE_EXHAUSTED"}}""" : """{"error":{"code":503,"status":"UNAVAILABLE"}}""") };
            if (uri.Host.Contains("generativelanguage"))
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
                lock (Gemini) Gemini.Add(body);
                var user = JsonNode.Parse(body["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>())!;
                var lines = user is JsonArray arr ? arr : user["lines"]!.AsArray();
                var outLines = lines.Select(l => "ES " + l!.GetValue<string>()).ToList();
                var inner = JsonSerializer.Serialize(new { language = "en", lines = outLines, description = GeminiDescription });
                return Json(new { candidates = new[] { new { content = new { parts = new[] { new { text = inner } } } } } });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object o) => new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
    }

    private ConfigStore Config(bool lyricsWidget = true, string genius = "genius-token", string gemini = "gemini-key", bool ai = true, int minChars = 0, string asked = "")
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".json");
        var lyrics = lyricsWidget ? """,{"id":"l","type":"lyrics","x":0,"y":0,"w":6,"h":4,"options":{"lookup":true,"translate":"only","translateTo":"es"}}""" : "";
        var aiOn = ai ? "true" : "false";
        File.WriteAllText(path, $$$"""
            {"translation":{"geminiKey":"{{{gemini}}}"},"genius":{"token":"{{{genius}}}"},
             "pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"s","type":"songinfo","x":6,"y":0,"w":6,"h":4,"options":{"translateTo":"es","aiFallback":{{{aiOn}}},"minGeniusChars":{{{minChars}}},"aiInstructions":{{{JsonSerializer.Serialize(asked)}}}}}{{{lyrics}}}]}]}
            """);
        return new ConfigStore(path);
    }

    private static MediaSnapshot Track() => new("Spotify", "Midnight Circuit", "Neon Harbor", "", true, 1000, 200_000, 0, true);

    private static (SongInfoService Info, LyricsTranslator Tr, LyricsService Lyrics) Make(ConfigStore cfg, Net net, string? cacheDir = null)
    {
        var lyrics = new LyricsService(cfg, NullLogger<LyricsService>.Instance, net);
        var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, net);
        return (new SongInfoService(cfg, lyrics, tr, NullLogger<SongInfoService>.Instance, net, cacheDir: cacheDir), tr, lyrics);
    }

    private static string UserText(JsonObject req) => req["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>();
    private static string SystemText(JsonObject req) => req["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>();

    [Fact]
    public async Task TheWidgetsExtraInstructionsGoToGeminiWhenItWritesTheDescription()
    {
        var net = new Net { Description = "?", LyricsFound = false };
        var (info, _, _) = Make(Config(lyricsWidget: false, asked: "Add trivia about the song"), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("gemini", a.Source);
        Assert.Contains("Add trivia about the song", SystemText(net.Gemini.Single()));
    }

    [Fact]
    public async Task TheWidgetsExtraInstructionsAreNotUsedForGeniussDescription()
    {
        var net = new Net { LyricsFound = false };
        var (info, _, _) = Make(Config(lyricsWidget: false, asked: "Add trivia about the song"), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("genius", a.Source);
        Assert.DoesNotContain("Add trivia", SystemText(net.Gemini.Single()));
    }

    [Fact]
    public async Task OffScreenGeminiWaitsButGeniusIsAsked()
    {
        var net = new Net { Description = "?", LyricsFound = false };
        var (info, _, _) = Make(Config(lyricsWidget: false), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None, prefetch: true);
        Assert.Equal("deferred", a.Status);
        Assert.NotEmpty(net.Genius);
        Assert.Empty(net.Gemini);
        var b = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("ok", b.Status);
        Assert.Single(net.Gemini);
    }

    [Fact]
    public async Task OffScreenASpanishGeniusDescriptionIsShownAtOnce()
    {
        var net = new Net { Description = "«Midnight Circuit» es el primer sencillo del segundo álbum de la banda. La canción habla de un narrador que maneja por la ciudad de noche y de los recuerdos que se le cruzan en el camino." };
        var (info, _, _) = Make(Config(lyricsWidget: false), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None, prefetch: true);
        Assert.Equal("ok", a.Status);
        Assert.Equal("genius", a.Source);
        Assert.Empty(net.Gemini);
    }

    [Fact]
    public async Task NewExtraInstructionsWriteTheDescriptionAgain()
    {
        var dir = Path.Combine(_dir, "song-info-" + Guid.NewGuid().ToString("N"));
        var net = new Net { Description = "?", LyricsFound = false };
        var (first, _, _) = Make(Config(lyricsWidget: false), net, dir);
        Assert.Equal("ok", (await first.ForAsync(Track(), null, "p/s", CancellationToken.None)).Status);
        var (second, _, _) = Make(Config(lyricsWidget: false), net, dir);
        await second.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Single(net.Gemini);
        var (third, _, _) = Make(Config(lyricsWidget: false, asked: "Add trivia"), net, dir);
        Assert.Equal("ok", (await third.ForAsync(Track(), null, "p/s", CancellationToken.None)).Status);
        Assert.Equal(2, net.Gemini.Count);
    }

    [Fact]
    public async Task AGeniusDescriptionShorterThanTheMinimumIsWrittenByGeminiFromIt()
    {
        var net = new Net { LyricsFound = false };
        var (info, _, _) = Make(Config(lyricsWidget: false, minChars: 250), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("gemini", a.Source);
        var user = UserText(net.Gemini.Single());
        Assert.Contains("genius_note", user);
        Assert.Contains("lead single", user);
        Assert.DoesNotContain("\"description\"", user);
    }

    [Fact]
    public async Task AGeniusDescriptionAtTheMinimumIsShown()
    {
        var net = new Net { LyricsFound = false };
        var (info, _, _) = Make(Config(lyricsWidget: false, minChars: Desc.Length), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("genius", a.Source);
        Assert.DoesNotContain("genius_note", UserText(net.Gemini.Single()));
    }

    [Fact]
    public async Task AShortGeniusDescriptionIsStillShownWhenGeminiKnowsNothing()
    {
        var net = new Net { LyricsFound = false, GeminiDescription = "", Description = "«Midnight Circuit» es el primer sencillo de la banda y habla de manejar de noche." };
        var (info, _, _) = Make(Config(lyricsWidget: false, minChars: 250), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("genius", a.Source);
        Assert.StartsWith("«Midnight Circuit» es el primer", a.Text);
    }

    public static TheoryData<Exception, string, int?> Failures() => new()
    {
        { new HttpRequestException("Gemini answered 503 UNAVAILABLE"), "overloaded", 503 },
        { new HttpRequestException("x", null, HttpStatusCode.InternalServerError), "overloaded", 500 },
        { new HttpRequestException("Gemini answered 429 RESOURCE_EXHAUSTED"), "quota", 429 },
        { new HttpRequestException("MyMemory's daily quota is used up"), "quota", null },
        { new HttpRequestException("Genius answered 401"), "badkey", 401 },
        { new LyricsTranslator.GeminiException("Gemini answered 400 INVALID_ARGUMENT", badKey: true), "badkey", 400 },
        { new HttpRequestException("Genius answered 404"), "refused", 404 },
        { new HttpRequestException("No such host", new System.Net.Sockets.SocketException(11001)), "network", null },
        { new TaskCanceledException("timeout"), "network", null },
        { new JsonException("bad"), "refused", null },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public void AFailureNamesItsReason(Exception ex, string code, int? status)
    {
        var r = SongReason.Of("gemini", ex);
        Assert.Equal("gemini", r.Source);
        Assert.Equal(code, r.Code);
        Assert.Equal(status, r.Status);
    }

    [Fact]
    public async Task NothingFoundSaysWhyForEachService()
    {
        var net = new Net { Description = "?", GeminiDescription = "", LyricsFound = false };
        var (info, _, _) = Make(Config(lyricsWidget: false), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("none", a.Status);
        Assert.Equal(["genius:nodesc", "gemini:unknown"], a.Reasons!.Select(r => r.Source + ":" + r.Code));
    }

    [Fact]
    public async Task AShortGeniusDescriptionGeminiCouldNotCompleteIsFlaggedAndNotKept()
    {
        var net = new Net { LyricsFound = false, GeminiDescription = "", Description = "«Midnight Circuit» es el primer sencillo de la banda y habla de manejar de noche." };
        var dir = Path.Combine(_dir, "cache2");
        var (info, _, _) = Make(Config(lyricsWidget: false, minChars: 250), net, dir);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.True(a.ShortFallback);
        Assert.Equal(["genius:short", "gemini:unknown"], a.Reasons!.Select(r => r.Source + ":" + r.Code));
        Assert.Empty(info.Saved());
    }

    [Fact]
    public async Task SavedDescriptionsAreListedWithTheSongAndForgotten()
    {
        var net = new Net { LyricsFound = false };
        var dir = Path.Combine(_dir, "cache");
        var (info, _, _) = Make(Config(lyricsWidget: false), net, dir);
        await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        var saved = Assert.Single(info.Saved());
        Assert.Equal("Midnight Circuit", saved.Title);
        Assert.Equal("Neon Harbor", saved.Artist);
        Assert.Equal(0, info.Forget(title: "Another Song", artist: "Neon Harbor"));
        Assert.Equal(0, info.Forget(key: "../x"));
        Assert.Equal(1, info.Forget(title: "Midnight Circuit", artist: "Neon Harbor"));
        Assert.Empty(info.Saved());
        // looked up again
        await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal(2, net.Gemini.Count);
        Assert.Equal(1, info.Forget());
    }

    [Fact]
    public async Task TheDescriptionAndTheLyricsGoToGeminiInOneRequest()
    {
        var net = new Net();
        var cfg = Config();
        var (info, tr, lyrics) = Make(cfg, net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("genius", a.Source);
        Assert.Equal("gemini", a.TranslatedBy);
        Assert.StartsWith("«Midnight Circuit»", a.Text);
        Assert.Equal("Bearer genius-token", net.GeniusAuth);
        Assert.Single(net.Gemini);
        var user = net.Gemini[0]["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("Hold the current", user);
        Assert.Contains("lead single", user);
        // the lyrics widget then finds its translation kept: no second request
        var found = await lyrics.ForAsync(Track(), null, "p/l", CancellationToken.None);
        var lt = await tr.TranslateAsync(LyricsTranslator.LinesOf(found), "es", new TranslatorAccess(GeminiKey: "gemini-key"), CancellationToken.None);
        Assert.Equal("ok", lt.Status);
        Assert.Equal("ES Hold the current", lt.Lines!["Hold the current"]);
        Assert.Single(net.Gemini);
        // asked again: kept, nobody is asked
        await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Single(net.Gemini);
        Assert.Equal(2, net.Genius.Count);
    }

    [Fact]
    public async Task TheLyricsTranslationAskingFirstTakesTheDescriptionAlong()
    {
        var net = new Net();
        var (info, _, _) = Make(Config(), net);
        await info.PrepareForLyricsAsync(Track(), null, "es", CancellationToken.None);
        Assert.Single(net.Gemini);
        Assert.Equal("ok", (await info.ForAsync(Track(), null, "p/s", CancellationToken.None)).Status);
        Assert.Single(net.Gemini);
    }

    [Theory]
    [InlineData("?")]
    [InlineData("")]
    [InlineData(null)]
    public async Task WithoutAGeniusDescriptionGeminiWritesOne(string? plain)
    {
        var net = new Net { Description = plain, LyricsFound = false };
        var (info, _, _) = Make(Config(lyricsWidget: false), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("gemini", a.Source);
        Assert.Null(a.TranslatedBy);
        var user = net.Gemini.Single()["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("\"song\"", user);
        Assert.Contains("Genius has no description", net.Gemini[0]["systemInstruction"]!.ToJsonString());
    }

    [Fact]
    public async Task GeminiKnowingNothingIsNone()
    {
        var net = new Net { Description = "?", GeminiDescription = "" };
        var (info, _, _) = Make(Config(lyricsWidget: false), net);
        Assert.Equal("none", (await info.ForAsync(Track(), null, "p/s", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task WithTheFallbackOffNothingIsWritten()
    {
        var net = new Net { Description = "?" };
        var (info, _, _) = Make(Config(lyricsWidget: false, ai: false), net);
        Assert.Equal("none", (await info.ForAsync(Track(), null, "p/s", CancellationToken.None)).Status);
        Assert.Empty(net.Gemini);
    }

    [Fact]
    public async Task NothingIsAskedForAnotherWidgetOrWithoutSetup()
    {
        var net = new Net();
        var (info, _, _) = Make(Config(), net);
        Assert.Equal("off", (await info.ForAsync(Track(), null, "p/l", CancellationToken.None)).Status);
        Assert.Equal("idle", (await info.ForAsync(null, null, "p/s", CancellationToken.None)).Status);
        var (bare, _, _) = Make(Config(genius: "", gemini: ""), net);
        var a = await bare.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("none", a.Status);
        Assert.True(a.Setup);
        Assert.Empty(net.Genius);
        Assert.Empty(net.Gemini);
    }

    [Fact]
    public async Task ADescriptionAlreadyInSpanishIsNotTranslated()
    {
        var net = new Net { Description = "«Midnight Circuit» es el primer sencillo de la banda. En la canción, el narrador recorre la ciudad de noche y habla de los pensamientos que no se apagan.", LyricsFound = false };
        var (info, _, _) = Make(Config(lyricsWidget: false), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("genius", a.Source);
        Assert.Null(a.TranslatedBy);
        Assert.Contains("primer sencillo", a.Text);
        Assert.Empty(net.Gemini);
    }

    [Theory]
    [InlineData("\"Midnight Circuit\" is the lead single of the band's second album. The song is about a narrator who drives through the city at night.", "es", false)]
    [InlineData("«Midnight Circuit» es el primer sencillo del segundo álbum de la banda. La canción habla de un narrador que maneja por la ciudad de noche.", "es", true)]
    [InlineData("\"Midnight Circuit\" is the lead single of the band's second album. The song is about a narrator who drives through the city at night.", "en", true)]
    [InlineData("Short text", "es", false)]
    public void LanguageOfADescription(string text, string target, bool same) => Assert.Equal(same, LyricsTranslator.LooksLike(text, target));

    [Fact]
    public async Task LyricsAlreadyInSpanishAreNotSentAnywhere()
    {
        var net = new Net();
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, net);
        string[] song = ["Te quiero más que a la vida", "y en la noche de la ciudad", "no hay nadie que me diga", "que el tiempo se va a olvidar", "de los días que pasamos", "en la orilla del mar"];
        var a = await tr.TranslateAsync(song, "es", new TranslatorAccess(GeminiKey: "gemini-key"), CancellationToken.None);
        Assert.Equal("same", a.Status);
        Assert.Null(a.Source);
        Assert.Empty(net.Gemini);
    }

    [Theory]
    [InlineData("Flower In A Hurricane (feat. Tame Impala, SZA) [From GTAVI: Original Score]", "Flower In A Hurricane")]
    [InlineData("Here Comes The Sun - Remastered 2019", "Here Comes The Sun")]
    [InlineData("Song - Live at Wembley", "Song")]
    [InlineData("Plain Song", null)]
    [InlineData("Up - Down", null)]
    public void GeniusIsSearchedWithTheBareTitleFirst(string title, string? bare)
    {
        var list = SongInfoService.SearchTitles(title);
        if (bare is null) Assert.Equal([title], list);
        else Assert.Equal([bare, title], list);
    }

    [Theory]
    [InlineData("YouTube", null, false)]
    [InlineData("VLC media player", null, false)]
    [InlineData("Google Chrome", "youtubemusic", true)]
    [InlineData("TIDAL", null, true)]
    public async Task OnlyMusicFromAStreamingServiceIsLookedUp(string app, string? service, bool asked)
    {
        var net = new Net();
        var cfg = Config();
        var (info, _, lyrics) = Make(cfg, net);
        var media = new MediaSnapshot(app, "Midnight Circuit", "Neon Harbor", "", true, 1000, 200_000, 0, true) { Service = service };
        var a = await info.ForAsync(media, null, "p/s", CancellationToken.None);
        var l = await lyrics.ForAsync(media, null, "p/l", CancellationToken.None);
        Assert.Equal(asked, a.Status != "notstreaming");
        Assert.Equal(asked, l.Status != "notstreaming");
        Assert.Equal(asked, net.Genius.Count > 0);
    }

    [Fact]
    public async Task WithTheStreamingOptionOffAnyPlayerIsLookedUp()
    {
        var path = Path.Combine(_dir, "any.json");
        File.WriteAllText(path, """{"genius":{"token":"t"},"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"s","type":"songinfo","x":0,"y":0,"w":6,"h":4,"options":{"streamingOnly":false}}]}]}""");
        var net = new Net();
        var (info, _, _) = Make(new ConfigStore(path), net);
        var media = new MediaSnapshot("VLC media player", "Midnight Circuit", "Neon Harbor", "", true, 1000, 200_000, 0, true);
        Assert.NotEqual("notstreaming", (await info.ForAsync(media, null, "p/s", CancellationToken.None)).Status);
        Assert.NotEmpty(net.Genius);
    }

    [Fact]
    public async Task GeminiDownDoesNotStopTheNextSongBeingLookedUp()
    {
        // song A: Genius has nothing and Gemini is overloaded -> error; song B: Genius has a description -> shown at
        // at once (Google asked to translate while Gemini rests), not the error of song A
        var net = new Net { Description = "?", LyricsFound = false, GeminiCode = HttpStatusCode.ServiceUnavailable };
        var (info, _, _) = Make(Config(lyricsWidget: false), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("error", a.Status);
        net.Description = Desc;
        var other = new MediaSnapshot("Spotify", "Other Song", "Neon Harbor", "", true, 1000, 200_000, 0, true);
        var b = await info.ForAsync(other, null, "p/s", CancellationToken.None);
        Assert.Equal("ok", b.Status);
        Assert.Equal("genius", b.Source);
        Assert.True(net.Google > 0, $"google not asked; {b.TranslatedBy} {b.Text} {string.Join(",", b.Reasons?.Select(r => r.Source + ":" + r.Code) ?? [])}");
    }

    [Fact]
    public async Task AnOverloadedModelHandsTheSongToTheBackupModel()
    {
        var net = new Net { BusyModels = { LyricsTranslator.DefaultGeminiModel } };
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, net);
        var a = await tr.TranslateAsync(["Hold the current", "Don't let go"], "es", new TranslatorAccess(GeminiKey: "gemini-key"), CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("gemini", a.Source);
        Assert.Equal([LyricsTranslator.DefaultGeminiModel, LyricsTranslator.DefaultGeminiBackupModel], net.Models);
        Assert.Equal(0, net.Google);
    }

    [Fact]
    public async Task TheBackupModelWritesTheDescriptionToo()
    {
        var net = new Net { Description = "?", BusyModels = { LyricsTranslator.DefaultGeminiModel } };
        var (info, _, _) = Make(Config(lyricsWidget: false), net);
        var a = await info.ForAsync(Track(), null, "p/s", CancellationToken.None);
        Assert.Equal("ok", a.Status);
        Assert.Equal("gemini", a.Source);
        Assert.Equal([LyricsTranslator.DefaultGeminiModel, LyricsTranslator.DefaultGeminiBackupModel], net.Models);
    }

    [Theory]
    [InlineData("off", HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(null, HttpStatusCode.TooManyRequests, 1)]
    [InlineData(LyricsTranslator.DefaultGeminiModel, HttpStatusCode.ServiceUnavailable, 1)]
    [InlineData(null, HttpStatusCode.ServiceUnavailable, 2)]
    public async Task TheBackupModelIsAskedOnlyWhenTheFirstIsOverloaded(string? backup, HttpStatusCode code, int asked)
    {
        var net = new Net { GeminiCode = code };
        using var tr = new LyricsTranslator(NullLogger<LyricsTranslator>.Instance, net);
        var a = await tr.TranslateAsync(["Hold the current", "Don't let go"], "es",
            new TranslatorAccess(GeminiKey: "gemini-key", GeminiBackupModel: backup), CancellationToken.None);
        Assert.Equal(asked, net.Models.Count);
        Assert.NotEqual("gemini", a.Source);
    }

    [Fact]
    public void TheBestHitIsTheSongByThatArtist()
    {
        using var doc = JsonDocument.Parse("""{"response":{"hits":[{"type":"song","result":{"id":1,"title":"Midnight Circuit (Remix)","artist_names":"Neon Harbor"}},{"type":"song","result":{"id":2,"title":"Midnight Circuit","artist_names":"Neon Harbor & Mara"}},{"type":"song","result":{"id":3,"title":"Midnight Circuit","artist_names":"Other"}}]}}""");
        Assert.Equal(2, SongInfoService.BestHit(doc.RootElement, "Midnight Circuit", "Neon Harbor"));
        Assert.Null(SongInfoService.BestHit(doc.RootElement, "Nothing Like It", "Nobody"));
    }

    [Fact]
    public void TheGeniusTokenIsNotInPlainSettingsReadsNorSentToThePhone()
    {
        var cfg = new AgentConfig { Genius = new GeniusConfig { Token = "secret-genius-token" } };
        var json = JsonSerializer.SerializeToNode(cfg, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject();
        SettingsSecrets.Redact(json);
        Assert.DoesNotContain("secret-genius-token", json.ToJsonString());
        Assert.DoesNotContain("secret-genius-token", JsonSerializer.Serialize(cfg.ToPublic()));
        var proposed = new AgentConfig { Genius = new GeniusConfig() };
        SettingsSecrets.Keep(proposed, cfg, "{}");
        Assert.Equal("secret-genius-token", proposed.Genius.Token);
    }
}
