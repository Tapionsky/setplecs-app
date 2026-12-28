using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Setplecs.App.Controls;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Sessions;

namespace Setplecs.App.Views;

/// <summary>Serial console tab: header, error notice and xterm.js terminal (the same one as SSH).</summary>
public sealed class SerialSessionView : UserControl
{
    private SerialTabViewModel? _vm;
    private readonly TerminalHost _term = new();
    private readonly TextBlock _placeholder = new() { Text = L.T("Preparing terminal…"), Style = SetplecsDialog.Res<Style>("T.Secondary"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, MaxWidth = 520 };
    private readonly Button _logButton;
    private bool _termReady;

    public SerialSessionView()
    {
        var root = new Grid { Margin = new Thickness(22, 18, 22, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = SessionChrome.Header(nameof(SerialTabViewModel.HeaderEndpointText), out var actions);
        actions.Children.Add(SessionChrome.Action(L.T("Send Break"), OnBreak, nameof(SessionTabViewModel.IsConnected),
            tooltip: L.T("Break signal on the serial line (300 ms): enters ROMMON or the password recovery menu on many devices.")));
        _logButton = SessionChrome.Action(L.T("Save log"), OnToggleLog, tooltip: L.T("Saves everything the device shows in Documents\\Setplecs\\COM logs."));
        actions.Children.Add(_logButton);
        actions.Children.Add(SessionChrome.Action(Loc.T("Session.Connect"), OnConnect, nameof(SessionTabViewModel.CanConnect)));
        actions.Children.Add(SessionChrome.Action(Loc.T("Session.Disconnect"), OnDisconnect, nameof(SessionTabViewModel.IsConnected)));
        var more = SessionChrome.Action("…", OnMore, tooltip: L.T("More actions"));
        System.Windows.Automation.AutomationProperties.SetName(more, L.T("More serial console actions"));
        actions.Children.Add(more);
        root.Children.Add(header);

        var banner = SessionChrome.FailureBanner(out var bannerButtons);
        bannerButtons.Children.Add(SessionChrome.Action(Loc.T("Session.EditConnection"), OnEdit));
        bannerButtons.Children.Add(SessionChrome.Action(Loc.T("Session.Reconnect"), OnConnect, primary: true));
        Grid.SetRow(banner, 1);
        root.Children.Add(banner);

        var frameGrid = new Grid();
        frameGrid.Children.Add(_term);
        frameGrid.Children.Add(_placeholder);
        var frame = new Border
        {
            CornerRadius = (CornerRadius)Application.Current.FindResource("R.Session"), BorderBrush = SetplecsDialog.Res<Brush>("B.Border"), BorderThickness = new Thickness(1),
            Background = SetplecsDialog.Res<Brush>("B.Terminal"), Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(8), Child = frameGrid, ClipToBounds = true,
        };
        Grid.SetRow(frame, 2);
        root.Children.Add(frame);
        Content = root;

        _term.Ready += OnTermReady;
        _term.Input += data => _vm?.Terminal.Send(data);
        _term.PasteRequested += OnPaste;
        _term.Failed += msg => Ui.Post(() => { _term.Visibility = Visibility.Collapsed; _placeholder.Visibility = Visibility.Visible; _placeholder.Text = msg; });
        DataContextChanged += (_, _) => Attach(DataContext as SerialTabViewModel);
        IsVisibleChanged += (_, _) => { if (IsVisible && _vm is { IsConnected: true, IsSelected: true }) Dispatcher.BeginInvoke(() => _term.FocusTerminal()); };
    }

    public void FocusTerminal() { if (_vm?.IsConnected == true) _term.FocusTerminal(); }

    private MainViewModel? Main => (Window.GetWindow(this) as MainWindow)?.ViewModel;

    private void Attach(SerialTabViewModel? vm)
    {
        if (_vm == vm || vm is null) return;
        _vm = vm;
        vm.Terminal.Output += (_, bytes) => Ui.Post(() => _term.Write(bytes));
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SessionTabViewModel.State)) OnStateChanged();
            if (e.PropertyName == nameof(SerialTabViewModel.IsLogging)) UpdateLogButton();
        };
        UpdateLogButton();
    }

    private void OnTermReady(uint cols, uint rows)
    {
        _termReady = true;
        _placeholder.Visibility = Visibility.Collapsed;
        if (_vm is null) return;
        if (_vm.Remembered) _term.SetState(false, L.T("Remembered tab. Press “Connect” to open the port."));
        if (_vm.AutoConnect) { _vm.AutoConnect = false; _ = Connect(); }
    }

