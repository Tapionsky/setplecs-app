using System.Collections.ObjectModel;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using Setplecs.App.Dialogs;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Diagnostics;
using Setplecs.Core.Model;
using Setplecs.Core.Persistence;
using Setplecs.Core.Sessions;
using static Setplecs.App.Views.ToolKit;

namespace Setplecs.App.Views;

public sealed class ScanRow(ScanHit hit, string inventory, Guid? profileId)
{
    public ScanHit Hit { get; } = hit;
    public string Ip => Hit.Address.ToString();
    public string Name => Hit.Name ?? "—";
    public string Service => Hit.ServiceHint;
    public string Ports => string.Join(", ", Hit.Ports.Select(p => $"{p.Port} {(p.Outcome == TcpOutcome.Accepted ? L.T("open") : p.Outcome == TcpOutcome.Refused ? L.T("closed") : L.T("no reply"))}"));
    public string At => Hit.At.ToString("HH:mm:ss");
    public string Inventory { get; } = inventory;
    public Guid? ProfileId { get; } = profileId;
}

/// <summary>IPv4 scanner for a subnet chosen by the operator. It does not start when the view opens.</summary>
public sealed class ScannerView : UserControl
{
    private readonly MainViewModel _main;
    private readonly ComboBox _subnets = new() { MinHeight = 44, IsEditable = true };
    private readonly TextBox _ports = new() { MinHeight = 44, Text = string.Join(", ", IpScanner.DefaultPorts) };
    private readonly CheckBox _ping = new() { Content = L.T("Include ping"), IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
    private readonly CheckBox _names = new() { Content = L.T("Resolve names (reverse DNS)"), IsChecked = true };
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
    private readonly ProgressBar _progress = new() { Height = 6, Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    private readonly TextBlock _status = new() { Margin = new Thickness(0, 6, 0, 0) };
    private readonly ObservableCollection<ScanRow> _rows = [];
    private readonly ListView _table;
    private readonly Button _start, _cancel, _openSsh, _openRdp, _save, _view;
    private CancellationTokenSource? _cts;

    public ScannerView(MainViewModel main)
    {
        _main = main;
        foreach (var s in IpScanner.LocalSubnets()) _subnets.Items.Add(s);
        if (_subnets.Items.Count > 0) _subnets.SelectedIndex = 0;
        _subnets.SelectionChanged += (_, _) => Dispatcher.BeginInvoke(UpdateSummary);
        _subnets.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateSummary()));

        _start = Primary(L.T("Start scan"), async (_, _) => await Start());
        _cancel = Secondary(L.T("Cancel"), (_, _) => _cts?.Cancel());
        _cancel.IsEnabled = false;

        _table = Table((L.T("IP address"), "Ip", 140), (L.T("Name"), "Name", 200), (L.T("Service hint"), "Service", 260), (L.T("Observed ports"), "Ports", 230),
            (L.T("Time"), "At", 80), (L.T("Inventory"), "Inventory", 220));
        _table.ItemsSource = _rows;
        _table.MinHeight = 240;
        _table.SelectionChanged += (_, _) => UpdateActions();
        _table.MouseDoubleClick += (_, _) => OpenSelected(Protocol.Ssh);

        _openSsh = Secondary(L.T("Open SSH"), (_, _) => OpenSelected(Protocol.Ssh));
        _openRdp = Secondary(L.T("Open RDP"), (_, _) => OpenSelected(Protocol.Rdp));
        _save = Secondary(L.T("Save to inventory…"), (_, _) => SaveSelected());
        _view = Secondary(L.T("View saved connection"), (_, _) => ViewSaved());

        var page = new StackPanel();
        page.Children.Add(Title(L.T("IP scanner")));
        page.Children.Add(Subtitle(L.T("Finds devices in an IPv4 subnet you choose. It checks only the given ports and does not try to authenticate. The scan does not begin until you start it.")));
        var form = new WrapPanel();
        form.Children.Add(Labeled(L.T("Subnet (CIDR)"), _subnets, 360));
        form.Children.Add(Labeled(L.T("TCP ports"), _ports, 220));
        var opts = Row(_ping, _names);
        opts.Margin = new Thickness(0, 30, 16, 0);
        form.Children.Add(opts);
        var formPanel = new StackPanel();
        formPanel.Children.Add(form);
        formPanel.Children.Add(_summary);
        var actions = Row(_start, _cancel);
        actions.Margin = new Thickness(0, 14, 0, 0);
        formPanel.Children.Add(actions);
        formPanel.Children.Add(_progress);
        formPanel.Children.Add(_status);
        page.Children.Add(Card(formPanel));

        var results = new StackPanel();
        results.Children.Add(Panel(L.T("Results")));
        results.Children.Add(Small(L.T("“(suggested)” means the service is inferred only from the port number. An observed SSH banner is shown as is.")));
        _table.Margin = new Thickness(0, 10, 0, 10);
        results.Children.Add(_table);
        results.Children.Add(Row(_openSsh, _openRdp, _save, _view));
        page.Children.Add(Card(results));
        Content = Page(page);
        UpdateSummary();
        UpdateActions();
    }

