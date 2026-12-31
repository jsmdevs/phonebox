using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <param name="Device">The Smart Life infrared remote (the device); <paramref name="Remote"/> is the air conditioner set up in it.</param>
public sealed record TuyaIrRemote(string Device, string DeviceName, string Remote, string Name, bool Aircon);

/// <summary>A data point of a device: its Tuya code and how many decimals its number carries.</summary>
internal sealed record TuyaPoint(string Code, int Scale);

/// <summary>Fork patch: Smart Life infrared remotes over Tuya's cloud, for the Air conditioner widget.</summary>
public sealed partial class TuyaCloud
{
    private static readonly string[] IrCategories = ["wnykq", "wsdykq", "hwktwkq", "infrared_tv"];
    private readonly Dictionary<string, Dictionary<string, TuyaPoint>> _models = [];

    /// <summary>The device's local key, for speaking to it on the network.</summary>
    internal async Task<string?> LocalKeyAsync(string id, TuyaConfig settings) =>
        Str(await CallAsync(settings, HttpMethod.Get, $"/v1.0/devices/{id}", null, ""), "local_key");

    /// <summary>The device's data points by number, from its model; asked once.</summary>
    internal async Task<Dictionary<string, TuyaPoint>> PointsAsync(string id, TuyaConfig settings)
    {
        lock (_models) if (_models.TryGetValue(id, out var known)) return known;
        var points = new Dictionary<string, TuyaPoint>();
        var result = await CallAsync(settings, HttpMethod.Get, $"/v2.0/cloud/thing/{id}/model", null, "");
        if (Str(result, "model") is { } text)
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("services", out var services) && services.ValueKind == JsonValueKind.Array)
                    foreach (var s in services.EnumerateArray())
                        if (s.TryGetProperty("properties", out var list) && list.ValueKind == JsonValueKind.Array)
                            foreach (var p in list.EnumerateArray())
                            {
                                if (Str(p, "code") is not { } code || !p.TryGetProperty("abilityId", out var a) || !a.TryGetInt32(out var dp)) continue;
                                var scale = p.TryGetProperty("typeSpec", out var spec) && spec.ValueKind == JsonValueKind.Object
                                    && spec.TryGetProperty("scale", out var sc) && sc.TryGetInt32(out var n) && n is >= 0 and <= 4 ? n : 0;
                                points[dp.ToString(CultureInfo.InvariantCulture)] = new(code, scale);
                            }
            }
            catch (JsonException) { }
        lock (_models) _models[id] = points;
        return points;
    }

    /// <summary>Settings › Air conditioner › Load remotes: what is set up in the account's infrared remotes.</summary>
    public async Task<object> ListIrRemotesAsync(TuyaConfig settings)
    {
        try
        {
            settings = TuyaConfig.Normalize(settings);
            var list = new List<TuyaIrRemote>();
            var query = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["size"] = "50" };
            var hubs = new List<(string Id, string Name)>();
            for (var page = 0; page < MaxPages; page++)
            {
                var result = await CallAsync(settings, HttpMethod.Get, "/v1.0/iot-01/associated-users/devices", query, "");
                if (result.ValueKind != JsonValueKind.Object) break;
                if (result.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Array)
                    foreach (var d in devices.EnumerateArray())
                        if (Str(d, "id") is { } id && DeviceId().IsMatch(id) && IrCategories.Contains(Str(d, "category")))
                            hubs.Add((id, Str(d, "name") is { Length: > 0 } n ? n : id));
                if (!result.TryGetProperty("has_more", out var more) || more.ValueKind != JsonValueKind.True
                    || Str(result, "last_row_key") is not { Length: > 0 } key) break;
                query["last_row_key"] = key;
            }
            foreach (var (id, name) in hubs.DistinctBy(x => x.Id))
            {
                var remotes = await CallAsync(settings, HttpMethod.Get, $"/v2.0/infrareds/{id}/remotes", null, "");
                if (remotes.ValueKind == JsonValueKind.Array)
                    foreach (var r in remotes.EnumerateArray())
                        if (Str(r, "remote_id") is { } remote && DeviceId().IsMatch(remote))
                            list.Add(new(id, name, remote, Str(r, "remote_name") is { Length: > 0 } rn ? rn : remote,
                                r.TryGetProperty("category_id", out var cat) && cat.TryGetInt32(out var c) && c == 5));
            }
            return new { error = (string?)null, remotes = list };
        }
        catch (Exception ex) { return new { error = (string?)Message(ex), remotes = new List<TuyaIrRemote>() }; }
    }

    /// <summary>The last state sent to the air conditioner through Smart Life (by the app or by PhoneBox). Tuya cannot
    /// know what the unit's own remote did.</summary>
    internal async Task<AirconState?> AcStatusAsync(string device, string remote, TuyaConfig settings)
    {
        var r = await CallAsync(settings, HttpMethod.Get, $"/v2.0/infrareds/{device}/remotes/{remote}/ac/status", null, "");
        int? Num(string name) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n
            : v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : null : null;
        if (Num("power") is not { } power) return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (power == 0) return new("off", null, now);
        var mode = TuyaAircon.Modes.ElementAtOrDefault(Num("mode") ?? -1) ?? "cool";
        var fan = mode == "dry" ? "low" : TuyaAircon.Winds.ElementAtOrDefault(Num("wind") ?? 0) ?? "auto";
        return new(mode, Tcl112.HasTemp(mode) ? Num("temp") : null, now, fan);
    }

    /// <summary>Sends a whole basic state through the infrared remote, so Smart Life shows it too.</summary>
    internal async Task AcCommandAsync(string device, string remote, int power, int mode, int temp, int wind, TuyaConfig settings)
    {
        var body = JsonSerializer.Serialize(new { power, mode, temp, wind });
        var result = await CallAsync(settings, HttpMethod.Post, $"/v2.0/infrareds/{device}/air-conditioners/{remote}/scenes/command", null, body);
        if (result.ValueKind == JsonValueKind.False) throw new TuyaException(0, "Tuya did not accept the command");
    }
}

