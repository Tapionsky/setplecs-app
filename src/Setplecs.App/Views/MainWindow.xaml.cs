using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;

namespace Setplecs.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _closingConfirmed;

    public MainWindow()
    {
        InitializeComponent();
        WindowCorners.Round(this);
        _vm = new MainViewModel();
        DataContext = _vm;
        // The window color goes with the active tab.
        var backdrop = new Backdrop();
        Background = backdrop.Brush;
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.SelectedTab)) backdrop.Show(_vm.SelectedTab?.IconKey); };
        RestoreSidebar();
        RestorePlacement();
        FitToWorkArea();
        StateChanged += (_, _) =>
        {
            // With WindowChrome, a maximized window extends beyond the work area.
            RootGrid.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaxIcon.Data = (System.Windows.Media.Geometry)FindResource(WindowState == WindowState.Maximized ? "I.Restore" : "I.Maximize");
        };
        PreviewKeyDown += OnGlobalKeys;
        InitSplit();
        InitTools();
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;

        // Vault: locked on opening if it is on; it locks on inactivity and when Windows is locked.
        var vault = AppServices.Current.Vault;
        void OnVault() => Dispatcher.BeginInvoke(ApplyVaultState);
        vault.LockStateChanged += OnVault;
        Closed += (_, _) => { vault.LockStateChanged -= OnVault; _idleTimer.Stop(); };
        ApplyVaultState();
        _idleTimer.Tick += (_, _) =>
        {
            var m = VaultUi.IdleMinutes;
            if (vault.IsUnlocked && m > 0 && VaultUi.SystemIdle() >= TimeSpan.FromMinutes(m))
            {
                AppServices.Current.Log.Write($"Vault locked after {m} min of inactivity.");
                vault.Lock();
            }
        };
        _idleTimer.Start();
    }

    private readonly System.Windows.Threading.DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(15) };

    public bool IsVaultLocked { get; private set; }

    /// <summary>With the vault locked, the whole work area (sidebar and tabs) is hidden and only the unlock panel is shown.</summary>
    private void ApplyVaultState()
    {
        var vault = AppServices.Current.Vault;
        var locked = vault.IsConfigured && !vault.IsUnlocked;
        if (locked == IsVaultLocked && (locked ? VaultLockHost.Content != null : VaultLockHost.Content == null)) return;
        IsVaultLocked = locked;
        if (locked) CloseTools(false);
        Workspace.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        Workspace.IsEnabled = !locked;
        VaultLockHost.Content = locked ? new VaultLockView() : null;
        VaultLockHost.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Workstation lock: remote content is hidden (native controls are hidden with their container) and input is not accepted.
    /// Sessions and transfers continue; on unlocking, their current state is shown.
    /// </summary>
    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var locked = e.Reason is Microsoft.Win32.SessionSwitchReason.SessionLock or Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect or Microsoft.Win32.SessionSwitchReason.RemoteDisconnect;
            var unlocked = e.Reason is Microsoft.Win32.SessionSwitchReason.SessionUnlock or Microsoft.Win32.SessionSwitchReason.ConsoleConnect or Microsoft.Win32.SessionSwitchReason.RemoteConnect;
            if (!locked && !unlocked) return;
            if (locked && AppServices.Current.Vault.IsUnlocked) AppServices.Current.Vault.Lock();
            TabContent.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
            LockPanel.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
            TabContent.IsEnabled = !locked;
            AppServices.Current.Log.Write(locked ? "Workstation locked: content hidden." : "Workstation unlocked.");
        });
    }

    public MainViewModel ViewModel => _vm;

    // ───────────── sidebar: width and visibility (per user) ─────────────

    private const double DefaultSidebarWidth = 268;
    private double _sidebarWidth = DefaultSidebarWidth;

    private bool SidebarVisible => Sidebar.Visibility == Visibility.Visible;

    private void RestoreSidebar()
    {
        var v = AppServices.Current.Inventory.GetSetting("ui.sidebar");
        var parts = v?.Split(';') ?? [];
        if (parts.Length > 0 && double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w))
            _sidebarWidth = Math.Clamp(w, SideColumn.MinWidth, SideColumn.MaxWidth);
        SetSidebar(parts.Length < 2 || parts[1] != "0", save: false);
    }

    private void SetSidebar(bool visible, bool save = true)
    {
        Sidebar.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        Splitter.Visibility = Sidebar.Visibility;
        if (visible) { SideColumn.MinWidth = 200; SideColumn.Width = new GridLength(_sidebarWidth); SplitterColumn.Width = new GridLength(5); }
        else { SideColumn.MinWidth = 0; SideColumn.Width = new GridLength(0); SplitterColumn.Width = new GridLength(0); }
        if (save) SaveSidebar();
    }

    private void SaveSidebar() =>
        AppServices.Current.Inventory.SetSetting("ui.sidebar",
            _sidebarWidth.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";" + (SidebarVisible ? "1" : "0"));

    public void ToggleSidebar() { CloseTools(false); SetSidebar(!SidebarVisible); }

    private void OnToggleSidebar(object sender, RoutedEventArgs e) => ToggleSidebar();

    private void OnSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _sidebarWidth = Math.Clamp(SideColumn.ActualWidth, SideColumn.MinWidth, SideColumn.MaxWidth);
        SaveSidebar();
    }

    // Global shortcuts: they only act when the focus is in Setplecs controls.
    // With the focus in the terminal or the remote desktop, keys go to the session.
    private void OnGlobalKeys(object sender, KeyEventArgs e)
    {
        if (IsVaultLocked) return;
        if (_toolsOpen && e.Key == Key.Escape) { CloseTools(true); e.Handled = true; return; }
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (ctrl && e.Key == Key.K) { FocusSearch(); e.Handled = true; }
        else if (ctrl && e.Key == Key.N) { _vm.NewConnection(); e.Handled = true; }
        else if (ctrl && e.Key == Key.B) { ToggleSidebar(); e.Handled = true; }
        // Ctrl+Shift+1…4: active pane (Ctrl+Alt is AltGr on the Spanish keyboard and would type “|”, “@”…).
        else if (ctrl && shift && e.Key is >= Key.D1 and <= Key.D4 && _vm.IsSplit) { _vm.ActivateCell(e.Key - Key.D1); FocusActiveCell(); e.Handled = true; }
        else if (ctrl && e.Key == Key.Tab) { CycleTab(shift ? -1 : 1); e.Handled = true; }
        else if (ctrl && e.Key == Key.F4 && _vm.SelectedTab is { CanClose: true } t) { _ = _vm.CloseTab(t); e.Handled = true; }
    }

    public void CycleTab(int delta)
    {
        if (_vm.Tabs.Count == 0) return;
        var i = Math.Max(0, _vm.Tabs.IndexOf(_vm.SelectedTab!));
        _vm.SelectedTab = _vm.Tabs[(i + delta + _vm.Tabs.Count) % _vm.Tabs.Count];
    }

    public void FocusSearch()
    {
        _vm.SelectedTab = _vm.ConnectionsTab;
        Dispatcher.BeginInvoke(() => ConnectionsView.Current?.FocusSearch(), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OnNavScanner(object s, RoutedEventArgs e) => _vm.OpenTool("scanner", Loc.T("Nav.Scanner"), "I.Target", () => new ScannerView(_vm));
    private void OnNavPing(object s, RoutedEventArgs e) => _vm.OpenTool("ping", Loc.T("Nav.Ping"), "I.Pulse", () => new DiagnosticsView(_vm, DiagnosticsMode.Ping));
    private void OnNavDns(object s, RoutedEventArgs e) => _vm.OpenTool("dns", Loc.T("Nav.Dns"), "I.Globe", () => new DiagnosticsView(_vm, DiagnosticsMode.Dns));
    private void OnNavVault(object s, RoutedEventArgs e) => _vm.OpenTool("vault", Loc.T("Nav.Vault"), "I.Shield", () => new VaultView(_vm));
    private void OnSettings(object s, RoutedEventArgs e) => _vm.OpenTool("settings", Loc.T("Nav.Settings"), "I.Settings", () => new SettingsView(_vm));

    private async void OnCloseTab(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TabViewModel t) await _vm.CloseTab(t);
    }

    private void OnSpaceMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Add(string text, Action a, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        Add(Loc.T("Space.New"), () => { if (SetplecsDialog.Prompt(L.T("New space"), L.T("Name of the customer or space")) is { } n) _vm.CreateSpace(n); });
        Add(Loc.T("Space.Rename"), () =>
        {
            if (_vm.SelectedSpace is { } sp && SetplecsDialog.Prompt(L.T("Rename space"), L.T("Name"), sp.Name,
                    L.T("Changing the name does not alter devices, profiles or trust: they are referenced by identifier.")) is { } n)
                _vm.RenameSpace(sp, n);
        }, _vm.SelectedSpace != null);
        Add(Loc.T("Space.Archive"), () => { if (_vm.SelectedSpace is { } sp) _vm.ArchiveSpace(sp); }, _vm.SelectedSpace != null);
        menu.IsOpen = true;
    }

    private void OnMinimize(object s, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximize(object s, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void OnClose(object s, RoutedEventArgs e) => Close();

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closingConfirmed) { base.OnClosing(e); return; }
        var sessions = _vm.Tabs.OfType<SessionTabViewModel>().Where(t => t.IsConnected || t.IsBusy).ToList();
        var transfers = _vm.Tabs.OfType<SshTabViewModel>().Sum(t => t.Transfers?.Jobs.Count(j => j.IsActive) ?? 0);
        if (sessions.Count > 0 || transfers > 0)
        {
            var msg = L.F($"There are {sessions.Count} open session(s)") + (transfers > 0 ? L.F($" and {transfers} transfer(s) in progress") : "") +
                      L.T(". When you exit they are disconnected (remote Windows sessions stay open on their servers) and transfers are canceled without leaving partial files as complete. ") +
                      L.T("Tabs will be remembered without reconnecting.");
            if (SetplecsDialog.Ask(L.T("Exit Setplecs"), msg, L.T("Exit")) != 0) { e.Cancel = true; return; }
        }
        e.Cancel = true;
        _vm.SaveRememberedTabs();
        SavePlacement();
        foreach (var t in _vm.Tabs.ToList())
            if (t is SessionTabViewModel s) { try { await ForceClose(s); } catch { } }
        _closingConfirmed = true;
        // Without sessions, the awaits finish synchronously and we are still inside OnClosing:
        // Close() here throws InvalidOperationException. It is deferred to the next dispatcher cycle.
        _ = Dispatcher.BeginInvoke(Close);
    }

    private static async Task ForceClose(SessionTabViewModel s)
    {
        if (s is SshTabViewModel ssh)
        {
            ssh.Transfers?.CancelAll(L.T("Setplecs was closed."));
            if (ssh.Transfers != null) await ssh.Transfers.DisposeAsync();
            if (ssh.Sftp != null) await ssh.Sftp.DisposeAsync();
            await ssh.Terminal.DisposeAsync();
        }
        else await s.CloseAsync();
        s.Unregister();
    }

    // ───────────── window position per user ─────────────

    private void RestorePlacement()
    {
        var v = AppServices.Current.Inventory.GetSetting("ui.window");
        if (v?.Split(';') is not [var l, var t, var w, var h, var max]) return;
        if (!double.TryParse(l, System.Globalization.CultureInfo.InvariantCulture, out var left) ||
            !double.TryParse(t, System.Globalization.CultureInfo.InvariantCulture, out var top) ||
            !double.TryParse(w, System.Globalization.CultureInfo.InvariantCulture, out var width) ||
            !double.TryParse(h, System.Globalization.CultureInfo.InvariantCulture, out var height)) return;
        // Reasonable limits: the title bar (drag area) must be visible on the virtual desktop;
        // if not (different DPI, monitor removed), the default position is used.
        var vs = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var header = new Rect(left, top, Math.Max(0, width), HeaderHeight);
        var visible = Rect.Intersect(vs, header);
        if (visible.IsEmpty || visible.Height < HeaderHeight || visible.Width < 120) return;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = left; Top = top; Width = Math.Max(MinWidth, width); Height = Math.Max(MinHeight, height);
        if (max == "1") WindowState = WindowState.Maximized;
    }

    private const double HeaderHeight = 56;

    /// <summary>
    /// The window cannot be larger than the work area or start with the title bar outside it
    /// (CenterScreen does not clip: at 1480×920 on a small screen the title bar would be above the edge).
    /// </summary>
    private void FitToWorkArea()
    {
        var wa = SystemParameters.WorkArea;
        if (WindowStartupLocation != WindowStartupLocation.Manual)
        {
            Width = Math.Min(Width, wa.Width);
            Height = Math.Min(Height, wa.Height);
            MinWidth = Math.Min(MinWidth, wa.Width);
            MinHeight = Math.Min(MinHeight, wa.Height);
            return;
        }
        // Position restored on the main monitor: it is adjusted to its work area. On other monitors
        // RestorePlacement already requires the title bar to be visible.
        if (!wa.Contains(new Point(Left, Top)) && !wa.Contains(new Point(Left + Width, Top))) return;
        // The minimums are limited too: otherwise WPF would impose 1024×640 on smaller work areas.
        MinWidth = Math.Min(MinWidth, wa.Width);
        MinHeight = Math.Min(MinHeight, wa.Height);
        Width = Math.Min(Width, wa.Width);
        Height = Math.Min(Height, wa.Height);
        Left = Math.Clamp(Left, wa.Left, Math.Max(wa.Left, wa.Right - Width));
        Top = Math.Clamp(Top, wa.Top, Math.Max(wa.Top, wa.Bottom - Height));
    }

    private void SavePlacement()
    {
        var r = RestoreBounds;
        var ci = System.Globalization.CultureInfo.InvariantCulture;
        AppServices.Current.Inventory.SetSetting("ui.window",
            string.Join(';', r.Left.ToString(ci), r.Top.ToString(ci), r.Width.ToString(ci), r.Height.ToString(ci), WindowState == WindowState.Maximized ? "1" : "0"));
    }
}
