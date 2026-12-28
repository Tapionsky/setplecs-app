using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Data;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;

namespace Setplecs.App.Views;

/// <summary>
/// Database tab: table explorer on the left; query editor and results on the right.
/// Run: F5 or Ctrl+Enter (the selection, or all the text). Results are limited to the profile's maximum.
/// </summary>
public sealed class DatabaseSessionView : UserControl
{
    private static T Res<T>(string key) where T : class => SetplecsDialog.Res<T>(key);

    private DatabaseTabViewModel? _vm;
    private DatabaseSession? Session => _vm?.Session;

    private readonly CheckBox _readOnly;
    private readonly ComboBox _databases = new() { MinWidth = 180, Margin = new Thickness(0, 4, 8, 4) };
    private readonly TextBox _editor = new()
    {
        AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.NoWrap, FontSize = 13.5,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalContentAlignment = VerticalAlignment.Top, MinHeight = 90,
    };
    private readonly Button _run, _cancel, _export;
    private readonly TextBlock _status = new() { Style = Res<Style>("T.Small"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) };
    private readonly TextBlock _messages = new() { Style = Res<Style>("T.Small"), TextWrapping = TextWrapping.Wrap, FontFamily = Res<FontFamily>("F.Mono"), Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 6) };
    private readonly ComboBox _resultPicker = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 220 };
    private readonly ListView _results;
    private readonly ListView _objects = ToolKit.Table((L.T("Object"), nameof(DbObject.Display), 230));
    private readonly ListView _columns = ToolKit.Table((L.T("Column"), nameof(DbColumnInfo.Display), 230));
    private readonly TextBox _filter;
    private readonly TextBlock _explorerNote = new() { Style = Res<Style>("T.Small"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 6) };
    private IReadOnlyList<DbObject> _allObjects = [];
    private DbExecution? _last;
    private CancellationTokenSource? _runCts;
    private bool _loadingDatabases;

    public DatabaseSessionView()
    {
        var root = new Grid { Margin = new Thickness(22, 18, 22, 18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = SessionChrome.Header(nameof(DatabaseTabViewModel.HeaderEndpointText), out var actions);
        _readOnly = new CheckBox { Style = Res<Style>("Switch"), VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(_readOnly, L.T("Read-only"));
        var roLabel = new TextBlock { Text = L.T("Read-only"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 16, 0) };
        var ro = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4),
            ToolTip = L.T("Rejects statements that modify data and runs each query in a transaction that is rolled back. It is on by default for Production devices.") };
        ro.Children.Add(_readOnly); ro.Children.Add(roLabel);
        actions.Children.Insert(1, ro);
        System.Windows.Automation.AutomationProperties.SetName(_databases, L.T("Database"));
        _databases.ToolTip = L.T("Active database");
        actions.Children.Insert(2, _databases);
        actions.Children.Add(SessionChrome.Action(Loc.T("Session.Connect"), async (_, _) => await Connect(), nameof(SessionTabViewModel.CanConnect)));
        actions.Children.Add(SessionChrome.Action(Loc.T("Session.Disconnect"), async (_, _) => { if (_vm != null) await _vm.DisconnectAsync(); }, nameof(SessionTabViewModel.IsConnected)));
        root.Children.Add(header);

        var banner = SessionChrome.FailureBanner(out var bannerButtons);
        bannerButtons.Children.Add(SessionChrome.Action(Loc.T("Session.Diagnose"), (_, _) => { if (_vm != null) Main?.OpenDiagnosis(_vm.Target, _vm.Error, _vm.Message); }));
        bannerButtons.Children.Add(SessionChrome.Action(Loc.T("Session.EditConnection"), (_, _) => Edit()));
        bannerButtons.Children.Add(SessionChrome.Action(Loc.T("Session.Reconnect"), async (_, _) => await Connect(), primary: true));
        Grid.SetRow(banner, 1);
        root.Children.Add(banner);

        // Body: explorer | splitter | editor and results
        var body = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(270), MinWidth = 180 });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 360 });

        var explorer = new DockPanel();
        var search = ToolKit.SearchBox(L.T("Find table or view"), out _filter);
        search.Margin = new Thickness(0, 0, 0, 8);
        DockPanel.SetDock(search, Dock.Top);
        explorer.Children.Add(search);
        DockPanel.SetDock(_explorerNote, Dock.Top);
        explorer.Children.Add(_explorerNote);
        var lists = new Grid();
        lists.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star) });
        lists.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        lists.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star) });
        lists.Children.Add(_objects);
        Grid.SetRow(_columns, 2);
        lists.Children.Add(_columns);
        var vsplit = new GridSplitter { Height = 10, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center, ResizeBehavior = GridResizeBehavior.PreviousAndNext, ResizeDirection = GridResizeDirection.Rows };
        Grid.SetRow(vsplit, 1);
        lists.Children.Add(vsplit);
        explorer.Children.Add(lists);
        body.Children.Add(explorer);
        var split = new GridSplitter { Width = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch, ResizeBehavior = GridResizeBehavior.PreviousAndNext };
        Grid.SetColumn(split, 1);
        body.Children.Add(split);

        var work = new Grid();
        work.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        work.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 90 });
        work.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        work.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star), MinHeight = 120 });
        _run = ToolKit.Primary(L.T("Run"), async (_, _) => await Run());
        _run.ToolTip = L.T("Runs the selection or, if there is none, all the text (F5 or Ctrl+Enter)");
        _cancel = ToolKit.Secondary(L.T("Cancel"), (_, _) => _runCts?.Cancel());
        _cancel.IsEnabled = false;
        _export = ToolKit.Secondary(L.T("Export CSV…"), (_, _) => Export());
        _export.IsEnabled = false;
        var copy = ToolKit.Ghost(L.T("Copy rows"), (_, _) => CopyRows());
        var toolbar = ToolKit.Row(_run, _cancel, _export, copy);
        toolbar.Margin = new Thickness(0, 0, 0, 8);
        work.Children.Add(toolbar);
        _editor.FontFamily = Res<FontFamily>("F.Mono");
        System.Windows.Automation.AutomationProperties.SetName(_editor, L.T("SQL query"));
        Grid.SetRow(_editor, 1);
        work.Children.Add(_editor);
        var hsplit = new GridSplitter { Height = 10, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center, ResizeBehavior = GridResizeBehavior.PreviousAndNext, ResizeDirection = GridResizeDirection.Rows };
        Grid.SetRow(hsplit, 2);
        work.Children.Add(hsplit);

        _results = new ListView { Style = Res<Style>("Table"), ItemContainerStyle = Res<Style>("TableRow"), SelectionMode = SelectionMode.Extended };
        _results.Resources.Add(typeof(GridViewColumnHeader), new Style(typeof(GridViewColumnHeader), Res<Style>("GridHeader")));
        VirtualizingPanel.SetIsVirtualizing(_results, true);
        VirtualizingPanel.SetVirtualizationMode(_results, VirtualizationMode.Recycling);
        System.Windows.Automation.AutomationProperties.SetName(_results, L.T("Results"));
        var resultsDock = new DockPanel();
        DockPanel.SetDock(_status, Dock.Top); resultsDock.Children.Add(_status);
        DockPanel.SetDock(_messages, Dock.Top); resultsDock.Children.Add(_messages);
        DockPanel.SetDock(_resultPicker, Dock.Top); resultsDock.Children.Add(_resultPicker);
        resultsDock.Children.Add(_results);
        Grid.SetRow(resultsDock, 3);
        work.Children.Add(resultsDock);
        Grid.SetColumn(work, 2);
        body.Children.Add(work);
        Grid.SetRow(body, 2);
        root.Children.Add(body);
        Content = root;

        _editor.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key == Key.F5 || (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)) { e.Handled = true; await Run(); }
        };
        _editor.TextChanged += (_, _) => { if (_vm != null) _vm.Script = _editor.Text; };
        _readOnly.Checked += (_, _) => { if (Session != null) Session.ReadOnly = true; };
        _readOnly.Unchecked += (_, _) => OnReadOnlyOff();
        _databases.SelectionChanged += async (_, _) => await OnDatabaseChosen();
        _filter.TextChanged += (_, _) => ApplyObjectFilter();
        _objects.SelectionChanged += async (_, _) => await LoadColumns();
        _objects.MouseDoubleClick += async (_, _) => await PreviewSelected();
        _objects.ContextMenu = ObjectMenu();
        _resultPicker.SelectionChanged += (_, _) => ShowResultSet(_resultPicker.SelectedIndex);
        _results.KeyDown += (_, e) => { if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) { CopyRows(); e.Handled = true; } };

        DataContextChanged += (_, _) => Attach(DataContext as DatabaseTabViewModel);
        Loaded += async (_, _) =>
        {
            if (_vm is { AutoConnect: true }) { _vm.AutoConnect = false; await Connect(); }
        };
        UpdateEnabled();
    }

    private MainViewModel? Main => (Window.GetWindow(this) as MainWindow)?.ViewModel;

    private void Attach(DatabaseTabViewModel? vm)
    {
        if (_vm == vm || vm is null) return;
        _vm = vm;
        _editor.Text = vm.Script;
        _readOnly.IsChecked = vm.Session.ReadOnly;
        vm.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName != nameof(SessionTabViewModel.State)) return;
            UpdateEnabled();
            if (vm.State == SessionState.Connected) await AfterConnect();
        };
        vm.CancelRequested += () => _runCts?.Cancel();
        if (vm.Remembered) _status.Text = L.T("Remembered tab. Press “Connect” to open the connection.");
        UpdateEnabled();
    }

    private async Task Connect()
    {
        if (_vm is null) return;
        _status.Text = L.F($"Connecting to {_vm.Target.UserAtEndpoint}…");
        await _vm.ConnectAsync();
        if (_vm.State != SessionState.Connected) _status.Text = "";
    }

    private async Task AfterConnect()
    {
        if (Session is null) return;
        _status.Text = L.F($"Connected · {_vm!.EngineText} {Session.ServerVersion}") + (Session.ReadOnly ? L.T(" · read-only") : "");
        _readOnly.IsChecked = Session.ReadOnly;
        try
        {
            _loadingDatabases = true;
            var dbs = await Session.ListDatabasesAsync();
            _databases.ItemsSource = dbs;
            _databases.SelectedItem = dbs.FirstOrDefault(d => string.Equals(d, Session.CurrentDatabase, StringComparison.OrdinalIgnoreCase));
        }
        catch (DbConnectException ex) { _explorerNote.Text = L.T("The list of databases could not be read: ") + ex.Message; }
        finally { _loadingDatabases = false; }
        await LoadObjects();
        _editor.Focus();
    }

    private async Task OnDatabaseChosen()
    {
        if (_loadingDatabases || Session is null || _databases.SelectedItem is not string db || string.Equals(db, Session.CurrentDatabase, StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            await Session.ChangeDatabaseAsync(db);
            _status.Text = L.F($"Active database: {Session.CurrentDatabase}");
            await LoadObjects();
        }
        catch (DbConnectException ex)
        {
            _status.Text = ex.Message;
            _loadingDatabases = true;
            _databases.SelectedItem = Session.CurrentDatabase;
            _loadingDatabases = false;
        }
    }

    private async Task LoadObjects()
    {
        if (Session is null) return;
        try
        {
            _allObjects = await Session.ListObjectsAsync();
            _explorerNote.Text = _allObjects.Count == 0 ? L.T("This database has no tables visible to the user.") : L.F($"{_allObjects.Count} tables and views");
        }
        catch (DbConnectException ex) { _allObjects = []; _explorerNote.Text = ex.Message; }
        ApplyObjectFilter();
        _columns.ItemsSource = null;
    }

    private void ApplyObjectFilter()
    {
        var f = _filter.Text.Trim();
        _objects.ItemsSource = f.Length == 0 ? _allObjects : _allObjects.Where(o => o.Display.Contains(f, StringComparison.CurrentCultureIgnoreCase)).ToList();
    }

    private async Task LoadColumns()
    {
        if (Session is null || _objects.SelectedItem is not DbObject o) { _columns.ItemsSource = null; return; }
        try { _columns.ItemsSource = await Session.ListColumnsAsync(o); }
        catch (DbConnectException ex) { _explorerNote.Text = ex.Message; }
    }

    private ContextMenu ObjectMenu()
    {
        var m = new ContextMenu();
        var preview = new MenuItem { Header = L.T("Show the first 100 rows") };
        preview.Click += async (_, _) => await PreviewSelected();
        var copy = new MenuItem { Header = L.T("Copy name") };
        copy.Click += (_, _) => { if (_objects.SelectedItem is DbObject o) try { Clipboard.SetText(o.Display); } catch { } };
        m.Items.Add(preview); m.Items.Add(copy);
        return m;
    }

    private async Task PreviewSelected()
    {
        if (Session is null || _objects.SelectedItem is not DbObject o) return;
        _editor.Text = Session.PreviewQuery(o);
        await Run();
    }

    private void OnReadOnlyOff()
    {
        if (Session is null) return;
        if (_vm!.Target.Db.EffectiveReadOnly(_vm.Target.Environment)
            && SetplecsDialog.Ask(L.T("Turn off read-only"), L.F($"“{_vm.Target.DisplayName}” is in {_vm.Target.Environment}. Without read-only, the statements you run will really modify data (with autocommit)."), L.T("Turn off")) != 0)
        {
            _readOnly.IsChecked = true;
            return;
        }
        Session.ReadOnly = false;
        AppServices.Current.Record(_vm.Target, "Database", L.T("Read-only turned off"));
    }

    // ───────────── run ─────────────

    private async Task Run()
    {
        if (Session is null || _vm is not { IsConnected: true } || _runCts != null) return;
        var sql = _editor.SelectionLength > 0 ? _editor.SelectedText : _editor.Text;
        if (string.IsNullOrWhiteSpace(sql)) return;
        _runCts = new CancellationTokenSource();
        UpdateEnabled();
        _status.Text = L.T("Running…");
        _messages.Visibility = Visibility.Collapsed;
        try
        {
            var exec = await Task.Run(() => Session.ExecuteAsync(sql, _runCts.Token));
            _last = exec;
            _status.Text = exec.Summary;
            if (exec.Messages.Count > 0) { _messages.Text = string.Join("\n", exec.Messages.Take(50)); _messages.Visibility = Visibility.Visible; }
            _resultPicker.ItemsSource = exec.ResultSets.Select((r, i) => L.F($"Result {i + 1} · {r.Rows.Count}{(r.Truncated ? "+" : "")} row(s)")).ToList();
            _resultPicker.Visibility = exec.ResultSets.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            _resultPicker.SelectedIndex = exec.ResultSets.Count > 0 ? 0 : -1;
            if (exec.ResultSets.Count == 0) ShowResultSet(-1);
            AppServices.Current.Record(_vm.Target, "Database", L.T("Query run"), Session.ReadOnly ? L.T("read-only") : null);
        }
        catch (DbConnectException ex)
        {
            _status.Text = ex.Error == SessionError.Cancelled ? L.T("Query canceled.") : ex.Message;
        }
        finally
        {
            _runCts.Dispose();
            _runCts = null;
            UpdateEnabled();
        }
    }

    private void ShowResultSet(int index)
    {
        var set = _last is { } l && index >= 0 && index < l.ResultSets.Count ? l.ResultSets[index] : null;
        var gv = new GridView();
        if (set != null)
        {
            for (var i = 0; i < set.Columns.Count; i++)
            {
                var c = set.Columns[i];
                var sample = set.Rows.Take(50).Select(r => r[i]?.Length ?? 4).DefaultIfEmpty(4).Max();
                var width = Math.Clamp(Math.Max(c.Name.Length, sample) * 8 + 24, 70, 420);
                var cell = new FrameworkElementFactory(typeof(TextBlock));
                cell.SetBinding(TextBlock.TextProperty, new Binding($"[{i}]") { TargetNullValue = "NULL" });
                cell.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
                cell.SetValue(TextBlock.FontFamilyProperty, Res<FontFamily>("F.Mono"));
                gv.Columns.Add(new GridViewColumn { Header = new TextBlock { Text = c.Name, ToolTip = c.Type }, Width = width, CellTemplate = new DataTemplate { VisualTree = cell } });
            }
        }
        _results.View = gv;
        _results.ItemsSource = set?.Rows;
        _export.IsEnabled = set is { Rows.Count: > 0 } || set is { Columns.Count: > 0 };
    }

    private DbResultSet? CurrentSet => _last is { } l && _resultPicker.SelectedIndex >= 0 && _resultPicker.SelectedIndex < l.ResultSets.Count ? l.ResultSets[_resultPicker.SelectedIndex] : null;

    private void Export()
    {
        if (CurrentSet is not { } set || _vm is null) return;
        var dlg = new SaveFileDialog { Title = L.T("Export results"), Filter = L.T("CSV (semicolon separated)|*.csv"), FileName = $"{_vm.Target.DisplayName}-{DateTime.Now:yyyyMMdd-HHmm}.csv" };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;
        try { DbCsv.WriteFile(set, dlg.FileName); _status.Text = L.F($"Exported {set.Rows.Count} row(s) to {dlg.FileName}") + (set.Truncated ? L.T(" (result cut at the profile's maximum number of rows)") : ""); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { SetplecsDialog.Info(L.T("Could not export"), ex.Message); }
    }

    private void CopyRows()
    {
        if (CurrentSet is not { } set) return;
        var rows = _results.SelectedItems.Count > 0 ? _results.SelectedItems.OfType<string?[]>().ToList() : set.Rows.ToList();
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(string.Join('\t', set.Columns.Select(c => c.Name)));
        foreach (var r in rows) sb.AppendLine(string.Join('\t', r.Select(v => (v ?? "NULL").Replace('\t', ' ').Replace('\n', ' '))));
        try { Clipboard.SetText(sb.ToString()); _status.Text = L.F($"{rows.Count} row(s) copied (tab separated, to paste into Excel)."); } catch { }
    }

    private void UpdateEnabled()
    {
        var connected = _vm?.IsConnected == true;
        var running = _runCts != null;
        _run.IsEnabled = connected && !running;
        _cancel.IsEnabled = running;
        _databases.IsEnabled = connected && !running;
        _readOnly.IsEnabled = connected || _vm?.CanConnect == true;
        _objects.IsEnabled = connected;
    }

    private void Edit()
    {
        if (_vm?.Target is not { AssetId: { } aid, ProfileId: { } pid }) return;
        var inv = AppServices.Current.Inventory;
        if (inv.GetAsset(aid) is { } a && inv.GetProfile(pid) is { } p) Main?.EditProfile(a, p);
    }
}
