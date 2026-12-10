using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>Fork patch: the air conditioner widget.</summary>
public sealed class AirconConfig
{
    /// <summary>What sends the orders. "broadlink" for now; a Smart Life infrared remote would be another
    /// <see cref="IAirconProvider"/>.</summary>
    public string Provider { get; set; } = "broadlink";
    public string? Host { get; set; }
    public string? Mac { get; set; }
    /// <summary>"tcl112": the agent builds the signals itself and the widget controls everything; null: the learned codes.</summary>
    public string? Protocol { get; set; }
    public List<AirconCode> Codes { get; set; } = [];

    internal static AirconConfig Normalize(AirconConfig? c)
    {
        c ??= new();
        c.Provider = "broadlink";
        c.Protocol = c.Protocol == "tcl112" ? "tcl112" : null;
        c.Host = string.IsNullOrWhiteSpace(c.Host) ? null : c.Host.Trim();
        c.Mac = string.IsNullOrWhiteSpace(c.Mac) ? null : c.Mac.Trim().ToLowerInvariant();
        c.Codes = (c.Codes ?? []).Where(x => x is not null && x.Tidy()).DistinctBy(x => x.Id).Take(100).ToList();
        return c;
    }
}

/// <summary>One learned order. An air conditioner's remote sends its whole state with every press (mode, temperature,
/// fan), so an order is a state to put the unit in, not a key.</summary>
public sealed class AirconCode
{
    public static readonly string[] Modes = ["off", "cool", "heat", "dry", "fan", "auto"];
    public string Mode { get; set; } = "";
    public int? Temp { get; set; }
    /// <summary>The infrared signal as the provider recorded it, Base64.</summary>
    public string Data { get; set; } = "";
    public string Id => Temp is { } t ? Mode + "-" + t.ToString(CultureInfo.InvariantCulture) : Mode;

    internal bool Tidy()
    {
        if (!Modes.Contains(Mode)) return false;
        if (Mode == "off" || Temp is < 10 or > 35) Temp = null;
        var buffer = new byte[4096];
        return !string.IsNullOrEmpty(Data) && Convert.TryFromBase64String(Data, buffer, out var n) && n > 4;
    }
}

/// <summary>Something that can give the air conditioner orders.</summary>
internal interface IAirconProvider
{
    string Id { get; }
    bool Configured(AgentConfig c);
    /// <summary>The states it can put the unit in.</summary>
    IReadOnlyList<AirconCode> Codes(AgentConfig c);
    Task SendAsync(AgentConfig c, AirconCode code, CancellationToken ct);
    /// <summary>It can put the unit in any state, not only the ones in <see cref="Codes"/>.</summary>
    bool Full(AgentConfig c) => false;
    Task SendStateAsync(AgentConfig c, AirconState order, CancellationToken ct) => throw new NotSupportedException();
    /// <summary>The unit's state where the provider keeps one; null for plain infrared, which is one-way.</summary>
    Task<AirconState?> ReadAsync(AgentConfig c, CancellationToken ct) => Task.FromResult<AirconState?>(null);
}

/// <param name="At">Unix milliseconds.</param>
public sealed record AirconState(string Mode, int? Temp, long At, string? Fan = null, bool Eco = false, bool SwingV = false, bool SwingH = false);

internal sealed class BroadlinkAircon(Broadlink remote) : IAirconProvider
{
    public string Id => "broadlink";
    public bool Configured(AgentConfig c) => c.Aircon.Host is not null && (Full(c) || c.Aircon.Codes.Count > 0);
    public bool Full(AgentConfig c) => c.Aircon.Protocol == "tcl112";
    public Task SendStateAsync(AgentConfig c, AirconState order, CancellationToken ct) =>
        remote.SendAsync(c.Aircon.Host!, c.Aircon.Mac, Tcl112.Broadlink(order), ct);
    public IReadOnlyList<AirconCode> Codes(AgentConfig c) => c.Aircon.Codes;
    public Task SendAsync(AgentConfig c, AirconCode code, CancellationToken ct) =>
        remote.SendAsync(c.Aircon.Host!, c.Aircon.Mac, Convert.FromBase64String(code.Data), ct);
}

/// <summary>The air conditioner widget's orders, and the last one sent (kept over restarts).</summary>
internal sealed class AirconService
{
    private readonly ConfigStore _config;
    private readonly ILogger<AirconService> _log;
    private readonly Broadlink _broadlink;
    private readonly IAirconProvider _provider;
    private readonly Lock _gate = new();
    private readonly string _path;
    private AirconState? _last;
    private bool _loaded;

    public AirconService(ConfigStore config, ILogger<AirconService> log) : this(config, log, new Broadlink()) { }
    internal AirconService(ConfigStore config, ILogger<AirconService> log, Broadlink broadlink)
    {
        (_config, _log, _broadlink, _provider) = (config, log, broadlink, new BroadlinkAircon(broadlink));
        _path = Path.Combine(config.DataDir, "aircon.json");
    }