    private Ipv4Range? CurrentRange(out string? interfaceText, out string? error)
    {
        interfaceText = null; error = null;
        var text = _subnets.SelectedItem is LocalSubnet ls && _subnets.Text == ls.ToString() ? ls.Range.ToString() : _subnets.Text.Split('·')[0].Trim();
        if (_subnets.SelectedItem is LocalSubnet sel && _subnets.Text == sel.ToString())
            interfaceText = $"{sel.Adapter} ({sel.Address}/{sel.Prefix})" + (sel.Prefix < Ipv4Range.MinPrefix ? L.F($" · the adapter's network is /{sel.Prefix}; limited to /{Ipv4Range.MinPrefix}") : "");
        if (!Ipv4Range.TryParse(text, out var r, out error)) return null;
        if (interfaceText is null)
        {
            var match = IpScanner.LocalSubnets().FirstOrDefault(s => (Ipv4Range.TryParse($"{s.Address}/{r!.Prefix}", out var rr, out _) && rr!.ToString() == r.ToString()));
            interfaceText = match is null ? L.T("no local interface in that network (traffic will follow the system route)") : $"{match.Adapter} ({match.Address})";
        }
        return r;
    }

    private void UpdateSummary()
    {
        var r = CurrentRange(out var itf, out var err);
        _summary.Text = r is null ? (err ?? "") : L.F($"Network {r} · prefix /{r.Prefix} · {r.HostCount} addresses · interface: {itf}");
        _summary.Foreground = r is null ? Res<System.Windows.Media.Brush>("B.Error") : Res<System.Windows.Media.Brush>("B.TextSecondary");
        _start.IsEnabled = r != null && _cts is null;
    }

