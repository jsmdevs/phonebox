using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>Fork patch: a Philips Hue bridge (the Hue lights widget).</summary>
public sealed class HueConfig
{
    public string? Host { get; set; }
    public string? BridgeId { get; set; }
    /// <summary>What the bridge gave this agent when its button was pressed. Never goes to the phone.</summary>
    public string? Key { get; set; }
    /// <summary>SHA-256 of the certificate the bridge had when it was linked (Hue bridges sign their own): the key is only
    /// sent to that one.</summary>
    public string? Cert { get; set; }
    /// <summary>Fork patch: the widget's brightness sliders change the light while the finger moves (a few times a second),
    /// not only when it lifts. Off: one command when the finger lifts, as before.</summary>
    public bool LiveBrightness { get; set; }

    internal static HueConfig Normalize(HueConfig? c)
    {
        c ??= new();
        c.Host = IPAddress.TryParse(c.Host?.Trim(), out var ip) ? ip.ToString() : null;
        c.BridgeId = string.IsNullOrWhiteSpace(c.BridgeId) ? null : c.BridgeId.Trim().ToUpperInvariant();
        c.Key = !string.IsNullOrEmpty(c.Key) && c.Key.Length <= 100 && c.Key.All(x => char.IsAsciiLetterOrDigit(x) || x is '-' or '_') ? c.Key : null;
        c.Cert = string.IsNullOrWhiteSpace(c.Cert) ? null : c.Cert.Trim();
        return c;
    }

    internal bool Linked => Host is not null && Key is not null && Cert is not null;
}

/// <param name="Bri">1 to 100; how bright it is, or will be when it is turned on.</param>
/// <param name="Ct">Whether its white can be warmer or colder.</param>
/// <param name="Rgb">The colour it shows ("#rrggbb").</param>
public sealed record HueWidgetLight(string Id, string Name, bool On, int Bri, bool Dims, bool Color, bool Ct, string Rgb, bool Reachable);
public sealed record HueRoom(string Id, string Name, bool On, int Bri, bool Dims, bool Color, bool Ct, string Rgb, bool Reachable)
{
    public IReadOnlyList<string> Lights { get; init; } = [];
    public IReadOnlyList<HueScene> Scenes { get; init; } = [];
}
/// <param name="Active">The room shows it now, as far as the bridge knows.</param>
/// <param name="Colors">Up to three of its colours ("#rrggbb").</param>
public sealed record HueScene(string Id, string Name, bool Active, IReadOnlyList<string> Colors);

internal sealed class HueException(string code, string message) : Exception(message) { public string Code => code; }

