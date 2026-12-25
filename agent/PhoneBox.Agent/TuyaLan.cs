namespace PhoneBox.Agent;

/// <summary>Fork patch: a Smart Life / Tuya device that is spoken to on the home network, without Tuya's cloud.</summary>
public sealed class TuyaLanDevice
{
    /// <summary>The Tuya device id ("Virtual ID" in Smart Life's device information).</summary>
    public string? Id { get; set; }
    public string? Name { get; set; }
    /// <summary>The device's local key, 16 characters. It changes when the device is paired again.</summary>
    public string? Key { get; set; }
}

/// <summary>Fork patch: Settings › General › Devices on your network. The phone speaks to them itself (TuyaLan.kt).</summary>
public sealed class TuyaLanConfig
{
    public List<TuyaLanDevice> Devices { get; set; } = [];

    /// <summary>The local key of the device of a "deviceId/code" switch, or null when it is not in the list.</summary>
    internal string? KeyOf(string? sw)
    {
        var slash = sw?.IndexOf('/') ?? -1;
        return slash <= 0 ? null : Devices.FirstOrDefault(d => d.Id == sw![..slash])?.Key;
    }

    internal static TuyaLanConfig Normalize(TuyaLanConfig? c)
    {
        c ??= new();
        var devices = new List<TuyaLanDevice>();
        foreach (var d in c.Devices ?? [])
        {
            if (d?.Id?.Trim() is not { } id || !TuyaCloud.DeviceId().IsMatch(id) || devices.Any(o => o.Id == id) || devices.Count == 50) continue;
            var key = d.Key?.Trim();
            devices.Add(new() { Id = id, Name = string.IsNullOrWhiteSpace(d.Name) ? null : d.Name.Trim(), Key = key is { Length: 16 } && key.All(ch => ch is > ' ' and <= '~') ? key : null });
        }
        c.Devices = devices;
        return c;
    }
}
