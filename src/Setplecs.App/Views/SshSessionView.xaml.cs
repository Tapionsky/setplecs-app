using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.App.Views;

public partial class SshSessionView : UserControl
{
    private SshTabViewModel? _vm;
    private SshTerminalSession? _hooked;
    private bool _termReady;

    public SshSessionView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as SshTabViewModel);
        Term.Ready += OnTermReady;
        Term.Input += data => _vm?.Terminal.Send(data);
        Term.Resized += (c, r) => _vm?.Terminal.Resize(c, r);
        Term.PasteRequested += OnPasteRequested;
        Term.FocusOut += OnTermFocusOut;
        Term.Failed += msg => Ui.Post(() =>
        {
            TermPlaceholder.Visibility = Visibility.Visible;
            Term.Visibility = Visibility.Collapsed;
            TermPlaceholderText.Text = msg;
        });
        // With several visible panes, only the active tab takes the keyboard.
        IsVisibleChanged += (_, _) => { if (IsVisible && _vm is { IsConnected: true, IsSelected: true }) Dispatcher.BeginInvoke(() => Term.FocusTerminal()); };
        DownloadDirText.Text = L.T("Downloads to ") + SftpPanelViewModel.DownloadDirectory;
        SizeChanged += (_, e) => { if (e.WidthChanged) { FitFilesToWidth(); ApplyHeaderLayout(); } };
        // The natural width of the buttons and of the performance strip changes with the state (Connect/Disconnect, active metrics).
        HeaderActions.SizeChanged += (_, e) => { if (e.WidthChanged) ApplyHeaderLayout(); };
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(VisibilityProperty, typeof(Border))
            .AddValueChanged(MetricsStrip, (_, _) => ApplyHeaderLayout());
    }

    private int _headerMode = -1;

    /// <summary>
    /// Header that adapts to the width of the pane (split view). With room, everything on one row. If it does not fit, the
    /// performance strip moves to its own row and, if it still does not fit, so do the buttons; the device name always keeps
    /// a minimum width and is trimmed with “…” instead of disappearing.
    /// </summary>
    private void ApplyHeaderLayout()
    {
        var w = ActualWidth;
        if (w <= 0) return;
        var compact = w < 1100;
        var tiny = w < 640;
        Root.Margin = compact ? new Thickness(12, 10, 12, 10) : new Thickness(22, 18, 22, 18);
        HeaderCard.Padding = compact ? new Thickness(14, 10, 14, 10) : new Thickness(20, 14, 20, 14);
        HeaderIcon.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        HeaderIdentity.Margin = new Thickness(tiny ? 0 : compact ? 12 : 16, 0, 0, 0);
        HeaderName.FontSize = compact ? 17 : 20;

        // Natural (unlimited) widths of each block.
        var inf = new Size(double.PositiveInfinity, double.PositiveInfinity);
        HeaderActions.Measure(inf);
        var actions = HeaderActions.DesiredSize.Width;
        var metrics = 0.0;
        if (MetricsStrip.Visibility == Visibility.Visible)
        {
            MetricsStrip.Measure(inf);
            metrics = MetricsStrip.DesiredSize.Width + 32;
        }
        var avail = w - Root.Margin.Left - Root.Margin.Right - HeaderCard.Padding.Left - HeaderCard.Padding.Right - 2;
        var ident = (tiny ? 0 : 56 + HeaderIdentity.Margin.Left) + 240;

        // 0: one row · 1: performance below · 2: performance and buttons below
        var mode = avail >= ident + metrics + actions ? 0 : avail >= ident + actions ? 1 : 2;
        var key = mode * 2 + (metrics > 0 ? 1 : 0);
        if (key == _headerMode) return;
        _headerMode = key;

        Grid.SetRow(MetricsHost, mode == 0 ? 0 : mode == 1 ? 1 : 2);
        Grid.SetColumn(MetricsHost, mode == 0 ? 2 : 0);
        Grid.SetColumnSpan(MetricsHost, mode == 0 ? 1 : 4);
        MetricsHost.Margin = mode == 0 ? new Thickness(24, 0, 8, 0) : new Thickness(0, metrics > 0 ? 10 : 0, 0, 0);
        MetricsHost.HorizontalAlignment = HorizontalAlignment.Left;

        Grid.SetRow(HeaderActions, mode == 2 ? 1 : 0);
        Grid.SetColumn(HeaderActions, mode == 2 ? 0 : 3);
        Grid.SetColumnSpan(HeaderActions, mode == 2 ? 4 : 1);
        HeaderActions.Margin = mode == 2 ? new Thickness(0, 10, 0, 0) : new Thickness(0);
        HeaderActions.HorizontalAlignment = HorizontalAlignment.Left;
    }

    /// <summary>Keyboard to the terminal (active pane of the split view).</summary>
    public void FocusTerminal() { if (_vm?.IsConnected == true) Term.FocusTerminal(); }

    private MainViewModel? Main =>(Window.GetWindow(this) as MainWindow)?.ViewModel;

    private void Attach(SshTabViewModel? vm)
    {
        _vm = vm;
        if (vm is null) return;
        if (_hooked != vm.Terminal)
        {
            _hooked = vm.Terminal;
            vm.Terminal.Output += (_, bytes) => Ui.Post(() => Term.Write(bytes));
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SessionTabViewModel.State)) OnStateChanged();
                if (e.PropertyName == nameof(SessionTabViewModel.HostKeyChanged)) FillHostKey();
            };
        }
        ApplyLayout();
    }

    private void ApplyLayout()
    {
        if (_vm is null) return;
        if (_vm.FilesOnly)
        {
            TerminalFrame.Visibility = Visibility.Collapsed;
            Splitter.Visibility = Visibility.Collapsed;
            TermCol.Width = new GridLength(0); TermCol.MinWidth = 0;
            FilesCol.Width = new GridLength(1, GridUnitType.Star);
            FilesPanel.Visibility = Visibility.Visible;
        }
        else
        {
            var show = _vm.ShowFiles;
            FilesPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            Splitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            FilesCol.MinWidth = show ? 320 : 0;
            FilesCol.Width = show ? new GridLength(Math.Max(460, FilesCol.ActualWidth)) : new GridLength(0);
            _vm.PropertyChanged -= OnShowFilesChanged;
            _vm.PropertyChanged += OnShowFilesChanged;
        }
        // Files-only tabs: connect when shown.
        if (_vm.FilesOnly && _vm.AutoConnect) { _vm.AutoConnect = false; _ = ConnectFilesOnly(); }
    }

    private void OnShowFilesChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SshTabViewModel.ShowFiles) || _vm is null) return;
        var show = _vm.ShowFiles;
        FilesPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Splitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        FilesCol.MinWidth = show ? 320 : 0;
        FilesCol.Width = show ? new GridLength(460) : new GridLength(0);
        FitFilesToWidth();
    }

    /// <summary>
    /// In a narrow pane (split view) the SFTP panel takes a proportional share instead of a fixed 460 px,
    /// so that the terminal is still useful.
    /// </summary>
    private void FitFilesToWidth()
    {
        if (_vm is null || _vm.FilesOnly || !_vm.ShowFiles || ActualWidth <= 0) return;
        if (ActualWidth < 1200)
        {
            // 320 px is the minimum for the panel not to be cut off.
            var w = Math.Clamp(ActualWidth * 0.45, 320, 460);
            FilesCol.MinWidth = 320;
            FilesCol.Width = new GridLength(w);
        }
        else if (FilesCol.ActualWidth < 320) { FilesCol.MinWidth = 320; FilesCol.Width = new GridLength(460); }
    }

    private void OnTermReady(uint cols, uint rows)
    {
        _termReady = true;
        TermPlaceholder.Visibility = Visibility.Collapsed;
        if (_vm is null) return;
        if (_vm.Remembered)
            Term.SetState(false, L.T("Remembered tab. Press “Connect” to open the session."));
        if (_vm.AutoConnect) { _vm.AutoConnect = false; _ = Connect(); }
    }

    private async Task Connect()
    {
        if (_vm is null) return;
        if (_vm.FilesOnly) { await ConnectFilesOnly(); return; }
        if (!_termReady) { _vm.AutoConnect = true; return; }
        var (c, r) = (Math.Max(Term.Cols, 20u), Math.Max(Term.Rows, 5u));
        Term.SetState(false, L.F($"Connecting to {_vm.Target.UserAtEndpoint}"));
        await _vm.ConnectAsync(c, r);
    }

    private async Task ConnectFilesOnly()
    {
        if (_vm is null) return;
        await _vm.Files.OpenAsync();
        if (_vm.Sftp is { State: SessionState.Connected }) _vm.ApplyFilesState(SessionState.Connected, SessionError.None, null);
    }

    private void OnStateChanged()
    {
        if (_vm is null || _vm.FilesOnly) return;
        switch (_vm.State)
        {
            case SessionState.Connected:
                Term.SetState(true, null);
                Term.FocusTerminal();
                // On reconnecting, earlier input and pastes are not replayed (the queue lives in the attempt).
                if (_vm.ShowFiles && !_vm.Files.Connected) _ = _vm.Files.OpenAsync();
                break;
            case SessionState.Disconnected:
                Term.SetState(false, L.F($"Disconnected · {DateTime.Now:HH:mm:ss}"));
                break;
            case SessionState.Failed:
                Term.SetState(false, $"{_vm.FailureText}");
                break;
        }
    }

    /// <summary>On files-only tabs it connects the SFTP session, not the terminal.</summary>
    private HostKeyCheck? LastHostKey => _vm is null ? null : _vm.FilesOnly ? _vm.Sftp?.LastHostKey : _vm.Terminal.LastHostKey;

    private void FillHostKey()
    {
        if (_vm is null || !_vm.HostKeyChanged) return;
        var hk = LastHostKey;
        if (hk is null) return;
        OldFingerprint.Text = string.Join("  ", hk.Registered.Select(r => $"{r.Algorithm} {r.Fingerprint}"));
        NewFingerprint.Text = $"{hk.Algorithm} {hk.PresentedFingerprint}";
    }

    // ───────────── header ─────────────

    private async void OnConnect(object sender, RoutedEventArgs e) => await Connect();

    private void OnMetricsPause(object sender, RoutedEventArgs e) { if (_vm != null) _vm.Metrics.Paused = !_vm.Metrics.Paused; }
    private void OnMetricsCopy(object sender, RoutedEventArgs e) => _vm?.Metrics.CopySummary();

    private async void OnDisconnect(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.Transfers?.HasActive == true && _vm.FilesOnly)
        {
            if (SetplecsDialog.Ask(L.T("Transfers in progress"), L.T("Disconnecting will cancel the active transfers."), L.T("Disconnect")) != 0) return;
            _vm.Transfers.CancelAll(L.T("Disconnected by the user."));
        }
        await _vm.DisconnectAsync();
    }

    private void OnSaveConnection(object sender, RoutedEventArgs e) { if (_vm != null) Main?.SaveQuickSession(_vm); }
    private void OnDiagnose(object sender, RoutedEventArgs e) { if (_vm != null) Main?.OpenDiagnosis(_vm.Target, _vm.Error, _vm.Message); }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (_vm?.Target is not { AssetId: { } aid, ProfileId: { } pid }) return;
        var inv = AppServices.Current.Inventory;
        if (inv.GetAsset(aid) is { } a && inv.GetProfile(pid) is { } p) Main?.EditProfile(a, p);
    }

    private async void OnFilesToggled(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (!_vm.Files.Connected && _vm.IsConnected) await _vm.Files.OpenAsync();
    }

    /// <summary>Verified replacement: the user pastes the fingerprint obtained through another channel; it is replaced only if it matches.</summary>
    private async void OnReplaceHostKey(object sender, RoutedEventArgs e)
    {
        if (_vm is null || LastHostKey is not { Outcome: HostKeyOutcome.Changed } hk) return;
        var pasted = SetplecsDialog.Prompt(L.T("Replace server fingerprint"),
            L.T("Fingerprint verified through an independent channel"),
            "",
            L.F($"Destination: {_vm.Target.Endpoint} · space “{AppServices.Current.SpaceName(_vm.Target.SpaceId)}”\n") +
            L.F($"Algorithm: {hk.Algorithm}\nPresented fingerprint: {hk.PresentedFingerprint}\n\n") +
            L.T("Paste the fingerprint given by the administrator or the server console (for example, ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub). ") +
            L.T("The previous fingerprint is kept in the trust history as replaced."));
        if (pasted is null) return;
        if (!FingerprintMatches(pasted, hk.PresentedFingerprint))
        {
            SetplecsDialog.Info(L.T("The fingerprint does not match"), L.T("The fingerprint you entered does not match the one presented by the server. Nothing was changed and the connection is still blocked."));
            return;
        }
        AppServices.Current.Trust.Replace(_vm.Target.SpaceId, Protocol.Ssh, _vm.Target.Host, _vm.Target.Port, hk.Algorithm, hk.PresentedFingerprint);
        AppServices.Current.Record(_vm.Target, L.T("Trust"), L.T("Fingerprint replaced"), hk.Algorithm);
        await Connect();
    }

    internal static bool FingerprintMatches(string pasted, string presented)
    {
        static string Norm(string s)
        {
            s = s.Trim();
            // Accepts the full line from ssh-keygen -lf: “256 SHA256:xxxx comment (ED25519)”.
            var token = s.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) ?? s;
            if (token.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)) token = token[7..];
            return token.TrimEnd('=');
        }
        return string.Equals(Norm(pasted), Norm(presented), StringComparison.Ordinal);
    }

    // ───────────── terminal ─────────────

    private void OnPasteRequested()
    {
        if (_vm is not { IsConnected: true }) return;
        string text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; } catch { return; }
        if (text.Length == 0) return;
        // A lone CR also runs a command; control characters (ESC above all) could close bracketed
        // paste mode. Line breaks are normalized and controls removed before counting.
        var (norm, hadControls) = SanitizePaste(text);
        text = norm;
        if (text.Length == 0) return;
        var lines = text.Split('\n');
        var multi = lines.Length > 1 && !(lines.Length == 2 && lines[1].Length == 0);
        if (multi || hadControls || text.Length > 4000)
        {
            var preview = string.Join("\n", lines.Take(12)) + (lines.Length > 12 ? L.F($"\n… ({lines.Length - 12} more lines)") : "");
            var body = new StackPanel();
            body.Children.Add(SetplecsDialog.Text(L.F($"You are about to paste {lines.Length} lines ({text.Length} characters) into {_vm.Target.UserAtEndpoint}. Each line break may run a command on the server.")));
            if (hadControls)
                body.Children.Add(SetplecsDialog.Text(L.T("The copied text contained control characters or escape sequences. They were removed; review the content before pasting it."), "T.FieldError"));
            var box = SetplecsDialog.ReadOnlyMono(preview);
            box.MaxHeight = 260; box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            body.Children.Add(box);
            var d = new SetplecsDialog(L.T("Review paste"), 640) { Body = body };
            var choice = -1;
            d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
            d.AddButton(L.T("Paste as a single line"), false, dd => { choice = 1; dd.DialogResult = true; });
            d.AddButton(L.T("Paste"), true, dd => { choice = 0; dd.DialogResult = true; }, isDefault: true);
            if (d.ShowDialog() != true) { Term.FocusTerminal(); return; }
            if (choice == 1) text = string.Join(" ", lines.Where(l => l.Length > 0));
        }
        Term.Paste(text);
        Term.FocusTerminal();
    }

    /// <summary>
    /// Normalizes CRLF and lone CR to LF and removes C0, DEL and C1 control characters except tab and LF.
    /// Returns whether any was removed.
    /// </summary>
    internal static (string Text, bool HadControls) SanitizePaste(string text)
    {
        var s = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var sb = new System.Text.StringBuilder(s.Length);
        var removed = false;
        foreach (var ch in s)
        {
            if ((ch < 0x20 && ch != '\t' && ch != '\n') || ch == 0x7F || ch is >= '\u0080' and <= '\u009F') { removed = true; continue; }
            sb.Append(ch);
        }
        return (sb.ToString(), removed);
    }

    private void OnTermFocusOut(string kind)
    {
        var w = Window.GetWindow(this) as MainWindow;
        if (w is null) return;
        switch (kind)
        {
            case "search": w.FocusSearch(); break;
            case "next-tab": w.CycleTab(+1); break;
            case "prev-tab": w.CycleTab(-1); break;
        }
    }

    // ───────────── browser ─────────────

    private SftpPanelViewModel? Files => _vm?.Files;

    private IReadOnlyList<RemoteEntryViewModel> Selection => FileList.SelectedItems.OfType<RemoteEntryViewModel>().ToList();

    private void OnFileSelection(object sender, SelectionChangedEventArgs e)
    {
        if (Files is null) return;
        var sel = Selection;
        Files.SingleSelectedName = sel.Count == 1 ? sel[0].Name : null;
        Files.SelectedCount = sel.Count;
    }

    private async void OnFileDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Files is null || (e.OriginalSource as FrameworkElement)?.DataContext is not RemoteEntryViewModel item) return;
        await Files.OpenEntryAsync(item);
    }

    private async void OnFileKeys(object sender, KeyEventArgs e)
    {
        if (Files is null) return;
        var sel = Selection;
        switch (e.Key)
        {
            case Key.Enter when sel.Count == 1: e.Handled = true; await Files.OpenEntryAsync(sel[0]); break;
            case Key.Back: e.Handled = true; await Files.UpAsync(); break;
            case Key.F5: e.Handled = true; await Files.RefreshAsync(); break;
            case Key.F2 when sel.Count == 1: e.Handled = true; await Files.RenameAsync(sel[0]); break;
            case Key.Delete when sel.Count > 0: e.Handled = true; await Files.DeleteAsync(sel); break;
            case Key.Apps: e.Handled = true; ShowFilesMenu(FileList); break;
        }
    }

    private async void OnPathKey(object sender, KeyEventArgs e)
    {
        if (Files is null) return;
        if (e.Key == Key.Enter)
        {
            var p = Files.PathInput.Trim();
            if (p.Length > 0) await Files.NavigateAsync(p);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) { Files.PathInput = Files.CurrentPath; e.Handled = true; }
    }

    private async void OnUp(object sender, RoutedEventArgs e) { if (Files != null) await Files.UpAsync(); }
    private async void OnRefresh(object sender, RoutedEventArgs e) { if (Files != null) await Files.RefreshAsync(); }
    private async void OnNewFolder(object sender, RoutedEventArgs e) { if (Files != null) await Files.CreateFolderAsync(); }
    private async void OnFilesReconnect(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.FilesOnly) await ConnectFilesOnly(); else await _vm.Files.OpenAsync();
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (Files is null) return;
        var sel = Selection;
        if (sel.Count == 0) { SetplecsDialog.Info(L.T("Download"), L.T("Select one or more files or folders in the list.")); return; }
        await Files.DownloadAsync(sel);
    }

    private async void OnDownloadTo()
    {
        if (Files is null) return;
        var sel = Selection;
        if (sel.Count == 0) return;
        var dlg = new OpenFolderDialog { Title = L.T("Local destination folder"), InitialDirectory = SftpPanelViewModel.DownloadDirectory };
        if (dlg.ShowDialog() == true) await Files.DownloadAsync(sel, dlg.FolderName);
    }

    private void OnUpload(object sender, RoutedEventArgs e)
    {
        if (Files is null) return;
        var dlg = new OpenFileDialog { Multiselect = true, Title = L.F($"Upload to {Files.CurrentPath}"), CheckFileExists = true };
        if (dlg.ShowDialog() == true) Files.Upload(dlg.FileNames);
    }

    private void OnUploadFolder()
    {
        if (Files is null) return;
        var dlg = new OpenFolderDialog { Title = L.F($"Upload folder to {Files.CurrentPath}") };
        if (dlg.ShowDialog() == true) Files.Upload([dlg.FolderName]);
    }

    private void OnFilesDragOver(object sender, DragEventArgs e)
    {
        e.Effects = Files?.CanOperate == true && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnFilesDrop(object sender, DragEventArgs e)
    {
        if (Files?.CanOperate != true || e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        // Dragging goes through the same queue and the same conflict rules as the button.
        var files = paths.Count(File.Exists);
        var dirs = paths.Count(Directory.Exists);
        var msg = L.F($"Upload {(files > 0 ? L.F($"{files} file(s)") : "")}{(files > 0 && dirs > 0 ? L.T(" and ") : "")}{(dirs > 0 ? L.F($"{dirs} folder(s)") : "")} to {Files.CurrentPath} on {_vm!.Target.UserAtEndpoint}?");
        if (SetplecsDialog.Ask(L.T("Upload files"), msg, L.T("Upload")) == 0) Files.Upload(paths);
    }

    private void OnFilesMore(object sender, RoutedEventArgs e) => ShowFilesMenu((UIElement)sender);

    private void ShowFilesMenu(UIElement anchor)
    {
        if (Files is null) return;
        var sel = Selection;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Add(string text, Action a, bool enabled = true, string gesture = "")
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled, InputGestureText = gesture };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        var can = Files.CanOperate;
        Add(L.T("Download to…"), OnDownloadTo, can && sel.Count > 0);
        Add(L.T("Upload local folder…"), OnUploadFolder, can);
        menu.Items.Add(new Separator());
        Add(Loc.T("Sftp.Rename"), () => _ = Files.RenameAsync(sel[0]), can && sel.Count == 1, "F2");
        Add(Loc.T("Sftp.Delete"), () => _ = Files.DeleteAsync(sel), can && sel.Count > 0, L.T("Del"));
        Add(L.T("Copy remote path"), () => { try { Clipboard.SetText(sel.Count == 1 ? sel[0].Entry.FullPath : Files.CurrentPath); } catch { } });
        menu.Items.Add(new Separator());
        var hidden = new MenuItem { Header = Loc.T("Sftp.ShowHidden"), IsCheckable = true, IsChecked = Files.ShowHidden };
        hidden.Click += (_, _) => Files.ShowHidden = hidden.IsChecked;
        menu.Items.Add(hidden);
        Add(L.T("Change downloads folder…"), () =>
        {
            var dlg = new OpenFolderDialog { Title = L.T("Local folder for downloads"), InitialDirectory = SftpPanelViewModel.DownloadDirectory };
            if (dlg.ShowDialog() != true) return;
            AppServices.Current.Inventory.SetSetting("sftp.downloadDir", dlg.FolderName);
            DownloadDirText.Text = L.T("Downloads to ") + dlg.FolderName;
        });
        Add(L.T("Open downloads folder"), () =>
        {
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(SftpPanelViewModel.DownloadDirectory) { UseShellExecute = true }); } catch { }
        });
        menu.IsOpen = true;
    }

    private void OnCancelJob(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is TransferJobViewModel j) Files?.Cancel(j); }
    private void OnRetryJob(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.Tag is TransferJobViewModel j) Files?.Retry(j); }
    private void OnRetryFailed(object sender, RoutedEventArgs e) => Files?.RetryFailed();
    private void OnClearJobs(object sender, RoutedEventArgs e) => Files?.ClearFinished();
}
