using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Setplecs.App.Infrastructure;
using Setplecs.Core.Inventory;
using Setplecs.Core.Ssh;

namespace Setplecs.App.ViewModels;

public enum MetricLevel { Ok, Warn, Bad }

public sealed class DiskRowViewModel(DiskUsage d)
{
    public string Mount { get; } = d.Mount;
    public string Detail { get; } = $"{d.Type} · {d.Device}";
    public string UsageText { get; } = $"{HostMetricsViewModel.Gb(d.UsedKiB)} / {HostMetricsViewModel.Gb(d.SizeKiB)} GB · {d.UsedFraction * 100:0} %";
    public double Fraction { get; } = d.UsedFraction;
    public MetricLevel Level { get; } = HostMetricsViewModel.LevelOf(d.UsedFraction);
}

/// <summary>
/// Host performance for an SSH session: periodic read of /proc and df through a separate channel (fixed read-only command),
/// only while the session is connected and on Unix-like servers. CPU history of the last 5 minutes.
/// </summary>
public sealed class HostMetricsViewModel : ObservableObject
{
    public const string EnabledSetting = "ssh.metrics";
    public const string IntervalSetting = "ssh.metricsInterval";
    public static readonly int[] Intervals = [5, 15, 30, 60];
    private static readonly CultureInfo Culture = L.Culture;
    private const double HistorySeconds = 300;
    public const double SparkWidth = 520, SparkHeight = 52;

    private readonly DispatcherTimer _timer = new();
    private HostMetrics _parser = new();
    private readonly List<(DateTime At, double Cpu)> _history = [];
    private SshTerminalSession? _session;
    private bool _busy;
    private int _failures;

    public HostMetricsViewModel() => _timer.Tick += async (_, _) => await SampleAsync();

    public static bool Enabled => AppServices.Current.Inventory.GetSetting(EnabledSetting) != "0";
    public static int IntervalSeconds =>
        int.TryParse(AppServices.Current.Inventory.GetSetting(IntervalSetting), out var s) && Intervals.Contains(s) ? s : 5;

    /// <summary>Starts reading if it is turned on and the server is Unix-like (not Windows or network devices).</summary>
    public void Start(SshTerminalSession session)
    {
        Stop();
        if (!Enabled || !OsDetection.AllowsOsRelease(session.ServerIdentification)) { IsActive = false; return; }
        _session = session;
        _parser = new HostMetrics(); // CPU is calculated between reads of the same session
        _history.Clear();
        _failures = 0;
        HasData = false;
        IsActive = true;
        _timer.Interval = TimeSpan.FromSeconds(IntervalSeconds);
        _timer.Start();
        _ = SampleAsync();
    }

    public void Stop()
    {
        _timer.Stop();
        _session = null;
        IsActive = false;
    }

    private bool _paused;
    public bool Paused { get => _paused; set { if (Set(ref _paused, value)) Raise(nameof(PauseText)); } }
    public string PauseText => Paused ? L.T("Resume") : L.T("Pause");

    private bool _isActive;
    public bool IsActive { get => _isActive; private set => Set(ref _isActive, value); }
    private bool _hasData;
    public bool HasData { get => _hasData; private set => Set(ref _hasData, value); }

    private async Task SampleAsync()
    {
        if (_busy || Paused || _session is not { } s) return;
        _busy = true;
        try
        {
            var output = await s.ReadMetricsAsync();
            if (!ReferenceEquals(s, _session)) return; // session changed while reading
            var snap = _parser.Parse(output);
            if (snap is null)
            {
                // Without /proc (another system) or without a reply: after two failures in a row it stops asking.
                if (++_failures >= 2) Stop();
                return;
            }
            _failures = 0;
            Apply(snap);
        }
        finally { _busy = false; }
    }

    // ───────────── values for the interface ─────────────

    public string CpuText { get; private set; } = "—";
    public string CpuSub { get; private set; } = "";
    public double CpuFraction { get; private set; }
    public MetricLevel CpuLevel { get; private set; }
    public string MemText { get; private set; } = "—";
    public string MemSub { get; private set; } = "";
    public double MemFraction { get; private set; }
    public MetricLevel MemLevel { get; private set; }
    public string DiskLabel { get; private set; } = L.T("Disk");
    public string DiskText { get; private set; } = "—";
    public string DiskSub { get; private set; } = "";
    public double DiskFraction { get; private set; }
    public MetricLevel DiskLevel { get; private set; }
    public string UptimeText { get; private set; } = "—";
    public string UpdatedText { get; private set; } = "";
    public string LoadText { get; private set; } = "";
    public string SwapText { get; private set; } = "";
    public string MemDetailText { get; private set; } = "";
    public string CpuStatsText { get; private set; } = "";
    public string WarningText { get; private set; } = "";
    public bool HasWarning => WarningText.Length > 0;
    public string IntervalText => L.F($"Every {IntervalSeconds} s while the session is connected");
    public PointCollection Spark { get; private set; } = [];
    public ObservableCollection<DiskRowViewModel> Disks { get; } = [];

    /// <summary>Text for “Copy summary” (to paste into a ticket).</summary>
    public string Summary { get; private set; } = "";

    public static string Gb(long kib) => (kib / 1024d / 1024d).ToString(kib >= 100L * 1024 * 1024 ? "0" : "0.0", Culture);
    public static MetricLevel LevelOf(double fraction) => fraction >= 0.9 ? MetricLevel.Bad : fraction >= 0.8 ? MetricLevel.Warn : MetricLevel.Ok;

