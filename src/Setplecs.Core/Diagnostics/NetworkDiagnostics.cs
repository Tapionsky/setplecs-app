using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Setplecs.Core.Diagnostics;

/// <summary>Result of a step. The indicators are kept as they are: they are not turned into generic failures.</summary>
public enum StepOutcome
{
    Ok,
    /// <summary>No reply (e.g. ICMP without echo). It does not mean that the device is off.</summary>
    NoResponse,
    Refused,
    Timeout,
    Failed,
    Skipped,
    NotChecked,
    Cancelled,
    Unavailable,
}

public sealed record DiagStep(
    string Name, DateTimeOffset Started, TimeSpan Duration, StepOutcome Outcome, string Summary,
    IReadOnlyList<string> Evidence, string? OriginText = null)
{
    public string Origin => OriginText ?? L.T("This PC");

    public static string OutcomeText(StepOutcome o) => o switch
    {
        StepOutcome.Ok => L.T("OK"),
        StepOutcome.NoResponse => L.T("No reply"),
        StepOutcome.Refused => L.T("Refused"),
        StepOutcome.Timeout => L.T("Timeout"),
        StepOutcome.Failed => "Error",
        StepOutcome.Skipped => L.T("Skipped"),
        StepOutcome.NotChecked => L.T("Not checked"),
        StepOutcome.Cancelled => L.T("Canceled"),
        StepOutcome.Unavailable => L.T("Not available"),
        _ => o.ToString(),
    };
}

public sealed record DnsResult(string Query, bool IsLiteral, IReadOnlyList<IPAddress> Addresses, IPAddress? Chosen, TimeSpan Duration, string? Error, bool Cancelled = false);

public enum TcpOutcome { Accepted, Refused, Timeout, Unreachable, DnsFailed, Cancelled, Error }
public sealed record TcpResult(string Host, int Port, IPAddress? Address, TcpOutcome Outcome, TimeSpan Duration, string? Detail, string? Banner = null);

public sealed record PingSample(int Sequence, IPAddress Address, IPStatus Status, long? RoundTripMs, DateTimeOffset At);

public sealed record AdapterInfo(string Name, string Description, string Type, string Status, IReadOnlyList<string> Addresses,
    IReadOnlyList<string> DnsServers, IReadOnlyList<string> Gateways, bool LooksLikeVpn);

public sealed record LocalContext(IReadOnlyList<AdapterInfo> Adapters, string? EffectiveSource, string? EffectiveAdapter, string? Note);

/// <summary>
/// Local network tests. They only observe: they do not attempt to authenticate or assess vulnerabilities.
/// TCP checks exclusively the requested host and port.
/// </summary>
public static class NetDiag
{
    private static readonly string[] VpnHints = ["vpn", "wireguard", "fortinet", "forticlient", "anyconnect", "globalprotect", "openvpn", "tap-windows", "wintun", "pangp", "zscaler", "tailscale", "utun", "ppp", "ipsec"];

    public static bool TryParseLiteral(string host, out IPAddress? address)
    {
        var h = host.Trim();
        if (h.StartsWith('[') && h.EndsWith(']')) h = h[1..^1];
        if (IPAddress.TryParse(h, out var a)) { address = a; return true; }
        address = null;
        return false;
    }

    public static async Task<DnsResult> ResolveAsync(string host, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (TryParseLiteral(host, out var literal))
            return new DnsResult(host, true, [literal!], literal, sw.Elapsed, null);
        try
        {
            var list = await Dns.GetHostAddressesAsync(host.Trim(), ct).ConfigureAwait(false);
            // The chosen address is the first one the connection would return (system order).
            return new DnsResult(host, false, list, list.FirstOrDefault(), sw.Elapsed, list.Length == 0 ? L.T("No addresses.") : null);
        }
        catch (OperationCanceledException) { return new DnsResult(host, false, [], null, sw.Elapsed, "Cancelado.", Cancelled: true); }
        catch (SocketException ex) { return new DnsResult(host, false, [], null, sw.Elapsed, DescribeSocket(ex.SocketErrorCode)); }
        catch (Exception ex) { return new DnsResult(host, false, [], null, sw.Elapsed, ex.Message); }
    }

