using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>Fork patch: the air conditioner widget.</summary>
public sealed class AirconConfig
{
    /// <summary>What sends the orders: "broadlink", or "tuya" (a Smart Life infrared remote: <see cref="TuyaAircon"/>).</summary>
    public string Provider { get; set; } = "broadlink";
    /// <summary>Smart Life: the infrared remote's device id, and the air conditioner set up in it.</summary>
    public string? Device { get; set; }
    public string? Remote { get; set; }
    /// <summary>The air conditioner's name in Smart Life, for Settings.</summary>
    public string? Name { get; set; }
    public string? Host { get; set; }
    public string? Mac { get; set; }
    /// <summary>"tcl112": the agent builds the signals itself and the widget controls everything; null: the learned codes.</summary>
    public string? Protocol { get; set; }
    public List<AirconCode> Codes { get; set; } = [];

    internal static AirconConfig Normalize(AirconConfig? c)
    {
        c ??= new();
        c.Provider = c.Provider == "tuya" ? "tuya" : "broadlink";
        c.Device = string.IsNullOrWhiteSpace(c.Device) || !TuyaCloud.DeviceId().IsMatch(c.Device.Trim()) ? null : c.Device.Trim();
        c.Name = string.IsNullOrWhiteSpace(c.Name) ? null : c.Name.Trim();
        c.Remote = string.IsNullOrWhiteSpace(c.Remote) || !TuyaCloud.DeviceId().IsMatch(c.Remote.Trim()) ? null : c.Remote.Trim();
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
    /// <summary>Puts the unit in a whole state; returns how it went where that matters ("local": Smart Life did not see it).</summary>
    Task<string?> SendStateAsync(AgentConfig c, AirconState order, AirconState? before, CancellationToken ct) => throw new NotSupportedException();
    /// <summary>The unit's state where the provider keeps one; null for plain infrared, which is one-way.</summary>
    Task<AirconState?> ReadAsync(AgentConfig c, CancellationToken ct) => Task.FromResult<AirconState?>(null);
}

/// <param name="At">Unix milliseconds.</param>
/// <param name="Via">Null: sent from here. "app": set in the Smart Life app. "local": sent from here, but Smart Life did not see it.</param>
public sealed record AirconState(string Mode, int? Temp, long At, string? Fan = null, bool Eco = false, bool SwingV = false, bool SwingH = false, string? Via = null);

internal sealed class BroadlinkAircon(Broadlink remote) : IAirconProvider
{
    public string Id => "broadlink";
    public bool Configured(AgentConfig c) => c.Aircon.Host is not null && (Full(c) || c.Aircon.Codes.Count > 0);
    public bool Full(AgentConfig c) => c.Aircon.Protocol == "tcl112";
    public async Task<string?> SendStateAsync(AgentConfig c, AirconState order, AirconState? before, CancellationToken ct)
    {
        await remote.SendAsync(c.Aircon.Host!, c.Aircon.Mac, Tcl112.Broadlink(order), ct);
        return null;
    }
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
    private readonly BroadlinkAircon _broadlinkProvider;
    private readonly TuyaAircon _tuya;
    private readonly Lock _gate = new();
    private readonly string _path;
    private AirconState? _last;
    private bool _loaded;

    public AirconService(ConfigStore config, ILogger<AirconService> log, TuyaCloud tuya, TuyaLocal local) : this(config, log, new Broadlink(), tuya, local) { }
    internal AirconService(ConfigStore config, ILogger<AirconService> log, Broadlink broadlink, TuyaCloud? tuya = null, TuyaLocal? local = null, TimeSpan? settle = null)
    {
        (_config, _log, _broadlink, _broadlinkProvider) = (config, log, broadlink, new BroadlinkAircon(broadlink));
        _tuya = new(tuya ?? new TuyaCloud(), local ?? new TuyaLocal(), log) { Settle = settle ?? TimeSpan.FromSeconds(1.5) };
        _path = Path.Combine(config.DataDir, "aircon.json");
    }

    private IAirconProvider Provider(AgentConfig c) => c.Aircon.Provider == "tuya" ? _tuya : _broadlinkProvider;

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

