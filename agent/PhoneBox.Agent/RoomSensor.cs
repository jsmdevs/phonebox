using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>Fork patch: the Smart Life temperature and humidity sensor of the Room sensor widget.</summary>
public sealed class RoomSensorConfig
{
    /// <summary>The Tuya device id.</summary>
    public string? Device { get; set; }
    public string? Name { get; set; }

    internal static RoomSensorConfig Normalize(RoomSensorConfig? c)
    {
        c ??= new();
        c.Device = string.IsNullOrWhiteSpace(c.Device) || !TuyaCloud.DeviceId().IsMatch(c.Device.Trim()) ? null : c.Device.Trim();
        c.Name = string.IsNullOrWhiteSpace(c.Name) ? null : c.Name.Trim();
        return c;
    }
}

/// <param name="Battery">Percent; BatteryLow also covers sensors that only say low / middle / high.</param>
/// <param name="At">When the sensor last reported, Unix milliseconds; null when Tuya does not say.</param>
public sealed record RoomReading(double? Temp, double? Humidity, int? Battery, bool BatteryLow, long? At);

public sealed record TuyaSensor(string Id, string Name, bool Online);

public sealed partial class TuyaCloud
{
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}\\z")]
    internal static partial Regex DeviceId();

    private static readonly string[] TempCodes = ["va_temperature", "temp_current", "cur_temperature", "temperature"];
    private static readonly string[] HumidityCodes = ["va_humidity", "humidity_value", "humidity_current", "cur_humidity", "humidity"];
    private static readonly string[] BatteryCodes = ["battery_percentage", "va_battery", "residual_electricity"];

    /// <summary>Settings › Room sensor › Load sensors (settings possibly unsaved; local only).</summary>
    public async Task<object> ListSensorsAsync(TuyaConfig settings)
    {
        try { return new { error = (string?)null, devices = await SensorsAsync(TuyaConfig.Normalize(settings)) }; }
        catch (Exception ex) { return new { error = (string?)Message(ex), devices = new List<TuyaSensor>() }; }
    }

    /// <summary>The linked account's temperature sensors. One that sleeps between reports is listed too: it counts as
    /// offline, and Tuya may list it without its values.</summary>
    internal async Task<List<TuyaSensor>> SensorsAsync(TuyaConfig settings)
    {
        var list = new List<TuyaSensor>();
        var query = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["size"] = "50" };
        for (var page = 0; page < MaxPages; page++)
        {
            var result = await CallAsync(settings, HttpMethod.Get, "/v1.0/iot-01/associated-users/devices", query, "");
            if (result.ValueKind != JsonValueKind.Object) break;
            if (result.TryGetProperty("devices", out var devices) && devices.ValueKind == JsonValueKind.Array)
                foreach (var d in devices.EnumerateArray())
                {
                    if (Str(d, "id") is not { } id || !DeviceId().IsMatch(id)) continue;
                    var has = Str(d, "category") is "wsdcg"
                        || d.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Array
                            && status.EnumerateArray().Any(s => TempCodes.Contains(Str(s, "code")));
                    if (has) list.Add(new(id, Str(d, "name") is { Length: > 0 } n ? n : id, d.TryGetProperty("online", out var o) && o.ValueKind == JsonValueKind.True));
                }
            if (!result.TryGetProperty("has_more", out var more) || more.ValueKind != JsonValueKind.True
                || Str(result, "last_row_key") is not { Length: > 0 } key) break;
            query["last_row_key"] = key;
        }
        return list.DistinctBy(s => s.Id).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private readonly Dictionary<string, Dictionary<string, int>> _scales = [];

    /// <summary>The last values the sensor left in the cloud, and when it did.</summary>
    internal async Task<RoomReading> ReadSensorAsync(string id, TuyaConfig settings)
    {
        JsonElement list = default;
        // the shadow has the time of every value; a project without that service still has the plain status
        try
        {
            var shadow = await CallAsync(settings, HttpMethod.Get, $"/v2.0/cloud/thing/{id}/shadow/properties", null, "");
            if (shadow.ValueKind == JsonValueKind.Object && shadow.TryGetProperty("properties", out var p)) list = p;
        }
        catch (TuyaException) { }
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
            list = await CallAsync(settings, HttpMethod.Get, $"/v1.0/iot-03/devices/{id}/status", null, "");
        var values = new Dictionary<string, (JsonElement Value, long? At)>();
        if (list.ValueKind == JsonValueKind.Array)
            foreach (var s in list.EnumerateArray())
                if (Str(s, "code") is { } code && s.TryGetProperty("value", out var v))
                    values[code] = (v, s.TryGetProperty("time", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var ms) && ms > 0 ? ms : null);

        return Reading(values, await ScalesAsync(id, settings));
    }

    /// <summary>A reading from the values of a sensor (code → value and when it was reported) and their decimals.</summary>
    internal static RoomReading Reading(Dictionary<string, (JsonElement Value, long? At)> values, Dictionary<string, int> scales)
    {
        double? Number(string? code, int guess) => code is not null && values[code].Value is { ValueKind: JsonValueKind.Number } n
            ? Math.Round(n.GetDouble() / Math.Pow(10, scales.TryGetValue(code, out var scale) ? scale : guess), 1) : null;
        var tempCode = TempCodes.FirstOrDefault(values.ContainsKey);
        var humidityCode = HumidityCodes.FirstOrDefault(values.ContainsKey);
        var temp = Number(tempCode, tempCode is "va_temperature" or "temp_current" ? 1 : 0);
        var humidity = Number(humidityCode, 0);
        if (humidity > 100) humidity /= 10; // some report tenths without saying so
        var battery = (int?)Number(BatteryCodes.FirstOrDefault(values.ContainsKey), 0);
        var low = battery is < 15
            || values.TryGetValue("battery_state", out var state) && state.Value is { ValueKind: JsonValueKind.String } b && b.GetString() == "low";
        var at = new[] { tempCode, humidityCode }.Where(c => c is not null).Max(c => values[c!].At);
        return new(temp, humidity, battery, low, at);
    }

    /// <summary>The usual data points of a temperature and humidity sensor, when Tuya cannot be asked for its own.</summary>
    private static readonly Dictionary<string, TuyaPoint> UsualPoints = new()
    {
        ["1"] = new("temp_current", 1), ["2"] = new("humidity_value", 0), ["3"] = new("battery_state", 0), ["4"] = new("battery_percentage", 0),
    };

    /// <summary>The sensor's values read on the home network, without the cloud: they are the current ones.</summary>
    internal async Task<RoomReading> ReadSensorLocallyAsync(string id, TuyaLocal local, TuyaConfig settings, CancellationToken ct)
    {
        Dictionary<string, TuyaPoint> points;
        try { points = await PointsAsync(id, settings); }
        catch (Exception ex) when (ex is not OperationCanceledException) { points = UsualPoints; }
        if (points.Count == 0) points = UsualPoints;
        var dps = await local.QueryAsync(id, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var values = new Dictionary<string, (JsonElement Value, long? At)>();
        foreach (var (dp, value) in dps)
            if (points.TryGetValue(dp, out var p)) values[p.Code] = (value, now);
        if (!TempCodes.Any(values.ContainsKey) && !HumidityCodes.Any(values.ContainsKey)) throw new TuyaLocal.LocalException("the device sent no temperature");
        return Reading(values, points.ToDictionary(p => p.Value.Code, p => p.Value.Scale));
    }

    /// <summary>How many decimals each value carries (215 with scale 1 is 21.5), from the device's specification; asked once.</summary>
    private async Task<Dictionary<string, int>> ScalesAsync(string id, TuyaConfig settings)
    {
        lock (_scales) if (_scales.TryGetValue(id, out var known)) return known;
        var scales = new Dictionary<string, int>();
        try
        {
            var spec = await CallAsync(settings, HttpMethod.Get, $"/v1.0/iot-03/devices/{id}/specification", null, "");
            if (spec.ValueKind == JsonValueKind.Object && spec.TryGetProperty("status", out var list) && list.ValueKind == JsonValueKind.Array)
                foreach (var s in list.EnumerateArray())
                {
                    if (Str(s, "code") is not { } code || Str(s, "values") is not { } text) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(text);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("scale", out var v)
                            && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n is >= 0 and <= 4) scales[code] = n;
                    }
                    catch (JsonException) { }
                }
        }
        catch (TuyaException) { } // a project without that service: the usual scales are guessed
        lock (_scales) _scales[id] = scales;
        return scales;
    }
}

