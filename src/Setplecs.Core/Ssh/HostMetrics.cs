using System.Globalization;

namespace Setplecs.Core.Ssh;

/// <summary>A mounted file system, in KiB.</summary>
public sealed record DiskUsage(string Mount, string Type, string Device, long SizeKiB, long UsedKiB)
{
    public double UsedFraction => SizeKiB <= 0 ? 0 : Math.Clamp((double)UsedKiB / SizeKiB, 0, 1);
}

/// <summary>Performance reading of a Linux/Unix host. CpuPercent is null on the first reading (two are needed).</summary>
public sealed record HostSnapshot(
    DateTime TakenUtc, double? CpuPercent, int Cores, double Load1, double Load5, double Load15,
    long MemTotalKiB, long MemAvailableKiB, long SwapTotalKiB, long SwapFreeKiB, TimeSpan Uptime, IReadOnlyList<DiskUsage> Disks)
{
    public long MemUsedKiB => Math.Max(0, MemTotalKiB - MemAvailableKiB);
    public double MemFraction => MemTotalKiB <= 0 ? 0 : Math.Clamp((double)MemUsedKiB / MemTotalKiB, 0, 1);
    public long SwapUsedKiB => Math.Max(0, SwapTotalKiB - SwapFreeKiB);
    /// <summary>Main disk: “/” if it exists; if not, the largest.</summary>
    public DiskUsage? MainDisk => Disks.FirstOrDefault(d => d.Mount == "/") ?? Disks.OrderByDescending(d => d.SizeKiB).FirstOrDefault();
}

/// <summary>
/// Host performance over SSH: one fixed read-only command (/proc and df) through a separate exec channel.
/// It never includes data entered by the user. The CPU calculation compares two consecutive readings.
/// </summary>
public sealed class HostMetrics
{
    public const string Command =
        "echo @@cpu; head -n 1 /proc/stat; echo @@cores; grep -c '^cpu[0-9]' /proc/stat; " +
        "echo @@mem; grep -E '^(MemTotal|MemAvailable|SwapTotal|SwapFree):' /proc/meminfo; " +
        "echo @@load; cat /proc/loadavg; echo @@up; cat /proc/uptime; echo @@df; LC_ALL=C df -P -k -T 2>/dev/null";

    private (long Total, long Idle)? _previousCpu;

    /// <summary>Interprets the output of <see cref="Command"/>. Returns null if it does not look like Linux (no /proc).</summary>
    public HostSnapshot? Parse(string? output, DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        var sections = Split(output);
        if (!sections.TryGetValue("cpu", out var cpuLines) || cpuLines.Count == 0 || ParseCpu(cpuLines[0]) is not { } cpu) return null;

        double? percent = null;
        if (_previousCpu is { } prev && cpu.Total > prev.Total)
        {
            var dt = cpu.Total - prev.Total;
            var di = Math.Max(0, cpu.Idle - prev.Idle);
            percent = Math.Clamp(100.0 * (dt - di) / dt, 0, 100);
        }
        _previousCpu = cpu;

        var cores = sections.TryGetValue("cores", out var c) && c.Count > 0 && int.TryParse(c[0].Trim(), out var n) ? n : 0;
        var mem = ParseMeminfo(sections.GetValueOrDefault("mem") ?? []);
        var load = ParseLoad(sections.GetValueOrDefault("load")?.FirstOrDefault());
        var up = ParseUptime(sections.GetValueOrDefault("up")?.FirstOrDefault());
        var disks = ParseDf(sections.GetValueOrDefault("df") ?? []);
        return new HostSnapshot(nowUtc ?? DateTime.UtcNow, percent, cores, load.L1, load.L5, load.L15,
            mem.GetValueOrDefault("MemTotal"), mem.GetValueOrDefault("MemAvailable"), mem.GetValueOrDefault("SwapTotal"), mem.GetValueOrDefault("SwapFree"),
            up, disks);
    }

    private static Dictionary<string, List<string>> Split(string output)
    {
        var d = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string>? cur = null;
        foreach (var raw in output.Replace("\r", "").Split('\n'))
        {
            if (raw.StartsWith("@@", StringComparison.Ordinal)) { cur = []; d[raw[2..].Trim()] = cur; continue; }
            if (cur != null && raw.Length > 0) cur.Add(raw);
        }
        return d;
    }

    /// <summary>Line “cpu  user nice system idle iowait irq softirq steal …” → total and idle (idle + iowait).</summary>
    public static (long Total, long Idle)? ParseCpu(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[0] != "cpu") return null;
        var values = new List<long>();
        // Only the first 8 fields: guest and guest_nice are already included in user and nice.
        foreach (var p in parts.Skip(1).Take(8)) { if (!long.TryParse(p, out var v)) return null; values.Add(v); }
        var idle = values[3] + (values.Count > 4 ? values[4] : 0);
        return (values.Sum(), idle);
    }

    public static Dictionary<string, long> ParseMeminfo(IEnumerable<string> lines)
    {
        var d = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var l in lines)
        {
            var i = l.IndexOf(':');
            if (i <= 0) continue;
            var num = l[(i + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (long.TryParse(num, out var v)) d[l[..i]] = v;
        }
        return d;
    }

    public static (double L1, double L5, double L15) ParseLoad(string? line)
    {
        var p = (line ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        double At(int i) => p.Length > i && double.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        return (At(0), At(1), At(2));
    }

    public static TimeSpan ParseUptime(string? line)
    {
        var first = (line ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s >= 0 ? TimeSpan.FromSeconds(s) : TimeSpan.Zero;
    }

    // File systems that are not data disks.
    private static readonly HashSet<string> PseudoTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "tmpfs", "devtmpfs", "devfs", "proc", "sysfs", "cgroup", "cgroup2", "squashfs", "ramfs", "efivarfs", "nsfs", "autofs",
        "mqueue", "debugfs", "tracefs", "securityfs", "pstore", "bpf", "configfs", "fusectl", "hugetlbfs", "rpc_pipefs", "binfmt_misc",
    };
    private static readonly string[] SkipPrefixes = ["/proc", "/sys", "/dev", "/run", "/snap", "/var/lib/docker", "/var/lib/containers", "/etc", "/boot/efi"];

    /// <summary>Output of “df -P -k -T” → real disks (without pseudo file systems, container mounts or single files).</summary>
    public static IReadOnlyList<DiskUsage> ParseDf(IEnumerable<string> lines)
    {
        var list = new List<DiskUsage>();
        foreach (var l in lines)
        {
            var p = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Filesystem Type 1024-blocks Used Available Capacity Mounted-on (the mount point may contain spaces)
            if (p.Length < 7 || !long.TryParse(p[2], out var size) || !long.TryParse(p[3], out var used)) continue;
            var mount = string.Join(' ', p.Skip(6));
            var type = p[1];
            if (PseudoTypes.Contains(type) || size <= 0) continue;
            if (type == "overlay" && mount != "/") continue; // container layers on the host
            if (mount != "/" && SkipPrefixes.Any(s => mount == s || mount.StartsWith(s + "/", StringComparison.Ordinal))) continue;
            list.Add(new DiskUsage(mount, type, p[0], size, used));
        }
        // The same device mounted several times (bind): the shortest mount point is kept.
        return list.GroupBy(d => (d.Device, d.SizeKiB)).Select(g => g.OrderBy(d => d.Mount.Length).First())
            .OrderBy(d => d.Mount == "/" ? "" : d.Mount, StringComparer.Ordinal).ToList();
    }
}
