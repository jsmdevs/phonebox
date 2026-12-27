using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Fork patch: the "a game opens" condition, read from what the Games Tab collector pushes.</summary>
public sealed class GameOpenedRuleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"phonebox-game-{Guid.NewGuid():N}");
    private readonly ConfigStore _cfg;
    private readonly PushStore _push;
    private readonly RuleEngine _engine;
    private long _ticks = 1_000_000;

    public GameOpenedRuleTests()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, "{}");
        _cfg = new ConfigStore(path);
        _push = new PushStore(NullLogger<PushStore>.Instance, Path.Combine(_dir, "push.json"));
        _engine = new RuleEngine(_cfg, _push, new SessionMonitor(NullLogger<SessionMonitor>.Instance, _cfg), new MediaMonitor(NullLogger<MediaMonitor>.Instance),
            new SystemMonitor(NullLogger<SystemMonitor>.Instance), new PrivacyMonitor(NullLogger<PrivacyMonitor>.Instance),
            new CalendarMonitor(_cfg, NullLogger<CalendarMonitor>.Instance), new ObsMonitor(_cfg, NullLogger<ObsMonitor>.Instance),
            new QuotaMonitor(NullLogger<QuotaMonitor>.Instance), new GitHubMonitor(NullLogger<GitHubMonitor>.Instance),
            new BatteryMonitor(NullLogger<BatteryMonitor>.Instance), new PingMonitor(), new AudioControl(),
            NullLogger<RuleEngine>.Instance) { Ticks = () => _ticks };
    }

    public void Dispose() { _push.Dispose(); try { Directory.Delete(_dir, true); } catch { } }

    private string? Save(string extra = "", string then = "goto") =>
        _cfg.Save($$"""{"pages":[{"id":"mine","title":"Games","widgets":[]}],"rules":[{"id":"g","name":"Game","when":"game-opened","then":"{{then}}","page":"mine","whileActive":false{{extra}}}]}""");

    private static object G(string exe) => new { n = exe.ToUpperInvariant(), exe };

    private void Idle() => _push.Set("game", JsonSerializer.SerializeToElement(new { on = false }), null);

    private void Game(string front, int? sec, params string[] behind) => _push.Set("game", JsonSerializer.SerializeToElement(
        new { on = true, g = G(front), sec, background = behind.Select(b => new { g = G(b) }).ToArray() }), null);

    /// <summary>One pass, a second later: the page switches the phone was asked for.</summary>
    private int Pass(int seconds = 1)
    {
        _ticks += seconds * 1000L;
        var seq = _push.Seq;
        _engine.Evaluate();
        var events = _push.Since(seq);
        Assert.DoesNotContain(events, e => e.Kind == "back");
        var gotos = events.Where(e => e.Kind == "goto").ToList();
        Assert.All(gotos, e =>
        {
            Assert.Equal("mine", e.Data!.Value.GetProperty("page").GetString());
            Assert.False(e.Data!.Value.GetProperty("hold").GetBoolean());
        });
        return gotos.Count;
    }

    [Fact]
    public void AGameActsOnceForAsLongAsItRunsAndNothingGoesBackWhenItCloses()
    {
        Assert.Null(Save());
        Idle();
        Assert.Equal(0, Pass());
        Game("hades", 0);
        Assert.Equal(1, Pass());
        for (var s = 1; s < 200; s++) { Game("hades", s); Assert.Equal(0, Pass()); }
        Idle();
        for (var s = 0; s < 10; s++) Assert.Equal(0, Pass());
    }

    [Fact]
    public void AnotherGameActsWithTheFirstStillOpenAndGoingBackToTheFirstDoesNot()
    {
        Assert.Null(Save());
        Pass(); // the rule starts to look
        Game("hades", 0);
        Assert.Equal(1, Pass());
        Game("celeste", 0, "hades");
        Assert.Equal(1, Pass());
        for (var s = 1; s < 120; s++) { Game("celeste", s, "hades"); Assert.Equal(0, Pass()); }
        Game("hades", 0, "celeste"); // the collector starts its session over
        Assert.Equal(0, Pass());
    }

    [Fact]
    public void TheSameGameActsAgainOnlyAfterItWasClosedForAMinute()
    {
        Assert.Null(Save());
        Pass(); // the rule starts to look
        Game("hades", 0);
        Assert.Equal(1, Pass());
        Idle();
        Pass(30);
        Game("hades", 0);
        Assert.Equal(0, Pass()); // restarted itself
        Idle();
        Pass(70);
        Game("hades", 0);
        Assert.Equal(1, Pass());
    }

    [Fact]
    public void AGameBehindCountsWhenItFirstComesToTheFront()
    {
        Assert.Null(Save());
        Game("hades", null);
        Assert.Equal(0, Pass());
        Game("hades", 0);
        Assert.Equal(1, Pass());
    }

    [Fact]
    public void AGameThatWasAlreadyOpenDoesNotAct()
    {
        Assert.Null(Save());
        Game("hades", 600); // the agent started in the middle of it
        Assert.Equal(0, Pass());
        Game("celeste", 0);
        _engine.Pause(10);
        Assert.Equal(0, Pass()); // opened during the pause
        _engine.Pause(0);
        Game("celeste", 1);
        Assert.Equal(0, Pass());
    }

    [Fact]
    public void AValueLeftByAStoppedCollectorDoesNotCount()
    {
        var item = new PushItem(JsonSerializer.SerializeToElement(new { on = true, g = G("hades"), sec = 5 }), 1_000_000, null);
        Assert.Null(new GameOpenings().Observe(item, 1_000_000 + GameOpenings.FreshMs + 1, 0));
        Assert.Equal("HADES", new GameOpenings().Observe(item, 1_000_000, 0)?.Name);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("\"text\"")]
    [InlineData("""{"on":true}""")]
    [InlineData("""{"on":true,"g":[],"sec":1}""")]
    [InlineData("""{"on":true,"g":{"exe":5},"sec":1,"background":[1,{"g":null}]}""")]
    public void AValueOfAnotherShapeIsNoGame(string json) =>
        Assert.Null(new GameOpenings().Observe(new PushItem(JsonDocument.Parse(json).RootElement, 0, null), 0, 0));

    [Fact]
    public void TheNamesChooseTheGames()
    {
        Assert.Null(Save(""","match":"celeste" """));
        Game("hades", 0);
        Assert.Equal(0, Pass());
        Game("celeste", 0, "hades");
        Assert.Equal(1, Pass());
    }

    [Fact]
    public void WhatOneMomentCannotDoIsRefused()
    {
        Assert.NotNull(Save(""","forSec":5"""));
        Assert.NotNull(Save(""","not":true"""));
        Assert.NotNull(Save(then: "night"));
        Assert.NotNull(_cfg.Save("""{"rules":[{"when":"game-opened","then":"goto","page":"home","whileActive":true}]}"""));
    }
}
