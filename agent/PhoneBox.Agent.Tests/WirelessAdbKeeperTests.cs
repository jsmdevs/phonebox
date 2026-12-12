using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Fork patch: the Wi-Fi ADB reconnect loop's parsing and planning. The mDNS lines are the ones a Windows PC with
/// platform-tools 37.0.1 printed for two phones with Wireless debugging on (one paired and connected, one not).
/// </summary>
public sealed class WirelessAdbKeeperTests
{
    private const string Mdns = "List of discovered mdns services\n"
        + "adb-RF8RA13WFBD-b4qkZ6\t_adb-tls-connect._tcp\t192.168.68.53:44565\n"
        + "adb-1C151HFDD516WK-bxguQa\t_adb-tls-connect._tcp\t192.168.68.66:34307\n"
        + "adb-RF8RA13WFBD-b4qkZ6\t_adb-tls-pairing._tcp\t192.168.68.53:37017\n";

    [Fact]
    public void Services_keep_the_connect_ones_with_their_phone_serial()
    {
        var list = WirelessAdbKeeper.ParseServices(Mdns);
        Assert.Equal(2, list.Count);
        Assert.Equal("RF8RA13WFBD", list[0].PhoneSerial);
        Assert.Equal("192.168.68.53:44565", list[0].Endpoint);
        Assert.Equal("192.168.68.53", list[0].Host);
        Assert.Equal("1C151HFDD516WK", list[1].PhoneSerial);
    }

    [Fact]
    public void Services_read_spaces_and_a_trailing_dot_and_refuse_internet_addresses()
    {
        var list = WirelessAdbKeeper.ParseServices("adb-ABC-123456   _adb-tls-connect._tcp.   10.0.0.5:40000\n"
            + "adb-XYZ-123456 _adb-tls-connect._tcp 8.8.8.8:40000\n"
            + "adb-BAD-123456 _adb-tls-connect._tcp -s:1\n");
        var s = Assert.Single(list);
        Assert.Equal("ABC", s.PhoneSerial);
        Assert.Equal("10.0.0.5:40000", s.Endpoint);
    }

    [Theory]
    [InlineData("adb-RF8RA13WFBD-b4qkZ6", "RF8RA13WFBD")]
    [InlineData("adb-my-serial-b4qkZ6", "my-serial")]
    [InlineData("Pixel 7", null)]
    [InlineData("adb--b4qkZ6", null)]
    public void Phone_serial_is_the_middle_of_the_name(string instance, string? serial) =>
        Assert.Equal(serial, new WirelessAdbKeeper.Service(instance, "10.0.0.5:4000").PhoneSerial);

    [Fact]
    public void Devices_parse_states()
    {
        var d = WirelessAdbKeeper.ParseDevices("* daemon started successfully\nList of devices attached\n192.168.68.53:44565\tdevice\nR58M1\toffline\n\n");
        Assert.Equal([new("192.168.68.53:44565", "device"), new("R58M1", "offline")], d);
    }

    [Fact]
    public void Plan_connects_only_remembered_phones_that_are_missing()
    {
        var services = WirelessAdbKeeper.ParseServices(Mdns);
        var (connect, drop) = WirelessAdbKeeper.Plan(["RF8RA13WFBD"], services, []);
        Assert.Equal("192.168.68.53:44565", Assert.Single(connect).Endpoint);
        Assert.Empty(drop);
    }

    [Fact]
    public void Plan_leaves_a_connected_phone_alone_by_address_or_mdns_name()
    {
        var services = WirelessAdbKeeper.ParseServices(Mdns);
        Assert.Empty(WirelessAdbKeeper.Plan(["RF8RA13WFBD"], services, [new("192.168.68.53:44565", "device")]).Connect);
        Assert.Empty(WirelessAdbKeeper.Plan(["RF8RA13WFBD"], services, [new("adb-RF8RA13WFBD-b4qkZ6._adb-tls-connect._tcp", "device")]).Connect);
    }

    [Fact]
    public void Plan_drops_offline_transports_to_the_same_phone_after_a_port_change()
    {
        var services = WirelessAdbKeeper.ParseServices(Mdns);
        var (connect, drop) = WirelessAdbKeeper.Plan(["RF8RA13WFBD"], services,
            [new("192.168.68.53:40001", "offline"), new("192.168.68.66:34307", "offline"), new("R58M1", "offline")]);
        Assert.Single(connect);
        Assert.Equal(["192.168.68.53:40001"], drop);
    }

    [Fact]
    public void Plan_ignores_phones_nobody_connected_before()
    {
        Assert.Empty(WirelessAdbKeeper.Plan([], WirelessAdbKeeper.ParseServices(Mdns), []).Connect);
    }

    [Fact]
    public void Config_keeps_only_serial_numbers()
    {
        var c = WirelessAdbConfig.Normalize(new() { Phones = [" RF8RA13WFBD ", "RF8RA13WFBD", "-s", "a b", "", "1C151HFDD516WK"] });
        Assert.True(c.AutoReconnect);
        Assert.Equal(["RF8RA13WFBD", "1C151HFDD516WK"], c.Phones);
    }

    [Theory]
    [InlineData("192.168.68.53:40001", "192.168.68.53:44565")]
    [InlineData("192.168.68.53:44565", null)]
    [InlineData("192.168.68.66:34307", null)]
    [InlineData("RF8RA13WFBD", null)]
    [InlineData(null, null)]
    public void Phone_to_use_follows_the_phone_to_its_new_port(string? deviceSerial, string? expected) =>
        Assert.Equal(expected, WirelessAdbKeeper.NewPhoneToUse(deviceSerial, new("adb-RF8RA13WFBD-b4qkZ6", "192.168.68.53:44565")));
}