/// <summary>
/// Fork patch: the air conditioner through a Smart Life infrared remote. Power, mode, temperature and fan go through
/// Tuya's cloud, so the Smart Life app shows the same state; what Smart Life has no button for (eco, louvres, quiet,
/// turbo) goes as a whole TCL signal straight to the remote on the home network. When the cloud fails, the whole order goes
/// on the network, and Smart Life is then behind.
/// </summary>
internal sealed class TuyaAircon(TuyaCloud cloud, TuyaLocal local, ILogger log) : IAirconProvider
{
    /// <summary>Tuya's numbers for the modes and fan speeds.</summary>
    public static readonly string[] Modes = ["cool", "heat", "auto", "fan", "dry"], Winds = ["auto", "low", "med", "high"];
    public const int MaxTemp = 30; // Smart Life's remote stops at 30
    private static readonly TimeSpan ReadEvery = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _cloudSeen; // the basic state Tuya had at the last look
    private DateTime _readAt;
    internal TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(1.5);

    public string Id => "tuya";
    public bool Configured(AgentConfig c) => c.Aircon.Device is not null && c.Aircon.Remote is not null && c.Tuya.AccessId is not null && c.Tuya.AccessSecret is not null;
    public bool Full(AgentConfig c) => true;
    /// <summary>Eco, louvres, quiet and turbo: only with a signal of the agent's own.</summary>
    public static bool Extras(AgentConfig c) => c.Aircon.Protocol == "tcl112";
    public IReadOnlyList<AirconCode> Codes(AgentConfig c) => [];
    public Task SendAsync(AgentConfig c, AirconCode code, CancellationToken ct) => throw new NotSupportedException();

    /// <summary>The order as this remote can give it.</summary>
    public static AirconState? Tidy(AgentConfig c, AirconState order)
    {
        if (order.Temp > MaxTemp) order = order with { Temp = MaxTemp };
        if (Tcl112.Tidy(order) is not { } s) return null;
        if (s.Mode == "fan" && s.Fan == "auto") s = s with { Fan = "low" }; // Smart Life's fan mode has no auto speed
        if (!Extras(c)) s = s with { Eco = false, SwingV = false, SwingH = false, Fan = s.Fan switch { "mute" => "low", "turbo" => "high", var f => f } };
        return s;
    }

    /// <summary>What Smart Life holds of a state: power, mode, temperature and fan.</summary>
    internal static string Basic(AirconState? s) => s is null ? "" : s.Mode == "off" ? "off"
        : $"{s.Mode}/{(Tcl112.HasTemp(s.Mode) ? s.Temp : null)}/{(s.Mode == "dry" ? "low" : s.Fan switch { "mute" => "low", "turbo" => "high", null => "auto", var f => f })}";
    private static bool HasExtras(AirconState s) => s.Mode != "off" && (s.Eco || s.SwingV || s.SwingH || s.Fan is "mute" or "turbo");

