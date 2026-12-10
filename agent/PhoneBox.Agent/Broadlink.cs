using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace PhoneBox.Agent;

/// <param name="Mac">As the app shows it ("ec:0b:..").</param>
/// <param name="Locked">"Lock device" is on in the BroadLink app: the remote refuses every local command.</param>
public sealed record BroadlinkDevice(string Host, int Type, string Mac, string Name, bool Locked);

/// <param name="code">locked, offline, nothing (no button pressed while learning) or device.</param>
internal sealed class BroadlinkException(string code, string message) : Exception(message) { public string Code => code; }

/// <summary>
/// Fork patch: BroadLink infrared remotes (RM4 and RM mini 3 families) over the local network, with BroadLink's own UDP
/// protocol as python-broadlink documents it. Nothing goes through BroadLink's cloud.
/// </summary>
internal sealed class Broadlink(int port = 80)
{
    private static readonly byte[] FirstKey = Convert.FromHexString("097628343fe99e23765c1513accf8b02");
    private static readonly byte[] Iv = Convert.FromHexString("562e17996d093d28ddb3ba695a2e6f58");
    private const int HeaderSize = 0x38;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Session? _session;
    private ushort _count = (ushort)Random.Shared.Next(0x8000, 0xffff);

    private sealed record Session(BroadlinkDevice Device, byte[] WireMac, uint Id, byte[] Key);

    // ---------------------------------------------------------------- packets
    internal static ushort Checksum(ReadOnlySpan<byte> data)
    {
        var sum = 0xbeaf;
        foreach (var b in data) sum += b;
        return (ushort)sum;
    }

