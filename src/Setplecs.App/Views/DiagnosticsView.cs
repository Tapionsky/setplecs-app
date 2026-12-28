using System.Collections.ObjectModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Diagnostics;
using static Setplecs.App.Views.ToolKit;

namespace Setplecs.App.Views;

public enum DiagnosticsMode { Ping, Dns }

/// <summary>Staged diagnosis, continuous ping, DNS and TCP against a destination. Never attempts to authenticate.</summary>
public sealed class DiagnosticsView : UserControl
{
    private readonly MainViewModel _main;
    private readonly TextBox _host = new() { MinHeight = 44 };
    private readonly TextBox _port = new() { MinHeight = 44, Text = "22" };
    private readonly StackPanel _steps = new();
    private readonly TextBlock _conclusion = new() { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBox _report = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MinHeight = 160, MaxHeight = 320, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly CheckBox _redact = new() { Content = L.T("Hide names and addresses in the report"), Margin = new Thickness(0, 8, 0, 8) };
    private readonly ObservableCollection<string> _pingLines = [];
    private readonly TextBlock _pingStats = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly Button _run, _ping, _cancel;
    private CancellationTokenSource? _cts;
    private IReadOnlyList<DiagStep> _last = [];
    private string _space = "", _asset = "", _protocol = "SSH";
    private (string Text, DateTimeOffset At)? _observedAuth;

    public DiagnosticsView(MainViewModel main, DiagnosticsMode mode)
    {
        _main = main;
        _report.Style = Res<Style>("TextBox.Mono");
        _run = Primary(L.T("Diagnose"), async (_, _) => await RunDiagnosis());
        _ping = Secondary(L.T("Continuous ping"), async (_, _) => await RunPing());
        _cancel = Secondary(L.T("Stop"), (_, _) => _cts?.Cancel());
        _cancel.IsEnabled = false;
        var dns = Secondary(L.T("DNS only"), async (_, _) => await RunDns());
        var tcp = Secondary(L.T("TCP only"), async (_, _) => await RunTcp());
        _host.KeyDown += async (_, e) => { if (e.Key == Key.Enter) await RunDiagnosis(); };
        _redact.Click += (_, _) => RefreshReport();

        var page = new StackPanel();
        page.Children.Add(Title(L.T("Diagnostics")));
        page.Children.Add(Subtitle(L.T("Tests from this PC: local context, DNS, ping and TCP to the given port. No authentication or vulnerability analysis is attempted.")));
        var form = new WrapPanel();
        form.Children.Add(Labeled(L.T("Name or IP address"), _host, 340));
        form.Children.Add(Labeled(L.T("TCP port"), _port, 110));
        var buttons = Row(_run, _ping, dns, tcp, _cancel);
        buttons.VerticalAlignment = VerticalAlignment.Bottom;
        buttons.Margin = new Thickness(0, 22, 0, 0);
        form.Children.Add(buttons);
        page.Children.Add(Card(form));

        var stepsPanel = new StackPanel();
        stepsPanel.Children.Add(Panel(L.T("Results")));
        stepsPanel.Children.Add(_steps);
        stepsPanel.Children.Add(_conclusion);
        var pingList = new ListBox { ItemsSource = _pingLines, MaxHeight = 180, FontFamily = Res<FontFamily>("F.Mono"), Margin = new Thickness(0, 10, 0, 0), BorderThickness = new Thickness(0) };
        stepsPanel.Children.Add(pingList);
        stepsPanel.Children.Add(_pingStats);
        page.Children.Add(Card(stepsPanel));

        var rep = new StackPanel();
        rep.Children.Add(Panel(L.T("Report to share")));
        rep.Children.Add(Small(L.T("Text preview with date and time zone. It contains no console content or secrets.")));
        rep.Children.Add(_redact);
        rep.Children.Add(_report);
        rep.Children.Add(Row(Secondary(L.T("Copy report"), (_, _) => { try { Clipboard.SetText(_report.Text); } catch { } })));
        ((FrameworkElement)rep.Children[^1]).Margin = new Thickness(0, 10, 0, 0);
        page.Children.Add(Card(rep));
        Content = Page(page);
        Loaded += (_, _) => { if (mode == DiagnosticsMode.Dns) _port.Text = "53"; _host.Focus(); };
    }

    /// <summary>Fills in from a connection's details (space, device, host and port).</summary>
    public void Prefill(string host, int port, string? space = null, string? asset = null, string protocol = "SSH", string? observedAuthFailure = null)
    {
        _host.Text = host; _port.Text = port.ToString();
        _observedAuth = observedAuthFailure is null ? null : (observedAuthFailure, DateTimeOffset.Now);
        _space = space ?? _main.SelectedSpace?.Name ?? ""; _asset = asset ?? host; _protocol = protocol;
        Dispatcher.BeginInvoke(async () => await RunDiagnosis());
    }

    /// <summary>
    /// Starts an operation. Each operation keeps its own token: when an earlier, canceled one ends,
    /// End does not touch the buttons of the operation still in progress.
    /// </summary>
    private bool Begin(out string host, out int port, out CancellationTokenSource cts)
    {
        host = _host.Text.Trim(); port = 0; cts = null!;
        var v = Setplecs.Core.Inventory.EndpointValidator.ValidateHost(host);
        if (!v.Ok) { SetplecsDialog.Info(L.T("Invalid destination"), v.Error ?? L.T("Check the destination.")); return false; }
        if (Setplecs.Core.Inventory.EndpointValidator.ValidatePort(_port.Text, out port) is { } perr) { SetplecsDialog.Info(L.T("Invalid port"), perr); return false; }
        host = v.Normalized;
        _cts?.Cancel();
        cts = _cts = new CancellationTokenSource();
        _run.IsEnabled = _ping.IsEnabled = false;
        _cancel.IsEnabled = true;
        return true;
    }

    private void End(CancellationTokenSource mine)
    {
        if (!ReferenceEquals(mine, _cts)) return; // another operation is already running
        _cts = null;
        _run.IsEnabled = _ping.IsEnabled = true; _cancel.IsEnabled = false;
    }

    private async Task RunDiagnosis()
    {
        if (!Begin(out var host, out var port, out var cts)) return;
        _steps.Children.Clear(); _pingLines.Clear(); _pingStats.Text = ""; _conclusion.Text = "";
        var req = new DiagnosisRunner.Request(_space.Length > 0 ? _space : (_main.SelectedSpace?.Name ?? "—"), _asset.Length > 0 ? _asset : host, host, port, _protocol);
        var progress = new Progress<DiagStep>(AddStep);
        try { _last = await Task.Run(() => DiagnosisRunner.RunAsync(req, progress, cts.Token)); }
        finally { End(cts); }
        if (_observedAuth is { } oa)
        {
            var merged = DiagnosisRunner.WithObservedAuthentication(_last, oa.Text, oa.At);
            if (!ReferenceEquals(merged, _last)) { _last = merged; _steps.Children.Clear(); foreach (var st in _last) AddStep(st); }
            _observedAuth = null;
        }
        _conclusion.Text = DiagnosisRunner.Conclude(_last);
        RefreshReport();
        _asset = ""; _space = "";
    }

    private void RefreshReport()
    {
        if (_last.Count == 0) return;
        var req = new DiagnosisRunner.Request(_main.SelectedSpace?.Name ?? "—", _host.Text.Trim(), _host.Text.Trim(), int.TryParse(_port.Text, out var p) ? p : 0, _protocol);
        _report.Text = DiagnosisRunner.Report(req, _last, _redact.IsChecked == true);
    }

    private void AddStep(DiagStep s)
    {
        var g = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var time = Small($"{s.Started:HH:mm:ss}\n{s.Duration.TotalMilliseconds:0} ms");
        var head = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        head.Children.Add(new System.Windows.Shapes.Ellipse { Width = 9, Height = 9, Fill = OutcomeBrush(s.Outcome), Margin = new Thickness(0, 5, 8, 0), VerticalAlignment = VerticalAlignment.Top });
        var name = new StackPanel();
        name.Children.Add(new TextBlock { Text = s.Name, FontWeight = FontWeights.SemiBold });
        name.Children.Add(Small(DiagStep.OutcomeText(s.Outcome)));
        head.Children.Add(name);
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = s.Summary, TextWrapping = TextWrapping.Wrap });
        foreach (var e in s.Evidence) body.Children.Add(new TextBlock { Text = e, Style = Res<Style>("T.Mono"), FontSize = 12.5, Foreground = Res<Brush>("B.TextSecondary"), TextWrapping = TextWrapping.Wrap });
        body.Children.Add(Small(L.T("Source: ") + s.Origin));
        Grid.SetColumn(head, 1); Grid.SetColumn(body, 2);
        g.Children.Add(time); g.Children.Add(head); g.Children.Add(body);
        System.Windows.Automation.AutomationProperties.SetName(g, $"{s.Name}: {DiagStep.OutcomeText(s.Outcome)}. {s.Summary}");
        _steps.Children.Add(g);
    }

    private async Task RunPing()
    {
        if (!Begin(out var host, out _, out var cts)) return;
        _pingLines.Clear(); _pingStats.Text = L.T("Resolving…");
        try
        {
            var dns = await NetDiag.ResolveAsync(host, cts.Token);
            if (dns.Chosen is null) { _pingStats.Text = dns.Cancelled ? "Cancelado." : $"DNS: {dns.Error}"; return; }
            int sent = 0, ok = 0; long sum = 0, min = long.MaxValue, max = 0;
            _pingStats.Text = L.F($"Pinging {host} ({dns.Chosen}). Press “Stop” to finish.");
            await foreach (var s in NetDiag.PingAsync(dns.Chosen, 0, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), cts.Token))
            {
                sent++;
                if (s.Status == IPStatus.Success && s.RoundTripMs is { } r) { ok++; sum += r; min = Math.Min(min, r); max = Math.Max(max, r); }
                _pingLines.Insert(0, s.Status == IPStatus.Success ? L.F($"{s.At:HH:mm:ss}  #{s.Sequence}  reply from {s.Address}  {s.RoundTripMs} ms") : L.F($"{s.At:HH:mm:ss}  #{s.Sequence}  no ICMP reply ({s.Status})"));
                if (_pingLines.Count > 500) _pingLines.RemoveAt(_pingLines.Count - 1);
                _pingStats.Text = L.F($"{dns.Chosen}: sent {sent}, received {ok}, loss {(sent - ok) * 100 / sent} %") + (ok > 0 ? L.F($", min/avg/max {min}/{sum / ok}/{max} ms") : "");
            }
            _pingStats.Text += L.T(" · Stopped.");
        }
        finally { End(cts); }
    }

    private async Task RunDns()
    {
        if (!Begin(out var host, out _, out var cts)) return;
        _steps.Children.Clear(); _conclusion.Text = "";
        try
        {
            var t0 = DateTimeOffset.Now;
            var r = await NetDiag.ResolveAsync(host, cts.Token);
            AddStep(new DiagStep("DNS", t0, r.Duration,
                r.IsLiteral ? StepOutcome.Skipped : r.Cancelled ? StepOutcome.Cancelled : r.Chosen is null ? StepOutcome.Failed : StepOutcome.Ok,
                r.IsLiteral ? L.T("It is an IP address: it does not need resolving.") : r.Chosen is null ? (r.Error ?? L.T("No result.")) : L.F($"{host} → {string.Join(", ", r.Addresses)}. Chosen: {r.Chosen}."),
                r.Addresses.Select(a => $"{(a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "AAAA" : "A")} {a}").ToList(),
                L.T("This PC (system resolver)")));
        }
        finally { End(cts); }
    }

    private async Task RunTcp()
    {
        if (!Begin(out var host, out var port, out var cts)) return;
        _steps.Children.Clear(); _conclusion.Text = "";
        try
        {
            var t0 = DateTimeOffset.Now;
            var r = await NetDiag.TcpAsync(host, null, port, TimeSpan.FromSeconds(5), readBanner: true, cts.Token);
            var o = r.Outcome switch
            {
                TcpOutcome.Accepted => StepOutcome.Ok, TcpOutcome.Refused => StepOutcome.Refused, TcpOutcome.Timeout => StepOutcome.Timeout,
                TcpOutcome.Cancelled => StepOutcome.Cancelled, _ => StepOutcome.Failed,
            };
            AddStep(new DiagStep($"TCP {port}", t0, r.Duration, o,
                r.Outcome switch
                {
                    TcpOutcome.Accepted => L.F($"Connection accepted at {r.Address}:{port}.") + (r.Banner is { } b ? L.F($" Identification: {b}.") : ""),
                    TcpOutcome.Refused => L.F($"{r.Address}:{port} refused the connection."),
                    TcpOutcome.Timeout => L.F($"No reply from {r.Address}:{port} in 5 s."),
                    TcpOutcome.DnsFailed => L.F($"{host} was not resolved. {r.Detail}"),
                    TcpOutcome.Cancelled => "Cancelado.",
                    _ => r.Detail ?? "Error.",
                }, []));
        }
        finally { End(cts); }
    }
}
