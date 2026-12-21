using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace PhoneBox.Agent;

/// <summary>
/// Minimal RFC 6762 / 6763 mDNS packet builder and query parser for advertising PhoneBox's paired Wi-Fi listener on the
/// local network (<c>_phonebox._tcp.local</c>). Keeps wire logic pure and testable with zero external dependencies.
/// Advertises only non-secret identity (hostname, port, OS, and 16-hex-char SHA-256 certificate fingerprint prefix);
/// paired phones still verify the full pinned TLS certificate before sending any bearer token.
/// </summary>
internal static class MdnsCodec
{
    public const string ServiceType = "_phonebox._tcp";
    public const string ServiceFqdn = "_phonebox._tcp.local";
    public const string ServiceEnumFqdn = "_services._dns-sd._udp.local";
    public const int DefaultTtlSeconds = 120;

    private const ushort TypeA = 1;
    private const ushort TypePtr = 12;
    private const ushort TypeTxt = 16;
    private const ushort TypeSrv = 33;
    private const ushort ClassIn = 1;
    private const ushort ClassInFlush = 0x8001;

    /// <summary>Short public certificate fingerprint prefix placed in the TXT record so paired phones match quickly.</summary>
    public static string ShortFingerprint(string fingerprint)
    {
        var clean = (fingerprint ?? "").Trim().ToLowerInvariant();
        return clean.Length <= 16 ? clean : clean[..16];
    }

    /// <summary>Sanitizes a machine name into a safe single DNS label (1..48 ASCII chars, no dots or control chars).</summary>
    public static string SafeInstanceName(string? machineName)
    {
        var sb = new StringBuilder();
        foreach (var ch in (machineName ?? "").Trim())
        {
            if (ch is '.' or '\r' or '\n' || char.IsControl(ch)) continue;
            if (ch >= 0x20 && ch <= 0x7E) sb.Append(ch);
            if (sb.Length == 48) break;
        }
        var s = sb.ToString().Trim();
        return s.Length > 0 ? s : "PhoneBox";
    }

