using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>Fork patch: the BroadLink air conditioner, the Smart Life room sensor and the Philips Hue lights.</summary>
public sealed class RemotesTests
{
    private static readonly byte[] FirstKey = Convert.FromHexString("097628343fe99e23765c1513accf8b02");

    [Fact]
    public async Task AnInfraredOrderReachesTheRemoteAsItWasLearned()
    {
        using var rm = new FakeRemote();
        var remote = new Broadlink(rm.Port);
        var learned = await remote.LearnAsync("127.0.0.1", null, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.Equal(FakeRemote.Signal, learned);
        await remote.SendAsync("127.0.0.1", null, learned, CancellationToken.None);
        Assert.Equal([FakeRemote.Signal], rm.Sent);
        Assert.Equal(1, rm.Logins); // one session for all of it
    }

    [Fact]
    public async Task ALockedRemoteIsLeftAlone()
    {
        using var rm = new FakeRemote { Locked = true };
        var ex = await Assert.ThrowsAsync<BroadlinkException>(() => new Broadlink(rm.Port).SendAsync("127.0.0.1", null, [1, 2, 3, 4, 5], CancellationToken.None));
        Assert.Equal("locked", ex.Code);
        Assert.Equal(0, rm.Logins);
    }

    [Fact]
    public async Task ARestartedRemoteIsLoggedInToAgain()
    {
        using var rm = new FakeRemote();
        var remote = new Broadlink(rm.Port);
        await remote.SendAsync("127.0.0.1", null, FakeRemote.Signal, CancellationToken.None);
        rm.Forget();
        await remote.SendAsync("127.0.0.1", null, FakeRemote.Signal, CancellationToken.None);
        Assert.Equal((2, 2), (rm.Logins, rm.Sent.Count));
    }

    [Fact]
    public async Task TheLastOrderIsRememberedOverARestart()
    {
        using var rm = new FakeRemote();
        var dir = Directory.CreateTempSubdirectory("phonebox-aircon-").FullName;
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"));
            var data = Convert.ToBase64String(FakeRemote.Signal);
            Assert.Null(store.Save(JsonSerializer.Serialize(new { aircon = new { host = "127.0.0.1", codes = new object[] {
                new { mode = "cool", temp = 24, data }, new { mode = "off", temp = 24, data }, new { mode = "jet", data }, new { mode = "heat", temp = 22, data = "not base64" } } } })));
            AirconService Service() => new(store, NullLogger<AirconService>.Instance, new Broadlink(rm.Port));
            Assert.Equal(["cool-24", "off"], store.Get().Aircon.Codes.Select(c => c.Id));
            Assert.Null(await Service().SendAsync("cool-24", CancellationToken.None));
            Assert.Equal("unknown", (await Service().SendAsync("heat-22", CancellationToken.None))?.Code);
            var state = JsonSerializer.SerializeToElement(await Service().StateAsync(CancellationToken.None));
            Assert.Equal("cool", state.GetProperty("last").GetProperty("Mode").GetString());
            Assert.False(state.GetProperty("reported").GetBoolean());
            Assert.DoesNotContain(data, state.GetRawText());
        }
        finally { Directory.Delete(dir, true); }
    }

    // what the remote of a TCL TACA-3300FCSA sends, from byte 3 on
    [Theory]
    [InlineData("cool", 17, "auto", false, false, false, "0200402000030000000088", "010024030e0000000080ca")]
    [InlineData("cool", 18, "auto", false, false, false, "0200402000030000000088", "010024030d0000000080c9")]
    [InlineData("dry", null, "low", false, false, false, "02004040000300000000a8", "01002402080200000080c5")]
    [InlineData("fan", null, "auto", false, false, false, "0200402000030000000088", "01002407080000000080c8")]
    [InlineData("auto", null, "auto", false, false, false, "0200402000030000000088", "01002408030000000080c4")]
    [InlineData("heat", 22, "high", false, true, true, "020040c0980300000000c0", "01002401093d0000008808")]
    [InlineData("cool", 17, "low", false, false, false, "02004040000300000000a8", "010024030e0200000080cc")]
    [InlineData("cool", 17, "med", false, false, false, "02004080000300000000e8", "010024030e0300000080cd")]
    [InlineData("cool", 17, "high", false, false, false, "020040c000030000000028", "010024030e0500000080cf")]
    [InlineData("cool", 17, "turbo", false, false, false, "020040c000030000000028", "010024430e05000000800f")]
    [InlineData("cool", 17, "mute", false, false, false, "02006040000300000000c8", "010024030e0200000080cc")]
    [InlineData("cool", 17, "mute", true, false, false, "02006040000300000000c8", "0100a4030e02000000804c")]
    [InlineData("cool", 17, "mute", false, false, true, "0200604090030000000058", "010024030e0200000088d4")]
    public void TclOrdersAreTheRemotesOwn(string mode, int? temp, string fan, bool eco, bool v, bool h, string details, string state)
    {
        var m = Tcl112.Messages(Tcl112.Tidy(new(mode, temp, 0, fan, eco, v, h))!);
        Assert.Equal(["23CB26" + details.Replace(" ", "").ToUpperInvariant(), "23CB26" + state.Replace(" ", "").ToUpperInvariant()], m.Select(Convert.ToHexString));
    }

