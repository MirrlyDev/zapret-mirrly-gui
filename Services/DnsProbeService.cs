using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace ZapretMirrlyGUI.Services;

public enum DnsSpoofVerdict
{
    Clean,
    SpoofedNxdomain,
    SpoofedBogusIp,
    EmptyAnswer,
    AuthoritativeFlagOnly,
    UdpBlockedOrTimeout
}

public enum AdapterDohVerificationState
{
    Disabled,
    Partial,
    Active
}

public enum WindowsDohOperationOutcome
{
    Success,
    PartialSuccess,
    Failed
}

public sealed record DohProviderDefinition(
    string Id,
    string DisplayName,
    string Hostname,
    string PrimaryIp,
    string SecondaryIp,
    string TemplateUrl);

public sealed record DnsQueryProbeResult(
    string Domain,
    string Transport,
    string Server,
    bool ReceivedResponse,
    int RCode,
    bool AuthoritativeAnswer,
    bool Truncated,
    List<string> Addresses,
    long LatencyMs,
    string? Error)
{
    public bool IsNxdomain => ReceivedResponse && RCode == 3;
}

public sealed record DohProbeResult(
    DohProviderDefinition Provider,
    bool IsReachable,
    long LatencyMs,
    List<string> Addresses,
    string? Error);

public sealed record DnsProbeReport(
    DnsSpoofVerdict Verdict,
    List<DnsQueryProbeResult> UdpResults,
    List<DnsQueryProbeResult> TcpFallbackResults,
    List<DohProbeResult> DohResults,
    List<string> Logs);

public sealed class AdapterDnsBackup
{
    public string InterfaceGuid { get; set; } = "";
    public string AdapterName { get; set; } = "";
    public string AdapterDescription { get; set; } = "";
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;
    public bool Ipv4WasDhcp { get; set; } = true;
    public List<string> Ipv4StaticServers { get; set; } = new();
    public bool Ipv6WasDhcp { get; set; } = true;
    public List<string> Ipv6StaticServers { get; set; } = new();

    public string FormatIpv4Summary()
    {
        if (Ipv4WasDhcp) return "DHCP";
        return Ipv4StaticServers.Count > 0 ? string.Join(", ", Ipv4StaticServers) : LocalizationService.T("Статический (пусто)", "Static (empty)");
    }

    public string FormatIpv6Summary()
    {
        if (Ipv6WasDhcp) return "DHCP";
        return Ipv6StaticServers.Count > 0 ? string.Join(", ", Ipv6StaticServers) : LocalizationService.T("Статический (пусто)", "Static (empty)");
    }

    public string FormatSummary()
        => $"IPv4: {FormatIpv4Summary()} • IPv6: {FormatIpv6Summary()}";
}

public sealed record AdapterDohServerState(
    string ServerIp,
    bool IsIpv6,
    bool InterfaceExplicitlyDisabled,
    bool InterfaceDohEnabled,
    bool WellKnownAutoUpgrade,
    bool UdpFallbackAllowed,
    string? EffectiveTemplate,
    bool IsDohActive);

public sealed record AdapterDohStatus(
    AdapterDohVerificationState State,
    string? MatchedProviderId,
    string? EffectiveTemplate,
    bool GlobalAutoDohDisabled,
    List<AdapterDohServerState> ServerStates,
    string Summary);

public sealed record DnsAdapterSnapshot(
    string InterfaceGuid,
    string Name,
    string Description,
    string InterfaceTypeLabel,
    int Ipv4InterfaceIndex,
    int Ipv6InterfaceIndex,
    bool IsUp,
    bool HasIpv4Gateway,
    bool IsIpv4Dhcp,
    List<string> Ipv4Servers,
    List<string> Ipv4StaticServers,
    bool IsIpv6Dhcp,
    List<string> Ipv6Servers,
    List<string> Ipv6StaticServers,
    AdapterDohStatus DohStatus)
{
    public string DisplayLabel
    {
        get
        {
            string statusTag = IsUp
                ? (HasIpv4Gateway ? "" : LocalizationService.T(" [без шлюза]", " [no gateway]"))
                : LocalizationService.T(" [отключён]", " [down]");
            return $"{Name} — {Description}{statusTag}";
        }
    }

    public string FormatIpv4Summary()
    {
        string mode = IsIpv4Dhcp
            ? "DHCP"
            : LocalizationService.T("Статический", "Static");
        string servers = Ipv4Servers.Count > 0
            ? string.Join(", ", Ipv4Servers)
            : LocalizationService.T("не назначены", "none");
        return $"{servers} ({mode})";
    }

    public string FormatIpv6Summary()
    {
        string mode = IsIpv6Dhcp
            ? "DHCP"
            : LocalizationService.T("Статический", "Static");
        string servers = Ipv6Servers.Count > 0
            ? string.Join(", ", Ipv6Servers)
            : LocalizationService.T("не назначены", "none");
        return $"{servers} ({mode})";
    }
}

public sealed record AdapterDnsOperationResult(
    string InterfaceGuid,
    string AdapterName,
    WindowsDohOperationOutcome Outcome,
    List<string> Errors,
    DnsAdapterSnapshot? VerifiedSnapshot,
    string Summary);

public sealed record WindowsDohApplyResult(
    bool Success,
    WindowsDohOperationOutcome Outcome,
    bool RequiresWindows11,
    string Summary,
    List<AdapterDnsOperationResult> AdapterResults,
    List<string> Logs);

public static class DnsProbeService
{
    private const int ProbeTimeoutMs = 2500;
    private const string TcpipInterfacesKeyPath = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
    private const string Tcpip6InterfacesKeyPath = @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces";
    private const string DnscacheParamsKeyPath = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters";
    private const string DohWellKnownKeyPath = @"SYSTEM\CurrentControlSet\Services\Dnscache\Parameters\DohWellKnownServers";
    private const string InterfaceSpecificParamsKeyPath = @"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters";

    private const long WellKnownFlagAutoUpgrade = 0x08;
    private const long WellKnownFlagUdpFallback = 0x04;