    /// <summary>Sanitizes a machine name into a safe RFC 1123 single host label for <c>&lt;host&gt;.local</c>.</summary>
    public static string SafeHostLabel(string? machineName)
    {
        var sb = new StringBuilder();
        foreach (var ch in (machineName ?? "").Trim().ToLowerInvariant())
        {
            if (ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') sb.Append(ch);
            else if (ch is ' ' or '_') sb.Append('-');
            if (sb.Length == 48) break;
        }
        var s = sb.ToString().Trim('-');
        return s.Length > 0 ? s : "phonebox-host";
    }

    /// <summary>Builds the TXT key=value entries advertised by both native Bonjour (<c>dns-sd</c>) and the mDNS responder.</summary>
    public static string[] TxtEntries(string fingerprint, string os, string instanceName) =>
    [
        "v=1",
        "fp=" + ShortFingerprint(fingerprint),
        "os=" + (string.IsNullOrWhiteSpace(os) ? "unknown" : os.Trim().ToLowerInvariant()),
        "name=" + SafeInstanceName(instanceName),
    ];

    /// <summary>Encodes an authoritative mDNS response announcing the service across <paramref name="ipv4Addresses"/>.</summary>
    public static byte[] BuildAnnouncement(
        string instanceName,
        string hostLabel,
        int port,
        string fingerprint,
        string os,
        IReadOnlyList<IPAddress> ipv4Addresses,
        uint ttlSeconds = DefaultTtlSeconds)
    {
        var instance = SafeInstanceName(instanceName);
        var host = SafeHostLabel(hostLabel);
        var instanceFqdn = $"{instance}.{ServiceFqdn}";
        var hostFqdn = $"{host}.local";
        var v4 = ipv4Addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Distinct().ToList();
        var txtEntries = TxtEntries(fingerprint, os, instance);

        using var ms = new MemoryStream(512);
        // Header: ID=0, Flags=0x8400 (QR=1, AA=1), QD=0, AN=3+v4.Count, NS=0, AR=0
        WriteU16(ms, 0);
        WriteU16(ms, 0x8400);
        WriteU16(ms, 0);
        WriteU16(ms, (ushort)(3 + v4.Count));
        WriteU16(ms, 0);
        WriteU16(ms, 0);

        // PTR _phonebox._tcp.local -> <instance>._phonebox._tcp.local (shared record: no cache-flush bit)
        WriteRecord(ms, ServiceFqdn, TypePtr, ClassIn, ttlSeconds, w => WriteName(w, instanceFqdn));

        // SRV <instance>._phonebox._tcp.local -> 0 0 <port> <host>.local
        WriteRecord(ms, instanceFqdn, TypeSrv, ClassInFlush, ttlSeconds, w =>
        {
            WriteU16(w, 0);
            WriteU16(w, 0);
            WriteU16(w, (ushort)Math.Clamp(port, 1, 65535));
            WriteName(w, hostFqdn);
        });

        // TXT <instance>._phonebox._tcp.local
        WriteRecord(ms, instanceFqdn, TypeTxt, ClassInFlush, ttlSeconds, w =>
        {
            foreach (var entry in txtEntries)
            {
                var bytes = Encoding.UTF8.GetBytes(entry);
                if (bytes.Length == 0 || bytes.Length > 255) continue;
                w.WriteByte((byte)bytes.Length);
                w.Write(bytes);
            }
        });

        // A <host>.local -> IPv4
        foreach (var ip in v4)
        {
            var raw = ip.GetAddressBytes();
            WriteRecord(ms, hostFqdn, TypeA, ClassInFlush, ttlSeconds, w => w.Write(raw));
        }

        return ms.ToArray();
    }

    /// <summary>Encodes an mDNS goodbye packet (TTL = 0) so peers drop cached records immediately on stop.</summary>
    public static byte[] BuildGoodbye(
        string instanceName,
        string hostLabel,
        int port,
        string fingerprint,
        string os,
        IReadOnlyList<IPAddress> ipv4Addresses) =>
        BuildAnnouncement(instanceName, hostLabel, port, fingerprint, os, ipv4Addresses, ttlSeconds: 0);

    /// <summary>
    /// True when <paramref name="packet"/> is a valid mDNS query asking for PhoneBox's service type, DNS-SD service
    /// enumeration, this host's service instance, or this host's <c>.local</c> address.
    /// </summary>
    public static bool QueriesService(ReadOnlySpan<byte> packet, string instanceName, string hostLabel)
    {
        if (packet.Length < 12) return false;
        var flags = BinaryPrimitives.ReadUInt16BigEndian(packet[2..4]);
        if ((flags & 0x8000) != 0) return false; // response, not query
        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet[4..6]);
        if (qdCount == 0 || qdCount > 64) return false;

        var instanceFqdn = $"{SafeInstanceName(instanceName)}.{ServiceFqdn}";
        var hostFqdn = $"{SafeHostLabel(hostLabel)}.local";
        var offset = 12;
        for (var i = 0; i < qdCount; i++)
        {
            if (!TryReadName(packet, ref offset, out var name)) return false;
            if (offset + 4 > packet.Length) return false;
            offset += 4; // QTYPE + QCLASS
            if (name.Equals(ServiceFqdn, StringComparison.OrdinalIgnoreCase)
                || name.Equals(ServiceEnumFqdn, StringComparison.OrdinalIgnoreCase)
                || name.Equals(instanceFqdn, StringComparison.OrdinalIgnoreCase)
                || name.Equals(hostFqdn, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal static bool TryReadName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        var labels = new List<string>();
        var pos = offset;
        var jumped = false;
        var steps = 0;
        while (pos < packet.Length && steps++ < 128)
        {
            var len = packet[pos];
            if (len == 0)
            {
                if (!jumped) offset = pos + 1;
                name = string.Join('.', labels);
                return true;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= packet.Length) { name = ""; return false; }
                var ptr = ((len & 0x3F) << 8) | packet[pos + 1];
                if (ptr >= packet.Length) { name = ""; return false; }
                if (!jumped) { offset = pos + 2; jumped = true; }
                pos = ptr;
                continue;
            }
            if ((len & 0xC0) != 0 || pos + 1 + len > packet.Length) { name = ""; return false; }
            labels.Add(Encoding.UTF8.GetString(packet.Slice(pos + 1, len)));
            pos += 1 + len;
        }
        name = "";
        return false;
    }

    private static void WriteRecord(MemoryStream ms, string name, ushort type, ushort @class, uint ttl, Action<MemoryStream> writeRdata)
    {
        WriteName(ms, name);
        WriteU16(ms, type);
        WriteU16(ms, @class);
        WriteU32(ms, ttl);
        using var rdata = new MemoryStream(64);
        writeRdata(rdata);
        var buf = rdata.ToArray();
        WriteU16(ms, (ushort)buf.Length);
        ms.Write(buf);
    }

    private static void WriteName(MemoryStream ms, string fqdn)
    {
        foreach (var label in fqdn.Trim('.').Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length == 0 || bytes.Length > 63) continue;
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);
    }

    private static void WriteU16(MemoryStream ms, ushort value)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, value);
        ms.Write(b);
    }

    private static void WriteU32(MemoryStream ms, uint value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        ms.Write(b);
    }
}