    internal static byte[] Hello(IPAddress from, int fromPort, DateTime now)
    {
        var p = new byte[0x30];
        BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(0x08), (int)TimeZoneInfo.Local.GetUtcOffset(now).TotalHours);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0x0c), (ushort)now.Year);
        p[0x0e] = (byte)now.Minute; p[0x0f] = (byte)now.Hour; p[0x10] = (byte)(now.Year % 100);
        p[0x11] = (byte)(now.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)now.DayOfWeek);
        p[0x12] = (byte)now.Day; p[0x13] = (byte)now.Month;
        var ip = from.GetAddressBytes();
        for (var i = 0; i < 4; i++) p[0x18 + i] = ip[3 - i];
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0x1c), (ushort)fromPort);
        p[0x26] = 6;
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0x20), Checksum(p));
        return p;
    }

    internal static BroadlinkDevice? ParseHello(string host, byte[] r)
    {
        if (r.Length < 0x40) return null;
        var name = r.AsSpan(0x40, Math.Min(0x7f, r.Length) - 0x40);
        var end = name.IndexOf((byte)0);
        return new(host, BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(0x34)),
            string.Join(':', Enumerable.Range(0, 6).Select(i => r[0x3f - i].ToString("x2"))),
            Encoding.UTF8.GetString(end < 0 ? name : name[..end]), r.Length > 0x7f && r[0x7f] != 0);
    }

    internal static byte[] Seal(int type, ushort command, ushort count, byte[] wireMac, uint id, byte[] key, byte[] payload)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var body = aes.EncryptCbc(Pad(payload), Iv, PaddingMode.None);
        var p = new byte[HeaderSize + body.Length];
        Convert.FromHexString("5aa5aa555aa5aa55").CopyTo(p, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0x24), (ushort)type);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0x26), command);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0x28), count);
        wireMac.CopyTo(p, 0x2a);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(0x30), id);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0x34), Checksum(payload));
        body.CopyTo(p, HeaderSize);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(0x20), Checksum(p));
        return p;
    }

    private static byte[] Pad(byte[] b) => [.. b, .. new byte[(16 - b.Length % 16) % 16]];

    internal static byte[] Open(byte[] packet, byte[] key)
    {
        var size = packet.Length - HeaderSize;
        if (size <= 0 || size % 16 != 0) return [];
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(packet.AsSpan(HeaderSize), Iv, PaddingMode.None);
    }

    private static bool Valid(byte[] r)
    {
        if (r.Length < HeaderSize) return false;
        var copy = (byte[])r.Clone();
        copy[0x20] = copy[0x21] = 0;
        return BinaryPrimitives.ReadUInt16LittleEndian(r.AsSpan(0x20)) == Checksum(copy);
    }

    /// <summary>RM4 remotes put the length in front of a command; the older RM mini 3 family does not.</summary>
    private static bool Framed(int type) => (type & 0xff00) != 0x2700;

    internal static byte[] Command(int type, uint command, ReadOnlySpan<byte> data)
    {
        var at = Framed(type) ? 2 : 0;
        var p = new byte[at + 4 + data.Length];
        if (at > 0) BinaryPrimitives.WriteUInt16LittleEndian(p, (ushort)(data.Length + 4));
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(at), command);
        data.CopyTo(p.AsSpan(at + 4));
        return p;
    }

    internal static byte[] Answer(int type, byte[] payload)
    {
        if (!Framed(type)) return payload.Length > 4 ? payload[4..] : [];
        if (payload.Length < 6) return [];
        var end = Math.Min(payload.Length, BinaryPrimitives.ReadUInt16LittleEndian(payload) + 2);
        return end > 6 ? payload[6..end] : [];
    }

    // ---------------------------------------------------------------- network
    /// <summary>The remotes on this computer's networks.</summary>
    public async Task<List<BroadlinkDevice>> DiscoverAsync(CancellationToken ct)
    {
        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
            .Select(a => a.Address).Distinct();
        var found = await Task.WhenAll(addresses.Select(a => HelloAsync(a, IPAddress.Broadcast, TimeSpan.FromSeconds(5), false, ct)));
        return found.SelectMany(x => x).DistinctBy(d => d.Mac).OrderBy(d => d.Host, StringComparer.Ordinal).ToList();
    }

    private async Task<List<BroadlinkDevice>> HelloAsync(IPAddress from, IPAddress to, TimeSpan limit, bool first, CancellationToken ct)
    {
        var list = new List<BroadlinkDevice>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(limit);
        try
        {
            using var udp = new UdpClient(new IPEndPoint(from, 0)) { EnableBroadcast = true };
            var hello = Hello(from, ((IPEndPoint)udp.Client.LocalEndPoint!).Port, DateTime.Now);
            while (true)
            {
                await udp.SendAsync(hello, new IPEndPoint(to, port), stop.Token);
                using var again = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                again.CancelAfter(1000);
                try
                {
                    while (true)
                    {
                        var r = await udp.ReceiveAsync(again.Token);
                        if (ParseHello(r.RemoteEndPoint.Address.ToString(), r.Buffer) is { } d && list.All(x => x.Mac != d.Mac)) list.Add(d);
                        if (first && list.Count > 0) return list;
                    }
                }
                catch (OperationCanceledException) when (!stop.IsCancellationRequested) { } // a second went by: ask again
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (SocketException) { } // an adapter that cannot broadcast
        return list;
    }

    private async Task<byte[]> ExchangeAsync(string host, byte[] packet, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient();
            udp.Connect(host, port);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await udp.SendAsync(packet, ct);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(3000);
                try
                {
                    while (true)
                    {
                        var r = (await udp.ReceiveAsync(wait.Token)).Buffer;
                        if (Valid(r)) return r;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
        }
        catch (SocketException) { }
        throw new BroadlinkException("offline", "The BroadLink remote did not answer");
    }

    private async Task<Session> ConnectAsync(string host, string? mac, CancellationToken ct)
    {
        var device = IPAddress.TryParse(host, out var ip) ? (await HelloAsync(IPAddress.Any, ip, TimeSpan.FromSeconds(3), true, ct)).FirstOrDefault() : null;
        // the router gave it another address
        if (mac is not null && device?.Mac != mac) device = (await DiscoverAsync(ct)).FirstOrDefault(d => d.Mac == mac);
        if (device is null) throw new BroadlinkException("offline", "The BroadLink remote is not on the network");
        if (device.Locked) throw Explain(-1);
        var wire = Convert.FromHexString(device.Mac.Replace(":", ""));
        Array.Reverse(wire);
        var hello = new byte[0x50];
        hello.AsSpan(0x04, 16).Fill(0x31);
        hello[0x1e] = 1; hello[0x2d] = 1;
        "Test 1"u8.CopyTo(hello.AsSpan(0x30));
        var r = await ExchangeAsync(device.Host, Seal(device.Type, 0x65, Next(), wire, 0, FirstKey, hello), ct);
        if (Error(r) is var error and not 0) throw Explain(error);
        var body = Open(r, FirstKey);
        if (body.Length < 0x14) throw new BroadlinkException("device", "The BroadLink remote gave an unexpected answer");
        return new(device, wire, BinaryPrimitives.ReadUInt32LittleEndian(body), body[0x04..0x14]);
    }

    private ushort Next() => _count = (ushort)((_count + 1) | 0x8000);
    private static short Error(byte[] r) => BinaryPrimitives.ReadInt16LittleEndian(r.AsSpan(0x22));
    private static BroadlinkException Explain(short error) => error is -1 or -7
        ? new("locked", "The BroadLink remote refuses this computer: turn off Lock device in the BroadLink app")
        : new("device", $"The BroadLink remote answered with error {error}");

    private async Task<(short Error, byte[] Data)> RunAsync(string host, string? mac, uint command, byte[] data, CancellationToken ct)
    {
        for (var retry = false; ; retry = true)
        {
            var fresh = _session is null || (mac is not null ? _session.Device.Mac != mac : _session.Device.Host != host);
            if (fresh) _session = await ConnectAsync(host, mac, ct);
            var s = _session!;
            byte[] r;
            try { r = await ExchangeAsync(s.Device.Host, Seal(s.Device.Type, 0x6a, Next(), s.WireMac, s.Id, s.Key, Command(s.Device.Type, command, data)), ct); }
            // it may have moved to another address since
            catch (BroadlinkException) when (!fresh && !retry) { _session = null; continue; }
            var error = Error(r);
            // it was restarted, or another program took the session over
            if (error is -1 or -7 && !retry) { _session = null; continue; }
            return (error, error == 0 ? Answer(s.Device.Type, Open(r, s.Key)) : []);
        }
    }

    public async Task SendAsync(string host, string? mac, byte[] ir, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (error, _) = await RunAsync(host, mac, 0x02, ir, ct);
            if (error != 0) throw Explain(error);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Waits for one press of the real remote pointed at the BroadLink.</summary>
    public async Task<byte[]> LearnAsync(string host, string? mac, TimeSpan limit, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (error, _) = await RunAsync(host, mac, 0x03, [], ct);
            if (error != 0) throw Explain(error);
            var until = DateTime.UtcNow + limit;
            while (DateTime.UtcNow < until)
            {
                await Task.Delay(800, ct);
                var (wait, ir) = await RunAsync(host, mac, 0x04, [], ct); // an error here: nothing caught yet
                if (wait == 0 && ir.Length > 4) return ir;
            }
            throw new BroadlinkException("nothing", "No button press arrived");
        }
        finally { _gate.Release(); }
    }
}