/// <summary>Philips Hue lights through the bridge's local API; nothing goes through Philips' cloud.</summary>
internal sealed class HueService(ConfigStore config, Func<string, string>? address = null)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<string, string> _address = address ?? (host => "https://" + host);
    private (string Key, DateTime At, object Value)? _cache;
    private string? _movedTo, _movedFrom;
    private (string Key, DateTime At, Dictionary<string, List<HueScene>> Value)? _scenes;
    private (string Key, DateTime At, Dictionary<string, string> Value)? _groups;

    /// <summary>The looks the widget offers: a white by its warmth (mired) or a colour by the bridge's hue and saturation.</summary>
    internal static readonly IReadOnlyDictionary<string, object> Looks = new Dictionary<string, object>
    {
        ["candle"] = new { ct = 454 }, ["warm"] = new { ct = 370 }, ["neutral"] = new { ct = 250 }, ["cold"] = new { ct = 153 },
        ["red"] = new { hue = 0, sat = 254 }, ["orange"] = new { hue = 5500, sat = 254 }, ["green"] = new { hue = 25500, sat = 254 },
        ["blue"] = new { hue = 45500, sat = 254 }, ["purple"] = new { hue = 50000, sat = 254 }, ["pink"] = new { hue = 58000, sat = 200 },
    };

    // ---------------------------------------------------------------- the bridge
    private static string Thumbprint(byte[] cert) => Convert.ToHexStringLower(SHA256.HashData(cert));

    private static async Task<(JsonElement Root, string? Cert)> SendAsync(string url, HttpMethod method, object? body, string? pin, CancellationToken ct, string? key = null)
    {
        string? seen = null;
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(4),
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    seen = cert is null ? null : Thumbprint(cert.GetRawCertData());
                    return seen is not null && (pin is null || seen == pin);
                },
            },
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        using var req = new HttpRequestMessage(method, url);
        if (key is not null) req.Headers.Add("hue-application-key", key);
        if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        try
        {
            using var res = await http.SendAsync(req, ct);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            return (doc.RootElement.Clone(), seen);
        }
        catch (HttpRequestException) when (pin is not null && seen is not null && seen != pin)
        {
            throw new HueException("link", "The Hue bridge has a new certificate: link it again");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new HueException("offline", "The Hue bridge did not answer");
        }
    }

    /// <summary>The bridge's error, if the answer is one ([{"error":{...}}]).</summary>
    private static HueException? ErrorOf(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in root.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("error", out var e))
            {
                var type = e.TryGetProperty("type", out var t) && t.TryGetInt32(out var n) ? n : 0;
                return type switch
                {
                    101 => new("press", "Press the button on the Hue bridge"),
                    1 => new("link", "The Hue bridge no longer knows this computer: link it again"),
                    _ => new("bridge", "The Hue bridge answered: " + (e.TryGetProperty("description", out var d) ? d.GetString() : type)),
                };
            }
        return null;
    }

    private async Task<JsonElement> CallAsync(HueConfig c, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var host = _movedFrom == c.Host && _movedTo is not null ? _movedTo : c.Host!;
        JsonElement root;
        try { (root, _) = await SendAsync($"{_address(host)}/api/{c.Key}{path}", method, body, c.Cert, ct); }
        catch (HueException ex) when (ex.Code == "offline" && c.BridgeId is not null)
        {
            // the router may have given it another address
            var found = (await FindAsync(ct)).FirstOrDefault(b => b.Id == c.BridgeId && b.Host != host);
            if (found is null) throw;
            (_movedFrom, _movedTo) = (c.Host, found.Host);
            (root, _) = await SendAsync($"{_address(found.Host)}/api/{c.Key}{path}", method, body, c.Cert, ct);
        }
        if (ErrorOf(root) is { } error) throw error;
        return root;
    }

    public sealed record Bridge(string Host, string Id, string Name);

    private async Task<Bridge?> DescribeAsync(string host, CancellationToken ct)
    {
        try
        {
            var (root, _) = await SendAsync($"{_address(host)}/api/0/config", HttpMethod.Get, null, null, ct);
            return Str(root, "bridgeid") is { Length: > 0 } id ? new(host, id.ToUpperInvariant(), Str(root, "name") ?? "Hue Bridge") : null;
        }
        catch (HueException) { return null; }
    }

    /// <summary>The bridges on this computer's networks: they answer a multicast DNS question for _hue._tcp.</summary>
    public async Task<List<Bridge>> FindAsync(CancellationToken ct)
    {
        byte[] question = [0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 4, .. "_hue"u8, 4, .. "_tcp"u8, 5, .. "local"u8, 0, 0, 12, 0x80, 1];
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork).Distinct();
        var answers = await Task.WhenAll(addresses.Select(async from =>
        {
            var hosts = new HashSet<string>();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(2500);
            try
            {
                using var udp = new UdpClient(new IPEndPoint(from, 0));
                await udp.SendAsync(question, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353), stop.Token);
                while (true)
                {
                    var r = await udp.ReceiveAsync(stop.Token);
                    if (r.Buffer.AsSpan().IndexOf("_hue"u8) >= 0) hosts.Add(r.RemoteEndPoint.Address.ToString());
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (SocketException) { }
            return hosts;
        }));
        var bridges = await Task.WhenAll(answers.SelectMany(x => x).Distinct().Select(h => DescribeAsync(h, ct)));
        return bridges.Where(b => b is not null).Select(b => b!).DistinctBy(b => b.Id).ToList();
    }

    /// <summary>Asks the bridge for a key; it gives one in the half minute after its button is pressed.</summary>
    public async Task<HueConfig> LinkAsync(string host, CancellationToken ct)
    {
        if (!IPAddress.TryParse(host, out var ip)) throw new HueException("offline", "Enter the bridge's IP address");
        var bridge = await DescribeAsync(ip.ToString(), ct) ?? throw new HueException("offline", "No Hue bridge answers at this address");
        var (root, cert) = await SendAsync($"{_address(bridge.Host)}/api", HttpMethod.Post, new { devicetype = "phonebox#agent" }, null, ct);
        if (ErrorOf(root) is { } error) throw error;
        var key = root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 && root[0].TryGetProperty("success", out var ok) ? Str(ok, "username") : null;
        return new() { Host = bridge.Host, BridgeId = bridge.Id, Key = key ?? throw new HueException("bridge", "The Hue bridge gave no key"), Cert = cert };
    }

    // ---------------------------------------------------------------- the lights
    public async Task<object> StateAsync(CancellationToken ct)
    {
        var c = config.Get().Hue;
        if (!c.Linked) return new { configured = false };
        await _gate.WaitAsync(ct);
        try
        {
            var key = $"{c.Host}/{c.Key}";
            if (_cache is { } kept && kept.Key == key && DateTime.UtcNow - kept.At < Fresh) return kept.Value;
            object value;
            try
            {
                var lights = Lights(await CallAsync(c, HttpMethod.Get, "/lights", null, ct));
                var rooms = Rooms(await CallAsync(c, HttpMethod.Get, "/groups", null, ct), lights);
                var scenes = await ScenesAsync(c, key, ct);
                rooms = rooms.Select(r => r with { Scenes = scenes.GetValueOrDefault(r.Id) ?? [] }).ToList();
                value = new { configured = true, error = (string?)null, code = (string?)null, rooms, lights };
            }
            catch (HueException ex) { value = new { configured = true, error = (string?)ex.Message, code = (string?)ex.Code, rooms = new List<HueRoom>(), lights = new List<HueWidgetLight>() }; }
            _cache = (key, DateTime.UtcNow, value);
            return value;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The scenes of each room, by the room's number. They come from the bridge's newer API, which knows the active
    /// one and leaves out what other apps keep as hidden scenes; none when that does not answer.</summary>
    private async Task<Dictionary<string, List<HueScene>>> ScenesAsync(HueConfig c, string key, CancellationToken ct)
    {
        if (_scenes is { } kept && kept.Key == key && DateTime.UtcNow - kept.At < TimeSpan.FromSeconds(10)) return kept.Value;
        var host = _movedFrom == c.Host && _movedTo is not null ? _movedTo : c.Host!;
        async Task<JsonElement> Get(string what) => (await SendAsync($"{_address(host)}/clip/v2/resource/{what}", HttpMethod.Get, null, c.Cert, ct, c.Key)).Root;
        var value = _scenes is { } old && old.Key == key ? old.Value : [];
        try
        {
            if (_groups is not { } g || g.Key != key || DateTime.UtcNow - g.At > TimeSpan.FromMinutes(5))
                _groups = g = (key, DateTime.UtcNow, Groups(await Get("room"), await Get("zone")));
            value = Scenes(await Get("scene"), g.Value);
        }
        catch (HueException) { }
        _scenes = (key, DateTime.UtcNow, value);
        return value;
    }

    private static IEnumerable<JsonElement> Data(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array ? d.EnumerateArray() : [];

    private static JsonElement At(JsonElement e, params string[] path)
    {
        foreach (var name in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out e)) return default;
        return e;
    }

    /// <summary>The newer API's room and zone ids to the older one's numbers.</summary>
    internal static Dictionary<string, string> Groups(params JsonElement[] roots)
    {
        var map = new Dictionary<string, string>();
        foreach (var g in roots.SelectMany(Data))
            if (Str(g, "id") is { } id && Str(g, "id_v1") is { } old && old.StartsWith("/groups/", StringComparison.Ordinal)) map[id] = old["/groups/".Length..];
        return map;
    }

    internal static Dictionary<string, List<HueScene>> Scenes(JsonElement root, Dictionary<string, string> groups)
    {
        var map = new Dictionary<string, List<HueScene>>();
        foreach (var s in Data(root))
        {
            if (Str(At(s, "group"), "rid") is not { } rid || !groups.TryGetValue(rid, out var room)) continue;
            if (Str(s, "id_v1") is not { } old || !old.StartsWith("/scenes/", StringComparison.Ordinal) || Str(At(s, "metadata"), "name") is not { Length: > 0 } name) continue;
            if (name == "HueEssentialsEffect") continue; // what the Hue Essentials app plays its effects with
            var colors = new List<string>();
            if (At(s, "actions") is { ValueKind: JsonValueKind.Array } actions)
                foreach (var a in actions.EnumerateArray())
                {
                    var act = At(a, "action");
                    if (At(act, "on", "on").ValueKind == JsonValueKind.False) continue;
                    var xy = At(act, "color", "xy");
                    if (At(xy, "x") is { ValueKind: JsonValueKind.Number } x && At(xy, "y") is { ValueKind: JsonValueKind.Number } y)
                        colors.Add(RgbOf(JsonSerializer.SerializeToElement(new { colormode = "xy", xy = new[] { x.GetDouble(), y.GetDouble() } })));
                    else if (At(act, "color_temperature", "mirek") is { ValueKind: JsonValueKind.Number } ct)
                        colors.Add(RgbOf(JsonSerializer.SerializeToElement(new { colormode = "ct", ct = (int)ct.GetDouble() })));
                }
            if (!map.TryGetValue(room, out var list)) map[room] = list = [];
            list.Add(new(old["/scenes/".Length..], name, Str(At(s, "status"), "active") is { } active && active != "inactive", colors.Distinct().Take(3).ToList()));
        }
        foreach (var list in map.Values) list.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
        return map;
    }

    /// <summary>Null when it was done; otherwise why not.</summary>
    public async Task<(string Code, string Message)?> SetAsync(string? kind, string? id, bool? on, int? bri, string? look, CancellationToken ct, string? scene = null)
    {
        var c = config.Get().Hue;
        if (!c.Linked) return ("link", "The Hue bridge is not linked");
        if (kind is not ("room" or "light") || id is not { Length: > 0 and < 10 } || !id.All(char.IsAsciiDigit)) return ("unknown", "unknown light");
        var body = new Dictionary<string, object>();
        if (on is { } o) body["on"] = o;
        if (bri is { } b) { body["on"] = true; body["bri"] = Math.Clamp((int)Math.Round(b * 2.54), 1, 254); }
        if (look is not null)
        {
            if (!Looks.TryGetValue(look, out var l)) return ("unknown", "unknown colour");
            body["on"] = true;
            foreach (var p in JsonSerializer.SerializeToElement(l).EnumerateObject()) body[p.Name] = p.Value.GetInt32();
        }
        if (scene is not null)
        {
            if (kind != "room" || scene.Length is 0 or > 40 || !scene.All(x => char.IsAsciiLetterOrDigit(x) || x == '-')) return ("unknown", "unknown scene");
            body.Clear();
            body["scene"] = scene;
        }
        if (body.Count == 0) return ("unknown", "nothing to change");
        await _gate.WaitAsync(ct);
        try
        {
            await CallAsync(c, HttpMethod.Put, kind == "room" ? $"/groups/{id}/action" : $"/lights/{id}/state", body, ct);
            (_cache, _scenes) = (null, null);
            return null;
        }
        catch (HueException ex) { return (ex.Code, ex.Message); }
        finally { _gate.Release(); }
    }

    internal static List<HueWidgetLight> Lights(JsonElement root)
    {
        var list = new List<HueWidgetLight>();
        if (root.ValueKind != JsonValueKind.Object) return list;
        foreach (var l in root.EnumerateObject())
        {
            if (l.Value.ValueKind != JsonValueKind.Object || !l.Value.TryGetProperty("state", out var s) || !s.TryGetProperty("on", out var on)) continue;
            bool color = s.TryGetProperty("xy", out _) || s.TryGetProperty("hue", out _), ct = s.TryGetProperty("ct", out _), dims = s.TryGetProperty("bri", out var bri);
            var reachable = !s.TryGetProperty("reachable", out var r) || r.ValueKind != JsonValueKind.False;
            list.Add(new(l.Name, Str(l.Value, "name") ?? l.Name, on.ValueKind == JsonValueKind.True && reachable,
                dims ? Percent(bri) : 100, dims, color, ct, RgbOf(s), reachable));
        }
        return list.OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static int Percent(JsonElement bri) => bri.TryGetInt32(out var n) ? Math.Clamp((int)Math.Round(n / 2.54), 1, 100) : 100;

    internal static List<HueRoom> Rooms(JsonElement root, List<HueWidgetLight> lights)
    {
        var list = new List<HueRoom>();
        if (root.ValueKind != JsonValueKind.Object) return list;
        foreach (var g in root.EnumerateObject())
        {
            if (Str(g.Value, "type") is not ("Room" or "Zone") || !g.Value.TryGetProperty("lights", out var ids) || ids.ValueKind != JsonValueKind.Array) continue;
            var mine = lights.Where(l => ids.EnumerateArray().Any(i => i.ValueKind == JsonValueKind.String && i.GetString() == l.Id)).ToList();
            if (mine.Count == 0) continue;
            var lit = mine.Where(l => l.On).ToList();
            var shown = lit.Count > 0 ? lit : mine;
            list.Add(new(g.Name, Str(g.Value, "name") ?? g.Name, lit.Count > 0, (int)Math.Round(shown.Average(l => l.Bri)),
                mine.Any(l => l.Dims), mine.Any(l => l.Color), mine.Any(l => l.Ct), shown[0].Rgb, mine.Any(l => l.Reachable)) { Lights = mine.Select(l => l.Id).ToList() });
        }
        return list.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>About the colour a light shows, for the tile.</summary>
    internal static string RgbOf(JsonElement s)
    {
        double r = 255, g = 214, b = 160; // a plain warm white bulb
        var mode = Str(s, "colormode");
        if (mode == "ct" && s.TryGetProperty("ct", out var mired) && mired.TryGetInt32(out var m) && m > 0)
        {
            var k = 10000.0 / m; // hundreds of kelvin
            g = 99.47 * Math.Log(k) - 161.12;
            b = k <= 19 ? 0 : 138.52 * Math.Log(k - 10) - 305.04;
            if (k > 66) { r = 255; g = 255; b = 255; }
        }
        else if (mode is "xy" or "hs" && s.TryGetProperty("xy", out var xy) && xy.ValueKind == JsonValueKind.Array && xy.GetArrayLength() == 2
            && xy[0].TryGetDouble(out var x) && xy[1].TryGetDouble(out var y) && y > 0.001)
        {
            double X = x / y, Z = (1 - x - y) / y;
            double[] lin = [X * 1.656492 - 0.354851 - Z * 0.255038, -X * 0.707196 + 1.655397 + Z * 0.036152, X * 0.051713 - 0.121364 + Z * 1.011530];
            var top = Math.Max(0.001, lin.Max());
            double Gamma(double v) { v = Math.Clamp(v / top, 0, 1); return 255 * (v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055); }
            (r, g, b) = (Gamma(lin[0]), Gamma(lin[1]), Gamma(lin[2]));
        }
        static int Byte(double v) => (int)Math.Clamp(Math.Round(v), 0, 255);
        return $"#{Byte(r):x2}{Byte(g):x2}{Byte(b):x2}";
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>Fork patch: the routes of the Hue lights widget.</summary>
internal static class HueApi
{
    public sealed record LinkRequest(string? Host);

    public static void MapHue(this WebApplication app)
    {
        // the widget (also over Wi-Fi: Lan.cs)
        app.ForPhone("fork: the Hue widget").MapGet("/api/hue", async (HueService hue, CancellationToken ct) => Results.Json(await hue.StateAsync(ct)));
        app.ForPhone("fork: the Hue widget's lights and scenes").MapPost("/api/hue/set", async (string? kind, string? id, bool? on, int? bri, string? look, string? scene, HueService hue, CancellationToken ct) =>
            await hue.SetAsync(kind, id, on, bri, look, ct, scene) is { } e ? Results.Json(new { code = e.Code, error = e.Message }, statusCode: 502) : Results.Json(new { ok = true }));
        // Settings (this computer only)
        app.MapPost("/api/hue/find", async (HueService hue, CancellationToken ct) => Results.Json(new { bridges = await hue.FindAsync(ct) }));
        app.MapPost("/api/hue/link", async (LinkRequest body, HueService hue, CancellationToken ct) =>
        {
            try { var c = await hue.LinkAsync(body.Host ?? "", ct); return Results.Json(new { hue = new { c.Host, c.BridgeId, c.Key, c.Cert } }); }
            catch (HueException ex) { return Results.Json(new { code = ex.Code, error = ex.Message }, statusCode: 502); }
        });
    }
}