    /// <summary>TCP connection to the given host:port. With <paramref name="readBanner"/> it reads at most one initial line (e.g. “SSH-2.0-…”), without sending anything.</summary>
    public static async Task<TcpResult> TcpAsync(string host, IPAddress? address, int port, TimeSpan timeout, bool readBanner = false, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        if (address is null)
        {
            var dns = await ResolveAsync(host, ct).ConfigureAwait(false);
            if (dns.Cancelled) return new TcpResult(host, port, null, TcpOutcome.Cancelled, sw.Elapsed, null);
            if (dns.Chosen is null) return new TcpResult(host, port, null, TcpOutcome.DnsFailed, sw.Elapsed, dns.Error);
            address = dns.Chosen;
        }
        using var sock = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await sock.ConnectAsync(new IPEndPoint(address, port), cts.Token).ConfigureAwait(false);
            var elapsed = sw.Elapsed;
            string? banner = null;
            if (readBanner)
            {
                try
                {
                    using var bcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    bcts.CancelAfter(TimeSpan.FromMilliseconds(Math.Min(1500, timeout.TotalMilliseconds)));
                    var buf = new byte[256];
                    var n = await sock.ReceiveAsync(buf, SocketFlags.None, bcts.Token).ConfigureAwait(false);
                    if (n > 0)
                    {
                        var text = Encoding.ASCII.GetString(buf, 0, n);
                        var line = text.Split('\n')[0].Trim('\r', ' ');
                        if (line.Length > 0 && line.All(c => c >= 0x20 && c < 0x7f)) banner = line.Length > 120 ? line[..120] : line;
                    }
                }
                catch { /* no banner: not an error */ }
            }
            return new TcpResult(host, port, address, TcpOutcome.Accepted, elapsed, null, banner);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new TcpResult(host, port, address, TcpOutcome.Cancelled, sw.Elapsed, null);
        }
        catch (OperationCanceledException)
        {
            return new TcpResult(host, port, address, TcpOutcome.Timeout, sw.Elapsed, L.F($"No reply in {timeout.TotalSeconds:0.#} s."));
        }
        catch (SocketException ex)
        {
            var o = ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => TcpOutcome.Refused,
                SocketError.TimedOut => TcpOutcome.Timeout,
                SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown => TcpOutcome.Unreachable,
                _ => TcpOutcome.Error,
            };
            return new TcpResult(host, port, address, o, sw.Elapsed, DescribeSocket(ex.SocketErrorCode));
        }
    }

    /// <summary>Sends ICMP echoes up to <paramref name="count"/> (0 = until canceled).</summary>
    public static async IAsyncEnumerable<PingSample> PingAsync(IPAddress address, int count, TimeSpan interval, TimeSpan timeout,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        using var ping = new Ping();
        var payload = new byte[32];
        for (var seq = 1; count == 0 || seq <= count; seq++)
        {
            if (ct.IsCancellationRequested) yield break;
            PingSample sample;
            try
            {
                var reply = await ping.SendPingAsync(address, timeout, payload, new PingOptions(64, true), ct).ConfigureAwait(false);
                sample = new PingSample(seq, address, reply.Status, reply.Status == IPStatus.Success ? reply.RoundtripTime : null, DateTimeOffset.Now);
            }
            catch (OperationCanceledException) { yield break; }
            catch (PingException) { sample = new PingSample(seq, address, IPStatus.Unknown, null, DateTimeOffset.Now); }
            yield return sample;
            if (count == 0 || seq < count)
            {
                try { await Task.Delay(interval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { yield break; }
            }
        }
    }

    public static LocalContext GetLocalContext(IPAddress? target)
    {
        var adapters = new List<AdapterInfo>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                IPInterfaceProperties? p = null;
                try { p = ni.GetIPProperties(); } catch { }
                var addrs = p?.UnicastAddresses.Select(u => $"{u.Address}/{u.PrefixLength}").ToList() ?? [];
                // Windows also lists NDIS/WFP filters (QoS, antivirus, Hyper-V…) and adapters without an address:
                // they play no part in the route and only add noise to the report.
                if (addrs.Count == 0) continue;
                List<string> dns = [];
                List<string> gw = [];
                try { dns = p?.DnsAddresses.Select(a => a.ToString()).ToList() ?? []; } catch { }
                try { gw = p?.GatewayAddresses.Select(g => g.Address.ToString()).ToList() ?? []; } catch { }
                var text = (ni.Name + " " + ni.Description).ToLowerInvariant();
                var vpn = ni.NetworkInterfaceType is NetworkInterfaceType.Ppp or NetworkInterfaceType.Tunnel || VpnHints.Any(text.Contains);
                adapters.Add(new AdapterInfo(ni.Name, ni.Description, ni.NetworkInterfaceType.ToString(), ni.OperationalStatus.ToString(), addrs, dns, gw, vpn));
            }
        }
        catch (Exception ex)
        {
            return new LocalContext(adapters, null, null, L.T("Not available: ") + ex.Message);
        }

        string? source = null, adapter = null, note = null;
        if (target != null)
        {
            try
            {
                // Source address the system would choose towards the destination (UDP connect sends no packets).
                using var s = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                s.Connect(new IPEndPoint(target, 9));
                if (s.LocalEndPoint is IPEndPoint lep)
                {
                    source = lep.Address.ToString();
                    adapter = adapters.FirstOrDefault(a => a.Addresses.Any(x => x.StartsWith(source + "/", StringComparison.Ordinal)))?.Name;
                    if (IPAddress.IsLoopback(lep.Address)) adapter = "loopback";
                }
            }
            catch (Exception ex) { note = L.T("Effective route not available: ") + ex.Message; }
        }
        return new LocalContext(adapters, source, adapter, note);
    }

    public static string DescribeSocket(SocketError e) => e switch
    {
        SocketError.HostNotFound => L.T("Name not found (NXDOMAIN)."),
        SocketError.TryAgain => L.T("The DNS server did not respond in time."),
        SocketError.NoData => L.T("The name exists but has no A/AAAA addresses."),
        SocketError.ConnectionRefused => L.T("Connection refused (port closed)."),
        SocketError.TimedOut => L.T("Time ran out."),
        SocketError.HostUnreachable => L.T("Device unreachable from this network."),
        SocketError.NetworkUnreachable => L.T("Network unreachable from this PC."),
        SocketError.NetworkDown => L.T("Local network down."),
        SocketError.AccessDenied => L.T("Access denied by the system."),
        _ => L.F($"Socket error {e}."),
    };
}

