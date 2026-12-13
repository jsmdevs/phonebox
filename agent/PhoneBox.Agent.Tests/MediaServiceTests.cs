using PhoneBox.Agent;
using Xunit;

// Fork: the streaming service Now playing shows the logo of, from the player's id or a browser's tab names.
public sealed class MediaServiceTests
{
    [Theory]
    [InlineData("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "spotify")]
    [InlineData("Spotify.exe", "spotify")]
    [InlineData("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App", "applemusic")]
    [InlineData("com.squirrel.TIDAL.TIDAL", "tidal")]
    [InlineData("Chrome._crx_cinhimbnkkaeohfgghhklpknlkffjgod", "youtubemusic")]
    [InlineData("com.github.th-ch.youtube-music", "youtubemusic")]
    [InlineData("Deezer.62021768415AF_q7m17pa7q8kj0!Deezer.Music", "deezer")]
    [InlineData("Amazon Music", "amazonmusic")]
    [InlineData("Chrome", null)]
    [InlineData("5319275A.WhatsAppDesktop_cv1g1gvanyjgm!App", null)]
    [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", null)]
    public void AppsNameTheirService(string id, string? expected) => Assert.Equal(expected, MediaService.FromName(id));

    [Fact]
    public void BrowsersAreLookedUpButWebAppsAreNot()
    {
        Assert.True(MediaService.IsBrowser("Chrome", "Chrome"));
        Assert.True(MediaService.IsBrowser("MSEdge", "Edge"));
        Assert.False(MediaService.IsBrowser("Chrome._crx_abc", "Chrome._crx_abc"));
        Assert.False(MediaService.IsBrowser("Spotify.exe", "Spotify"));
    }

    [Fact]
    public void TheAudibleTabNamesTheService()
    {
        string[] tabs = ["tidal svg logo - Buscar con Google", "PhoneBox Settings", "YouTube Music: Reproducción de audio", "Gmail"];
        Assert.Equal("youtubemusic", MediaService.FromTabs(tabs, "I Kissed A Girl"));
    }

    [Fact]
    public void SpotifysSongTitleTabIsSpotify()
    {
        string[] tabs = ["Go Easy (from GTAVI: The Album) • Dua Lipa, Grand Theft Auto VI - Audio playing", "Go Easy lyrics - Google Search"];
        Assert.Equal("spotify", MediaService.FromTabs(tabs, "Go Easy (from GTAVI: The Album)"));
    }

    [Fact]
    public void TwoSoundingTabsPickTheOneWithTheSong()
    {
        string[] tabs = ["Some video - YouTube - Audio playing", "Song • Artist - Audio playing"];
        Assert.Equal("spotify", MediaService.FromTabs(tabs, "Song"));
        Assert.Null(MediaService.FromTabs(tabs, "Some other song")); // YouTube and Spotify both sound: unclear, no logo
    }

    [Fact]
    public void ATabThatOnlyMentionsAServiceIsNoPlayer()
    {
        string[] tabs = ["Tidal music Icons, Logos – Free Download", "Spotify – Web Player"];
        Assert.Null(MediaService.FromTabs(tabs, "Video title"));
    }
}