    [Fact]
    public void ATclSignalIsWellFormed()
    {
        Assert.Equal(0x20, Tcl112.Messages(new("off", null, 0))[1][5]); // off
        var ir = Tcl112.Broadlink(new("cool", 24, 0, "auto"));
        Assert.Equal(0x26, ir[0]);
        Assert.Equal(ir.Length - 4, ir[2] | ir[3] << 8);
        int pulses = 0;
        for (var i = 4; i < ir.Length; pulses++) i += ir[i] == 0 ? 3 : 1;
        Assert.Equal(456, pulses); // as the real remote's
        Assert.Null(Tcl112.Tidy(new("cool", 40, 0)));
        Assert.Null(Tcl112.Tidy(new("jet", 24, 0)));
        Assert.Equal(new AirconState("dry", null, 0, "low"), Tcl112.Tidy(new("dry", 24, 0, "turbo", true)));
    }

    [Fact]
    public async Task AWholeStateIsSentAndRemembered()
    {
        using var rm = new FakeRemote();
        var dir = Directory.CreateTempSubdirectory("phonebox-aircon-").FullName;
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"));
            Assert.Null(store.Save("""{"aircon":{"host":"127.0.0.1","protocol":"tcl112"}}"""));
            AirconService Service() => new(store, NullLogger<AirconService>.Instance, new Broadlink(rm.Port));
            var order = new AirconState("cool", 23, 0, "med", true, true);
            Assert.Null(await Service().SendStateAsync(order, CancellationToken.None));
            Assert.Equal(Tcl112.Broadlink(order), rm.Sent.Single().Take(Tcl112.Broadlink(order).Length));
            Assert.Equal("unknown", (await Service().SendStateAsync(order with { Temp = 99 }, CancellationToken.None))?.Code);
            var state = JsonSerializer.SerializeToElement(await Service().StateAsync(CancellationToken.None));
            Assert.True(state.GetProperty("configured").GetBoolean());
            Assert.Equal("med", state.GetProperty("last").GetProperty("Fan").GetString());
            Assert.True(state.GetProperty("last").GetProperty("SwingV").GetBoolean());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a project without the shadow service
    public async Task ASleepingSensorGivesItsLastValues(bool shadow)
    {
        using var f = new FakeTuyaSensor { Shadow = shadow };
        var cloud = new TuyaCloud(f.Endpoint);
        var settings = new TuyaConfig { AccessId = "id", AccessSecret = "secret" };
        Assert.Equal([new TuyaSensor("domo", "Living", false)], await cloud.SensorsAsync(settings));
        Assert.Equal(new RoomReading(23.4, 51, null, true, shadow ? 1765000000000 : null), await cloud.ReadSensorAsync("domo", settings));
    }

    [Fact]
    public void HueRoomsShowTheirLights()
    {
        var lights = HueService.Lights(JsonDocument.Parse("""
            {"1":{"name":"Desk","state":{"on":true,"bri":127,"ct":370,"colormode":"ct","reachable":true}},
             "2":{"name":"Lamp","state":{"on":false,"bri":254,"xy":[0.7,0.29],"hue":0,"sat":254,"ct":370,"colormode":"xy","reachable":true}},
             "3":{"name":"Cut off","state":{"on":true,"bri":254,"reachable":false}},
             "4":{"name":"Plug","state":{"on":true}}}
            """).RootElement);
        Assert.Equal(["Cut off", "Desk", "Lamp", "Plug"], lights.Select(l => l.Name));
        Assert.Equal([false, true, false, true], lights.Select(l => l.On)); // a bulb without power is not on
        Assert.Equal((50, true, false), (lights[1].Bri, lights[1].Ct, lights[1].Color));
        Assert.StartsWith("#ff", lights[2].Rgb);
        Assert.False(lights[3].Dims);
        var room = Assert.Single(HueService.Rooms(JsonDocument.Parse("""
            {"1":{"name":"Office","type":"Room","lights":["1","2"]},"2":{"name":"TV","type":"Entertainment","lights":["1"]},"3":{"name":"Empty","type":"Room","lights":[]}}
            """).RootElement, lights));
        Assert.Equal(("1", "Office", true, 50, true), (room.Id, room.Name, room.On, room.Bri, room.Color));
        Assert.Equal(["1", "2"], room.Lights.Order());
    }

    [Fact]
    public void HueScenesGoWithTheirRoom()
    {
        var groups = HueService.Groups(JsonDocument.Parse("""{"errors":[],"data":[{"id":"r-1","id_v1":"/groups/81"},{"id":"r-2"}]}""").RootElement,
            JsonDocument.Parse("""{"errors":[{"description":"none"}]}""").RootElement);
        var scenes = HueService.Scenes(JsonDocument.Parse("""
            {"data":[
             {"id":"a","id_v1":"/scenes/abc","metadata":{"name":"Relax"},"group":{"rid":"r-1"},"status":{"active":"static"},"actions":[
               {"action":{"on":{"on":true},"color_temperature":{"mirek":447}}},{"action":{"on":{"on":true},"color_temperature":{"mirek":447}}},
               {"action":{"on":{"on":true},"color":{"xy":{"x":0.1593,"y":0.1341}}}},{"action":{"on":{"on":false},"color":{"xy":{"x":0.7,"y":0.29}}}}]},
             {"id":"b","id_v1":"/scenes/def","metadata":{"name":"Bright"},"group":{"rid":"r-1"},"status":{"active":"inactive"}},
             {"id":"c","id_v1":"/scenes/ghi","metadata":{"name":"HueEssentialsEffect"},"group":{"rid":"r-1"}},
             {"id":"d","id_v1":"/scenes/jkl","metadata":{"name":"Elsewhere"},"group":{"rid":"r-9"}},
             {"id":"e","metadata":{"name":"No number"},"group":{"rid":"r-1"}}]}
            """).RootElement, groups);
        var room = Assert.Single(scenes);
        Assert.Equal("81", room.Key);
        Assert.Equal([("def", "Bright", false), ("abc", "Relax", true)], room.Value.Select(s => (s.Id, s.Name, s.Active)));
        Assert.Equal(2, room.Value[1].Colors.Count);
    }

    [Theory]
    [InlineData("light", "abc")]
    [InlineData("room", "../lights")]
    public async Task OnlyARoomTakesAScene(string kind, string scene)
    {
        var dir = Directory.CreateTempSubdirectory("phonebox-hue-").FullName;
        try
        {
            var store = new ConfigStore(Path.Combine(dir, "config.json"));
            Assert.Null(store.Save("""{"hue":{"host":"127.0.0.1","key":"k","cert":"c"}}"""));
            Assert.Equal("unknown", (await new HueService(store).SetAsync(kind, "1", null, null, null, CancellationToken.None, scene))?.Code);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("""{ "hue": { "host": "evil.example", "key": "k" } }""", null, "k")]
    [InlineData("""{ "hue": { "host": " 192.168.1.5 ", "key": "a/../b" } }""", "192.168.1.5", null)]
    public void OnlyAPlainHueAddressAndKeyAreKept(string json, string? host, string? key)
    {
        var hue = HueConfig.Normalize(JsonSerializer.Deserialize<AgentConfig>(json, ConfigStore.ReadOpts)!.Hue);
        Assert.Equal((host, key), (hue.Host, hue.Key));
    }

    [Fact]
    public void TheHueKeyIsHiddenAndStaysWithItsBridge()
    {
        var stored = new AgentConfig { Hue = new() { Host = "192.168.1.5", Key = "k", Cert = "c" } };
        var same = new AgentConfig { Hue = new() { Host = "192.168.1.5", Cert = "c" } };
        var other = new AgentConfig { Hue = new() { Host = "192.168.1.6", Cert = "c" } };
        SettingsSecrets.Keep(same, stored, "{}");
        SettingsSecrets.Keep(other, stored, "{}");
        Assert.Equal(("k", (string?)null), (same.Hue.Key, other.Hue.Key));
    }

    /// <summary>An RM4 remote: says hello, logs in, learns one signal and takes orders.</summary>
    private sealed class FakeRemote : IDisposable
    {
        public static readonly byte[] Signal = [0x26, 0, 8, 0, 1, 2, 3, 4, 5, 6, 7];
        private static readonly byte[] SessionKey = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        private readonly UdpClient _udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private int _waits, _id;
        public bool Locked { get; init; }
        public int Logins;
        public List<byte[]> Sent { get; } = [];
        public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
        public FakeRemote() => _ = Serve();
        public void Forget() => _id = 0;

        private async Task Serve()
        {
            try { while (true) { var r = await _udp.ReceiveAsync(); await _udp.SendAsync(Answer(r.Buffer), r.RemoteEndPoint); } }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException) { }
        }

        private byte[] Answer(byte[] p)
        {
            if (p.Length == 0x30)
            {
                var hello = new byte[0x80];
                BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(0x34), 0x6539);
                byte[] mac = [6, 5, 4, 3, 2, 1];
                mac.CopyTo(hello, 0x3a);
                "RM4"u8.CopyTo(hello.AsSpan(0x40));
                hello[0x7f] = (byte)(Locked ? 1 : 0);
                return hello;
            }
            short error = 0;
            byte[] body = [];
            var key = SessionKey;
            if (p[0x26] == 0x65)
            {
                Logins++;
                _id = Logins;
                key = FirstKey;
                body = [(byte)_id, 0, 0, 0, .. SessionKey];
            }
            else if (_id == 0 || p[0x30] != _id) error = -7;
            else
            {
                var inner = Broadlink.Open(p, SessionKey);
                var data = Broadlink.Answer(0x6539, inner);
                switch (inner[2])
                {
                    case 2: Sent.Add(data); break;
                    case 4 when _waits++ == 0: error = -5; break;
                    case 4: body = Broadlink.Command(0x6539, 4, Signal); break;
                }
            }
            var r = Broadlink.Seal(0x6539, 0x3e9, 1, [6, 5, 4, 3, 2, 1], 0, key, body);
            BinaryPrimitives.WriteInt16LittleEndian(r.AsSpan(0x22), error);
            r[0x20] = r[0x21] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(0x20), Broadlink.Checksum(r));
            return r;
        }

