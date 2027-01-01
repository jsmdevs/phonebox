using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
#endif

namespace PhoneBox.Agent;

/// <summary>One fan for the Fans widget. Max: its top speed as Armoury Crate measured it, null when unknown. Pct: the share
/// of its power the device itself reports (a graphics card), null for a fan of the mainboard.</summary>
public sealed record FanReading(string Id, string Name, double? Rpm,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Max = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Pct = null);

/// <summary>Board: "ok", "closed" (HWiNFO is not running), "silent" (it runs, but reports nothing to its Gadget) or
/// "empty" (it reports, but no fan). List: the mainboard's fans, then the graphics cards'.</summary>
public sealed record FansSnapshot(string Board, IReadOnlyList<FanReading> List);

/// <summary>
/// Fork patch: the fans of the computer, for the Fans widget. The mainboard's come from HWiNFO, which writes the values
/// ticked under Sensor settings › HWiNFO Gadget to the registry (free, no administrator rights needed to read them);
/// their top speeds come from Armoury Crate's own calibration. LibreHardwareMonitor can't read every mainboard chip.
/// </summary>
internal static partial class Fans
{
    internal const string WidgetType = "fans";
    internal const int MaxFans = 32;
    private const int MaxValues = 512, MaxNameLength = 80;
    private const long MaxCalibrationBytes = 1_000_000;
    /// <summary>HWiNFO writes every 2 s by default. Values older than this were left behind by one that is gone.</summary>
    internal static readonly TimeSpan Stale = TimeSpan.FromSeconds(15);

    internal static bool Shown(AgentConfig cfg) => cfg.Widgets(enabledPagesOnly: true).Any(w => w.Type == WidgetType);

    /// <summary>The fans among the Gadget values: <paramref name="value"/> gives a registry value by its name. HWiNFO
    /// numbers them, and a number can be missing.</summary>
    internal static List<FanReading> Parse(IEnumerable<string> names, Func<string, string?> value, IReadOnlyDictionary<string, double>? tops = null)
    {
        var list = new List<FanReading>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var numbers = names.Select(n => n.StartsWith("Label", StringComparison.Ordinal) && int.TryParse(n.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var i) ? i : -1)
            .Where(i => i >= 0).Distinct().Order().Take(MaxValues);
        foreach (var i in numbers)
        {
            if (list.Count >= MaxFans) break;
            if (value("Value" + i)?.TrimEnd().EndsWith("RPM", StringComparison.OrdinalIgnoreCase) != true) continue;
            var name = value("Label" + i)?.Trim();
            if (string.IsNullOrEmpty(name) || Rpm(value("ValueRaw" + i)) is not { } rpm) continue;
            if (name.Length > MaxNameLength) name = name[..MaxNameLength];
            // by name, not by number: HWiNFO's numbers move when another value is ticked
            var id = name;
            for (var n = 2; !ids.Add(id); n++) id = $"{name} #{n}";
            list.Add(new FanReading(id, name, rpm, tops is not null && Header(name) is { } header && tops.TryGetValue(header, out var top) ? top : null));
        }
        return list;
    }

    /// <summary>"1062", "1062.5" or, in some languages, "1062,5". Null for what is no speed.</summary>
    internal static double? Rpm(string? raw) =>
        double.TryParse(raw?.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && v is >= 0 and < 100_000
            ? Math.Round(v) : null;

    /// <summary>The mainboard's fan header a name stands for, the same for HWiNFO's names (in its language) and Armoury
    /// Crate's: "Chasis1" and "Chassis Fan 1" are "chassis1". The pump header is called CPU_OPT by HWiNFO on a board that
    /// has one fifth header; null for a name that says nothing.</summary>
    internal static string? Header(string name)
    {
        var s = Separators().Replace(name.ToLowerInvariant(), "");
        if (s is "cpu" or "cpufan" or "cpufan1") return "cpu";
        if (s is "cpuopt" or "cpufanopt" or "aiopump" or "pump") return "pump";
        return Chassis().Match(s) is { Success: true } m ? "chassis" + m.Groups[1].Value : null;
    }

    /// <summary>Each header's top speed in Armoury Crate's FanCalibrationData.xml: the highest of its rpmtable. A header
    /// that was never calibrated, or has no fan, has zeros and is left out.</summary>
    internal static Dictionary<string, double> Calibration(string xml)
    {
        var tops = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var fan in XDocument.Parse(xml).Root?.Elements("fan") ?? [])
        {
            if (Header((string?)fan.Element("name") ?? "") is not { } header) continue;
            var top = (fan.Element("rpmtable")?.Elements() ?? []).Select(e => Rpm(e.Value) ?? 0).DefaultIfEmpty(0).Max();
            if (top > 0) tops[header] = top;
        }
        return tops;
    }