    private int[]? ParsePorts()
    {
        var list = new List<int>();
        foreach (var p in _ports.Text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(p, out var n) || n is < 1 or > 65535) { SetplecsDialog.Info(L.T("Invalid ports"), L.F($"“{p}” is not a valid TCP port.")); return null; }
            if (!list.Contains(n)) list.Add(n);
        }
        if (list.Count is 0 or > 16) { SetplecsDialog.Info(L.T("Ports"), L.T("Enter between 1 and 16 ports.")); return null; }
        return list.ToArray();
    }

    private async Task Start()
    {
        var range = CurrentRange(out var itf, out var err);
        if (range is null) { SetplecsDialog.Info(L.T("Invalid subnet"), err ?? ""); return; }
        if (ParsePorts() is not { } ports) return;
        _rows.Clear();
        _cts = new CancellationTokenSource();
        _start.IsEnabled = false; _cancel.IsEnabled = true;
        _progress.Visibility = Visibility.Visible; _progress.Value = 0; _progress.Maximum = range.HostCount;
        var space = _main.SelectedSpace;
        var started = DateTime.Now;
        // WPF controls are only read on the UI thread, not inside Task.Run.
        var ping = _ping.IsChecked == true;
        var names = _names.IsChecked == true;
        var token = _cts.Token;
        var progress = new Progress<ScanProgress>(p => { _progress.Value = p.Done; _status.Text = L.F($"{p.Done} of {p.Total} addresses · {p.Found} devices found"); });
        try
        {
            var hits = await Task.Run(() => IpScanner.ScanAsync(range.Hosts().ToList(), ports, 64, TimeSpan.FromMilliseconds(800), ping, names,
                progress, h => Ui.Post(() => InsertSorted(ToRow(h, space))), token));
            _status.Text = (_cts.IsCancellationRequested ? L.T("Canceled") : L.T("Finished")) + L.F($" · {_rows.Count} devices · {(DateTime.Now - started).TotalSeconds:0} s · network {range} · {itf}");
        }
        finally
        {
            _cts = null;
            _cancel.IsEnabled = false;
            _progress.Visibility = Visibility.Collapsed;
            UpdateSummary();
        }
    }

    private void InsertSorted(ScanRow row)
    {
        var key = BitConverter.ToUInt32(row.Hit.Address.GetAddressBytes().Reverse().ToArray());
        var i = 0;
        while (i < _rows.Count && BitConverter.ToUInt32(_rows[i].Hit.Address.GetAddressBytes().Reverse().ToArray()) < key) i++;
        _rows.Insert(i, row);
    }

    /// <summary>Recognizes existing profiles by space and endpoint.</summary>
    private static ScanRow ToRow(ScanHit h, Space? space)
    {
        if (space is null) return new ScanRow(h, "—", null);
        var inv = AppServices.Current.Inventory;
        var ip = h.Address.ToString();
        var asset = inv.GetAssets(space.Id).FirstOrDefault(a => TrustStore.NormalizeHost(a.Host) == ip || (h.Name != null && TrustStore.NormalizeHost(a.Host) == TrustStore.NormalizeHost(h.Name)));
        if (asset is null) return new ScanRow(h, L.T("Not in the inventory"), null);
        var profiles = inv.GetProfiles(asset.Id);
        var open = AppServices.Current.Sessions.FindByAsset(asset.Id).Count;
        return new ScanRow(h, L.F($"Saved: {asset.Name}") + (open > 0 ? L.T(" · open session") : ""), profiles.FirstOrDefault()?.Id);
    }

    private ScanRow? Selected => _table.SelectedItem as ScanRow;

    private void UpdateActions()
    {
        var s = Selected;
        _openSsh.IsEnabled = s != null;
        _openRdp.IsEnabled = s != null;
        _save.IsEnabled = s != null && _main.SelectedSpace != null;
        _view.IsEnabled = s?.ProfileId != null;
        if (s?.ProfileId is { } pid && AppServices.Current.Inventory.GetProfile(pid) is { } p && AppServices.Current.Sessions.FindByAsset(p.AssetId).Count > 0)
            _view.Content = Loc.T("Conn.GoToSession");
        else _view.Content = L.T("View saved connection");
    }

    private ConnectTarget QuickTarget(ScanRow r, Protocol proto)
    {
        var host = r.Hit.Address.ToString();
        var port = proto switch
        {
            Protocol.Ssh => r.Hit.OpenPorts.FirstOrDefault(p => r.Hit.Ports.Any(o => o.Port == p && o.Banner?.StartsWith("SSH-") == true)) is var sp and > 0 ? sp : 22,
            _ => ConnectionProfile.DefaultPort(proto),
        };
        return new ConnectTarget
        {
            SpaceId = _main.SelectedSpace?.Id ?? Guid.Empty, DisplayName = r.Hit.Name ?? host, Protocol = proto, Host = host, Port = port,
        };
    }

    private void OpenSelected(Protocol proto)
    {
        if (Selected is not { } r) return;
        if (r.ProfileId is { } pid && AppServices.Current.Inventory.GetProfile(pid) is { } p && p.Protocol == proto && AppServices.Current.Inventory.GetAsset(p.AssetId) is { } a)
        {
            _main.OpenSession(a, p, forceNew: false);
            return;
        }
        if (_main.SelectedSpace is null) { SetplecsDialog.Info(L.T("Choose a space"), L.T("Select the customer's space in the sidebar before connecting.")); return; }
        // One-time connection: the editor lets the user review user name and port before connecting.
        var dlg = new ConnectionEditorDialog(_main.SelectedSpace.Id, null, null, QuickTarget(r, proto), offerConnect: true);
        // Same treatment as creation: “Connect once”, “Save” and “Save and connect” (HTTPS too).
        if (_main.HandleEditorResult(dlg) && dlg.SavedAsset != null) { RecordScannedOs(r, dlg.SavedAsset); AppServices.Current.NotifyInventoryChanged(); }
        RefreshInventoryColumn();
    }

    private void SaveSelected()
    {
        if (Selected is not { } r || _main.SelectedSpace is null) return;
        var proto = r.Hit.Ports.Any(p => p.Outcome == TcpOutcome.Accepted && p.Port == 3389) ? Protocol.Rdp : Protocol.Ssh;
        var dlg = new ConnectionEditorDialog(_main.SelectedSpace.Id, null, null, QuickTarget(r, proto));
        if (dlg.ShowDialog() == true && dlg.SavedAsset != null) { RecordScannedOs(r, dlg.SavedAsset); AppServices.Current.NotifyInventoryChanged(); }
        RefreshInventoryColumn();
    }

    /// <summary>When saving a device from the scanner, its SSH banner (if there was one) gives the operating system family.</summary>
    private static void RecordScannedOs(ScanRow r, Asset saved)
    {
        var banner = r.Hit.Ports.Select(p => p.Banner).FirstOrDefault(b => b?.StartsWith("SSH-", StringComparison.Ordinal) == true);
        if (Setplecs.Core.Inventory.OsDetection.FromSshBanner(banner) is { } os) AppServices.Current.Inventory.RecordDetectedOs(saved.Id, os, precise: false);
    }

    private void ViewSaved()
    {
        if (Selected?.ProfileId is not { } pid) return;
        var open = AppServices.Current.Inventory.GetProfile(pid) is { } p ? AppServices.Current.Sessions.FindByAsset(p.AssetId).FirstOrDefault() : null;
        if (open != null) { _main.FocusSession(open.SessionId); return; }
        _main.SelectedTab = _main.ConnectionsTab;
        _main.Connections.SearchText = Selected.Ip;
    }

    private void RefreshInventoryColumn()
    {
        var space = _main.SelectedSpace;
        for (var i = 0; i < _rows.Count; i++) _rows[i] = ToRow(_rows[i].Hit, space);
        UpdateActions();
    }
}
