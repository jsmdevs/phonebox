using Xunit;

namespace PhoneBox.Agent.Tests;

/// <summary>Fork patch: the Fans widget's readings: HWiNFO's Gadget values, Armoury Crate's calibration and the GPUs.</summary>
public class FansTests
{
    private static readonly Dictionary<string, string> Gadget = new()
    {
        ["Sensor0"] = "ASUS PRIME B840M-A WIFI (Nuvoton NCT6701D)", ["Label0"] = "Chasis1", ["Value0"] = "686 RPM", ["ValueRaw0"] = "686",
        ["Label1"] = "CPU", ["Value1"] = "1,062 RPM", ["ValueRaw1"] = "1062",
        ["Label10"] = "CPU_OPT", ["Value10"] = "0 RPM", ["ValueRaw10"] = "0",
        ["Label2"] = "CPU", ["Value2"] = "39 °C", ["ValueRaw2"] = "39",
        ["Label4"] = "Chasis2", ["Value4"] = "RPM", ["ValueRaw4"] = "",
        ["LabelX"] = "no number",
    };

    private const string Xml = """
        <?xml version="1.0" encoding="UTF-8" standalone="no" ?>
        <root>
          <fan key="0"><name>CPU Fan</name><rpmtable><rpm_0>1058</rpm_0><rpm_10>1915</rpm_10></rpmtable><pwmrpmtable><rpm_10>9999</rpm_10></pwmrpmtable></fan>
          <fan key="1"><name>Chassis Fan 1</name><rpmtable><rpm_0>0</rpm_0><rpm_10>1756</rpm_10></rpmtable></fan>
          <fan key="4"><name>AIO Pump</name><rpmtable><rpm_0>0</rpm_0><rpm_10>0</rpm_10></rpmtable></fan>
        </root>
        """;

    private static List<FanReading> Parse(Dictionary<string, string> values, Dictionary<string, double>? tops = null) =>
        Fans.Parse(values.Keys, values.GetValueOrDefault, tops);

    [Fact]
    public void OnlyTheFansAmongTheGadgetValuesInTheirOrder() => Assert.Equal(
        [new("Chasis1", "Chasis1", 686, 1756), new("CPU", "CPU", 1062, 1915), new("CPU_OPT", "CPU_OPT", 0)],
        Parse(Gadget, Fans.Calibration(Xml)));

    [Fact]
    public void TwoFansOfTheSameNameStayApart() => Assert.Equal(["Fan", "Fan #2"], Parse(new()
    {
        ["Label0"] = "Fan", ["Value0"] = "500 RPM", ["ValueRaw0"] = "500", ["Label1"] = "Fan", ["Value1"] = "600 RPM", ["ValueRaw1"] = "600",
    }).Select(f => f.Id));

    [Fact]
    public void AHeaderNeverCalibratedHasNoTopSpeed()
    {
        var tops = Fans.Calibration(Xml);
        Assert.Equal(1915, tops["cpu"]);
        Assert.Equal(1756, tops["chassis1"]);
        Assert.Equal(2, tops.Count);
    }

    [Theory]
    [InlineData("Chasis1", "chassis1")]
    [InlineData("Chassis Fan 1", "chassis1")]
    [InlineData("CHA_FAN2", "chassis2")]
    [InlineData("CPU", "cpu")]
    [InlineData("CPU Fan", "cpu")]
    [InlineData("CPU_OPT", "pump")]
    [InlineData("AIO Pump", "pump")]
    [InlineData("GPU Fan", null)]
    [InlineData("Chassis", null)]
    public void NamesOfBothProgramsMeetAtTheHeader(string name, string? header) => Assert.Equal(header, Fans.Header(name));

    [Theory]
    [InlineData("1062", 1062d)]
    [InlineData("1062,5", 1062d)]
    [InlineData("0", 0d)]
    [InlineData("-1", null)]
    [InlineData("NaN", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Speeds(string? raw, double? rpm) => Assert.Equal(rpm, Fans.Rpm(raw));

    [Fact]
    public void ANewCalibrationIsReadByItselfAndAHalfWrittenOneKeepsTheOld()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".xml");
        try
        {
            Assert.Null(Fans.Tops(path));
            File.WriteAllText(path, Xml);
            File.SetLastWriteTimeUtc(path, new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            Assert.Equal(1915, Fans.Tops(path)!["cpu"]);
            File.WriteAllText(path, "<root><fan>");
            File.SetLastWriteTimeUtc(path, new DateTime(2027, 1, 1, 0, 0, 1, DateTimeKind.Utc));
            Assert.Equal(1915, Fans.Tops(path)!["cpu"]);
            File.WriteAllText(path, Xml.Replace("1915", "1965"));
            File.SetLastWriteTimeUtc(path, new DateTime(2027, 1, 1, 0, 0, 2, DateTimeKind.Utc));
            Assert.Equal(1965, Fans.Tops(path)!["cpu"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AGraphicsCardWithoutAFanIsLeftOut()
    {
        GpuInfo Gpu(string name, double? fan, double? rpm) => new(name, null, null, null, null, null, null, fan, null, FanRpm: rpm);
        Assert.Equal([new("gpu:1", "RTX 3050", 1429, Pct: 30)], Fans.OfGpus([Gpu("Radeon 740M", null, null), Gpu("RTX 3050", 30, 1429.4)]));
    }

    [Fact]
    public void OnlyAFansWidgetOnAnEnabledPageAsksForThem()
    {
        AgentConfig With(string type) => System.Text.Json.JsonSerializer.Deserialize<AgentConfig>(
            $$"""{"pages":[{"id":"p","title":"P","widgets":[{"id":"a","type":"{{type}}","x":0,"y":0,"w":4,"h":3}]}]}""", ConfigStore.ReadOpts)!;
        Assert.True(Fans.Shown(With("fans")));
        Assert.True(NvidiaDemand.WidgetShown(With("fans")));
        Assert.False(Fans.Shown(With("clock")));
    }
}