/// <summary>Staged diagnosis of an inventory destination.</summary>
public sealed class DiagnosisRunner
{
    public sealed record Request(string SpaceName, string AssetName, string Host, int Port, string Protocol, string? RouteText = null)
    {
        public string Route => RouteText ?? L.T("direct");
    }

    public static async Task<IReadOnlyList<DiagStep>> RunAsync(Request req, IProgress<DiagStep>? progress, CancellationToken ct)
    {
        var steps = new List<DiagStep>();
        void Add(DiagStep s) { steps.Add(s); progress?.Report(s); }
        bool Cancelled() => ct.IsCancellationRequested;

        // 1. DNS
        var t0 = DateTimeOffset.Now;
        var dns = await NetDiag.ResolveAsync(req.Host, ct).ConfigureAwait(false);
        if (dns.IsLiteral)
            Add(new DiagStep("DNS", t0, dns.Duration, StepOutcome.Skipped, L.F($"{req.Host} is an IP address: it does not need resolving."), []));
        else if (dns.Cancelled)
            Add(new DiagStep("DNS", t0, dns.Duration, StepOutcome.Cancelled, "Cancelado.", []));
        else if (dns.Chosen is null)
            Add(new DiagStep("DNS", t0, dns.Duration, StepOutcome.Failed, L.F($"{req.Host} was not resolved. {dns.Error}"), []));
        else
            Add(new DiagStep("DNS", t0, dns.Duration, StepOutcome.Ok,
                L.F($"{req.Host} → {string.Join(", ", dns.Addresses)}. Address chosen to connect: {dns.Chosen}."),
                dns.Addresses.Select(a => $"{(a.AddressFamily == AddressFamily.InterNetworkV6 ? "AAAA" : "A")} {a}").ToList()));

        // 2. Local context
        t0 = DateTimeOffset.Now;
        var sw = Stopwatch.StartNew();
        var ctx = NetDiag.GetLocalContext(dns.Chosen);
        var route = ctx.EffectiveSource is null ? L.T("Effective route: Not available.") : L.F($"Source {ctx.EffectiveSource} through {ctx.EffectiveAdapter ?? L.T("unidentified interface")}.");
        var vpn = ctx.Adapters.Where(a => a.LooksLikeVpn && a.Status == "Up").Select(a => a.Name).ToList();
        Add(new DiagStep(L.T("Local context"), t0, sw.Elapsed, StepOutcome.Ok,
            route + (vpn.Count > 0 ? L.F($" Possible active VPN: {string.Join(", ", vpn)}.") : L.T(" No active VPN identified.")),
            ctx.Adapters.Where(a => a.Status == "Up").Select(a => $"{a.Name} ({a.Type}) {string.Join(" ", a.Addresses)}; DNS {(a.DnsServers.Count == 0 ? "—" : string.Join(", ", a.DnsServers))}").ToList()));

        if (dns.Chosen is null || Cancelled())
        {
            var why = Cancelled() ? StepOutcome.Cancelled : StepOutcome.Skipped;
            Add(new DiagStep("Ping", DateTimeOffset.Now, TimeSpan.Zero, why, why == StepOutcome.Cancelled ? "Cancelado." : L.T("Skipped: there is no address."), []));
            Add(new DiagStep($"TCP {req.Port}", DateTimeOffset.Now, TimeSpan.Zero, why, why == StepOutcome.Cancelled ? "Cancelado." : L.T("Skipped: there is no address."), []));
            Add(new DiagStep(L.T("Authentication"), DateTimeOffset.Now, TimeSpan.Zero, StepOutcome.NotChecked, L.T("Not started."), []));
            return steps;
        }

        // 3. Ping (3 echoes)
        t0 = DateTimeOffset.Now;
        sw.Restart();
        var samples = new List<PingSample>();
        try
        {
            await foreach (var s in NetDiag.PingAsync(dns.Chosen, 3, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false))
                samples.Add(s);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        if (Cancelled())
            Add(new DiagStep("Ping", t0, sw.Elapsed, StepOutcome.Cancelled, "Cancelado.", []));
        else
        {
            var ok = samples.Where(s => s.Status == IPStatus.Success).ToList();
            var loss = samples.Count == 0 ? 100 : 100 * (samples.Count - ok.Count) / samples.Count;
            Add(new DiagStep("Ping", t0, sw.Elapsed, ok.Count > 0 ? StepOutcome.Ok : StepOutcome.NoResponse,
                ok.Count > 0 ? L.F($"{ok.Count}/{samples.Count} replies, average latency {ok.Average(s => s.RoundTripMs ?? 0):0} ms, loss {loss} %.")
                             : L.T("No ICMP reply. Many devices and firewalls do not answer ping; on its own this does not mean the device is off."),
                samples.Select(s => $"#{s.Sequence} {s.Status}{(s.RoundTripMs is { } r ? $" {r} ms" : "")}").ToList()));
        }

        // 4. TCP to the profile's port
        t0 = DateTimeOffset.Now;
        var tcp = Cancelled() ? new TcpResult(req.Host, req.Port, dns.Chosen, TcpOutcome.Cancelled, TimeSpan.Zero, null)
            : await NetDiag.TcpAsync(req.Host, dns.Chosen, req.Port, TimeSpan.FromSeconds(5), readBanner: req.Protocol is "SSH" or "SFTP", ct).ConfigureAwait(false);
        var tcpOutcome = tcp.Outcome switch
        {
            TcpOutcome.Accepted => StepOutcome.Ok,
            TcpOutcome.Refused => StepOutcome.Refused,
            TcpOutcome.Timeout => StepOutcome.Timeout,
            TcpOutcome.Cancelled => StepOutcome.Cancelled,
            _ => StepOutcome.Failed,
        };
        var tcpText = tcp.Outcome switch
        {
            TcpOutcome.Accepted => L.F($"Connection accepted at {tcp.Address}:{req.Port} ({tcp.Duration.TotalMilliseconds:0} ms).") + (tcp.Banner is { } b ? L.F($" Service identification: {b}.") : ""),
            TcpOutcome.Refused => L.F($"{tcp.Address}:{req.Port} refused the connection: the device responds but no service is listening or a firewall rejects it."),
            TcpOutcome.Timeout => L.F($"No reply from {tcp.Address}:{req.Port} in 5 s (filtered, routing or device off)."),
            TcpOutcome.Unreachable => L.F($"{tcp.Address} unreachable from this network. {tcp.Detail}"),
            TcpOutcome.Cancelled => "Cancelado.",
            _ => tcp.Detail ?? "Error.",
        };
        Add(new DiagStep($"TCP {req.Port}", t0, tcp.Duration, tcpOutcome, tcpText, []));

        // 5. Authentication: never attempted from diagnostics.
        Add(new DiagStep(L.T("Authentication"), DateTimeOffset.Now, TimeSpan.Zero, StepOutcome.NotChecked,
            tcp.Outcome == TcpOutcome.Accepted ? L.T("Not started. A port that accepts connections does not guarantee that authentication works.") : L.T("Not started."), []));
        return steps;
    }

    /// <summary>
    /// Adds the authentication result observed in a real session attempt (diagnostics never authenticates).
    /// It only applies if TCP answered in this run.
    /// </summary>
    public static IReadOnlyList<DiagStep> WithObservedAuthentication(IReadOnlyList<DiagStep> steps, string observation, DateTimeOffset at)
    {
        var tcp = steps.FirstOrDefault(s => s.Name.StartsWith("TCP", StringComparison.Ordinal));
        if (tcp?.Outcome != StepOutcome.Ok) return steps;
        var list = steps.Where(s => s.Name != L.T("Authentication")).ToList();
        list.Add(new DiagStep(L.T("Authentication"), at, TimeSpan.Zero, StepOutcome.Refused, observation, [], L.T("Session attempt in Setplecs")));
        return list;
    }

    /// <summary>Conclusion limited to what was observed.</summary>
    public static string Conclude(IReadOnlyList<DiagStep> steps)
    {
        var dns = steps.FirstOrDefault(s => s.Name == "DNS");
        var tcp = steps.FirstOrDefault(s => s.Name.StartsWith("TCP", StringComparison.Ordinal));
        if (steps.Any(s => s.Outcome == StepOutcome.Cancelled)) return L.T("Diagnostics canceled: no conclusions can be drawn from the incomplete steps.");
        if (dns?.Outcome == StepOutcome.Failed) return L.T("The name does not resolve from this PC. Check the name, DNS or VPN.");
        var auth = steps.LastOrDefault(s => s.Name == L.T("Authentication"));
        if (tcp?.Outcome == StepOutcome.Ok && auth?.Outcome == StepOutcome.Refused)
            return L.T("The service is reachable and rejected the credentials in the session: check the user, domain, password or authentication method.");
        return tcp?.Outcome switch
        {
            StepOutcome.Ok => L.T("The service accepts TCP connections from this PC. If the session fails, the problem is in the negotiation or authentication."),
            StepOutcome.Refused => L.T("The device responds but refuses the port: service stopped, different port or firewall."),
            StepOutcome.Timeout => L.T("The port does not respond from this PC: filtered, routing, VPN or device off. Authentication never started."),
            _ => L.T("A TCP connection to the destination could not be established."),
        };
    }

    public static string Report(Request req, IReadOnlyList<DiagStep> steps, bool redact)
    {
        var now = DateTimeOffset.Now;
        string R(string s)
        {
            if (!redact) return s;
            s = s.Replace(req.Host, L.T("‹destination›"), StringComparison.OrdinalIgnoreCase);
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\b\d{1,3}(\.\d{1,3}){3}\b", "‹IPv4›");
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\b([0-9a-f]{1,4}:){2,7}[0-9a-f]{0,4}\b", "‹IPv6›", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return s;
        }
        var sb = new StringBuilder();
        sb.AppendLine(L.T("Diagnostics report · Setplecs"));
        sb.AppendLine(L.F($"Date: {now:yyyy-MM-dd HH:mm:ss} (UTC{now:zzz}, {TimeZoneInfo.Local.Id})"));
        sb.AppendLine(L.F($"Customer: {(redact ? L.T("‹customer›") : req.SpaceName)} · Device: {(redact ? L.T("‹device›") : req.AssetName)}"));
        sb.AppendLine(L.F($"Source: this PC ({(redact ? L.T("‹local PC›") : Environment.MachineName)}) · Route: {req.Route}"));
        sb.AppendLine(L.F($"Destination: {R(req.Host)} · Port {req.Port} · {req.Protocol}"));
        sb.AppendLine();
        foreach (var s in steps)
        {
            sb.AppendLine(L.F($"[{s.Started:HH:mm:ss}] {s.Name} — {DiagStep.OutcomeText(s.Outcome)} ({s.Duration.TotalMilliseconds:0} ms) · source: {s.Origin}"));
            sb.AppendLine("    " + R(s.Summary));
            foreach (var e in s.Evidence) sb.AppendLine("    · " + R(e));
        }
        sb.AppendLine();
        sb.AppendLine(L.T("Conclusion: ") + Conclude(steps));
        sb.AppendLine(L.T("The report contains no console content or secrets."));
        return sb.ToString();
    }
}
