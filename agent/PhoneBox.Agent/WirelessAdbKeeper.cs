using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// Fork patch: Settings › Phone connection › Wi-Fi ADB › "Reconnect automatically". Nothing about the phone is fixed in
/// the code: every phone that has been connected over Wi-Fi ADB once is remembered by its serial number (ro.serialno, in
/// <see cref="WirelessAdbConfig.Phones"/>), and whenever such a phone is not connected the agent looks for it on the
/// network the way Android Studio does: Wireless debugging announces itself by mDNS as <c>adb-&lt;serial&gt;-&lt;random&gt;</c>
/// on <c>_adb-tls-connect._tcp</c>, with its current address and port (the port changes each time the phone restarts
/// Wireless debugging). Then it runs <c>adb connect</c> to that address. The pairing itself is adb's own and stays.
/// </summary>
public sealed class WirelessAdbConfig
{
    /// <summary>Reconnect the remembered phones by themselves (on by default; nothing happens until a phone was connected once).</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>The phones to reconnect, by serial number (ro.serialno). Learned when a phone is connected over Wi-Fi ADB.</summary>
    public string[] Phones { get; set; } = [];

    internal const int MaxPhones = 10;

    internal static WirelessAdbConfig Normalize(WirelessAdbConfig? c)
    {
        c ??= new();
        c.Phones = (c.Phones ?? []).Select(p => p?.Trim() ?? "").Where(IsPhoneSerial)
            .Distinct(StringComparer.Ordinal).Take(MaxPhones).ToArray();
        return c;
    }

    /// <summary>A serial number as Android reports it: letters, digits and a few separators, nothing adb could read as an option.</summary>
    internal static bool IsPhoneSerial(string? s) => s is { Length: > 0 and <= 64 } && s[0] != '-' && s.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-');
}

public sealed partial class WirelessAdbKeeper(ConfigStore config, ILogger<WirelessAdbKeeper> log) : BackgroundService
{
    internal const string TlsConnect = "_adb-tls-connect._tcp";

    /// <summary>A phone with Wireless debugging on, as <c>adb mdns services</c> lists it.</summary>
    internal sealed record Service(string Instance, string Endpoint)
    {
        /// <summary>The phone's serial number: the middle of <c>adb-&lt;serial&gt;-&lt;random&gt;</c>; null for another name.</summary>
        public string? PhoneSerial => InstancePattern().Match(Instance) is { Success: true } m ? m.Groups["serial"].Value : null;
        public string Host => Endpoint[..Endpoint.LastIndexOf(':')];
    }

    internal sealed record Device(string Serial, string State);

    /// <summary>What the settings page shows under the switch.</summary>
    internal sealed record Status(string[] Connected, string[] Waiting, string? Last, long? LastAtMs);

    private volatile Status _status = new([], [], null, null);
    internal Status Current => _status;

    internal static TimeSpan AdbTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Settled = TimeSpan.FromSeconds(30), Looking = TimeSpan.FromSeconds(10), FirstRetry = TimeSpan.FromSeconds(10), MaxRetry = TimeSpan.FromMinutes(2);

    // ---------------------------------------------------------------- parsing (tested)