    private async Task Connect()
    {
        if (_vm is null) return;
        if (!_termReady) { _vm.AutoConnect = true; return; }
        _term.SetState(false, L.F($"Opening {_vm.Target.UserAtEndpoint}"));
        await _vm.ConnectAsync();
    }

    private void OnStateChanged()
    {
        if (_vm is null) return;
        switch (_vm.State)
        {
            case SessionState.Connected:
                _term.SetState(true, null);
                // A serial console says nothing until Enter is pressed: the terminal itself says so.
                _term.Write(System.Text.Encoding.UTF8.GetBytes(L.F($"\x1b[2m[Setplecs] {_vm.Terminal.PortName} open at {_vm.Target.Serial.Short}. Press Enter if the device shows nothing.\x1b[0m\r\n")));
                _term.FocusTerminal();
                break;
            case SessionState.Disconnected:
                _term.SetState(false, _vm.Error == SessionError.ConnectionLost ? _vm.FailureText : L.F($"Port closed · {DateTime.Now:HH:mm:ss}"));
                break;
            case SessionState.Failed:
                _term.SetState(false, _vm.FailureText);
                break;
        }
    }

    private async void OnConnect(object sender, RoutedEventArgs e) => await Connect();
    private async void OnDisconnect(object sender, RoutedEventArgs e) { if (_vm != null) await _vm.DisconnectAsync(); }

    private async void OnBreak(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var ok = await _vm.Terminal.SendBreakAsync();
        if (!ok) SetplecsDialog.Info(L.T("Break not sent"), L.T("The adapter did not allow the break signal to be sent. Some cheap USB adapters do not support it."));
        else AppServices.Current.Record(_vm.Target, "Serial", L.T("Break sent"));
        _term.FocusTerminal();
    }

    private void OnToggleLog(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.IsLogging) { _vm.StopLog(); return; }
        try
        {
            var path = _vm.StartLog();
            _term.Write(System.Text.Encoding.UTF8.GetBytes(L.F($"\x1b[2m[Setplecs] Saving the output to {path}\x1b[0m\r\n")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetplecsDialog.Info(L.T("The log could not be created"), ex.Message);
        }
    }

    private void UpdateLogButton()
    {
        if (_vm is null) return;
        _logButton.Content = _vm.IsLogging ? L.T("Stop log") : L.T("Save log");
        _logButton.ToolTip = _vm.IsLogging ? L.F($"Saving to {_vm.LogPath}") : L.T("Saves everything the device shows in Documents\\Setplecs\\COM logs.");
    }

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Add(string text, Action a, bool enabled = true) { var mi = new MenuItem { Header = text, IsEnabled = enabled }; mi.Click += (_, _) => a(); menu.Items.Add(mi); }
        Add(L.T("Open the logs folder"), () =>
        {
            Directory.CreateDirectory(AppPaths.SerialLogs);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.SerialLogs}\"") { UseShellExecute = true });
        });
        Add(L.T("Clear the screen"), () => _term.Reset());
        Add(L.T("Find in the terminal"), () => _term.OpenFind());
        menu.Items.Add(new Separator());
        Add(Loc.T("Session.EditConnection"), () => OnEdit(this, new RoutedEventArgs()), _vm.Target.ProfileId != null);
        menu.IsOpen = true;
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (_vm?.Target is not { AssetId: { } aid, ProfileId: { } pid }) return;
        var inv = AppServices.Current.Inventory;
        if (inv.GetAsset(aid) is { } a && inv.GetProfile(pid) is { } p) Main?.EditProfile(a, p);
    }

    private void OnPaste()
    {
        if (_vm is not { IsConnected: true }) return;
        string text;
        try { text = Clipboard.ContainsText() ? Clipboard.GetText() : ""; } catch { return; }
        var (norm, hadControls) = SshSessionView.SanitizePaste(text);
        if (norm.Length == 0) return;
        var lines = norm.Split('\n');
        var multi = lines.Length > 1 && !(lines.Length == 2 && lines[1].Length == 0);
        if (multi || hadControls)
        {
            var msg = L.F($"You are about to paste {lines.Length} lines into the console of {_vm.Target.DisplayName}. Each line runs as a command on the device.")
                      + (hadControls ? L.T(" Control characters were removed from the copied text.") : "");
            if (SetplecsDialog.Ask(L.T("Review paste"), msg, L.T("Paste")) != 0) { _term.FocusTerminal(); return; }
        }
        _term.Paste(norm);
        _term.FocusTerminal();
    }
}