    /// <summary>The graphics cards' fans. A card that reports neither a speed nor a share has none (or none it tells).</summary>
    internal static IEnumerable<FanReading> OfGpus(IReadOnlyList<GpuInfo> gpus) => gpus
        .Select((g, i) => (Gpu: g, Id: "gpu:" + i))
        .Where(x => x.Gpu.Fan is not null || x.Gpu.FanRpm is not null)
        .Select(x => new FanReading(x.Id, x.Gpu.Name, x.Gpu.FanRpm is { } rpm ? Math.Round(rpm) : null, Pct: x.Gpu.Fan));

    private static (string Path, DateTime At, Dictionary<string, double> Tops)? _calibration;

    /// <summary>The top speeds in this file, read again only when it changes, so a new calibration shows by itself.</summary>
    internal static IReadOnlyDictionary<string, double>? Tops(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxCalibrationBytes) return null;
            var at = file.LastWriteTimeUtc;
            if (_calibration is { } kept && kept.Path == path && kept.At == at) return kept.Tops;
            var tops = Calibration(File.ReadAllText(path));
            _calibration = (path, at, tops);
            return tops;
        }
        // half written by Armoury Crate just now: the ones from before, and the next second tries again
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            return _calibration is { } old && old.Path == path ? old.Tops : null;
        }
    }

    internal static string CalibrationPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ASUS", "Dip", "FanXpert", "FanCalibrationData.xml");

    internal static FansSnapshot Read(IReadOnlyList<GpuInfo> gpus)
    {
        var (status, board) = ReadBoard();
        return new FansSnapshot(status, [.. board, .. OfGpus(gpus)]);
    }

#if WINDOWS
    private const string GadgetKey = @"Software\HWiNFO64\VSB";

    private static (string Status, List<FanReading> List) ReadBoard()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(GadgetKey);
            if (key is not null && Written(key) is { } at && DateTime.UtcNow - at < Stale)
            {
                var list = Parse(key.GetValueNames(), n => key.GetValue(n) as string, Tops(CalibrationPath));
                return (list.Count > 0 ? "ok" : "empty", list);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return (Running() ? "silent" : "closed", []);
    }

    /// <summary>When a value of the key was last written; HWiNFO writes them all on every round, changed or not.</summary>
    private static DateTime? Written(RegistryKey key) =>
        RegQueryInfoKey(key.Handle, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, out var time) == 0 && time > 0 ? DateTime.FromFileTimeUtc(time) : null;

    private static bool Running()
    {
        var found = false;
        foreach (var name in (string[])["HWiNFO64", "HWiNFO32", "HWiNFO_ARM64"])
            foreach (var p in Process.GetProcessesByName(name)) { found = true; p.Dispose(); }
        return found;
    }

    [DllImport("advapi32.dll", EntryPoint = "RegQueryInfoKeyW")]
    private static extern int RegQueryInfoKey(SafeRegistryHandle key, nint cls, nint clsLength, nint reserved, nint subKeys, nint maxSubKey,
        nint maxClass, nint values, nint maxName, nint maxValue, nint security, out long lastWrite);
#else
    private static (string Status, List<FanReading> List) ReadBoard() => ("closed", []);
#endif

    [GeneratedRegex(@"[\s_\-#.]+")]
    private static partial Regex Separators();
    [GeneratedRegex(@"^(?:chassis|chasis|cha|case|system|sys)(?:fan)?(\d{1,2})$")]
    private static partial Regex Chassis();
}
