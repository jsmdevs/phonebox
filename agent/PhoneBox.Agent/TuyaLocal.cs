using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Fork patch: Smart Life / Tuya devices spoken to from this computer over the home network, protocol 3.3 (most
/// infrared remotes and sensors that stay plugged in). The phone's own TuyaLan.kt speaks 3.5 to the PC's plug; this is
/// the agent's, for the Air conditioner and Room sensor widgets. A device is found by the broadcast it sends every few
/// seconds; its local key comes from the Devices on your network list or, failing that, once from Tuya's cloud. The key
/// is never logged, shown or sent anywhere.
/// </summary>
internal sealed class TuyaLocal : IDisposable
{
    internal sealed class LocalException(string message) : Exception(message);
    private sealed record Found(IPAddress Address, string Version, DateTime At);

    private static readonly byte[] BroadcastKey = MD5.HashData("yGAdlopoPVldABfn"u8);
    private static readonly TimeSpan Forget = TimeSpan.FromMinutes(3);
    private readonly ConfigStore? _config;
    private readonly TuyaCloud? _cloud;
    private readonly ILogger? _log;
    private readonly Dictionary<string, Found> _found = [];
    private readonly Dictionary<string, (byte[] Key, DateTime At)> _keys = [];
    private readonly Dictionary<string, SemaphoreSlim> _lines = [];
    private readonly List<UdpClient> _listeners = [];
    private readonly CancellationTokenSource _stop = new();
    private bool _listening;
    private int _seq;
    internal int Port { get; init; } = 6668;

    public TuyaLocal(ConfigStore config, TuyaCloud cloud, ILogger<TuyaLocal> log) => (_config, _cloud, _log) = (config, cloud, log);
    /// <summary>Tests: a device at a known address with a known key.</summary>
    internal TuyaLocal() { }
    internal void Pin(string id, IPAddress address, byte[] key)
    {
        lock (_found) { _found[id] = new(address, "3.3", DateTime.MaxValue); _keys[id] = (key, DateTime.MaxValue); _listening = true; }
    }

    /// <summary>Whether the device was heard on the network lately, speaking a version this class knows.</summary>
    public bool Near(string id)
    {
        Listen();
        lock (_found) return _found.TryGetValue(id, out var f) && DateTime.UtcNow - f.At < Forget && f.Version == "3.3";
    }

    /// <summary>The device's data points, by number.</summary>
    public async Task<Dictionary<string, JsonElement>> QueryAsync(string id, CancellationToken ct)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var json = JsonSerializer.Serialize(new { gwId = id, devId = id, uid = id, t });
        foreach (var answer in await AskAsync(id, 10, json, false, ct))
            if (answer.TryGetProperty("dps", out var dps) && dps.ValueKind == JsonValueKind.Object)
                return dps.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        throw new LocalException("the device sent no values");
    }

    /// <summary>Sets data points (number → value).</summary>
    public async Task SetAsync(string id, Dictionary<string, object> dps, CancellationToken ct)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        await AskAsync(id, 7, JsonSerializer.Serialize(new { devId = id, uid = id, t, dps }), true, ct);
    }

    private async Task<List<JsonElement>> AskAsync(string id, int command, string json, bool versioned, CancellationToken ct)
    {
        Found? found;
        lock (_found) _found.TryGetValue(id, out found);
        if (found is null || !Near(id)) throw new LocalException(found is null ? "the device was not found on this network" : $"the device speaks Tuya {found.Version}, not 3.3");
        SemaphoreSlim line;
        lock (_lines) line = _lines.TryGetValue(id, out var l) ? l : _lines[id] = new(1, 1);
        await line.WaitAsync(ct); // one connection at a time: these devices take only one or two
        try
        {
            var key = await KeyAsync(id, false);
            try { return await ExchangeAsync(found.Address, key, command, json, versioned, ct); }
            catch (LocalException ex) when (ex.Message == "wrong key" && _cloud is not null)
            {
                // paired again: a new key
                return await ExchangeAsync(found.Address, await KeyAsync(id, true), command, json, versioned, ct);
            }
        }
        finally { line.Release(); }
    }

    private async Task<byte[]> KeyAsync(string id, bool fresh)
    {
        lock (_found)
            if (_keys.TryGetValue(id, out var k) && (!fresh || DateTime.UtcNow - k.At < TimeSpan.FromMinutes(10))) return k.Key;
        var c = _config?.Get() ?? throw new LocalException("no key for the device");
        var text = c.TuyaLan.Devices.FirstOrDefault(d => d.Id == id)?.Key;
        if (text is null || fresh)
            text = await (_cloud ?? throw new LocalException("no key for the device")).LocalKeyAsync(id, c.Tuya)
                ?? throw new LocalException("Tuya gave no local key for the device");
        var key = Encoding.ASCII.GetBytes(text);
        if (key.Length != 16) throw new LocalException("the device's local key is not 16 characters");
        lock (_found) _keys[id] = (key, DateTime.UtcNow);
        return key;
    }

    private async Task<List<JsonElement>> ExchangeAsync(IPAddress address, byte[] key, int command, string json, bool versioned, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var tcp = new TcpClient();
        try { await tcp.ConnectAsync(address, Port, timeout.Token); }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested) { throw new LocalException("the device does not answer"); }
        var stream = tcp.GetStream();
        var payload = Encrypt(key, Encoding.UTF8.GetBytes(json));
        if (versioned) payload = [.. "3.3"u8, .. new byte[12], .. payload];
        await stream.WriteAsync(Frame(Interlocked.Increment(ref _seq), command, payload), timeout.Token);
        var answers = new List<JsonElement>();
        // a control is answered with an empty frame, then the new values; a query with the values
        try
        {
            while (answers.Count == 0 || command == 7 && answers.Count < 2)
            {
                var (cmd, body) = await ReadFrameAsync(stream, timeout.Token);
                if (body.Length == 0) { if (cmd == command && command == 7) break; continue; }
                if (body.AsSpan().StartsWith("3.3"u8)) body = body[15..];
                byte[] plain;
                try { plain = Decrypt(key, body); }
                catch (CryptographicException) { throw new LocalException("wrong key"); }
                try { using var doc = JsonDocument.Parse(plain); answers.Add(doc.RootElement.Clone()); }
                catch (JsonException) { if (Encoding.UTF8.GetString(plain).Contains("unvalid", StringComparison.Ordinal)) throw new LocalException("wrong key"); }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { if (answers.Count == 0 && command != 7) throw new LocalException("the device does not answer"); }
        catch (IOException) { if (answers.Count == 0) throw new LocalException("the device closed the connection"); }
        return answers;
    }

    internal static byte[] Frame(int seq, int command, byte[] payload)
    {
        var frame = new byte[16 + payload.Length + 8];
        BinaryPrimitives.WriteUInt32BigEndian(frame, 0x000055AA);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), seq);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8), command);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(12), payload.Length + 8);
        payload.CopyTo(frame, 16);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(16 + payload.Length), Crc32(frame.AsSpan(0, 16 + payload.Length)));
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(20 + payload.Length), 0x0000AA55);
        return frame;
    }

    /// <summary>One frame from the device: its command and payload, without the return code.</summary>
    internal static async Task<(int Command, byte[] Payload)> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[16];
        await stream.ReadExactlyAsync(head, ct);
        if (BinaryPrimitives.ReadUInt32BigEndian(head) != 0x55AA) throw new IOException("not a Tuya frame");
        var length = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(12));
        if (length is < 8 or > 65536) throw new IOException("bad Tuya frame");
        var rest = new byte[length];
        await stream.ReadExactlyAsync(rest, ct);
        var body = rest.AsSpan(0, length - 8);
        // from the device a payload starts with a 4-byte return code (0 is fine)
        if (body.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(body) is 0 or 1) body = body[4..];
        return (BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(8)), body.ToArray());
    }

    internal static byte[] Encrypt(byte[] key, byte[] plain) { using var aes = Aes.Create(); aes.Key = key; return aes.EncryptEcb(plain, PaddingMode.PKCS7); }
    internal static byte[] Decrypt(byte[] key, byte[] data) { using var aes = Aes.Create(); aes.Key = key; return aes.DecryptEcb(data, PaddingMode.PKCS7); }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();
    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    // ---------------------------------------------------------------- finding devices
    private void Listen()
    {
        lock (_found)
        {
            if (_listening) return;
            _listening = true;
        }
        foreach (var port in new[] { 6666, 6667 })
            try
            {
                var udp = new UdpClient(AddressFamily.InterNetwork);
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, port));
                lock (_listeners) _listeners.Add(udp);
                _ = HearAsync(udp, port == 6667);
            }
            catch (SocketException ex) { _log?.LogWarning("Smart Life on the network: cannot listen on {Port}: {Msg}", port, ex.Message); }
    }

    private async Task HearAsync(UdpClient udp, bool encrypted)
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult got;
            try { got = await udp.ReceiveAsync(_stop.Token); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException) { continue; }
            if (Broadcast(got.Buffer, encrypted) is not { } b) continue;
            lock (_found) _found[b.Id] = new(got.RemoteEndPoint.Address, b.Version, DateTime.UtcNow);
        }
    }

    /// <summary>A device's "I am here" broadcast: its id and protocol version.</summary>
    internal static (string Id, string Version)? Broadcast(byte[] data, bool encrypted)
    {
        try
        {
            if (data.Length < 28 || BinaryPrimitives.ReadUInt32BigEndian(data) != 0x55AA) return null;
            var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(12));
            if (length < 12 || 16 + length > data.Length) return null;
            var body = data.AsSpan(16, length - 8);
            if (BinaryPrimitives.ReadUInt32BigEndian(body) == 0) body = body[4..];
            var plain = encrypted ? Decrypt(BroadcastKey, body.ToArray()) : body.ToArray();
            using var doc = JsonDocument.Parse(plain);
            var root = doc.RootElement;
            var id = root.TryGetProperty("gwId", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null;
            var version = root.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return id is { Length: > 0 } && TuyaCloud.DeviceId().IsMatch(id) && version is { Length: > 0 and < 8 } ? (id, version) : null;
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or ArgumentException) { return null; }
    }

    public void Dispose()
    {
        _stop.Cancel();
        lock (_listeners) foreach (var u in _listeners) u.Dispose();
    }
}