    public async Task<string?> SendStateAsync(AgentConfig c, AirconState order, AirconState? before, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            string? via = null;
            if (before is null || Basic(order) != Basic(before))
            {
                try
                {
                    var on = order.Mode != "off";
                    var shape = on ? order : before is { Mode: not "off" } b ? b : new AirconState("cool", 24, 0);
                    var temp = Math.Clamp(shape.Temp ?? before?.Temp ?? 24, Tcl112.MinTemp, MaxTemp);
                    var wind = shape.Mode == "dry" ? 0 : Math.Max(0, Array.IndexOf(Winds, shape.Fan switch { "mute" => "low", "turbo" => "high", null => "auto", var f => f }));
                    await cloud.AcCommandAsync(c.Aircon.Device!, c.Aircon.Remote!, on ? 1 : 0, Array.IndexOf(Modes, shape.Mode), temp, wind, c.Tuya);
                    (_cloudSeen, _readAt) = (Basic(order), DateTime.UtcNow);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && Extras(c))
                {
                    log.LogWarning("air conditioner: Smart Life did not take it ({Msg}); sending it on the network", ex.Message);
                    try { await LocalAsync(c, order, ct); }
                    catch (TuyaLocal.LocalException local) { throw new AirconException("tuya", $"{ex.Message}; on the network: {local.Message}"); }
                    return "local";
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { throw new AirconException("tuya", ex.Message); }
                if (!HasExtras(order) || !Extras(c)) return via;
                await Task.Delay(Settle, ct); // let the unit take the first signal
            }
            else if (!Extras(c)) return via;
            try { await LocalAsync(c, order, ct); }
            catch (TuyaLocal.LocalException ex)
            {
                throw new AirconException("partial", ex.Message) { Applied = before is not null && Basic(order) == Basic(before) ? before : order with { Eco = false, SwingV = false, SwingH = false } };
            }
            return via;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The whole order as the unit's own remote would send it, through the infrared remote on the network.</summary>
    private async Task LocalAsync(AgentConfig c, AirconState order, CancellationToken ct)
    {
        var device = c.Aircon.Device!;
        var dp = "201";
        try { dp = (await cloud.PointsAsync(device, c.Tuya)).FirstOrDefault(p => p.Value.Code == "ir_send").Key ?? dp; }
        catch (Exception ex) when (ex is not OperationCanceledException) { } // the usual number
        await local.SetAsync(device, new() { [dp] = Signal(order) }, ct);
    }

    /// <summary>What a Smart Life remote takes to send a raw signal: the pulses in microseconds, 16 bits each.</summary>
    internal static string Signal(AirconState order)
    {
        var pulses = Tcl112.Pulses(order);
        var bytes = new byte[pulses.Count * 2];
        for (var i = 0; i < pulses.Count; i++)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), (ushort)Math.Min(pulses[i], ushort.MaxValue));
        return JsonSerializer.Serialize(new { control = "send_ir", head = "", key1 = "1" + Convert.ToBase64String(bytes), type = 0, delay = 300 });
    }

    /// <summary>A state set from the Smart Life app since the last look, or null. Tuya is asked every 30 seconds at most
    /// (its free plan counts calls), and only while a widget asks.</summary>
    public async Task<AirconState?> ChangedElsewhereAsync(AgentConfig c, AirconState? last, CancellationToken ct)
    {
        if (DateTime.UtcNow - _readAt < ReadEvery || !await _gate.WaitAsync(0, ct)) return null;
        try
        {
            _readAt = DateTime.UtcNow;
            if (await cloud.AcStatusAsync(c.Aircon.Device!, c.Aircon.Remote!, c.Tuya) is not { } now) return null;
            var key = Basic(now);
            // after a restart: news only when it differs from the last order, unless that one never reached Smart Life
            var news = _cloudSeen is null ? last is null || (last.Via != "local" && key != Basic(last)) : key != _cloudSeen;
            _cloudSeen = key;
            if (!news) return null;
            // the app's signal sets eco and the louvres back to off
            return now with { Via = "app" };
        }
        finally { _gate.Release(); }
    }
}

/// <summary>An order that did not go out, or (code "partial") went out only in part: <see cref="Applied"/> is the state the unit took.</summary>
internal sealed class AirconException(string code, string message) : Exception(message)
{
    public string Code => code;
    public AirconState? Applied { get; init; }
}