    private AirconState? Last()
    {
        lock (_gate)
        {
            if (_loaded) return _last;
            _loaded = true;
            try { if (File.Exists(_path)) _last = JsonSerializer.Deserialize<AirconState>(File.ReadAllText(_path), ConfigStore.ReadOpts); }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { _log.LogWarning("air conditioner: {Msg}", ex.Message); }
            return _last;
        }
    }

    private void Remember(AirconState state)
    {
        lock (_gate)
        {
            (_last, _loaded) = (state, true);
            try { File.WriteAllText(_path, JsonSerializer.Serialize(state)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.LogWarning("air conditioner: {Msg}", ex.Message); }
        }
    }

    /// <summary>"reported": the state is the unit's own; otherwise it is only the last order sent from here.</summary>
    public async Task<object> StateAsync(CancellationToken ct)
    {
        var c = _config.Get();
        var ready = _provider.Configured(c);
        AirconState? reported = null;
        if (ready)
            try { reported = await _provider.ReadAsync(c, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("air conditioner: {Msg}", ex.Message); }
        return new { configured = ready, provider = _provider.Id, reported = reported is not null, last = reported ?? Last(),
            full = _provider.Full(c) ? new { modes = Tcl112.Modes, fans = Tcl112.Fans, min = Tcl112.MinTemp, max = Tcl112.MaxTemp } : null,
            codes = _provider.Codes(c).Select(x => new { x.Id, x.Mode, x.Temp }) };
    }

    /// <summary>Null when it was sent; otherwise why not.</summary>
    public async Task<(string Code, string Message)?> SendAsync(string? id, CancellationToken ct)
    {
        var c = _config.Get();
        if (!_provider.Configured(c) || _provider.Codes(c).FirstOrDefault(x => x.Id == id) is not { } code) return ("unknown", "This order has not been learned");
        try { await _provider.SendAsync(c, code, ct); }
        catch (BroadlinkException ex) { return (ex.Code, ex.Message); }
        Remember(new(code.Mode, code.Temp, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return null;
    }

    /// <summary>Puts the unit in a whole state. Null when it was sent; otherwise why not.</summary>
    public async Task<(string Code, string Message)?> SendStateAsync(AirconState order, CancellationToken ct)
    {
        var c = _config.Get();
        if (!_provider.Configured(c) || !_provider.Full(c) || Tcl112.Tidy(order) is not { } tidy) return ("unknown", "The air conditioner does not take this order");
        try { await _provider.SendStateAsync(c, tidy, ct); }
        catch (BroadlinkException ex) { return (ex.Code, ex.Message); }
        Remember(tidy with { At = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        return null;
    }

    public Task<List<BroadlinkDevice>> DiscoverAsync(CancellationToken ct) => _broadlink.DiscoverAsync(ct);

    public async Task<(string? Data, string? Code, string? Error)> LearnAsync(string host, string? mac, CancellationToken ct)
    {
        try { return (Convert.ToBase64String(await _broadlink.LearnAsync(host, mac, TimeSpan.FromSeconds(25), ct)), null, null); }
        catch (BroadlinkException ex) { return (null, ex.Code, ex.Message); }
    }
}

/// <summary>Fork patch: the routes of the air conditioner and room sensor widgets.</summary>
internal static class ClimateApi
{
    public sealed record LearnRequest(string? Host, string? Mac);

    public static void MapClimate(this WebApplication app)
    {
        // the widgets (also over Wi-Fi: Lan.cs)
        app.MapGet("/api/aircon", async (AirconService ac, CancellationToken ct) => Results.Json(await ac.StateAsync(ct)));
        app.MapPost("/api/aircon/send", async (string? id, string? mode, int? temp, string? fan, bool? eco, bool? swingV, bool? swingH, AirconService ac, CancellationToken ct) =>
            await (mode is null ? ac.SendAsync(id, ct) : ac.SendStateAsync(new(mode, temp, 0, fan, eco == true, swingV == true, swingH == true), ct)) is { } e ? Results.Json(new { code = e.Code, error = e.Message }, statusCode: 502) : Results.Json(new { ok = true }));
        app.MapGet("/api/room", async (RoomSensor room) => Results.Json(await room.ReadAsync()));
        // Settings (this computer only)
        app.MapPost("/api/aircon/find", async (AirconService ac, CancellationToken ct) => Results.Json(new { devices = await ac.DiscoverAsync(ct) }));
        app.MapPost("/api/aircon/learn", async (LearnRequest body, AirconService ac, CancellationToken ct) =>
        {
            if (body.Host is null || !System.Net.IPAddress.TryParse(body.Host, out _)) return Results.BadRequest(new { error = "choose the BroadLink remote first" });
            var (data, code, error) = await ac.LearnAsync(body.Host, body.Mac, ct);
            return data is null ? Results.Json(new { code, error }, statusCode: 502) : Results.Json(new { data });
        });
        app.MapPost("/api/tuya/sensors", async (TuyaConfig body, TuyaCloud tuya) => Results.Json(await tuya.ListSensorsAsync(body)));
    }
}