/// <summary>
/// Advertises PhoneBox's paired Wi-Fi HTTPS port over mDNS / Bonjour (<c>_phonebox._tcp.local</c>) so paired Android
/// panels automatically discover the computer's new LAN IP after DHCP changes or Mac sleep/wake without subnet scanning.
/// On macOS, registers directly with Apple's system <c>mDNSResponder</c> via <c>/usr/bin/dns-sd</c> (with pure-C# mDNS
/// fallback); on Windows and Linux, runs the built-in RFC 6762 UDP multicast responder on <c>224.0.0.251:5353</c>.
/// </summary>
public sealed class LanDiscoveryService(
    ConfigStore cfg,
    int? activeLanPort,
    string? fingerprint,
    ILogger<LanDiscoveryService> log) : BackgroundService
{
    private static readonly IPAddress MulticastGroup = IPAddress.Parse("224.0.0.251");
    private const int MdnsPort = 5353;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (activeLanPort is not { } port || string.IsNullOrWhiteSpace(fingerprint)) return;

        while (!ct.IsCancellationRequested)
        {
            if (!cfg.Get().Lan.Discoverable)
            {
                await DelayQuietly(TimeSpan.FromSeconds(2), ct);
                continue;
            }

            try
            {
                if (OperatingSystem.IsMacOS() && File.Exists("/usr/bin/dns-sd"))
                    await RunMacBonjourAsync(port, fingerprint, ct);
                else
                    await RunManagedMdnsAsync(port, fingerprint, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning("mDNS auto-discovery paused: {Message}", ex.Message);
                await DelayQuietly(TimeSpan.FromSeconds(15), ct);
            }
        }
    }

    private async Task RunMacBonjourAsync(int port, string fp, CancellationToken ct)
    {
        var instance = MdnsCodec.SafeInstanceName(Environment.MachineName);
        var psi = new ProcessStartInfo("/usr/bin/dns-sd")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-R");
        psi.ArgumentList.Add(instance);
        psi.ArgumentList.Add(MdnsCodec.ServiceType);
        psi.ArgumentList.Add("local");
        psi.ArgumentList.Add(port.ToString());
        foreach (var entry in MdnsCodec.TxtEntries(fp, AppPaths.Os, instance))
            psi.ArgumentList.Add(entry);

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            await RunManagedMdnsAsync(port, fp, ct);
            return;
        }
        log.LogInformation("mDNS/Bonjour advertising {Instance} ({Service}) on port {Port}", instance, MdnsCodec.ServiceType, port);
        try
        {
            while (!ct.IsCancellationRequested && !proc.HasExited && cfg.Get().Lan.Discoverable)
                await DelayQuietly(TimeSpan.FromSeconds(1), ct);
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            log.LogInformation("mDNS/Bonjour advertisement stopped");
        }
    }

    private async Task RunManagedMdnsAsync(int port, string fp, CancellationToken ct)
    {
        var instance = MdnsCodec.SafeInstanceName(Environment.MachineName);
        var host = MdnsCodec.SafeHostLabel(Environment.MachineName);
        using var udp = new UdpClient();
        udp.ExclusiveAddressUse = false;
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
        udp.MulticastLoopback = false;

        var joined = JoinLanMulticast(udp);
        var target = new IPEndPoint(MulticastGroup, MdnsPort);
        var currentIps = CurrentLanIpv4();
        log.LogInformation("mDNS responder advertising {Instance} ({Service}) on port {Port} ({Ifaces} interface(s))",
            instance, MdnsCodec.ServiceType, port, joined);

        async Task SendAsync(byte[] packet)
        {
            if (packet.Length == 0) return;
            try { await udp.SendAsync(packet, target, ct); }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        // Initial announcement + 1s repeat per RFC 6762 §8.3
        if (currentIps.Count > 0)
        {
            var ann = MdnsCodec.BuildAnnouncement(instance, host, port, fp, AppPaths.Os, currentIps);
            await SendAsync(ann);
            await DelayQuietly(TimeSpan.FromSeconds(1), ct);
            if (!ct.IsCancellationRequested && cfg.Get().Lan.Discoverable) await SendAsync(ann);
        }

        var lastReplyAt = 0L;
        var lastIpCheckAt = Environment.TickCount64;
        var lastIpKey = string.Join(',', currentIps.Select(a => a.ToString()));

        try
        {
            while (!ct.IsCancellationRequested && cfg.Get().Lan.Discoverable)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    var received = await udp.ReceiveAsync(waitCts.Token);
                    var now = Environment.TickCount64;
                    if (now - lastReplyAt >= 500 && MdnsCodec.QueriesService(received.Buffer, instance, host))
                    {
                        var ips = CurrentLanIpv4();
                        if (ips.Count > 0)
                        {
                            lastReplyAt = now;
                            await SendAsync(MdnsCodec.BuildAnnouncement(instance, host, port, fp, AppPaths.Os, ips));
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

                var tick = Environment.TickCount64;
                if (tick - lastIpCheckAt >= 5_000)
                {
                    lastIpCheckAt = tick;
                    var latest = CurrentLanIpv4();
                    var key = string.Join(',', latest.Select(a => a.ToString()));
                    if (key != lastIpKey)
                    {
                        lastIpKey = key;
                        currentIps = latest;
                        JoinLanMulticast(udp);
                        if (latest.Count > 0)
                            await SendAsync(MdnsCodec.BuildAnnouncement(instance, host, port, fp, AppPaths.Os, latest));
                    }
                }
            }
        }
        finally
        {
            if (currentIps.Count > 0)
            {
                try
                {
                    var bye = MdnsCodec.BuildGoodbye(instance, host, port, fp, AppPaths.Os, currentIps);
                    udp.Send(bye, bye.Length, target);
                }
                catch { }
            }
        }
    }

    private IReadOnlyList<IPAddress> CurrentLanIpv4()
    {
        var list = new List<IPAddress>();
        foreach (var raw in Lan.Addresses(cfg.Get().Lan.ExtraHosts))
        {
            if (IPAddress.TryParse(raw, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                list.Add(ip);
        }
        return list;
    }

    private static int JoinLanMulticast(UdpClient udp)
    {
        var count = 0;
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var props = ni.GetIPProperties();
            foreach (var ua in props.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                try
                {
                    udp.JoinMulticastGroup(MulticastGroup, ua.Address);
                    count++;
                }
                catch { }
            }
        }
        if (count == 0)
        {
            try { udp.JoinMulticastGroup(MulticastGroup); count = 1; } catch { }
        }
        return count;
    }

    private static async Task DelayQuietly(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { }
    }
}
