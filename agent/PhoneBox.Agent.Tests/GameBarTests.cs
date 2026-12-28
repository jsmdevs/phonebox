using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

/// <summary>
/// Fork patch, Game Bar widget: only its own widget may press the keys, and the captures folder says when the last
/// capture was taken and whether a video is still being recorded. The folder, the clock and the keys are made up.
/// </summary>
public sealed class GameBarTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("pb-gamebar-").FullName;
    private string Captures => Path.Combine(_dir, "Captures");
    private DateTime _now = new(2026, 12, 11, 4, 0, 0, DateTimeKind.Utc);
    private readonly List<string> _sent = [];

    public GameBarTests() => Directory.CreateDirectory(Captures);
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private GameBar Make(object? options = null, bool pageEnabled = true)
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            pages = new object[]
            {
                new { id = "home", title = "Home", enabled = true, widgets = Array.Empty<object>() }, // a phone always has one page shown
                new { id = "games", title = "Games", enabled = pageEnabled, widgets = new[] { new { id = "gb", type = "gamebar", x = 0, y = 4, w = 6, h = 2, options = options ?? new { } } } },
            },
        }));
        return new GameBar(new ConfigStore(path), NullLogger<GameBar>.Instance)
        {
            FolderOverride = () => Captures,
            UtcNow = () => _now,
            Send = _sent.Add,
        };
    }

    private void File_(string name, DateTime created, DateTime written)
    {
        var p = Path.Combine(Captures, name);
        File.WriteAllText(p, "x");
        File.SetCreationTimeUtc(p, created);
        File.SetLastWriteTimeUtc(p, written);
    }

    private static JsonElement Json(object body) => JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web);

    [Fact]
    public void Presses_the_game_bar_shortcuts()
    {
        var bar = Make();
        Assert.Equal(200, bar.Act(null, "games/gb", "record").Status);
        Assert.Equal(200, bar.Act(null, "games/gb", "screenshot").Status);
        Assert.Equal(200, bar.Act(null, "games/gb", "clip").Status);
        Assert.Equal(new[] { "win+alt+r", "win+alt+printscreen", "win+alt+g" }, _sent);
        foreach (var keys in _sent) KeySender.Parse(keys); // every shortcut is one the key sender knows
    }

    [Fact]
    public void Only_its_own_widget_on_an_enabled_page_with_keys_allowed()
    {
        Assert.Equal(404, Make().Act(null, "games/other", "record").Status);
        Assert.Equal(404, Make(pageEnabled: false).Act(null, "games/gb", "record").Status);
        Assert.Equal(403, Make(new { allow = false }).Act(null, "games/gb", "record").Status);
        Assert.Equal(400, Make().Act(null, "games/gb", "shutdown").Status);
        Assert.Empty(_sent);
    }

    [Fact]
    public void Reads_the_last_capture_and_a_recording_in_progress()
    {
        var bar = Make();
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return; // creation times can't be set on Linux
        File_("old.png", _now.AddMinutes(-30), _now.AddMinutes(-30));
        File_("clip.mp4", _now.AddMinutes(-4), _now.AddMinutes(-4).AddSeconds(1));
        var (last, recording) = bar.Scan(Captures);
        Assert.Equal("video", last!.Kind);
        Assert.Null(recording);

        File_("game.mp4", _now.AddMinutes(-3), _now.AddSeconds(-1)); // still growing
        (last, recording) = bar.Scan(Captures);
        Assert.Equal(_now.AddMinutes(-3), recording);
        Assert.Equal(180_000, Json(bar.State(null, "games/gb").Body).GetProperty("recording").GetProperty("elapsed").GetInt64());

        _now = _now.AddSeconds(30); // stopped: not written any more
        Assert.Null(bar.Scan(Captures).Recording);
    }

    [Fact]
    public void State_says_whether_the_keys_are_allowed()
    {
        var state = Json(Make(new { allow = false }).State(null, "games/gb").Body);
        if (!state.GetProperty("supported").GetBoolean()) return;
        Assert.False(state.GetProperty("allowed").GetBoolean());
        Assert.Equal(404, Make().State(null, "nope/gb").Status);
    }
}