/// <summary>The Room sensor widget's reading. A sensor that is heard on the home network (one that stays plugged in) is
/// read there every 10 seconds; otherwise Tuya's cloud, whose free plan counts calls, is asked every 5 minutes at most.
/// Both only while a widget asks.</summary>
internal sealed class RoomSensor(ConfigStore config, TuyaCloud tuya, TuyaLocal local, ILogger<RoomSensor> log)
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5), AfterError = TimeSpan.FromMinutes(2), Nearby = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _for = "";
    private DateTime _until, _cloudUntil;
    private RoomReading? _reading;
    private string? _error, _via, _localError;

    public async Task<object> ReadAsync()
    {
        var c = config.Get();
        if (c.RoomSensor.Device is not { } id || c.Tuya.AccessId is null || c.Tuya.AccessSecret is null) return new { configured = false };
        await _gate.WaitAsync();
        try
        {
            var key = $"{id}/{c.Tuya.Region}/{c.Tuya.AccessId}/{c.Tuya.AccessSecret}";
            if (key != _for) { _for = key; _until = _cloudUntil = default; _reading = null; _error = _via = null; }
            var now = DateTime.UtcNow;
            if (now >= _until)
            {
                _until = now + Nearby;
                var done = false;
                if (local.Near(id))
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        (_reading, _error, _via, done) = (await tuya.ReadSensorLocallyAsync(id, local, c.Tuya, cts.Token), null, "local", true);
                        _localError = null;
                    }
                    catch (Exception ex) when (ex is TuyaLocal.LocalException or OperationCanceledException or IOException)
                    {
                        if (_localError != ex.Message) log.LogInformation("room sensor on the network: {Msg}", ex.Message);
                        _localError = ex.Message;
                    }
                if (!done && now >= _cloudUntil)
                    try { (_reading, _error, _via) = (await tuya.ReadSensorAsync(id, c.Tuya), null, "cloud"); _cloudUntil = now + Every; }
                    catch (Exception ex) { _error = ex is TaskCanceledException ? "Tuya did not answer" : ex.Message; _cloudUntil = now + AfterError; }
            }
            return new { configured = true, name = c.RoomSensor.Name, reading = _reading, error = _error, via = _via };
        }
        finally { _gate.Release(); }
    }
}