    /// <summary>"reported": the state is the unit's own; otherwise it is only the last order sent (from here, or from the
    /// Smart Life app when the unit is set up there).</summary>
    public async Task<object> StateAsync(CancellationToken ct)
    {
        var c = _config.Get();
        var provider = Provider(c);
        var ready = provider.Configured(c);
        AirconState? reported = null;
        if (ready)
            try
            {
                reported = await provider.ReadAsync(c, ct);
                if (provider == _tuya && await _tuya.ChangedElsewhereAsync(c, Last(), ct) is { } elsewhere) Remember(elsewhere);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("air conditioner: {Msg}", ex.Message); }
        var extras = provider != _tuya || TuyaAircon.Extras(c);
        return new { configured = ready, provider = provider.Id, reported = reported is not null, last = reported ?? Last(),
            full = provider.Full(c) ? new
            {
                modes = Tcl112.Modes, fans = extras ? Tcl112.Fans : TuyaAircon.Winds, min = Tcl112.MinTemp, max = provider == _tuya ? TuyaAircon.MaxTemp : Tcl112.MaxTemp,
                extras = extras ? new[] { "eco", "swingV", "swingH" } : [], noAutoFan = provider == _tuya ? new[] { "fan" } : [],
            } : null,
            codes = provider.Codes(c).Select(x => new { x.Id, x.Mode, x.Temp }) };
    }

    /// <summary>Null when it was sent; otherwise why not.</summary>
    public async Task<(string Code, string Message)?> SendAsync(string? id, CancellationToken ct)
    {
        var c = _config.Get();
        var provider = Provider(c);
        if (!provider.Configured(c) || provider.Codes(c).FirstOrDefault(x => x.Id == id) is not { } code) return ("unknown", "This order has not been learned");
        try { await provider.SendAsync(c, code, ct); }
        catch (BroadlinkException ex) { return (ex.Code, ex.Message); }
        Remember(new(code.Mode, code.Temp, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return null;
    }

    /// <summary>Puts the unit in a whole state. Null when it was sent; otherwise why not.</summary>
    public async Task<(string Code, string Message)?> SendStateAsync(AirconState order, CancellationToken ct)
    {
        var c = _config.Get();
        var provider = Provider(c);
        var tidy = provider == _tuya ? TuyaAircon.Tidy(c, order) : Tcl112.Tidy(order);
        if (!provider.Configured(c) || !provider.Full(c) || tidy is null) return ("unknown", "The air conditioner does not take this order");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        try { Remember(tidy with { At = now, Via = await provider.SendStateAsync(c, tidy with { Via = null }, Last(), ct) }); }
        catch (BroadlinkException ex) { return (ex.Code, ex.Message); }
        catch (AirconException ex)
        {
            if (ex.Applied is { } applied) Remember(applied with { At = now });
            return (ex.Code, ex.Message);
        }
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
        app.ForPhone("fork: the air conditioner widget").MapGet("/api/aircon", async (AirconService ac, CancellationToken ct) => Results.Json(await ac.StateAsync(ct)));
        app.ForPhone("fork: the air conditioner widget's orders").MapPost("/api/aircon/send", async (string? id, string? mode, int? temp, string? fan, bool? eco, bool? swingV, bool? swingH, AirconService ac, CancellationToken ct) =>
            await (mode is null ? ac.SendAsync(id, ct) : ac.SendStateAsync(new(mode, temp, 0, fan, eco == true, swingV == true, swingH == true), ct)) is { } e ? Results.Json(new { code = e.Code, error = e.Message }, statusCode: 502) : Results.Json(new { ok = true }));
        app.ForPhone("fork: the room sensor widget").MapGet("/api/room", async (RoomSensor room) => Results.Json(await room.ReadAsync()));
        // Settings (this computer only)
        app.MapPost("/api/aircon/find", async (AirconService ac, CancellationToken ct) => Results.Json(new { devices = await ac.DiscoverAsync(ct) }));
        app.MapPost("/api/aircon/learn", async (LearnRequest body, AirconService ac, CancellationToken ct) =>
        {
            if (body.Host is null || !System.Net.IPAddress.TryParse(body.Host, out _)) return Results.BadRequest(new { error = "choose the BroadLink remote first" });
            var (data, code, error) = await ac.LearnAsync(body.Host, body.Mac, ct);
            return data is null ? Results.Json(new { code, error }, statusCode: 502) : Results.Json(new { data });
        });
        app.MapPost("/api/tuya/sensors", async (TuyaConfig body, TuyaCloud tuya) => Results.Json(await tuya.ListSensorsAsync(body)));
        app.MapPost("/api/tuya/irremotes", async (TuyaConfig body, TuyaCloud tuya) => Results.Json(await tuya.ListIrRemotesAsync(body)));
    }
}