    private static readonly string[] TestDomains = { "youtube.com", "discord.com" };
    private static readonly string[] UdpTestServers = { "8.8.8.8", "1.1.1.1" };
    private static readonly HashSet<string> SyntheticIpv6DnsPlaceholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "fec0:0:0:ffff::1",
        "fec0:0:0:ffff::2",
        "fec0:0:0:ffff::3"
    };

    public static readonly IReadOnlyList<DohProviderDefinition> Providers = new[]
    {
        new DohProviderDefinition(
            "quad9",
            "Quad9 (dns.quad9.net)",
            "dns.quad9.net",
            "9.9.9.9",
            "149.112.112.112",
            "https://dns.quad9.net/dns-query"),
        new DohProviderDefinition(
            "google",
            "Google (dns.google)",
            "dns.google",
            "8.8.8.8",
            "8.8.4.4",
            "https://dns.google/dns-query"),
        new DohProviderDefinition(
            "cloudflare",
            "Cloudflare (cloudflare-dns.com)",
            "cloudflare-dns.com",
            "1.1.1.1",
            "1.0.0.1",
            "https://cloudflare-dns.com/dns-query")
    };

    public static DohProviderDefinition GetProvider(string? id)
    {
        return Providers.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
               ?? Providers[0];
    }

    public static bool IsWindows11OrNewer => Environment.OSVersion.Version.Build >= 22000;

    public static string NormalizeInterfaceGuid(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim();
        if (Guid.TryParse(trimmed, out var parsed))
            return $"{{{parsed:D}}}".ToUpperInvariant();
        return trimmed.ToUpperInvariant();
    }

    public static async Task<DnsProbeReport> ProbeAsync(CancellationToken ct = default)
    {
        var logs = new List<string>();
        var udpResults = new List<DnsQueryProbeResult>();
        var tcpResults = new List<DnsQueryProbeResult>();

        // 1. Probe raw UDP/53 directly to public resolvers (bypassing OS DoH / local cache).
        foreach (var domain in TestDomains)
        {
            var res = await QueryUdpDnsAsync(UdpTestServers[0], domain, ct);
            if (!res.ReceivedResponse && UdpTestServers.Length > 1)
            {
                var alt = await QueryUdpDnsAsync(UdpTestServers[1], domain, ct);
                logs.Add(FormatDnsQueryLog(res));
                udpResults.Add(alt);
                logs.Add(FormatDnsQueryLog(alt));
            }
            else
            {
                udpResults.Add(res);
                logs.Add(FormatDnsQueryLog(res));
            }
        }

        bool anyNxdomain = udpResults.Any(r => r.IsNxdomain);
        bool anyBogus = udpResults.Any(r => r.ReceivedResponse && r.RCode == 0 && r.Addresses.Any(IsBogusOrStubIp));
        bool anyEmpty = udpResults.Any(r => r.ReceivedResponse && r.RCode == 0 && r.Addresses.Count == 0);
        bool allNoResp = udpResults.All(r => !r.ReceivedResponse);
        bool anyAa = udpResults.Any(r => r.ReceivedResponse && r.AuthoritativeAnswer && r.RCode == 0 && r.Addresses.Count > 0);

        // 2. If UDP/53 shows tampering or timeout, test TCP/53 to report whether DNAT affects UDP only.
        if (anyNxdomain || anyBogus || anyEmpty || allNoResp)
        {
            foreach (var domain in TestDomains)
            {
                var tcpRes = await QueryTcpDnsAsync(UdpTestServers[0], domain, ct);
                tcpResults.Add(tcpRes);
                logs.Add(FormatDnsQueryLog(tcpRes));
            }
        }

        // 3. Probe DoH providers via bootstrap IP (isolated from proxy & poisoned UDP/53).
        var dohTasks = Providers.Select(p => ProbeDohProviderAsync(p, TestDomains[0], ct)).ToArray();
        var dohResults = (await Task.WhenAll(dohTasks)).ToList();
        foreach (var doh in dohResults)
        {
            logs.Add(doh.IsReachable
                ? $"[DoH] {doh.Provider.Hostname} -> OK ({doh.LatencyMs} ms, {string.Join(", ", doh.Addresses.Take(2))})"
                : $"[DoH] {doh.Provider.Hostname} -> FAIL ({doh.Error ?? "no response"})");
        }

        DnsSpoofVerdict verdict;
        if (anyNxdomain)
            verdict = DnsSpoofVerdict.SpoofedNxdomain;
        else if (anyBogus)
            verdict = DnsSpoofVerdict.SpoofedBogusIp;
        else if (allNoResp)
            verdict = DnsSpoofVerdict.UdpBlockedOrTimeout;
        else if (anyEmpty)
            verdict = DnsSpoofVerdict.EmptyAnswer;
        else if (anyAa)
            verdict = DnsSpoofVerdict.AuthoritativeFlagOnly;
        else
            verdict = DnsSpoofVerdict.Clean;

        return new DnsProbeReport(verdict, udpResults, tcpResults, dohResults, logs);
    }

    public static byte[] BuildDnsQueryPacket(string domain, ushort transactionId)
    {
        var labels = domain.Trim().TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        using var ms = new MemoryStream();
        ms.WriteByte((byte)(transactionId >> 8));
        ms.WriteByte((byte)(transactionId & 0xFF));
        ms.WriteByte(0x01); // RD = 1
        ms.WriteByte(0x00);
        ms.WriteByte(0x00); ms.WriteByte(0x01); // QDCOUNT = 1
        ms.WriteByte(0x00); ms.WriteByte(0x00); // ANCOUNT = 0
        ms.WriteByte(0x00); ms.WriteByte(0x00); // NSCOUNT = 0
        ms.WriteByte(0x00); ms.WriteByte(0x00); // ARCOUNT = 0

        foreach (var label in labels)
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            ms.WriteByte((byte)Math.Min(bytes.Length, 63));
            ms.Write(bytes, 0, Math.Min(bytes.Length, 63));
        }
        ms.WriteByte(0x00); // root terminator
        ms.WriteByte(0x00); ms.WriteByte(0x01); // QTYPE = A
        ms.WriteByte(0x00); ms.WriteByte(0x01); // QCLASS = IN
        return ms.ToArray();
    }

    public static bool TryParseDnsResponse(
        byte[] packet,
        ushort expectedTxId,
        out int rcode,
        out bool authoritative,
        out bool truncated,
        out List<string> ipv4Addresses)
    {
        rcode = -1;
        authoritative = false;
        truncated = false;
        ipv4Addresses = new List<string>();

        if (packet.Length < 12) return false;

        ushort txId = (ushort)((packet[0] << 8) | packet[1]);
        if (txId != expectedTxId) return false;

        ushort flags = (ushort)((packet[2] << 8) | packet[3]);
        bool isResponse = (flags & 0x8000) != 0;
        if (!isResponse) return false;

        authoritative = (flags & 0x0400) != 0;
        truncated = (flags & 0x0200) != 0;
        rcode = flags & 0x000F;

        int qdCount = (packet[4] << 8) | packet[5];
        int anCount = (packet[6] << 8) | packet[7];

        int offset = 12;
        for (int i = 0; i < qdCount; i++)
        {
            if (!SkipDnsName(packet, ref offset)) return true;
            if (offset + 4 > packet.Length) return true;
            offset += 4; // QTYPE + QCLASS
        }

        for (int i = 0; i < anCount; i++)
        {
            if (!SkipDnsName(packet, ref offset)) break;
            if (offset + 10 > packet.Length) break;

            int type = (packet[offset] << 8) | packet[offset + 1];
            int cls = (packet[offset + 2] << 8) | packet[offset + 3];
            int rdLength = (packet[offset + 8] << 8) | packet[offset + 9];
            offset += 10;

            if (offset + rdLength > packet.Length) break;

            if (type == 1 && cls == 1 && rdLength == 4)
            {
                ipv4Addresses.Add(new IPAddress(new ReadOnlySpan<byte>(packet, offset, 4)).ToString());
            }

            offset += rdLength;
        }

        return true;
    }

    public static bool IsBogusOrStubIp(string ipText)
    {
        if (!IPAddress.TryParse(ipText, out var ip)) return true;
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;

        byte[] b = ip.GetAddressBytes();
        return b[0] == 0 ||
               b[0] == 10 ||
               b[0] == 127 ||
               (b[0] == 169 && b[1] == 254) ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
               (b[0] == 192 && b[1] == 168) ||
               (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
               b[0] >= 224;
    }

    private static bool SkipDnsName(byte[] packet, ref int offset)
    {
        int jumps = 0;
        while (offset < packet.Length)
        {
            byte len = packet[offset];
            if (len == 0)
            {
                offset++;
                return true;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (offset + 1 >= packet.Length) return false;
                offset += 2;
                return true;
            }
            if ((len & 0xC0) != 0)
                return false;

            offset += 1 + len;
            if (++jumps > 128) return false;
        }
        return false;
    }

    private static async Task<DnsQueryProbeResult> QueryUdpDnsAsync(string serverIp, string domain, CancellationToken ct)
    {
        ushort txId = (ushort)RandomNumberGenerator.GetInt32(1, 65535);
        byte[] query = BuildDnsQueryPacket(domain, txId);
        var sw = Stopwatch.StartNew();

        try
        {
            using var udp = new UdpClient();
            udp.Connect(IPAddress.Parse(serverIp), 53);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ProbeTimeoutMs);

            await udp.SendAsync(query, timeoutCts.Token);
            var recv = await udp.ReceiveAsync(timeoutCts.Token);
            sw.Stop();

            if (TryParseDnsResponse(recv.Buffer, txId, out int rcode, out bool aa, out bool tc, out var addrs))
            {
                return new DnsQueryProbeResult(domain, "UDP/53", serverIp, true, rcode, aa, tc, addrs, sw.ElapsedMilliseconds, null);
            }
            return new DnsQueryProbeResult(domain, "UDP/53", serverIp, false, -1, false, false, new List<string>(), sw.ElapsedMilliseconds, "Malformed response");
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new DnsQueryProbeResult(domain, "UDP/53", serverIp, false, -1, false, false, new List<string>(), sw.ElapsedMilliseconds, "Timeout");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DnsQueryProbeResult(domain, "UDP/53", serverIp, false, -1, false, false, new List<string>(), sw.ElapsedMilliseconds, ex.Message);
        }
    }

    private static async Task<DnsQueryProbeResult> QueryTcpDnsAsync(string serverIp, string domain, CancellationToken ct)
    {
        ushort txId = (ushort)RandomNumberGenerator.GetInt32(1, 65535);
        byte[] query = BuildDnsQueryPacket(domain, txId);
        var sw = Stopwatch.StartNew();

        try
        {
            using var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(ProbeTimeoutMs);

            await tcp.ConnectAsync(IPAddress.Parse(serverIp), 53, timeoutCts.Token);
            using var stream = tcp.GetStream();

            var framed = new byte[query.Length + 2];
            framed[0] = (byte)(query.Length >> 8);
            framed[1] = (byte)(query.Length & 0xFF);
            Buffer.BlockCopy(query, 0, framed, 2, query.Length);
            await stream.WriteAsync(framed, timeoutCts.Token);

            var lenBuf = new byte[2];
            int read = await ReadExactAsync(stream, lenBuf, 0, 2, timeoutCts.Token);
            if (read < 2)
                return new DnsQueryProbeResult(domain, "TCP/53", serverIp, false, -1, false, false, new List<string>(), sw.ElapsedMilliseconds, "Incomplete length");

            int respLen = (lenBuf[0] << 8) | lenBuf[1];
            if (respLen <= 0 || respLen > 4096)
                return new DnsQueryProbeResult(domain, "TCP/53", serverIp, false, -1, false, false, new List<string>(), sw.ElapsedMilliseconds, "Invalid length");

            var respBuf = new byte[respLen];
            read = await ReadExactAsync(stream, respBuf, 0, respLen, timeoutCts.Token);
            sw.Stop();
            if (read < respLen)
                return new DnsQueryProbeResult(domain, "TCP/53", serverIp, false, -1, false, false, new List<string>(), sw.ElapsedMilliseconds, "Incomplete response");

            if (TryParseDnsResponse(respBuf, txId, out int rcode, out bool aa, out bool tc, out var addrs))
            {
                return new DnsQueryProbeResult(domain, "TCP/53", serverIp, true, rcode, aa, tc, addrs, sw.ElapsedMilliseconds, null);
            }
            return new DnsQueryProbeResult(domain, "TCP/53", serverIp, false, -1, false, false, new List<string>(), sw.ElapsedMilliseconds, "Malformed response");
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new DnsQueryProbeResult(domain, "TCP/53", serverIp, false, -1, false, false, new List<string>(), sw.ElapsedMilliseconds, "Timeout");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DnsQueryProbeResult(domain, "TCP/53", serverIp, false, -1, false, false, new List<string>(), sw.ElapsedMilliseconds, ex.Message);
        }
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset + total, count - total), ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static async Task<DohProbeResult> ProbeDohProviderAsync(DohProviderDefinition provider, string domain, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var bootstrapIp = IPAddress.Parse(provider.PrimaryIp);
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromMilliseconds(ProbeTimeoutMs),
                ConnectCallback = async (context, token) =>
                {
                    var socket = new Socket(bootstrapIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        socket.NoDelay = true;
                        await socket.ConnectAsync(bootstrapIp, context.DnsEndPoint.Port, token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMilliseconds(ProbeTimeoutMs + 500)
            };

            byte[] wireQuery = BuildDnsQueryPacket(domain, transactionId: 0);
            string b64 = Convert.ToBase64String(wireQuery).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            string url = $"{provider.TemplateUrl}?dns={b64}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url)
            {
                // Quad9 rejects HTTP/1.1 with 505; RFC 8484 DoH requires HTTP/2 (with downgrade allowed).
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            req.Headers.TryAddWithoutValidation("Accept", "application/dns-message");

            using var resp = await client.SendAsync(req, ct);
            sw.Stop();
            if (!resp.IsSuccessStatusCode)
                return new DohProbeResult(provider, false, sw.ElapsedMilliseconds, new List<string>(), $"HTTP {(int)resp.StatusCode}");

            var body = await resp.Content.ReadAsByteArrayAsync(ct);
            if (TryParseDnsResponse(body, expectedTxId: 0, out int rcode, out _, out _, out var addrs) &&
                rcode == 0 &&
                addrs.Count > 0 &&
                addrs.All(ip => !IsBogusOrStubIp(ip)))
            {
                return new DohProbeResult(provider, true, sw.ElapsedMilliseconds, addrs, null);
            }

            return new DohProbeResult(provider, false, sw.ElapsedMilliseconds, addrs, $"RCODE={rcode}");
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new DohProbeResult(provider, false, sw.ElapsedMilliseconds, new List<string>(), "Timeout");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DohProbeResult(provider, false, sw.ElapsedMilliseconds, new List<string>(), ex.Message);
        }
    }

    private static string FormatDnsQueryLog(DnsQueryProbeResult r)
    {
        if (!r.ReceivedResponse)
            return $"[{r.Transport}] {r.Server} {r.Domain} -> NO_RESPONSE ({r.Error ?? "timeout"}, {r.LatencyMs} ms)";

        string rcodeName = r.RCode switch
        {
            0 => "NOERROR",
            2 => "SERVFAIL",
            3 => "NXDOMAIN",
            5 => "REFUSED",
            _ => $"RCODE={r.RCode}"
        };
        string addrsText = r.Addresses.Count > 0 ? string.Join(", ", r.Addresses.Take(3)) : "empty";
        string aaText = r.AuthoritativeAnswer ? ", AA=1" : "";
        return $"[{r.Transport}] {r.Server} {r.Domain} -> {rcodeName} ({addrsText}{aaText}, {r.LatencyMs} ms)";
    }

    // ── Per-Adapter DNS Discovery & Factual DoH Verification (#20, #23) ────

    private static bool IsCandidatePhysicalAdapter(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType is not (
            NetworkInterfaceType.Ethernet or
            NetworkInterfaceType.Wireless80211 or
            NetworkInterfaceType.GigabitEthernet or
            NetworkInterfaceType.FastEthernetFx or
            NetworkInterfaceType.FastEthernetT))
        {
            return false;
        }

        string desc = $"{nic.Name} {nic.Description}";
        if (desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("TAP", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("TUN", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("WAN Miniport", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("Filter Driver", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("Packet Scheduler", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("LightWeight Filter", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("WFP ", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("Virtual WiFi", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("Microsoft Wi-Fi Direct", StringComparison.OrdinalIgnoreCase) ||
            desc.Contains("Kernel Debug", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static List<DnsAdapterSnapshot> GetNetworkAdapters(bool includeDownPhysical = false)
    {
        var result = new List<DnsAdapterSnapshot>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (!IsCandidatePhysicalAdapter(nic))
                    continue;
                if (!includeDownPhysical && nic.OperationalStatus != OperationalStatus.Up)
                    continue;

                var snapshot = ReadAdapterSnapshot(nic);
                if (snapshot.Ipv4InterfaceIndex <= 0 && snapshot.Ipv6InterfaceIndex <= 0)
                    continue;
                result.Add(snapshot);
            }
            catch (Exception ex)
            {
                ZapretService.Log($"[DNS] Failed to read adapter '{nic.Name}': {ex.Message}");
            }
        }

        return result
            .GroupBy(a => a.InterfaceGuid, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(a => a.IsUp && a.HasIpv4Gateway)
            .ThenByDescending(a => a.IsUp)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static List<string> GetActivePhysicalAdapterNames()
    {
        return GetNetworkAdapters(includeDownPhysical: false)
            .Where(a => a.IsUp && a.HasIpv4Gateway)
            .Select(a => a.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static DnsAdapterSnapshot? GetAdapterSnapshotByGuid(string? interfaceGuid)
    {
        string normalized = NormalizeInterfaceGuid(interfaceGuid);
        if (string.IsNullOrEmpty(normalized)) return null;

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (string.Equals(NormalizeInterfaceGuid(nic.Id), normalized, StringComparison.OrdinalIgnoreCase))
                    return ReadAdapterSnapshot(nic);
            }
            catch (Exception ex)
            {
                AppLogger.Debug("DnsProbeService", $"Не удалось прочитать снимок адаптера {nic.Name}", ex);
            }
        }
        return null;
    }

    public static DnsAdapterSnapshot? InspectSelectedOrPrimaryAdapter(string? preferredGuid = null)
    {
        string targetGuid = NormalizeInterfaceGuid(preferredGuid ?? SettingsManager.Instance.SelectedDnsAdapterGuid);
        if (!string.IsNullOrEmpty(targetGuid))
        {
            var selected = GetAdapterSnapshotByGuid(targetGuid);
            if (selected != null) return selected;
        }

        return GetNetworkAdapters(includeDownPhysical: false).FirstOrDefault();
    }

    public static bool CheckAdapterDohEnabled(string? interfaceGuid = null)
    {
        var adapter = InspectSelectedOrPrimaryAdapter(interfaceGuid);
        return adapter != null && adapter.DohStatus.State == AdapterDohVerificationState.Active;
    }

    private static DnsAdapterSnapshot ReadAdapterSnapshot(NetworkInterface nic)
    {
        string guid = NormalizeInterfaceGuid(nic.Id);
        bool isUp = nic.OperationalStatus == OperationalStatus.Up;
        var props = nic.GetIPProperties();
        bool hasIpv4Gateway = props.GatewayAddresses.Any(g =>
            g.Address.AddressFamily == AddressFamily.InterNetwork &&
            !IPAddress.Any.Equals(g.Address));

        string typeLabel = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
            ? "Wi-Fi"
            : "Ethernet";

        int ipv4Index = -1;
        int ipv6Index = -1;
        try { ipv4Index = props.GetIPv4Properties()?.Index ?? -1; }
        catch (Exception ex) { AppLogger.Debug("DnsProbeService", $"IPv4 properties unavailable for {nic.Name}", ex); }
        try { ipv6Index = props.GetIPv6Properties()?.Index ?? -1; }
        catch (Exception ex) { AppLogger.Debug("DnsProbeService", $"IPv6 properties unavailable for {nic.Name}", ex); }

        var ipv4Static = ReadRegistryDnsList(TcpipInterfacesKeyPath, guid, "NameServer");
        var ipv4Dhcp = ReadRegistryDnsList(TcpipInterfacesKeyPath, guid, "DhcpNameServer");
        bool isIpv4Dhcp = ipv4Static.Count == 0;

        var liveIpv4 = props.DnsAddresses
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.ToString())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var effectiveIpv4 = !isIpv4Dhcp
            ? ipv4Static
            : (liveIpv4.Count > 0 ? liveIpv4 : ipv4Dhcp);

        var ipv6Static = ReadRegistryDnsList(Tcpip6InterfacesKeyPath, guid, "NameServer");
        var ipv6Dhcp = ReadRegistryDnsList(Tcpip6InterfacesKeyPath, guid, "DhcpNameServer")
            .Where(ip => !SyntheticIpv6DnsPlaceholders.Contains(ip))
            .ToList();
        bool isIpv6Dhcp = ipv6Static.Count == 0;

        var liveIpv6 = props.DnsAddresses
            .Where(a => a.AddressFamily == AddressFamily.InterNetworkV6)
            .Select(a => a.ToString())
            .Where(ip => !SyntheticIpv6DnsPlaceholders.Contains(ip))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var effectiveIpv6 = !isIpv6Dhcp
            ? ipv6Static
            : (liveIpv6.Count > 0 ? liveIpv6 : ipv6Dhcp);

        var dohStatus = ReadAdapterDohStatus(guid, effectiveIpv4, effectiveIpv6);

        return new DnsAdapterSnapshot(
            guid,
            nic.Name,
            nic.Description,
            typeLabel,
            ipv4Index,
            ipv6Index,
            isUp,
            hasIpv4Gateway,
            isIpv4Dhcp,
            effectiveIpv4,
            ipv4Static,
            isIpv6Dhcp,
            effectiveIpv6,
            ipv6Static,
            dohStatus);
    }

    private static List<string> ReadRegistryDnsList(string rootKeyPath, string guid, string valueName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{rootKeyPath}\{guid}");
            if (key == null) return new List<string>();
            var raw = key.GetValue(valueName) as string;
            if (string.IsNullOrWhiteSpace(raw)) return new List<string>();

            return raw
                .Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => IPAddress.TryParse(s, out _))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("DnsProbeService", $"Не удалось прочитать список DNS из реестра ({valueName})", ex);
            return new List<string>();
        }
    }

    private static bool IsGlobalAutoDohDisabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(DnscacheParamsKeyPath);
            var raw = key?.GetValue("EnableAutoDoh");
            if (raw != null && Convert.ToInt64(raw) == 0)
                return true;
        }
        catch (Exception ex)
        {
            AppLogger.Debug("DnsProbeService", "Не удалось прочитать EnableAutoDoh из реестра", ex);
        }
        return false;
    }

    private static (bool HasOverride, long Flags, string? Template) ReadInterfaceServerDohOverride(string guid, string ip, bool isIpv6)
    {
        string familyKey = isIpv6 ? "Doh6" : "Doh";
        string[] candidateSubPaths =
        {
            $@"{InterfaceSpecificParamsKeyPath}\{guid}\DohInterfaceSettings\{familyKey}\{ip}",
            $@"{InterfaceSpecificParamsKeyPath}\{guid}\DohProfileSettings\{familyKey}\{ip}"
        };

        foreach (var path in candidateSubPaths)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(path);
                if (key == null) continue;
                var rawFlags = key.GetValue("DohFlags");
                var template = key.GetValue("DohTemplate") as string;
                if (rawFlags != null)
                {
                    long flags = Convert.ToInt64(rawFlags);
                    return (true, flags, string.IsNullOrWhiteSpace(template) ? null : template.Trim());
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug("DnsProbeService", $"Не удалось прочитать DoH override интерфейса {guid} ({ip})", ex);
            }
        }

        return (false, 0, null);
    }

    private static (bool Found, long Flags, string? Template) ReadWellKnownDohServer(string ip)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"{DohWellKnownKeyPath}\{ip}");
            if (key == null) return (false, 0, null);
            var rawFlags = key.GetValue("Flags");
            long flags = rawFlags != null ? Convert.ToInt64(rawFlags) : 0;
            var template = key.GetValue("Template") as string;
            return (true, flags, string.IsNullOrWhiteSpace(template) ? null : template.Trim());
        }
        catch (Exception ex)
        {
            AppLogger.Debug("DnsProbeService", $"Не удалось прочитать глобальную запись DoH ({ip})", ex);
            return (false, 0, null);
        }
    }

    private static AdapterDohStatus ReadAdapterDohStatus(string guid, List<string> ipv4Servers, List<string> ipv6Servers)
    {
        bool globalDisabled = IsGlobalAutoDohDisabled();
        var serverStates = new List<AdapterDohServerState>();

        void InspectServers(IEnumerable<string> servers, bool isIpv6)
        {
            foreach (var ip in servers)
            {
                var (hasOverride, overrideFlags, overrideTemplate) = ReadInterfaceServerDohOverride(guid, ip, isIpv6);
                var (_, wellKnownFlags, wellKnownTemplate) = ReadWellKnownDohServer(ip);

                bool ifaceExplicitlyDisabled = hasOverride && overrideFlags == 0;
                bool ifaceDohEnabled = hasOverride && overrideFlags > 0;
                bool wkAutoUpgrade = (wellKnownFlags & WellKnownFlagAutoUpgrade) != 0;
                bool udpFallbackAllowed = (wellKnownFlags & WellKnownFlagUdpFallback) != 0;
                string? template = overrideTemplate ?? wellKnownTemplate;

                bool isDohActive = !ifaceExplicitlyDisabled &&
                                   (ifaceDohEnabled || (wkAutoUpgrade && !globalDisabled));

                serverStates.Add(new AdapterDohServerState(
                    ip,
                    isIpv6,
                    ifaceExplicitlyDisabled,
                    ifaceDohEnabled,
                    wkAutoUpgrade,
                    udpFallbackAllowed,
                    template,
                    isDohActive));
            }
        }

        InspectServers(ipv4Servers, isIpv6: false);
        InspectServers(ipv6Servers, isIpv6: true);

        if (serverStates.Count == 0)
        {
            return new AdapterDohStatus(
                AdapterDohVerificationState.Disabled,
                null,
                null,
                globalDisabled,
                serverStates,
                LocalizationService.T("DNS-серверы для адаптера не назначены.", "No DNS servers assigned to this adapter."));
        }

        int activeCount = serverStates.Count(s => s.IsDohActive);
        AdapterDohVerificationState state;
        if (activeCount == serverStates.Count)
            state = AdapterDohVerificationState.Active;
        else if (activeCount > 0)
            state = AdapterDohVerificationState.Partial;
        else
            state = AdapterDohVerificationState.Disabled;

        string? matchedTemplate = serverStates.FirstOrDefault(s => s.IsDohActive && !string.IsNullOrWhiteSpace(s.EffectiveTemplate))?.EffectiveTemplate
                                  ?? serverStates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.EffectiveTemplate))?.EffectiveTemplate;
        string? matchedProviderId = MatchProviderId(serverStates);

        string summary;
        if (globalDisabled && state != AdapterDohVerificationState.Active)
        {
            summary = LocalizationService.T(
                "Глобальное автообновление DoH отключено политикой Windows (EnableAutoDoh=0).",
                "Global DoH auto-upgrade is disabled by Windows policy (EnableAutoDoh=0).");
        }
        else if (state == AdapterDohVerificationState.Active)
        {
            string providerLabel = matchedProviderId != null
                ? GetProvider(matchedProviderId).DisplayName
                : (matchedTemplate ?? "DoH");
            bool anyFallback = serverStates.Any(s => s.IsDohActive && s.UdpFallbackAllowed);
            summary = anyFallback
                ? LocalizationService.T(
                    $"DoH активен для всех DNS адаптера ({providerLabel}, разрешён UDP-fallback).",
                    $"DoH is active for all adapter DNS servers ({providerLabel}, UDP fallback allowed).")
                : LocalizationService.T(
                    $"DoH активен для всех DNS адаптера ({providerLabel}, udpfallback=no).",
                    $"DoH is active for all adapter DNS servers ({providerLabel}, udpfallback=no).");
        }
        else if (state == AdapterDohVerificationState.Partial)
        {
            var disabledIps = serverStates.Where(s => !s.IsDohActive).Select(s => s.ServerIp);
            summary = LocalizationService.T(
                $"DoH активен частично ({activeCount}/{serverStates.Count}). Без DoH: {string.Join(", ", disabledIps)}.",
                $"DoH is partially active ({activeCount}/{serverStates.Count}). Without DoH: {string.Join(", ", disabledIps)}.");
        }
        else
        {
            bool anyExplicitDisable = serverStates.Any(s => s.InterfaceExplicitlyDisabled);
            summary = anyExplicitDisable
                ? LocalizationService.T(
                    "DoH явно отключён для DNS-серверов этого адаптера (DohFlags=0).",
                    "DoH is explicitly disabled for this adapter's DNS servers (DohFlags=0).")
                : LocalizationService.T(
                    $"DoH не активен для текущих DNS адаптера ({string.Join(", ", serverStates.Select(s => s.ServerIp))}).",
                    $"DoH is not active for this adapter's current DNS ({string.Join(", ", serverStates.Select(s => s.ServerIp))}).");
        }

        return new AdapterDohStatus(state, matchedProviderId, matchedTemplate, globalDisabled, serverStates, summary);
    }

    private static string? MatchProviderId(List<AdapterDohServerState> serverStates)
    {
        foreach (var provider in Providers)
        {
            bool matchesTemplate = serverStates.Any(s =>
                !string.IsNullOrWhiteSpace(s.EffectiveTemplate) &&
                s.EffectiveTemplate.Equals(provider.TemplateUrl, StringComparison.OrdinalIgnoreCase));
            bool matchesIp = serverStates.Any(s =>
                s.ServerIp.Equals(provider.PrimaryIp, StringComparison.OrdinalIgnoreCase) ||
                s.ServerIp.Equals(provider.SecondaryIp, StringComparison.OrdinalIgnoreCase));
            if (matchesTemplate || matchesIp)
                return provider.Id;
        }
        return null;
    }

    // ── Backup Storage & Restore (#21) ─────────────────────────────────────

    public static AdapterDnsBackup? GetAdapterBackup(string? interfaceGuid)
    {
        string normalized = NormalizeInterfaceGuid(interfaceGuid);
        if (string.IsNullOrEmpty(normalized)) return null;
        if (SettingsManager.Instance.DnsAdapterBackups != null &&
            SettingsManager.Instance.DnsAdapterBackups.TryGetValue(normalized, out var backup))
        {
            return backup;
        }
        return null;
    }

    public static bool HasAdapterBackup(string? interfaceGuid) => GetAdapterBackup(interfaceGuid) != null;

    private static bool EnsureBackupSaved(DnsAdapterSnapshot snapshot, List<string> logs, out string? error)
    {
        error = null;
        try
        {
            SettingsManager.Instance.DnsAdapterBackups ??= new Dictionary<string, AdapterDnsBackup>(StringComparer.OrdinalIgnoreCase);
            if (SettingsManager.Instance.DnsAdapterBackups.ContainsKey(snapshot.InterfaceGuid))
            {
                var existing = SettingsManager.Instance.DnsAdapterBackups[snapshot.InterfaceGuid];
                logs.Add($"[BACKUP] Сохранённая резервная копия для «{snapshot.Name}» уже существует ({existing.FormatSummary()}).");
                return true;
            }

            var backup = new AdapterDnsBackup
            {
                InterfaceGuid = snapshot.InterfaceGuid,
                AdapterName = snapshot.Name,
                AdapterDescription = snapshot.Description,
                SavedAtUtc = DateTime.UtcNow,
                Ipv4WasDhcp = snapshot.IsIpv4Dhcp,
                Ipv4StaticServers = new List<string>(snapshot.Ipv4StaticServers),
                Ipv6WasDhcp = snapshot.IsIpv6Dhcp,
                Ipv6StaticServers = new List<string>(snapshot.Ipv6StaticServers)
            };

            SettingsManager.Instance.DnsAdapterBackups[snapshot.InterfaceGuid] = backup;
            SettingsManager.Save();

            if (!File.Exists(SettingsManager.SettingsFilePath))
            {
                error = LocalizationService.T(
                    "Не удалось сохранить резервную копию настроек DNS на диск.",
                    "Failed to save DNS backup to disk.");
                logs.Add($"[ERROR] {error}");
                return false;
            }

            logs.Add($"[BACKUP] Сохранены исходные DNS для «{snapshot.Name}»: {backup.FormatSummary()}.");
            ZapretService.Log($"[DNS BACKUP] Saved original DNS for '{snapshot.Name}' ({snapshot.InterfaceGuid}): {backup.FormatSummary()}");
            return true;
        }
        catch (Exception ex)
        {
            error = LocalizationService.T(
                $"Ошибка сохранения резервной копии DNS: {ex.Message}",
                $"Failed to save DNS backup: {ex.Message}");
            logs.Add($"[ERROR] {error}");
            ZapretService.Log($"[DNS BACKUP ERROR] {ex.Message}");
            return false;
        }
    }

    private static void ClearAdapterBackup(string interfaceGuid)
    {
        string normalized = NormalizeInterfaceGuid(interfaceGuid);
        if (string.IsNullOrEmpty(normalized) || SettingsManager.Instance.DnsAdapterBackups == null)
            return;

        if (SettingsManager.Instance.DnsAdapterBackups.Remove(normalized))
        {
            SettingsManager.Save();
        }
    }

    // ── Checked Command Execution (#22) ────────────────────────────────────

    private static bool RunCheckedCommand(
        string fileName,
        string arguments,
        List<string> logs,
        string logPrefix,
        out string? error,
        out string stdout)
    {
        var res = ZapretService.ExecuteCommandWithResult(fileName, arguments, timeoutMs: 15000);
        stdout = res.StdOut ?? "";

        if (res.Success)
        {
            string line = FirstLine(res.StdOut);
            logs.Add($"[{logPrefix}] OK (exit 0): {line}");
            error = null;
            return true;
        }

        string reason = !string.IsNullOrWhiteSpace(res.ErrorMessage)
            ? res.ErrorMessage
            : FirstLine(!string.IsNullOrWhiteSpace(res.StdErr) ? res.StdErr : res.StdOut);
        if (string.IsNullOrWhiteSpace(reason))
            reason = res.TimedOut ? "timeout" : $"exit code {res.ExitCode}";

        error = $"{fileName} {arguments} -> exit {res.ExitCode}: {reason}";
        logs.Add($"[ERROR] [{logPrefix}] {error}");
        ZapretService.Log($"[DNS ERROR] [{logPrefix}] {error}");
        return false;
    }

    private static string FormatNetshInterfaceSelector(DnsAdapterSnapshot adapter, bool isIpv6)
    {
        int index = isIpv6 ? adapter.Ipv6InterfaceIndex : adapter.Ipv4InterfaceIndex;
        if (index > 0)
            return index.ToString();

        string escaped = adapter.Name.Replace("\"", "");
        return $"\"{escaped}\"";
    }

    private static bool TryClearInterfaceExplicitDohDisable(string guid, string ip, bool isIpv6, List<string> logs, out string? error)
    {
        error = null;
        string familyKey = isIpv6 ? "Doh6" : "Doh";
        string[] candidateSubPaths =
        {
            $@"{InterfaceSpecificParamsKeyPath}\{guid}\DohInterfaceSettings\{familyKey}\{ip}",
            $@"{InterfaceSpecificParamsKeyPath}\{guid}\DohProfileSettings\{familyKey}\{ip}"
        };

        foreach (var path in candidateSubPaths)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(path, writable: true);
                if (key == null) continue;
                var rawFlags = key.GetValue("DohFlags");
                if (rawFlags != null && Convert.ToInt64(rawFlags) == 0)
                {
                    key.DeleteValue("DohFlags", throwOnMissingValue: false);
                    logs.Add($"[DoH] Снята блокировка DohFlags=0 в {familyKey}\\{ip} для интерфейса {guid}.");
                }
            }
            catch (Exception ex)
            {
                error = $"Registry {familyKey}\\{ip}: {ex.Message}";
                logs.Add($"[ERROR] [DoH] {error}");
                return false;
            }
        }
        return true;
    }

    // ── Single-Adapter Operations (#20, #21, #22, #23) ─────────────────────

    public static Task<WindowsDohApplyResult> EnableWindowsDohAsync(string providerId, string interfaceGuid)
    {
        return Task.Run(() =>
        {
            var provider = GetProvider(providerId);
            var logs = new List<string>();
            var adapterResults = new List<AdapterDnsOperationResult>();

            if (!IsWindows11OrNewer)
            {
                string msg = LocalizationService.T(
                    $"Встроенный системный DoH доступен только в Windows 11. В браузере укажите шаблон: {provider.TemplateUrl}",
                    $"Native system DoH requires Windows 11. In your browser, set template: {provider.TemplateUrl}");
                logs.Add($"[INFO] {msg}");
                return new WindowsDohApplyResult(false, WindowsDohOperationOutcome.Failed, true, msg, adapterResults, logs);
            }

            if (!Program.IsAdministrator())
            {
                string msg = LocalizationService.T(
                    "Для настройки системного DoH требуются права администратора.",
                    "Administrator rights are required to configure system DoH.");
                logs.Add($"[ERROR] {msg}");
                return new WindowsDohApplyResult(false, WindowsDohOperationOutcome.Failed, false, msg, adapterResults, logs);
            }

            string normalizedGuid = NormalizeInterfaceGuid(interfaceGuid);
            var beforeSnapshot = GetAdapterSnapshotByGuid(normalizedGuid);
            if (beforeSnapshot == null)
            {
                string msg = LocalizationService.T(
                    "Выбранный сетевой адаптер не найден. Обновите список адаптеров.",
                    "Selected network adapter was not found. Refresh the adapter list.");
                logs.Add($"[ERROR] {msg}");
                return new WindowsDohApplyResult(false, WindowsDohOperationOutcome.Failed, false, msg, adapterResults, logs);
            }

            var errors = new List<string>();
            if (!EnsureBackupSaved(beforeSnapshot, logs, out string? backupErr))
            {
                string msg = backupErr ?? LocalizationService.T("Не удалось создать резервную копию DNS.", "Failed to create DNS backup.");
                errors.Add(msg);
                adapterResults.Add(new AdapterDnsOperationResult(beforeSnapshot.InterfaceGuid, beforeSnapshot.Name, WindowsDohOperationOutcome.Failed, errors, beforeSnapshot, msg));
                return new WindowsDohApplyResult(false, WindowsDohOperationOutcome.Failed, false, msg, adapterResults, logs);
            }

            logs.Add($"[INFO] Целевой адаптер: «{beforeSnapshot.Name}» ({beforeSnapshot.Description}) [{beforeSnapshot.InterfaceGuid}]");
            logs.Add($"[INFO] Текущий IPv4 DNS: {beforeSnapshot.FormatIpv4Summary()}; IPv6 DNS: {beforeSnapshot.FormatIpv6Summary()}");

            bool anyTemplateOk = false;
            foreach (var ip in new[] { provider.PrimaryIp, provider.SecondaryIp })
            {
                bool setOk = RunCheckedCommand(
                    "netsh.exe",
                    $"dns set encryption server={ip} dohtemplate={provider.TemplateUrl} autoupgrade=yes udpfallback=no",
                    logs,
                    $"DoH set {ip}",
                    out string? setErr,
                    out _);

                if (setOk)
                {
                    anyTemplateOk = true;
                }
                else
                {
                    bool addOk = RunCheckedCommand(
                        "netsh.exe",
                        $"dns add encryption server={ip} dohtemplate={provider.TemplateUrl} autoupgrade=yes udpfallback=no",
                        logs,
                        $"DoH add {ip}",
                        out string? addErr,
                        out _);
                    if (addOk)
                    {
                        anyTemplateOk = true;
                        // Remove previous set error from final error list since fallback add succeeded.
                        logs.Add($"[INFO] [DoH] Для {ip} применён add после неуспешного set.");
                    }
                    else
                    {
                        errors.Add(addErr ?? setErr ?? $"Failed to configure DoH template for {ip}");
                    }
                }

                if (!TryClearInterfaceExplicitDohDisable(beforeSnapshot.InterfaceGuid, ip, isIpv6: false, logs, out string? regErr) && regErr != null)
                {
                    errors.Add(regErr);
                }
            }

            string ifaceSelectorV4 = FormatNetshInterfaceSelector(beforeSnapshot, isIpv6: false);
            bool primaryDnsSet = RunCheckedCommand(
                "netsh.exe",
                $"interface ipv4 set dnsservers name={ifaceSelectorV4} source=static address={provider.PrimaryIp} register=primary validate=no",
                logs,
                $"DNS set {beforeSnapshot.Name}",
                out string? setDnsErr,
                out _);
            if (!primaryDnsSet && setDnsErr != null)
                errors.Add(setDnsErr);

            bool secondaryDnsSet = RunCheckedCommand(
                "netsh.exe",
                $"interface ipv4 add dnsservers name={ifaceSelectorV4} address={provider.SecondaryIp} index=2 validate=no",
                logs,
                $"DNS add2 {beforeSnapshot.Name}",
                out string? addDnsErr,
                out _);
            if (!secondaryDnsSet && addDnsErr != null)
                errors.Add(addDnsErr);

            bool flushOk = RunCheckedCommand("ipconfig.exe", "/flushdns", logs, "DNS flush", out string? flushErr, out _);
            if (!flushOk && flushErr != null)
                errors.Add(flushErr);

            // Allow Dnscache a brief moment to commit interface DNS & DoH template state before factual readback.
            Thread.Sleep(200);

            bool netshPrimaryVerified = VerifyNetshDohTemplate(provider.PrimaryIp, provider.TemplateUrl, logs, out string? verifyErr1);
            bool netshSecondaryVerified = VerifyNetshDohTemplate(provider.SecondaryIp, provider.TemplateUrl, logs, out string? verifyErr2);
            if (!netshPrimaryVerified && verifyErr1 != null) errors.Add(verifyErr1);
            if (!netshSecondaryVerified && verifyErr2 != null) errors.Add(verifyErr2);

            var verifiedSnapshot = GetAdapterSnapshotByGuid(beforeSnapshot.InterfaceGuid);
            bool dnsMatches = verifiedSnapshot != null &&
                              !verifiedSnapshot.IsIpv4Dhcp &&
                              verifiedSnapshot.Ipv4StaticServers.Contains(provider.PrimaryIp, StringComparer.OrdinalIgnoreCase) &&
                              verifiedSnapshot.Ipv4StaticServers.Contains(provider.SecondaryIp, StringComparer.OrdinalIgnoreCase);

            bool dohVerifiedOnAdapter = verifiedSnapshot != null &&
                                        verifiedSnapshot.DohStatus.State == AdapterDohVerificationState.Active &&
                                        string.Equals(verifiedSnapshot.DohStatus.MatchedProviderId, provider.Id, StringComparison.OrdinalIgnoreCase) &&
                                        verifiedSnapshot.DohStatus.ServerStates
                                            .Where(s => !s.IsIpv6)
                                            .All(s => s.IsDohActive && !s.UdpFallbackAllowed);

            if (verifiedSnapshot != null)
            {
                logs.Add($"[VERIFY] «{verifiedSnapshot.Name}»: IPv4={verifiedSnapshot.FormatIpv4Summary()}; DoH={verifiedSnapshot.DohStatus.State} ({verifiedSnapshot.DohStatus.Summary})");
            }
            else
            {
                errors.Add(LocalizationService.T(
                    "Не удалось повторно прочитать состояние адаптера после применения.",
                    "Could not re-read adapter configuration after applying settings."));
            }

            if (!dnsMatches)
            {
                errors.Add(LocalizationService.T(
                    $"Фактические IPv4 DNS адаптера «{beforeSnapshot.Name}» не совпадают с {provider.PrimaryIp}, {provider.SecondaryIp}.",
                    $"Actual IPv4 DNS on '{beforeSnapshot.Name}' does not match {provider.PrimaryIp}, {provider.SecondaryIp}."));
            }

            if (!dohVerifiedOnAdapter)
            {
                errors.Add(LocalizationService.T(
                    $"Шифрование DoH ({provider.DisplayName}, udpfallback=no) не подтвердилось для адаптера «{beforeSnapshot.Name}».",
                    $"DoH encryption ({provider.DisplayName}, udpfallback=no) could not be confirmed on '{beforeSnapshot.Name}'."));
            }

            WindowsDohOperationOutcome outcome;
            string summary;
            if (errors.Count == 0 && dnsMatches && dohVerifiedOnAdapter && netshPrimaryVerified && netshSecondaryVerified)
            {
                outcome = WindowsDohOperationOutcome.Success;
                summary = LocalizationService.T(
                    $"DoH включён и подтверждён для «{beforeSnapshot.Name}»: {provider.DisplayName} (udpfallback=no).",
                    $"DoH enabled and verified for '{beforeSnapshot.Name}': {provider.DisplayName} (udpfallback=no).");
                logs.Add($"[FIX] {summary}");
            }
            else if (primaryDnsSet || secondaryDnsSet || anyTemplateOk ||
                     (verifiedSnapshot != null && verifiedSnapshot.Ipv4StaticServers.Contains(provider.PrimaryIp, StringComparer.OrdinalIgnoreCase)))
            {
                outcome = WindowsDohOperationOutcome.PartialSuccess;
                summary = LocalizationService.T(
                    $"Частичный успех для «{beforeSnapshot.Name}»: ошибок — {errors.Count}. Проверьте детали ниже.",
                    $"Partial success for '{beforeSnapshot.Name}': {errors.Count} error(s). Check details below.");
                logs.Add($"[WARN] {summary}");
            }
            else
            {
                outcome = WindowsDohOperationOutcome.Failed;
                summary = LocalizationService.T(
                    $"Не удалось применить DoH для «{beforeSnapshot.Name}»: ошибок — {errors.Count}.",
                    $"Failed to apply DoH for '{beforeSnapshot.Name}': {errors.Count} error(s).");
                logs.Add($"[ERROR] {summary}");
            }

            ZapretService.Log($"[DNS DOH APPLY] adapter='{beforeSnapshot.Name}' provider={provider.Id} outcome={outcome} errors={errors.Count}");
            adapterResults.Add(new AdapterDnsOperationResult(beforeSnapshot.InterfaceGuid, beforeSnapshot.Name, outcome, errors, verifiedSnapshot, summary));
            return new WindowsDohApplyResult(outcome == WindowsDohOperationOutcome.Success, outcome, false, summary, adapterResults, logs);
        });
    }

    public static Task<WindowsDohApplyResult> RestorePreviousDnsAsync(string interfaceGuid)
    {
        return Task.Run(() =>
        {
            var logs = new List<string>();
            var adapterResults = new List<AdapterDnsOperationResult>();

            if (!Program.IsAdministrator())
            {
                string msg = LocalizationService.T(
                    "Для восстановления DNS требуются права администратора.",
                    "Administrator rights are required to restore DNS.");
                logs.Add($"[ERROR] {msg}");
                return new WindowsDohApplyResult(false, WindowsDohOperationOutcome.Failed, false, msg, adapterResults, logs);
            }

            string normalizedGuid = NormalizeInterfaceGuid(interfaceGuid);
            var backup = GetAdapterBackup(normalizedGuid);
            if (backup == null)
            {
                string msg = LocalizationService.T(
                    "Сохранённая резервная копия для выбранного адаптера отсутствует.",
                    "No saved backup exists for the selected adapter.");
                logs.Add($"[WARN] {msg}");
                return new WindowsDohApplyResult(false, WindowsDohOperationOutcome.Failed, false, msg, adapterResults, logs);
            }

            var current = GetAdapterSnapshotByGuid(normalizedGuid);
            string adapterName = current?.Name ?? backup.AdapterName;
            string escapedAdapter = adapterName.Replace("\"", "");
            string ifaceSelectorV4 = current != null ? FormatNetshInterfaceSelector(current, isIpv6: false) : $"\"{escapedAdapter}\"";
            string ifaceSelectorV6 = current != null ? FormatNetshInterfaceSelector(current, isIpv6: true) : $"\"{escapedAdapter}\"";
            var errors = new List<string>();
            bool anyApplied = false;

            logs.Add($"[INFO] Восстановление исходных DNS для «{adapterName}»: {backup.FormatSummary()}");

            // Restore IPv4
            if (backup.Ipv4WasDhcp)
            {
                bool ok = RunCheckedCommand(
                    "netsh.exe",
                    $"interface ipv4 set dnsservers name={ifaceSelectorV4} source=dhcp",
                    logs,
                    $"DNSv4 restore DHCP {adapterName}",
                    out string? err,
                    out _);
                if (ok) anyApplied = true;
                else if (err != null) errors.Add(err);
            }
            else if (backup.Ipv4StaticServers.Count > 0)
            {
                bool ok = RunCheckedCommand(
                    "netsh.exe",
                    $"interface ipv4 set dnsservers name={ifaceSelectorV4} source=static address={backup.Ipv4StaticServers[0]} register=primary validate=no",
                    logs,
                    $"DNSv4 restore static1 {adapterName}",
                    out string? err1,
                    out _);
                if (ok) anyApplied = true;
                else if (err1 != null) errors.Add(err1);

                for (int i = 1; i < backup.Ipv4StaticServers.Count; i++)
                {
                    bool okN = RunCheckedCommand(
                        "netsh.exe",
                        $"interface ipv4 add dnsservers name={ifaceSelectorV4} address={backup.Ipv4StaticServers[i]} index={i + 1} validate=no",
                        logs,
                        $"DNSv4 restore static{i + 1} {adapterName}",
                        out string? errN,
                        out _);
                    if (okN) anyApplied = true;
                    else if (errN != null) errors.Add(errN);
                }
            }
            else
            {
                bool ok = RunCheckedCommand(
                    "netsh.exe",
                    $"interface ipv4 set dnsservers name={ifaceSelectorV4} source=dhcp",
                    logs,
                    $"DNSv4 restore clear {adapterName}",
                    out string? err,
                    out _);
                if (ok) anyApplied = true;
                else if (err != null) errors.Add(err);
            }

            // Restore IPv6
            if (!backup.Ipv6WasDhcp && backup.Ipv6StaticServers.Count > 0)
            {
                bool ok6 = RunCheckedCommand(
                    "netsh.exe",
                    $"interface ipv6 set dnsservers name={ifaceSelectorV6} source=static address={backup.Ipv6StaticServers[0]} register=primary validate=no",
                    logs,
                    $"DNSv6 restore static1 {adapterName}",
                    out string? err6,
                    out _);
                if (ok6) anyApplied = true;
                else if (err6 != null) errors.Add(err6);

                for (int i = 1; i < backup.Ipv6StaticServers.Count; i++)
                {
                    bool ok6N = RunCheckedCommand(
                        "netsh.exe",
                        $"interface ipv6 add dnsservers name={ifaceSelectorV6} address={backup.Ipv6StaticServers[i]} index={i + 1} validate=no",
                        logs,
                        $"DNSv6 restore static{i + 1} {adapterName}",
                        out string? err6N,
                        out _);
                    if (ok6N) anyApplied = true;
                    else if (err6N != null) errors.Add(err6N);
                }
            }
            else if (backup.Ipv6WasDhcp && current != null && !current.IsIpv6Dhcp)
            {
                bool ok6 = RunCheckedCommand(
                    "netsh.exe",
                    $"interface ipv6 set dnsservers name={ifaceSelectorV6} source=dhcp",
                    logs,
                    $"DNSv6 restore DHCP {adapterName}",
                    out string? err6,
                    out _);
                if (ok6) anyApplied = true;
                else if (err6 != null) errors.Add(err6);
            }

            bool flushOk = RunCheckedCommand("ipconfig.exe", "/flushdns", logs, "DNS flush", out string? flushErr, out _);
            if (!flushOk && flushErr != null)
                errors.Add(flushErr);

            Thread.Sleep(200);
            var verified = GetAdapterSnapshotByGuid(normalizedGuid);
            bool ipv4Matches = verified != null &&
                               verified.IsIpv4Dhcp == backup.Ipv4WasDhcp &&
                               (backup.Ipv4WasDhcp || ListsEqualIgnoreCase(verified.Ipv4StaticServers, backup.Ipv4StaticServers));
            bool ipv6Matches = verified != null &&
                               verified.IsIpv6Dhcp == backup.Ipv6WasDhcp &&
                               (backup.Ipv6WasDhcp || ListsEqualIgnoreCase(verified.Ipv6StaticServers, backup.Ipv6StaticServers));

            if (verified != null)
            {
                logs.Add($"[VERIFY] «{verified.Name}»: IPv4={verified.FormatIpv4Summary()}; IPv6={verified.FormatIpv6Summary()}");
            }
            else
            {
                errors.Add(LocalizationService.T(
                    "Не удалось повторно прочитать настройки адаптера после восстановления.",
                    "Could not re-read adapter settings after restore."));
            }

            if (!ipv4Matches)
            {
                errors.Add(LocalizationService.T(
                    $"Фактические IPv4 DNS не совпадают с резервной копией ({backup.FormatIpv4Summary()}).",
                    $"Actual IPv4 DNS does not match backup ({backup.FormatIpv4Summary()})."));
            }
            if (!ipv6Matches)
            {
                errors.Add(LocalizationService.T(
                    $"Фактические IPv6 DNS не совпадают с резервной копией ({backup.FormatIpv6Summary()}).",
                    $"Actual IPv6 DNS does not match backup ({backup.FormatIpv6Summary()})."));
            }

            WindowsDohOperationOutcome outcome;
            string summary;
            if (errors.Count == 0 && ipv4Matches && ipv6Matches)
            {
                ClearAdapterBackup(normalizedGuid);
                outcome = WindowsDohOperationOutcome.Success;
                summary = LocalizationService.T(
                    $"Предыдущие DNS восстановлены для «{adapterName}» ({backup.FormatSummary()}).",
                    $"Previous DNS restored for '{adapterName}' ({backup.FormatSummary()}).");
                logs.Add($"[FIX] {summary}");
            }
            else if (anyApplied)
            {
                outcome = WindowsDohOperationOutcome.PartialSuccess;
                summary = LocalizationService.T(
                    $"Частичное восстановление для «{adapterName}»: ошибок — {errors.Count}. Резервная копия сохранена.",
                    $"Partial restore for '{adapterName}': {errors.Count} error(s). Backup preserved.");
                logs.Add($"[WARN] {summary}");
            }
            else
            {
                outcome = WindowsDohOperationOutcome.Failed;
                summary = LocalizationService.T(
                    $"Не удалось восстановить DNS для «{adapterName}»: ошибок — {errors.Count}. Резервная копия сохранена.",
                    $"Failed to restore DNS for '{adapterName}': {errors.Count} error(s). Backup preserved.");
                logs.Add($"[ERROR] {summary}");
            }

            ZapretService.Log($"[DNS RESTORE] adapter='{adapterName}' outcome={outcome} errors={errors.Count}");
            adapterResults.Add(new AdapterDnsOperationResult(normalizedGuid, adapterName, outcome, errors, verified, summary));
            return new WindowsDohApplyResult(outcome == WindowsDohOperationOutcome.Success, outcome, false, summary, adapterResults, logs);
        });
    }

    public static Task<WindowsDohApplyResult> ResetDnsToDhcpAsync(string interfaceGuid)
    {
        return Task.Run(() =>
        {
            var logs = new List<string>();
            var adapterResults = new List<AdapterDnsOperationResult>();

            if (!Program.IsAdministrator())
            {
                string msg = LocalizationService.T(
                    "Для сброса DNS требуются права администратора.",
                    "Administrator rights are required to reset DNS.");
                logs.Add($"[ERROR] {msg}");
                return new WindowsDohApplyResult(false, WindowsDohOperationOutcome.Failed, false, msg, adapterResults, logs);
            }

            string normalizedGuid = NormalizeInterfaceGuid(interfaceGuid);
            var beforeSnapshot = GetAdapterSnapshotByGuid(normalizedGuid);
            if (beforeSnapshot == null)
            {
                string msg = LocalizationService.T(
                    "Выбранный сетевой адаптер не найден. Обновите список адаптеров.",
                    "Selected network adapter was not found. Refresh the adapter list.");
                logs.Add($"[ERROR] {msg}");
                return new WindowsDohApplyResult(false, WindowsDohOperationOutcome.Failed, false, msg, adapterResults, logs);
            }

            var errors = new List<string>();
            if (!EnsureBackupSaved(beforeSnapshot, logs, out string? backupErr) && backupErr != null)
            {
                errors.Add(backupErr);
                adapterResults.Add(new AdapterDnsOperationResult(beforeSnapshot.InterfaceGuid, beforeSnapshot.Name, WindowsDohOperationOutcome.Failed, errors, beforeSnapshot, backupErr));
                return new WindowsDohApplyResult(false, WindowsDohOperationOutcome.Failed, false, backupErr, adapterResults, logs);
            }

            string ifaceSelectorV4 = FormatNetshInterfaceSelector(beforeSnapshot, isIpv6: false);
            bool v4Ok = RunCheckedCommand(
                "netsh.exe",
                $"interface ipv4 set dnsservers name={ifaceSelectorV4} source=dhcp",
                logs,
                $"DNSv4 DHCP {beforeSnapshot.Name}",
                out string? v4Err,
                out _);
            if (!v4Ok && v4Err != null)
                errors.Add(v4Err);

            bool v6ResetNeeded = !beforeSnapshot.IsIpv6Dhcp;
            bool v6Ok = true;
            if (v6ResetNeeded)
            {
                string ifaceSelectorV6 = FormatNetshInterfaceSelector(beforeSnapshot, isIpv6: true);
                v6Ok = RunCheckedCommand(
                    "netsh.exe",
                    $"interface ipv6 set dnsservers name={ifaceSelectorV6} source=dhcp",
                    logs,
                    $"DNSv6 DHCP {beforeSnapshot.Name}",
                    out string? v6Err,
                    out _);
                if (!v6Ok && v6Err != null)
                    errors.Add(v6Err);
            }

            bool flushOk = RunCheckedCommand("ipconfig.exe", "/flushdns", logs, "DNS flush", out string? flushErr, out _);
            if (!flushOk && flushErr != null)
                errors.Add(flushErr);

            Thread.Sleep(200);
            var verified = GetAdapterSnapshotByGuid(beforeSnapshot.InterfaceGuid);
            bool v4Verified = verified != null && verified.IsIpv4Dhcp;
            bool v6Verified = verified != null && (!v6ResetNeeded || verified.IsIpv6Dhcp);

            if (verified != null)
            {
                logs.Add($"[VERIFY] «{verified.Name}»: IPv4={verified.FormatIpv4Summary()}; IPv6={verified.FormatIpv6Summary()}");
            }
            else
            {
                errors.Add(LocalizationService.T(
                    "Не удалось повторно прочитать настройки адаптера после сброса.",
                    "Could not re-read adapter settings after DHCP reset."));
            }

            if (!v4Verified)
            {
                errors.Add(LocalizationService.T(
                    $"Адаптер «{beforeSnapshot.Name}» не перешёл в режим IPv4 DHCP.",
                    $"Adapter '{beforeSnapshot.Name}' did not switch to IPv4 DHCP."));
            }
            if (!v6Verified)
            {
                errors.Add(LocalizationService.T(
                    $"Адаптер «{beforeSnapshot.Name}» не перешёл в режим IPv6 DHCP.",
                    $"Adapter '{beforeSnapshot.Name}' did not switch to IPv6 DHCP."));
            }

            WindowsDohOperationOutcome outcome;
            string summary;
            if (errors.Count == 0 && v4Verified && v6Verified)
            {
                outcome = WindowsDohOperationOutcome.Success;
                summary = LocalizationService.T(
                    $"DNS сброшен на DHCP для «{beforeSnapshot.Name}».",
                    $"DNS reset to DHCP for '{beforeSnapshot.Name}'.");
                logs.Add($"[FIX] {summary}");
            }
            else if (v4Ok || (v6ResetNeeded && v6Ok) || v4Verified)
            {
                outcome = WindowsDohOperationOutcome.PartialSuccess;
                summary = LocalizationService.T(
                    $"Частичный сброс DNS для «{beforeSnapshot.Name}»: ошибок — {errors.Count}.",
                    $"Partial DNS reset for '{beforeSnapshot.Name}': {errors.Count} error(s).");
                logs.Add($"[WARN] {summary}");
            }
            else
            {
                outcome = WindowsDohOperationOutcome.Failed;
                summary = LocalizationService.T(
                    $"Не удалось сбросить DNS на DHCP для «{beforeSnapshot.Name}»: ошибок — {errors.Count}.",
                    $"Failed to reset DNS to DHCP for '{beforeSnapshot.Name}': {errors.Count} error(s).");
                logs.Add($"[ERROR] {summary}");
            }

            ZapretService.Log($"[DNS RESET DHCP] adapter='{beforeSnapshot.Name}' outcome={outcome} errors={errors.Count}");
            adapterResults.Add(new AdapterDnsOperationResult(beforeSnapshot.InterfaceGuid, beforeSnapshot.Name, outcome, errors, verified, summary));
            return new WindowsDohApplyResult(outcome == WindowsDohOperationOutcome.Success, outcome, false, summary, adapterResults, logs);
        });
    }

    private static bool VerifyNetshDohTemplate(string serverIp, string expectedTemplateUrl, List<string> logs, out string? error)
    {
        error = null;
        bool ok = RunCheckedCommand(
            "netsh.exe",
            $"dns show encryption server={serverIp}",
            logs,
            $"DoH verify {serverIp}",
            out string? cmdErr,
            out string output);
        if (!ok)
        {
            error = cmdErr;
            return false;
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            error = LocalizationService.T(
                $"Шаблон DoH для {serverIp} отсутствует в netsh dns show encryption.",
                $"DoH template for {serverIp} is missing in netsh dns show encryption.");
            logs.Add($"[ERROR] [DoH verify {serverIp}] {error}");
            return false;
        }

        bool templateMatch = output.Contains(expectedTemplateUrl, StringComparison.OrdinalIgnoreCase);
        bool autoUpgradeYes = RegexHasLineValue(output, "Auto-upgrade", "Автоматическ", "yes", "да");
        bool udpFallbackNo = RegexHasLineValue(output, "UDP-fallback", "Резервный UDP", "no", "нет");

        // Cross-check registry DohWellKnownServers in case localized Windows netsh wording differs.
        if (!templateMatch || !autoUpgradeYes || !udpFallbackNo)
        {
            var (found, wkFlags, wkTemplate) = ReadWellKnownDohServer(serverIp);
            if (found)
            {
                bool regTemplateMatch = !string.IsNullOrWhiteSpace(wkTemplate) &&
                                        wkTemplate.Equals(expectedTemplateUrl, StringComparison.OrdinalIgnoreCase);
                bool regAutoUpgrade = (wkFlags & WellKnownFlagAutoUpgrade) != 0;
                bool regUdpFallbackNo = (wkFlags & WellKnownFlagUdpFallback) == 0;
                if (regTemplateMatch && regAutoUpgrade && regUdpFallbackNo)
                {
                    logs.Add($"[DoH verify {serverIp}] Confirmed via DohWellKnownServers registry (Flags={wkFlags}).");
                    return true;
                }
            }
        }

        if (!templateMatch || !autoUpgradeYes || !udpFallbackNo)
        {
            error = LocalizationService.T(
                $"Несовпадение DoH-профиля {serverIp}: template={templateMatch}, auto-upgrade={autoUpgradeYes}, udp-fallback=no:{udpFallbackNo}.",
                $"DoH profile mismatch for {serverIp}: template={templateMatch}, auto-upgrade={autoUpgradeYes}, udp-fallback=no:{udpFallbackNo}.");
            logs.Add($"[WARN] [DoH verify {serverIp}] {error}");
            return false;
        }

        return true;
    }

    private static bool ListsEqualIgnoreCase(List<string> a, List<string> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private static bool RegexHasLineValue(string output, string enKey, string ruKey, string enExpected, string ruExpected)
    {
        foreach (var raw in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.IndexOf(enKey, StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf(ruKey, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }
            int colon = line.IndexOf(':');
            string val = colon >= 0 ? line.Substring(colon + 1).Trim() : line;
            if (val.Equals(enExpected, StringComparison.OrdinalIgnoreCase) ||
                val.Equals(ruExpected, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "OK";
        var line = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return string.IsNullOrWhiteSpace(line) ? "OK" : line;
    }
}
