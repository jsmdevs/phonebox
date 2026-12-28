using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Wireless debugging uses the same adb tunnel as a USB cable, and everything on it was called "USB". The names people read
/// now go by the serial the phone is connected under.
/// </summary>
[Collection("Approval request expiry")] // shares the static PhoneLastSeen with ApprovalExpiryTests
public sealed class WirelessDebuggingLabelTests
{
    private const string Cable = "R58M12345", Address = "192.168.1.20:41000", Mdns = "adb-R58M12345-AbCdEf._adb-tls-connect._tcp";
    private static readonly string Key = new('a', 64);

    [Theory]
    [InlineData(Cable, "USB")]
    [InlineData(Address, "Wi-Fi")]
    [InlineData(Mdns, "Wi-Fi")]
    public void The_tunnel_is_named_after_how_the_phone_is_connected(string serial, string via)
    {
        var usb = new UsbLink(45678, "pin");
        usb.SetKey(serial, Key);
        Assert.Equal(via, usb.ViaOf("Bearer " + Key));
    }

    [Fact]
    public void Plugging_the_cable_in_and_out_changes_the_name()
    {
        var usb = new UsbLink(45678, "pin");
        usb.SetKey(Address, Key);
        Assert.Equal("Wi-Fi", usb.ViaOf("Bearer " + Key));
        // the cable is used while plugged in; adb still lists the wireless connection
        usb.SetKey(Cable, Key);
        usb.Forget(Address);
        Assert.Equal("USB", usb.ViaOf("Bearer " + Key));
        usb.Forget(Cable);
        usb.SetKey(Address, Key);
        Assert.Equal("Wi-Fi", usb.ViaOf("Bearer " + Key));
    }

    [Fact]
    public void Each_phone_has_its_own_name()
    {
        var usb = new UsbLink(45678, "pin");
        var other = new string('b', 64);
        usb.SetKey(Cable, Key);
        usb.SetKey(Address, other);
        Assert.Equal("USB", usb.ViaOf("Bearer " + Key));
        Assert.Equal("Wi-Fi", usb.ViaOf("Bearer " + other));
    }

    [Fact]
    public void A_stream_on_the_wifi_port_knows_the_phones_tunnel_by_its_device_id()
    {
        var usb = new UsbLink(45678, "pin");
        usb.SetKey(Address, Key);
        Assert.Null(usb.ViaOfDevice("phone1")); // has not used the tunnel yet
        usb.RememberDevice("Bearer " + Key, "phone1");
        Assert.Equal("Wi-Fi", usb.ViaOfDevice("phone1"));
        Assert.Null(usb.ViaOfDevice("phone2"));
        usb.Forget(Address);
        Assert.Null(usb.ViaOfDevice("phone1")); // no tunnel now
        usb.SetKey(Cable, Key);
        usb.RememberDevice("Bearer " + Key, "phone1");
        Assert.Equal("USB", usb.ViaOfDevice("phone1"));
    }

    [Fact]
    public void The_badge_and_the_tray_say_wifi_for_wireless_debugging()
    {
        Assert.Equal("Wi-Fi", ApprovalStore.LinkVia(usb: false, wirelessDebugging: true));
        Assert.Equal("USB", ApprovalStore.LinkVia(usb: true, wirelessDebugging: true));
    }
}