    private void Apply(HostSnapshot s)
    {
        if (s.CpuPercent is { } cpu)
        {
            _history.Add((s.TakenUtc, cpu));
            _history.RemoveAll(h => (s.TakenUtc - h.At).TotalSeconds > HistorySeconds);
            CpuText = cpu.ToString(cpu < 10 ? "0.0" : "0", Culture) + " %";
            CpuFraction = cpu / 100;
        }
        else { CpuText = "…"; CpuFraction = 0; }
        CpuLevel = LevelOf(CpuFraction);
        CpuSub = L.F($"load {s.Load1.ToString("0.00", Culture)}");
        LoadText = L.F($"Load {s.Load1.ToString("0.00", Culture)} · {s.Load5.ToString("0.00", Culture)} · {s.Load15.ToString("0.00", Culture)}  (1 · 5 · 15 min)");
        if (_history.Count > 0)
            CpuStatsText = L.F($"max. {_history.Max(h => h.Cpu).ToString("0", Culture)} % · average {_history.Average(h => h.Cpu).ToString("0.0", Culture)} %");

        MemText = $"{Gb(s.MemUsedKiB)} / {Gb(s.MemTotalKiB)} GB";
        MemSub = $"{s.MemFraction * 100:0} %";
        MemFraction = s.MemFraction;
        MemLevel = LevelOf(s.MemFraction);
        MemDetailText = L.F($"{Gb(s.MemUsedKiB)} GB used of {Gb(s.MemTotalKiB)} GB · {Gb(s.MemAvailableKiB)} GB available");
        SwapText = s.SwapTotalKiB > 0 ? L.F($"Swap {Gb(s.SwapUsedKiB)} / {Gb(s.SwapTotalKiB)} GB") : L.T("No swap");

        if (s.MainDisk is { } d)
        {
            DiskLabel = L.F($"Disk {d.Mount}");
            DiskText = $"{Gb(d.UsedKiB)} / {Gb(d.SizeKiB)} GB";
            DiskSub = $"{d.UsedFraction * 100:0} %";
            DiskFraction = d.UsedFraction;
        }
        else { DiskLabel = L.T("Disk"); DiskText = "—"; DiskSub = ""; DiskFraction = 0; }
        // The strip warning reflects the fullest disk, not only the main one.
        DiskLevel = s.Disks.Count == 0 ? MetricLevel.Ok : (MetricLevel)s.Disks.Max(x => (int)LevelOf(x.UsedFraction));
        Disks.Clear();
        foreach (var x in s.Disks) Disks.Add(new DiskRowViewModel(x));
        var full = s.Disks.Where(x => x.UsedFraction >= 0.9).Select(x => x.Mount).ToList();
        WarningText = full.Count == 0 ? "" : L.F($"{string.Join(", ", full)} above 90 %");

        UptimeText = s.Uptime.TotalDays >= 1 ? $"{(int)s.Uptime.TotalDays} d {s.Uptime.Hours} h" : $"{s.Uptime.Hours} h {s.Uptime.Minutes} min";
        UpdatedText = L.F($"Updated {s.TakenUtc.ToLocalTime():HH:mm:ss}");
        Spark = BuildSpark(s.TakenUtc);
        Summary = L.F($"{_session?.Target.DisplayName} ({_session?.Target.Host}) · {s.TakenUtc.ToLocalTime():yyyy-MM-dd HH:mm}\n") +
                  L.F($"CPU {CpuText} ({s.Cores} cores) · {LoadText}\nMemory {MemDetailText} · {SwapText}\n") +
                  string.Join("\n", s.Disks.Select(x => L.F($"Disk {x.Mount}: {Gb(x.UsedKiB)} / {Gb(x.SizeKiB)} GB ({x.UsedFraction * 100:0} %)"))) +
                  L.F($"\nUptime {UptimeText}");
        HasData = true;
        CoresText = s.Cores > 0 ? L.F($"CPU · {s.Cores} cores") : "CPU";
        RaiseAll();
    }

    public string CoresText { get; private set; } = "CPU";

    private PointCollection BuildSpark(DateTime now)
    {
        var pts = new PointCollection();
        foreach (var (at, cpu) in _history)
        {
            var x = SparkWidth * (1 - (now - at).TotalSeconds / HistorySeconds);
            pts.Add(new Point(Math.Clamp(x, 0, SparkWidth), SparkHeight - 2 - (SparkHeight - 4) * cpu / 100));
        }
        pts.Freeze();
        return pts;
    }

    private void RaiseAll()
    {
        foreach (var n in new[]
                 {
                     nameof(CpuText), nameof(CpuSub), nameof(CpuFraction), nameof(CpuLevel), nameof(MemText), nameof(MemSub), nameof(MemFraction),
                     nameof(MemLevel), nameof(DiskLabel), nameof(DiskText), nameof(DiskSub), nameof(DiskFraction), nameof(DiskLevel), nameof(UptimeText),
                     nameof(UpdatedText), nameof(LoadText), nameof(SwapText), nameof(MemDetailText), nameof(CpuStatsText), nameof(WarningText),
                     nameof(HasWarning), nameof(Spark), nameof(Summary), nameof(CoresText), nameof(IntervalText),
                 })
            Raise(n);
    }

    public void CopySummary()
    {
        if (Summary.Length == 0) return;
        try { Clipboard.SetText(Summary); } catch { /* clipboard busy */ }
    }
}