    /// <summary>
    /// The lines of <c>adb mdns services</c>: "adb-RF8RA13WFBD-b4qkZ6  _adb-tls-connect._tcp  192.168.68.53:44565" (tabs or
    /// spaces; some adb versions end the type with a dot). Only the connect service: the pairing one has another port.
    /// </summary>
    internal static List<Service> ParseServices(string output)
    {
        var list = new List<Service>();
        foreach (var raw in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || !parts[1].TrimEnd('.').Equals(TlsConnect, StringComparison.OrdinalIgnoreCase)) continue;
            if (!WifiAdb.TryEndpoint(parts[^1], out var endpoint)) continue; // a local address only, as for a typed one
            list.Add(new(parts[0], endpoint));
        }
        return list;
    }

    /// <summary>The lines of <c>adb devices</c> after its header: "serial&lt;TAB&gt;state".</summary>
    internal static List<Device> ParseDevices(string output) =>
        output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith("List of devices", StringComparison.Ordinal) && !l.StartsWith('*'))
            .Select(l => l.Split(['\t', ' '], 2, StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length == 2)
            .Select(p => new Device(p[0], p[1].Trim()))
            .ToList();

    /// <summary>Whether adb already has <paramref name="s"/> as a working device: by its address, or by the mDNS name adb uses
    /// when it connected the phone by itself (<c>adb-…-…._adb-tls-connect._tcp</c>).</summary>
    internal static bool IsOnline(Service s, IEnumerable<Device> devices) => devices.Any(d => d.State == "device"
        && (d.Serial == s.Endpoint || d.Serial.StartsWith(s.Instance + ".", StringComparison.Ordinal)));

    /// <summary>
    /// What to do in one round: the remembered phones that mDNS sees and adb does not have (one service per phone: the
    /// newest line wins, which is the last), and the offline network transports to the same address.
    /// </summary>
    internal static (List<Service> Connect, List<string> Drop) Plan(IReadOnlyCollection<string> phones, List<Service> services, List<Device> devices)
    {
        var connect = new List<Service>();
        var drop = new List<string>();
        foreach (var group in services.Where(s => s.PhoneSerial is { } p && phones.Contains(p, StringComparer.Ordinal)).GroupBy(s => s.PhoneSerial))
        {
            if (group.Any(s => IsOnline(s, devices))) continue;
            var s = group.Last();
            connect.Add(s);
            // an offline transport to the phone's address (the old port, or this one gone stale) is dropped first:
            // "adb connect" would answer "already connected" to a stale one
            drop.AddRange(devices.Where(d => d.State != "device" && AgentConfig.IsNetworkSerial(d.Serial)
                && d.Serial.LastIndexOf(':') is > 0 and var i && d.Serial[..i] == s.Host).Select(d => d.Serial));
        }
        return (connect, drop);
    }

    // ---------------------------------------------------------------- the loop

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(5), ct); } catch (OperationCanceledException) { return; }
        var wait = FirstRetry;
        while (!ct.IsCancellationRequested)
        {
            var refused = false;
            try { refused = await RoundAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogDebug(ex, "Wi-Fi ADB reconnect: round failed"); }
            // looking costs one mDNS query: a phone that is away is looked for every few seconds, so it is back soon after
            // it returns; a phone that mDNS sees but that refuses the connection is tried less and less often
            wait = refused ? TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, MaxRetry.Ticks)) : FirstRetry;
            var waiting = _status.Waiting.Length > 0;
            try { await Task.Delay(refused ? wait : waiting ? Looking : Settled, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One look; true when a remembered phone that mDNS sees refused the connection.</summary>
    internal async Task<bool> RoundAsync(CancellationToken ct)
    {
        var cfg = config.Get();
        if (!cfg.WirelessAdb.AutoReconnect || AdbReverse.SessionEnding || AdbReverse.FindAdb(cfg.AdbPath) is not { } adb)
        {
            _status = _status with { Connected = [], Waiting = [] };
            return false;
        }
        var devices = ParseDevices((await RunAsync(adb, ct, "devices")).Output);
        var services = ParseServices((await RunAsync(adb, ct, "mdns", "services")).Output);
        var phones = cfg.WirelessAdb.Phones.ToList();

        // learn: a phone connected over Wi-Fi (by hand in Settings, or by adb itself) is remembered by its serial number
        var learned = new List<string>();
        foreach (var d in devices.Where(d => d.State == "device" && AgentConfig.IsNetworkSerial(d.Serial)))
        {
            var serial = services.FirstOrDefault(s => s.Endpoint == d.Serial || d.Serial.StartsWith(s.Instance + ".", StringComparison.Ordinal))?.PhoneSerial
                ?? (await RunAsync(adb, ct, "-s", d.Serial, "shell", "getprop", "ro.serialno")).Output.Trim();
            if (WirelessAdbConfig.IsPhoneSerial(serial) && !phones.Contains(serial, StringComparer.Ordinal) && phones.Count < WirelessAdbConfig.MaxPhones)
            {
                phones.Add(serial);
                learned.Add(serial);
            }
        }
        if (learned.Count > 0)
            Save(c => c.WirelessAdb.Phones = c.WirelessAdb.Phones.Concat(learned).Distinct(StringComparer.Ordinal).Take(WirelessAdbConfig.MaxPhones).ToArray(),
                $"will reconnect {string.Join(", ", learned)} by itself from now on");

        var (connect, drop) = Plan(phones, services, devices);
        foreach (var stale in drop) await RunAsync(adb, ct, "disconnect", stale);
        var stillMissing = new List<string>();
        foreach (var s in connect)
        {
            var result = await RunAsync(adb, ct, "connect", s.Endpoint);
            var kind = WifiAdb.ConnectFailure(result.Output + "\n" + result.Error);
            if (kind is null)
            {
                log.LogInformation("Wi-Fi ADB: reconnected {Phone} at {Address}", s.PhoneSerial, s.Endpoint);
                _status = _status with { Last = s.PhoneSerial, LastAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                // "Phone to use" named this phone by its old address and port: it follows the phone to the new port
                if (NewPhoneToUse(config.Get().DeviceSerial, s) is { } moved)
                    Save(c => { if (NewPhoneToUse(c.DeviceSerial, s) is not null) c.DeviceSerial = moved; }, $"Phone to use is now {moved}");
            }
            else
            {
                log.LogWarning("Wi-Fi ADB: reconnecting {Phone} at {Address} failed ({Kind})", s.PhoneSerial, s.Endpoint, kind);
                stillMissing.Add(s.PhoneSerial!);
            }
        }
        // the status: which remembered phones adb has now, and which are away (not seen by mDNS or refused)
        devices = connect.Count > 0 ? ParseDevices((await RunAsync(adb, ct, "devices")).Output) : devices;
        var online = phones.Where(p => services.Any(s => s.PhoneSerial == p && IsOnline(s, devices))).ToArray();
        var waiting = phones.Except(online).ToArray();
        _status = _status with { Connected = online, Waiting = waiting };
        return stillMissing.Count > 0;
    }

    /// <summary>The new "Phone to use" when it names <paramref name="s"/>'s address under another port; else null.</summary>
    internal static string? NewPhoneToUse(string? deviceSerial, Service s) =>
        deviceSerial is { } d && d != s.Endpoint && AgentConfig.IsNetworkSerial(d) && d.LastIndexOf(':') is > 0 and var i && d[..i] == s.Host
            ? s.Endpoint : null;

    /// <summary>Saves a change made on a copy, only if the settings did not change meanwhile (the next round tries again).</summary>
    private void Save(Action<AgentConfig> change, string what)
    {
        var (current, version) = config.GetLive();
        var copy = JsonSerializer.Deserialize<AgentConfig>(JsonSerializer.Serialize(current, ConfigStore.WriteOpts), ConfigStore.WriteOpts)!;
        change(copy);
        var err = config.Save(JsonSerializer.Serialize(copy, ConfigStore.WriteOpts), version);
        if (err is null) log.LogInformation("Wi-Fi ADB: {What}", what);
        else log.LogDebug("Wi-Fi ADB: not saved yet ({What}): {Error}", what, err);
    }

    private static async Task<ToolProcess.Result> RunAsync(string adb, CancellationToken ct, params string[] args)
    {
        var start = new ProcessStartInfo(adb);
        foreach (var a in args) start.ArgumentList.Add(a);
        try { return await ToolProcess.RunAsync(start, AdbTimeout, ct); }
        catch (Exception ex) when (ex is TimeoutException or IOException or Win32Exception or InvalidOperationException)
        {
            return new(-1, "", ex.Message);
        }
    }

    public static void Map(IEndpointRouteBuilder app) =>
        app.MapGet("/api/adb/wifi/reconnect", (WirelessAdbKeeper keeper) =>
        {
            var s = keeper.Current;
            return Results.Json(new { connected = s.Connected, waiting = s.Waiting, last = s.Last, lastAt = s.LastAtMs });
        });

    [GeneratedRegex(@"^adb-(?<serial>[A-Za-z0-9._-]+)-[A-Za-z0-9]{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex InstancePattern();
}