        public void Dispose() => _udp.Dispose();
    }

    private sealed class FakeTuyaSensor : IDisposable
    {
        private readonly HttpListener _server = TestPorts.Listen();
        public bool Shadow { get; init; }
        public string Endpoint => _server.Prefixes.Single().TrimEnd('/');
        public FakeTuyaSensor() => _ = Serve();

        private async Task Serve()
        {
            try
            {
                while (true)
                {
                    var c = await _server.GetContextAsync();
                    var path = c.Request.Url!.AbsolutePath;
                    const string no = """{"success":false,"code":28841105,"msg":"no"}""";
                    var answer = path switch
                    {
                        "/v1.0/token" => """{"success":true,"result":{"access_token":"t","expire_time":7200}}""",
                        "/v1.0/iot-01/associated-users/devices" => """{"success":true,"result":{"devices":[{"id":"domo","name":"Living","category":"wsdcg","online":false},{"id":"plug","category":"cz","status":[{"code":"switch_1","value":true}]}]}}""",
                        "/v2.0/cloud/thing/domo/shadow/properties" when Shadow => """{"success":true,"result":{"properties":[{"code":"va_temperature","time":1765000000000,"value":234},{"code":"va_humidity","time":1764999999000,"value":51},{"code":"battery_state","time":1,"value":"low"}]}}""",
                        "/v1.0/iot-03/devices/domo/status" => """{"success":true,"result":[{"code":"va_temperature","value":234},{"code":"va_humidity","value":51},{"code":"battery_state","value":"low"}]}""",
                        "/v1.0/iot-03/devices/domo/specification" => """{"success":true,"result":{"status":[{"code":"va_temperature","values":"{\"scale\":1}"},{"code":"va_humidity","values":"{\"scale\":0}"}]}}""",
                        _ => no,
                    };
                    await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(answer));
                    c.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
        }

        public void Dispose() => _server.Close();
    }
}
