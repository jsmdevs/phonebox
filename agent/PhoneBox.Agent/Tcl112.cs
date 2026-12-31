using System.Buffers.Binary;

namespace PhoneBox.Agent;

/// <summary>
/// Fork patch: the infrared signals of TCL air conditioners ("TCL112AC"), built here instead of learned one by one. The
/// layout is what a TCL TACA-3300FCSA's own remote sends (RemotesTests has its signals); field names follow IRremoteESP8266.
/// Every press sends two 14-byte messages: the fan's and louvres' details, then the whole state.
/// </summary>
internal static class Tcl112
{
    public const int MinTemp = 16, MaxTemp = 31;
    public static readonly string[] Modes = ["cool", "heat", "dry", "fan", "auto"];
    public static readonly string[] Fans = ["auto", "mute", "low", "med", "high", "turbo"];
    public static bool HasTemp(string mode) => mode is "cool" or "heat";

    /// <summary>The order as the unit takes it: no temperature where the mode has none, and so on. Null when it makes no sense.</summary>
    public static AirconState? Tidy(AirconState s)
    {
        if (s.Mode == "off") return new("off", null, s.At);
        if (!Modes.Contains(s.Mode)) return null;
        var settable = HasTemp(s.Mode);
        if (settable && s.Temp is not (>= MinTemp and <= MaxTemp)) return null;
        var fan = s.Fan ?? "auto";
        if (!Fans.Contains(fan)) return null;
        if (s.Mode == "dry") fan = "low"; // the remote fixes it
        else if (fan == "turbo" && !settable) fan = "high";
        return s with { Temp = settable ? s.Temp : null, Fan = fan, Eco = s.Eco && settable };
    }

    internal static byte[][] Messages(AirconState order)
    {
        var on = order.Mode != "off";
        var s = on ? order : new AirconState("cool", 24, 0);
        var (speed, fine) = s.Fan switch { "mute" or "low" => (2, 0x40), "med" => (3, 0x80), "high" or "turbo" => (5, 0xc0), _ => (0, 0x20) };
        var mode = s.Mode switch { "heat" => 1, "dry" => 2, "fan" => 7, "auto" => 8, _ => 3 };
        var temp = HasTemp(s.Mode) ? MaxTemp - s.Temp!.Value : s.Mode == "auto" ? 3 : 8;
        byte[] details = [0x23, 0xcb, 0x26, 2, 0, (byte)(s.Fan == "mute" ? 0x60 : 0x40), (byte)fine, (byte)((s.SwingH ? 0x90 : 0) | (s.SwingV ? 0x08 : 0)), 3, 0, 0, 0, 0, 0];
        byte[] state = [0x23, 0xcb, 0x26, 1, 0, (byte)(0x20 | (on ? 4 : 0) | (s.Eco ? 0x80 : 0)), (byte)(mode | (s.Fan == "turbo" ? 0x40 : 0)), (byte)temp,
            (byte)(speed | (s.SwingV ? 0x38 : 0)), 0, 0, 0, (byte)(0x80 | (s.SwingH ? 8 : 0)), 0];
        details[13] = (byte)(details.Sum(b => b) + 0x0f);
        state[13] = (byte)state.Sum(b => b);
        return [details, state];
    }

    /// <summary>The order as mark and space lengths, in microseconds.</summary>
    public static List<int> Pulses(AirconState order)
    {
        var pulses = new List<int>();
        var messages = Messages(order);
        for (var m = 0; m < messages.Length; m++)
        {
            pulses.Add(3000); pulses.Add(1640);
            foreach (var b in messages[m])
                for (var bit = 0; bit < 8; bit++) { pulses.Add(470); pulses.Add((b >> bit & 1) != 0 ? 1110 : 350); }
            pulses.Add(470); pulses.Add(m == 0 ? 70_180 : 101_500);
        }
        return pulses;
    }

    /// <summary>The order as a BroadLink remote sends it.</summary>
    public static byte[] Broadlink(AirconState order)
    {
        var body = new List<byte>();
        foreach (var us in Pulses(order))
        {
            var ticks = (us * 269 + 4096) / 8192; // BroadLink counts in 8192/269 µs
            if (ticks > 255) { body.Add(0); body.Add((byte)(ticks >> 8)); }
            body.Add((byte)ticks);
        }
        var data = new byte[4 + body.Count];
        data[0] = 0x26;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), (ushort)body.Count);
        body.CopyTo(data, 4);
        return data;
    }
}
