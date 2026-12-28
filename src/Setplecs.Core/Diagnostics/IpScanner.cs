using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Setplecs.Core.Diagnostics;

public sealed record Ipv4Range(IPAddress Network, int Prefix)
{
    /// <summary>V1 limit: up to /20 (4094 usable addresses) per scan.</summary>
    public const int MinPrefix = 20;

    public uint First => ToUInt(Network) & Mask;
    public uint Mask => Prefix == 0 ? 0 : uint.MaxValue << (32 - Prefix);
    public long Size => 1L << (32 - Prefix);

    /// <summary>Addresses to probe (without network or broadcast, except /31 and /32).</summary>
    public IEnumerable<IPAddress> Hosts()
    {
        if (Prefix >= 31) { for (long i = 0; i < Size; i++) yield return FromUInt((uint)(First + i)); yield break; }
        for (long i = 1; i < Size - 1; i++) yield return FromUInt((uint)(First + i));
    }
    public int HostCount => Prefix >= 31 ? (int)Size : (int)Math.Max(0, Size - 2);

    public override string ToString() => $"{FromUInt(First)}/{Prefix}";

    public static bool TryParse(string text, out Ipv4Range? range, out string? error)
    {
        range = null; error = null;
        var t = text.Trim();
        var parts = t.Split('/');
        if (parts.Length is < 1 or > 2 || !IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        { error = L.T("Type an IPv4 network with its prefix, for example 192.168.10.0/24."); return false; }
        var prefix = 32;
        if (parts.Length == 2 && (!int.TryParse(parts[1], out prefix) || prefix is < 0 or > 32))
        { error = L.T("The prefix must be between /0 and /32."); return false; }
        if (prefix < MinPrefix)
        { error = L.F($"The scanner supports /{MinPrefix} networks or smaller ({(1 << (32 - MinPrefix)) - 2} addresses). Split the network into ranges."); return false; }
        range = new Ipv4Range(ip, prefix);
        return true;
    }

    internal static uint ToUInt(IPAddress a) { var b = a.GetAddressBytes(); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
    internal static IPAddress FromUInt(uint v) => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
}

public sealed record LocalSubnet(string Adapter, IPAddress Address, int Prefix, Ipv4Range Range)
{
    public override string ToString() => $"{Range} · {Adapter} ({Address})";
}

public sealed record ScanPortObservation(int Port, TcpOutcome Outcome, string? Banner);

public sealed record ScanHit(IPAddress Address, string? Name, IReadOnlyList<ScanPortObservation> Ports, bool PingReply, DateTimeOffset At)
{
    public IEnumerable<int> OpenPorts => Ports.Where(p => p.Outcome == TcpOutcome.Accepted).Select(p => p.Port);

    /// <summary>Service hint. “(suggested)” when it is only inferred from the port number.</summary>
    public string ServiceHint
    {
        get
        {
            var hints = new List<string>();
            foreach (var p in Ports.Where(p => p.Outcome == TcpOutcome.Accepted))
            {
                if (p.Banner is { } b && b.StartsWith("SSH-", StringComparison.Ordinal)) { hints.Add($"SSH ({b})"); continue; }
                hints.Add(p.Port switch
                {
                    22 => L.T("SSH (suggested)"),
                    3389 => L.T("RDP (suggested)"),
                    443 => L.T("HTTPS (suggested)"),
                    80 => L.T("HTTP (suggested)"),
                    445 => L.T("SMB (suggested)"),
                    23 => L.T("Telnet (suggested)"),
                    8443 => L.T("Alternative HTTPS (suggested)"),
                    _ => $"TCP {p.Port}",
                });
            }
            return hints.Count == 0 ? (PingReply ? L.T("Responds to ping") : L.T("Responds (port closed)")) : string.Join(", ", hints);
        }
    }
}

public sealed record ScanProgress(int Done, int Total, int Found);

/// <summary>
/// Inventory discovery on an IPv4 subnet chosen by the operator. Bounded and cancelable concurrency.
/// A device is considered present if it accepts or actively refuses any port, or if it replies to ping.
/// </summary>
public static class IpScanner
{
    public static readonly int[] DefaultPorts = [22, 3389, 443, 80];

    public static IReadOnlyList<LocalSubnet> LocalSubnets()
    {
        var list = new List<LocalSubnet>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var u in ni.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(u.Address)) continue;
                    var b = u.Address.GetAddressBytes();
                    if (b[0] == 169 && b[1] == 254) continue; // APIPA
                    var prefix = Math.Max(u.PrefixLength, Ipv4Range.MinPrefix);
                    list.Add(new LocalSubnet(ni.Name, u.Address, u.PrefixLength, new Ipv4Range(u.Address, prefix)));
                }
            }
        }
        catch { /* Not available on this platform */ }
        return list;
    }

    public static async Task<IReadOnlyList<ScanHit>> ScanAsync(IReadOnlyList<IPAddress> targets, IReadOnlyList<int> ports, int concurrency,
        TimeSpan timeout, bool ping, bool resolveNames, IProgress<ScanProgress>? progress, Action<ScanHit>? onHit, CancellationToken ct)
    {
        var hits = new List<ScanHit>();
        var done = 0;
        using var gate = new SemaphoreSlim(Math.Clamp(concurrency, 1, 256));
        var tasks = targets.Select(async ip =>
        {
            try { await gate.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try
            {
                if (ct.IsCancellationRequested) return;
                var obs = new List<ScanPortObservation>();
                foreach (var port in ports)
                {
                    if (ct.IsCancellationRequested) return;
                    // The first line is read on any open port: SSH is recognized by its banner even if it is not on 22.
                    var r = await NetDiag.TcpAsync(ip.ToString(), ip, port, timeout, readBanner: true, ct).ConfigureAwait(false);
                    if (r.Outcome == TcpOutcome.Cancelled) return;
                    obs.Add(new ScanPortObservation(port, r.Outcome, r.Banner));
                }
                var pingOk = false;
                if (ping && !obs.Any(o => o.Outcome == TcpOutcome.Accepted))
                {
                    try
                    {
                        using var p = new Ping();
                        var rep = await p.SendPingAsync(ip, timeout, new byte[16], null, ct).ConfigureAwait(false);
                        pingOk = rep.Status == IPStatus.Success;
                    }
                    catch (OperationCanceledException) { return; }
                    catch { }
                }
                var present = pingOk || obs.Any(o => o.Outcome is TcpOutcome.Accepted or TcpOutcome.Refused);
                if (present)
                {
                    string? name = null;
                    if (resolveNames)
                    {
                        try
                        {
                            using var ncts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            ncts.CancelAfter(TimeSpan.FromSeconds(2));
                            var e = await Dns.GetHostEntryAsync(ip.ToString(), ncts.Token).ConfigureAwait(false);
                            if (!string.IsNullOrEmpty(e.HostName) && e.HostName != ip.ToString()) name = e.HostName;
                        }
                        catch { }
                    }
                    var hit = new ScanHit(ip, name, obs, pingOk, DateTimeOffset.Now);
                    lock (hits) hits.Add(hit);
                    onHit?.Invoke(hit);
                }
            }
            finally
            {
                gate.Release();
                var d = Interlocked.Increment(ref done);
                int found; lock (hits) found = hits.Count;
                progress?.Report(new ScanProgress(d, targets.Count, found));
            }
        }).ToList();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        lock (hits) return hits.OrderBy(h => Ipv4Range.ToUInt(h.Address)).ToList();
    }
}
