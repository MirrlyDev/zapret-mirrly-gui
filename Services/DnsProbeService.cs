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

public sealed record WindowsDohApplyResult(
    bool Success,
    bool RequiresWindows11,
    string Summary,
    List<string> Logs);

public static class DnsProbeService
{
    private const int ProbeTimeoutMs = 2500;
    private static readonly string[] TestDomains = { "youtube.com", "discord.com" };
    private static readonly string[] UdpTestServers = { "8.8.8.8", "1.1.1.1" };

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

        // 3. Probe DoH providers from Flowseal list-general.txt via bootstrap IP (isolated from proxy & poisoned UDP/53).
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

    public static List<string> GetActivePhysicalAdapterNames()
    {
        var names = new List<string>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is not (
                    NetworkInterfaceType.Ethernet or
                    NetworkInterfaceType.Wireless80211 or
                    NetworkInterfaceType.GigabitEthernet or
                    NetworkInterfaceType.FastEthernetFx or
                    NetworkInterfaceType.FastEthernetT))
                {
                    continue;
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
                    desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                bool hasIpv4Gateway = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));
                if (!hasIpv4Gateway) continue;

                names.Add(nic.Name);
            }
            catch { }
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static Task<WindowsDohApplyResult> EnableWindowsDohAsync(string providerId)
    {
        return Task.Run(() =>
        {
            var provider = GetProvider(providerId);
            var logs = new List<string>();

            if (!IsWindows11OrNewer)
            {
                string msg = LocalizationService.T(
                    $"Встроенный системный DoH доступен только в Windows 11. В браузере укажите шаблон: {provider.TemplateUrl}",
                    $"Native system DoH requires Windows 11. In your browser, set template: {provider.TemplateUrl}");
                logs.Add($"[INFO] {msg}");
                return new WindowsDohApplyResult(false, true, msg, logs);
            }

            if (!Program.IsAdministrator())
            {
                string msg = LocalizationService.T(
                    "Для настройки системного DoH требуются права администратора.",
                    "Administrator rights are required to configure system DoH.");
                logs.Add($"[ERROR] {msg}");
                return new WindowsDohApplyResult(false, false, msg, logs);
            }

            var adapters = GetActivePhysicalAdapterNames();
            if (adapters.Count == 0)
            {
                string msg = LocalizationService.T(
                    "Активный физический сетевой адаптер (Ethernet/Wi-Fi) не найден.",
                    "No active physical network adapter (Ethernet/Wi-Fi) found.");
                logs.Add($"[ERROR] {msg}");
                return new WindowsDohApplyResult(false, false, msg, logs);
            }

            // Register DoH encryption templates with udpfallback=no to prevent silent downgrade to spoofed UDP/53.
            foreach (var ip in new[] { provider.PrimaryIp, provider.SecondaryIp })
            {
                string setRes = ZapretService.ExecuteCommand(
                    "netsh.exe",
                    $"dns set encryption server={ip} dohtemplate={provider.TemplateUrl} autoupgrade=yes udpfallback=no");
                bool setOk = string.IsNullOrWhiteSpace(setRes) ||
                             setRes.Trim().Equals("Ok.", StringComparison.OrdinalIgnoreCase) ||
                             setRes.Trim().Equals("ОК.", StringComparison.OrdinalIgnoreCase) ||
                             setRes.Trim().Equals("OK", StringComparison.OrdinalIgnoreCase);
                if (!setOk)
                {
                    string addRes = ZapretService.ExecuteCommand(
                        "netsh.exe",
                        $"dns add encryption server={ip} dohtemplate={provider.TemplateUrl} autoupgrade=yes udpfallback=no");
                    logs.Add($"[DoH] add {ip}: {FirstLine(addRes)}");
                }
                else
                {
                    logs.Add($"[DoH] set {ip}: {FirstLine(setRes)}");
                }
            }

            foreach (var adapter in adapters)
            {
                string escapedAdapter = adapter.Replace("\"", "");
                string r1 = ZapretService.ExecuteCommand(
                    "netsh.exe",
                    $"interface ipv4 set dnsservers name=\"{escapedAdapter}\" source=static address={provider.PrimaryIp} register=primary validate=no");
                string r2 = ZapretService.ExecuteCommand(
                    "netsh.exe",
                    $"interface ipv4 add dnsservers name=\"{escapedAdapter}\" address={provider.SecondaryIp} index=2 validate=no");
                logs.Add($"[DNS] {adapter}: {provider.PrimaryIp} / {provider.SecondaryIp} ({FirstLine(r1)}; {FirstLine(r2)})");
            }

            ZapretService.ExecuteCommand("ipconfig.exe", "/flushdns");
            string verifyShow = ZapretService.ExecuteCommand("netsh.exe", $"dns show encryption server={provider.PrimaryIp}");
            if (!string.IsNullOrWhiteSpace(verifyShow))
            {
                logs.Add($"[DoH] verify {provider.PrimaryIp}: {string.Join(" | ", verifyShow.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()))}");
            }

            bool verified = SystemDiagnosticsService.CheckWindowsDohEnabled();
            bool templateConfirmed = verifyShow.Contains(provider.TemplateUrl, StringComparison.OrdinalIgnoreCase) &&
                                     RegexHasAutoUpgradeYes(verifyShow);
            bool ok = verified || templateConfirmed;
            logs.Add(ok
                ? $"[FIX] Системный DoH ({provider.DisplayName}) включён и подтверждён ({(verified ? "DohFlags" : "netsh")})."
                : $"[WARN] Шаблоны DoH записаны, но автообновление DoH не подтвердилось. Перепроверьте «Параметры -> Сеть -> DNS».");

            string summary = ok
                ? LocalizationService.T(
                    $"Включён системный DoH: {provider.DisplayName} (udpfallback=no).",
                    $"Enabled system DoH: {provider.DisplayName} (udpfallback=no).")
                : LocalizationService.T(
                    $"Команды DoH применены ({provider.DisplayName}), требуется проверка в параметрах Windows.",
                    $"DoH commands applied ({provider.DisplayName}); verify in Windows Settings.");

            return new WindowsDohApplyResult(ok, false, summary, logs);
        });
    }

    public static Task<WindowsDohApplyResult> ResetDnsToDhcpAsync()
    {
        return Task.Run(() =>
        {
            var logs = new List<string>();
            if (!Program.IsAdministrator())
            {
                string msg = LocalizationService.T(
                    "Для сброса DNS требуются права администратора.",
                    "Administrator rights are required to reset DNS.");
                logs.Add($"[ERROR] {msg}");
                return new WindowsDohApplyResult(false, false, msg, logs);
            }

            var adapters = GetActivePhysicalAdapterNames();
            if (adapters.Count == 0)
            {
                string msg = LocalizationService.T(
                    "Активный физический сетевой адаптер не найден.",
                    "No active physical network adapter found.");
                logs.Add($"[ERROR] {msg}");
                return new WindowsDohApplyResult(false, false, msg, logs);
            }

            foreach (var adapter in adapters)
            {
                string escapedAdapter = adapter.Replace("\"", "");
                string r = ZapretService.ExecuteCommand(
                    "netsh.exe",
                    $"interface ipv4 set dnsservers name=\"{escapedAdapter}\" source=dhcp");
                logs.Add($"[DNS] {adapter} -> DHCP ({FirstLine(r)})");
            }

            ZapretService.ExecuteCommand("ipconfig.exe", "/flushdns");
            string summary = LocalizationService.T(
                $"DNS сброшен на DHCP для: {string.Join(", ", adapters)}.",
                $"DNS reset to DHCP for: {string.Join(", ", adapters)}.");
            logs.Add($"[FIX] {summary}");
            return new WindowsDohApplyResult(true, false, summary, logs);
        });
    }

    private static bool RegexHasAutoUpgradeYes(string output)
    {
        foreach (var raw in output.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.IndexOf("Auto-upgrade", StringComparison.OrdinalIgnoreCase) < 0 &&
                line.IndexOf("Автоматическ", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }
            int colon = line.IndexOf(':');
            string val = colon >= 0 ? line.Substring(colon + 1).Trim() : line;
            if (val.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                val.Equals("да", StringComparison.OrdinalIgnoreCase))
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
