using System.Net;
using System.Text;
using PhoneBox.Agent;
using Xunit;

public sealed class AmoledBlackoutAndDiscoveryTests
{
    private static AgentConfig Load(string json)
    {
        var path = Path.Combine(Path.GetTempPath(), $"phonebox-blackout-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, json);
        try { return new ConfigStore(path).Get(); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AmoledBlackoutConfigDefaultsAndClamping()
    {
        var defaults = Load("{}");
        Assert.False(defaults.Display.BlackoutWhenUnreachable);
        Assert.False(defaults.Display.BlackoutWhenLocked);
        Assert.Equal(10, defaults.Display.BlackoutDelaySec);
        Assert.True(defaults.Lan.Discoverable);
        Assert.Equal("ChamupathiD/phonebox", defaults.Updates.Repo);

        var clampedHigh = Load("""{ "display": { "blackoutWhenUnreachable": true, "blackoutDelaySec": 9999, "blackoutWhenLocked": true }, "lan": { "discoverable": false } }""");
        Assert.True(clampedHigh.Display.BlackoutWhenUnreachable);
        Assert.True(clampedHigh.Display.BlackoutWhenLocked);
        Assert.Equal(300, clampedHigh.Display.BlackoutDelaySec);
        Assert.False(clampedHigh.Lan.Discoverable);

        var clampedLow = Load("""{ "display": { "blackoutDelaySec": 0 } }""");
        Assert.Equal(3, clampedLow.Display.BlackoutDelaySec);

        // Malformed opt-in booleans read safely as false
        var malformed = Load("""{ "display": { "blackoutWhenUnreachable": "yes", "blackoutWhenLocked": 1 } }""");
        Assert.False(malformed.Display.BlackoutWhenUnreachable);
        Assert.False(malformed.Display.BlackoutWhenLocked);
    }

    [Theory]
    [InlineData("config.default.macos.json", true, true, 10, "amoled")]
    [InlineData("config.default.json", true, true, 10, "default")]
    [InlineData("config.default.linux.json", true, true, 10, "default")]
    public void ShippedDefaultConfigsEnableAmoledBlackoutAndDiscovery(string file, bool unreachable, bool locked, int delaySec, string theme)
    {
        var path = Path.Combine(AppContext.BaseDirectory, file);
        var cfg = new ConfigStore(path).Get();
        Assert.Equal(unreachable, cfg.Display.BlackoutWhenUnreachable);
        Assert.Equal(locked, cfg.Display.BlackoutWhenLocked);
        Assert.Equal(delaySec, cfg.Display.BlackoutDelaySec);
        Assert.Equal(theme, cfg.Display.Theme);
        Assert.True(cfg.Lan.Discoverable);
    }

    [Fact]
    public void HostSessionStateEvaluatesCrossPlatformLockCorrectly()
    {
        var off = new AgentConfig();
        var blackoutOnly = new AgentConfig { Display = new DisplayConfig { BlackoutWhenLocked = true } };
        var macFollow = new AgentConfig { Display = new DisplayConfig { FollowComputerLock = true } };

        // macOS: either FollowComputerLock or BlackoutWhenLocked exposes Mac lock state
        Assert.False(HostSessionState.Evaluate(true, false, false, off, macLocked: true, false, false, false));
        Assert.True(HostSessionState.Evaluate(true, false, false, blackoutOnly, macLocked: true, false, false, false));
        Assert.True(HostSessionState.Evaluate(true, false, false, macFollow, macLocked: true, false, false, false));
        Assert.False(HostSessionState.Evaluate(true, false, false, blackoutOnly, macLocked: false, false, false, false));

        // Windows: ADB follow (windowsHeldDark) OR BlackoutWhenLocked (windowsSessionLocked)
        Assert.False(HostSessionState.Evaluate(false, true, false, off, false, windowsHeldDark: false, windowsSessionLocked: true, false));
        Assert.True(HostSessionState.Evaluate(false, true, false, off, false, windowsHeldDark: true, windowsSessionLocked: false, false));
        Assert.True(HostSessionState.Evaluate(false, true, false, blackoutOnly, false, windowsHeldDark: false, windowsSessionLocked: true, false));

        // Linux: BlackoutWhenLocked exposes Linux lock state
        Assert.False(HostSessionState.Evaluate(false, false, true, off, false, false, false, linuxLocked: true));
        Assert.True(HostSessionState.Evaluate(false, false, true, blackoutOnly, false, false, false, linuxLocked: true));
    }

    [Fact]
    public void MdnsCodecBuildsValidAnnouncementAndGoodbyePackets()
    {
        var ips = new[] { IPAddress.Parse("192.168.1.42"), IPAddress.Parse("10.0.0.8") };
        var fp = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var packet = MdnsCodec.BuildAnnouncement("My Mac.Book", "My Mac.Book", 8766, fp, "macos", ips);

        // Header: QR=1, AA=1 (0x8400), QD=0, AN=3+2=5
        Assert.Equal(0x84, packet[2]);
        Assert.Equal(0x00, packet[3]);
        Assert.Equal(0, packet[5]);
        Assert.Equal(5, packet[7]);

        var ascii = Encoding.ASCII.GetString(packet);
        Assert.Contains("_phonebox", ascii);
        Assert.Contains("fp=0123456789abcdef", ascii);
        Assert.Contains("os=macos", ascii);
        Assert.Contains("v=1", ascii);

        // Goodbye uses identical structure with TTL = 0
        var bye = MdnsCodec.BuildGoodbye("My Mac.Book", "My Mac.Book", 8766, fp, "macos", ips);
        Assert.Equal(packet.Length, bye.Length);
        Assert.NotEqual(packet, bye);
    }

    [Fact]
    public void MdnsCodecMatchesServiceQueriesAndIgnoresResponsesAndOtherServices()
    {
        byte[] BuildQuery(string qname, ushort flags = 0x0000)
        {
            using var ms = new MemoryStream();
            ms.Write([0, 0, (byte)(flags >> 8), (byte)(flags & 0xFF), 0, 1, 0, 0, 0, 0, 0, 0]);
            foreach (var label in qname.Split('.'))
            {
                var bytes = Encoding.ASCII.GetBytes(label);
                ms.WriteByte((byte)bytes.Length);
                ms.Write(bytes);
            }
            ms.WriteByte(0);
            ms.Write([0, 12, 0, 1]); // PTR IN
            return ms.ToArray();
        }

        Assert.True(MdnsCodec.QueriesService(BuildQuery("_phonebox._tcp.local"), "StudioMac", "StudioMac"));
        Assert.True(MdnsCodec.QueriesService(BuildQuery("_services._dns-sd._udp.local"), "StudioMac", "StudioMac"));
        Assert.True(MdnsCodec.QueriesService(BuildQuery("StudioMac._phonebox._tcp.local"), "StudioMac", "StudioMac"));
        Assert.True(MdnsCodec.QueriesService(BuildQuery("studiomac.local"), "StudioMac", "StudioMac"));

        Assert.False(MdnsCodec.QueriesService(BuildQuery("_http._tcp.local"), "StudioMac", "StudioMac"));
        Assert.False(MdnsCodec.QueriesService(BuildQuery("_phonebox._tcp.local", flags: 0x8400), "StudioMac", "StudioMac"));
        Assert.False(MdnsCodec.QueriesService(new byte[5], "StudioMac", "StudioMac"));
    }
}
