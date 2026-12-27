using PhoneBox.Agent;
using Xunit;

// Fork: the apps Now playing has met, offered in Settings › Now playing also while they are closed.
public sealed class MediaSourcesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"phonebox-media-sources-{Guid.NewGuid():N}");
    private string FilePath => Path.Combine(_dir, "media-sources.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void AnAppStaysAfterItCloses_AndAfterARestart_TheLastSeenFirst()
    {
        var clock = new Clock();
        var sources = new MediaSources(FilePath, clock);
        sources.Note([("Spotify.exe", "Spotify")]);
        clock.Now = clock.Now.AddHours(1);
        sources.Note([("chrome", "Chrome")]);
        sources.Note([]);
        Assert.Equal(["chrome", "Spotify.exe"], new MediaSources(FilePath, clock).All().Select(s => s.Key));
        clock.Now = clock.Now.AddHours(1);
        sources.Note([("SPOTIFY.exe", "Spotify")]); // the same app, whatever its case
        var all = sources.All();
        Assert.Equal(["SPOTIFY.exe", "chrome"], all.Select(s => s.Key));
        Assert.Equal(clock.Now, all[0].Last);
    }

    [Fact]
    public void AnAppThatKeepsPlayingIsNotWrittenOnEveryReading()
    {
        var clock = new Clock();
        var sources = new MediaSources(FilePath, clock);
        sources.Note([("chrome", "Chrome")]);
        File.Delete(FilePath);
        clock.Now = clock.Now.AddMinutes(5);
        sources.Note([("chrome", "Chrome")]);
        Assert.False(File.Exists(FilePath));
        clock.Now = clock.Now.AddMinutes(30);
        sources.Note([("chrome", "Chrome")]);
        Assert.True(File.Exists(FilePath));
    }

    [Fact]
    public void TheOldestGoesPastTheLimit_AndABrokenFileCountsAsNone()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ not a list");
        var clock = new Clock();
        var sources = new MediaSources(FilePath, clock);
        Assert.Empty(sources.All());
        for (var i = 0; i <= MediaSources.Max; i++) { clock.Now = clock.Now.AddMinutes(1); sources.Note([($"app{i}", "")]); }
        Assert.Equal(MediaSources.Max, sources.All().Count);
        Assert.DoesNotContain(sources.All(), s => s.Key == "app0");
    }
}
