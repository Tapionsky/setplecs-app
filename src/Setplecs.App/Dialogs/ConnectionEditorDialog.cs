using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Setplecs.App.Infrastructure;
using Setplecs.Core.Inventory;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;
using static Setplecs.App.Infrastructure.SetplecsDialog;

namespace Setplecs.App.Dialogs;

public enum EditorOutcome { None, Save, SaveAndConnect, ConnectOnce }

/// <summary>
/// Shared panel for quick creation and editing. First space, protocol and destination; then only the relevant settings.
/// Effective summary before saving. Secrets are captured with protected controls and go to the Windows store.
/// </summary>
public sealed class ConnectionEditorDialog : SetplecsDialog
{
    public EditorOutcome Outcome { get; private set; }
    public Asset? SavedAsset { get; private set; }
    public ConnectionProfile? SavedProfile { get; private set; }
    public ConnectTarget? OneOffTarget { get; private set; }

    private readonly Asset? _asset;
    private readonly ConnectionProfile? _profile;
    private readonly IReadOnlyList<Space> _spaces;
    private readonly IReadOnlyList<Credential> _credentials;

    private readonly ComboBox _space = new() { ItemTemplate = NameTemplate() };
    private readonly TextBox _newSpace = new() { Tag = L.T("Space name (customer)") };
    private readonly Dictionary<Protocol, RadioButton> _proto = [];
    private readonly TextBox _host = new() { Style = Res<Style>("TextBox.Mono"), Tag = L.T("10.20.1.12 or srv.domain.local") };
    private readonly TextBox _port = new() { Style = Res<Style>("TextBox.Mono") };
    private readonly TextBox _name = new() { Tag = L.T("Display name (defaults to the address)") };
    private readonly TextBox _user = new();
    private readonly TextBox _domain = new() { Tag = L.T("Optional") };
    private readonly ComboBox _auth = new();
    private readonly ComboBox _cred = new();
    private readonly TextBox _credAlias = new() { Tag = L.T("Visible alias, e.g. “lab admin”") };
    private readonly PasswordBox _secret = new();
    private readonly TextBox _keyPath = new() { Style = Res<Style>("TextBox.Mono") };
    private readonly ComboBox _resolution = new();
    private readonly CheckBox _nla = new() { Content = L.T("Network Level Authentication (NLA)"), IsChecked = true };
    private readonly CheckBox _clip = new() { Content = L.T("Clipboard"), IsChecked = true };
    private readonly CheckBox _drives = new() { Content = L.T("Local drives") };
    private readonly CheckBox _printers = new() { Content = L.T("Printers") };
    private readonly TextBox _path = new() { Style = Res<Style>("TextBox.Mono") };
    private readonly ComboBox _env = new() { IsEditable = true };
    private readonly ComboBox _site = new() { IsEditable = true };
    private readonly ComboBox _folder = new();
    private static string OsAuto => L.T("Automatic (detect on connect)");
    private readonly ComboBox _os = new() { IsEditable = true };
    private readonly TextBlock _osHint = new() { Style = Res<Style>("T.Small"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private Guid? _initialFolder;
    private sealed record FolderItem(Guid? Id, string Text) { public override string ToString() => Text; }
    private readonly TextBox _tags = new() { Tag = L.T("Separated by commas") };
    private readonly TextBox _notes = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 120, VerticalContentAlignment = VerticalAlignment.Top };
    private readonly TextBlock _hostErr = Err(), _portErr = Err(), _userErr = Err(), _spaceErr = Err(), _credErr = Err();
    private readonly TextBlock _summary = new() { TextWrapping = TextWrapping.Wrap, FontFamily = Res<FontFamily>("F.Mono"), FontSize = 13 };
    private readonly TextBlock _credNote = Text("", "T.Small", 0);
    private StackPanel _userRow = null!, _domainRow = null!, _authRow = null!, _credRow = null!, _aliasRow = null!, _secretRow = null!, _keyRow = null!, _rdpRow = null!, _pathRow = null!;
    private StackPanel _serialRow = null!, _dbRow = null!, _instanceRow = null!, _portField = null!, _hostField = null!;
    private TextBlock _secretLabel = null!, _hostLabel = null!, _userLabel = null!;

    // Serial port
    private sealed record Choice<T>(T Value, string Text) { public override string ToString() => Text; }
    private readonly ComboBox _comPort = new() { IsEditable = true };
    private readonly ComboBox _baud = new() { IsEditable = true };
    private readonly ComboBox _dataBits = new();
    private readonly ComboBox _parity = new();
    private readonly ComboBox _stopBits = new();
    private readonly ComboBox _flow = new();
    private readonly ComboBox _newLine = new();
    private readonly CheckBox _ctrlH = new() { Content = L.T("Backspace sends ^H") };
    private readonly CheckBox _echo = new() { Content = L.T("Local echo") };
    private readonly TextBlock _comErr = Err(), _comHint = new() { Style = Res<Style>("T.Small"), TextWrapping = TextWrapping.Wrap };

    // Database
    private readonly ComboBox _engine = new();
    private readonly TextBox _dbName = new() { Style = Res<Style>("TextBox.Mono"), Tag = L.T("Empty = the user's default") };
    private readonly TextBox _instance = new() { Style = Res<Style>("TextBox.Mono"), Tag = L.T("Empty = default instance (port)") };
    private readonly ComboBox _tls = new();
    private readonly ComboBox _dbReadOnly = new();
    private readonly TextBlock _tlsHint = new() { Style = Res<Style>("T.Small"), TextWrapping = TextWrapping.Wrap };

    private sealed record CredItem(Credential? Credential, string Text) { public override string ToString() => Text; }
    private sealed record AuthItem(AuthMode Mode, string Text) { public override string ToString() => Text; }

    /// <param name="prefill">Initial values (an open one-time session or a device found by the scanner).</param>
    /// <param name="offerConnect">With <paramref name="prefill"/>, also offer “Connect once” and “Save and connect”
    /// (scanner). Without it, the dialog only saves (saving a session that is already open).</param>
    /// <param name="folderId">Folder proposed for a new connection (the one selected in the tree).</param>
    public ConnectionEditorDialog(Guid? spaceId, Asset? asset, ConnectionProfile? profile, ConnectTarget? prefill = null, bool offerConnect = false,
        Guid? folderId = null)
        : base(asset is null ? (prefill is null || offerConnect ? L.T("New connection") : L.T("Save connection")) : L.F($"Edit · {asset.Name}"), 1120)
    {
        _asset = asset;
        _profile = profile;
        _initialFolder = asset?.FolderId ?? folderId;
        var inv = AppServices.Current.Inventory;
        _spaces = inv.GetSpaces();
        _credentials = inv.GetCredentials();

        Body = BuildForm();
        Load(spaceId, prefill);
        if (string.IsNullOrEmpty(_os.Text)) _os.Text = OsAuto;

        AddButton(Loc.T("Dlg.Cancel"), false, d => d.DialogResult = false, isCancel: true);
        var connects = prefill is null || offerConnect;
        if (asset is null && connects) AddButton(Loc.T("Editor.ConnectOnce"), false, _ => Commit(EditorOutcome.ConnectOnce));
        if (connects)
        {
            AddButton(Loc.T("Editor.Save"), false, _ => Commit(EditorOutcome.Save));
            AddButton(Loc.T("Editor.SaveAndConnect"), true, _ => Commit(EditorOutcome.SaveAndConnect), isDefault: true);
        }
        else AddButton(Loc.T("Editor.Save"), true, _ => Commit(EditorOutcome.Save), isDefault: true);
        Loaded += (_, _) => { (_spaces.Count == 0 ? _newSpace : (UIElement)_host).Focus(); };
    }

    private static TextBlock Err() => new() { Style = Res<Style>("T.FieldError"), Visibility = Visibility.Collapsed };

    private UIElement BuildForm()
    {
        // Two columns: the connection on the left; organization and summary on the right.
        // “root” keeps the open-sessions notice at the top (Load inserts it at position 0), at full width.
        var root = new StackPanel();
        var scroll = new ScrollViewer { Content = root, MaxHeight = SystemParameters.WorkArea.Height - 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) };
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new StackPanel();
        var right = new StackPanel();
        Grid.SetColumn(right, 2);
        columns.Children.Add(left); columns.Children.Add(right);
        root.Children.Add(columns);

        // Space and protocol
        var spaceHost = new Grid();
        spaceHost.Children.Add(_space);
        spaceHost.Children.Add(_newSpace);
        left.Children.Add(Field(L.T("Space (customer)"), spaceHost, _spaceErr));

        var protoPanel = new WrapPanel();
        foreach (var p in new[] { Protocol.Ssh, Protocol.Sftp, Protocol.Rdp, Protocol.Https, Protocol.Serial, Protocol.Database })
        {
            var label = p switch { Protocol.Serial => "COM", Protocol.Database => L.T("Database"), _ => p.ToString().ToUpperInvariant() };
            var rb = new RadioButton { Content = label, Style = Res<Style>("Segment"), GroupName = "proto" };
            if (p == Protocol.Serial) rb.ToolTip = L.T("Serial port console (console cable or USB adapter)");
            System.Windows.Automation.AutomationProperties.SetName(rb, L.F($"Protocol {p}"));
            rb.Checked += (_, _) => OnProtocolChanged(p);
            _proto[p] = rb;
            protoPanel.Children.Add(rb);
        }
        left.Children.Add(Field(L.T("Protocol"), protoPanel));

        // Destination: separate address and port
        var dest = new Grid();
        dest.ColumnDefinitions.Add(new ColumnDefinition());
        dest.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        dest.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        var hostField = Field(L.T("IP address or DNS name"), _host, _hostErr);
        var portField = Field(L.T("Port"), _port, _portErr);
        _hostField = hostField; _portField = portField; _hostLabel = (TextBlock)hostField.Children[0];
        Grid.SetColumn(portField, 2);
        dest.Children.Add(hostField); dest.Children.Add(portField);
        left.Children.Add(BuildSerialRow());
        left.Children.Add(dest);
        left.Children.Add(BuildDatabaseRow());
        left.Children.Add(Field(L.T("Device name"), _name));

        // Identity
        var who = new Grid();
        who.ColumnDefinitions.Add(new ColumnDefinition());
        who.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        who.ColumnDefinitions.Add(new ColumnDefinition());
        _userRow = Field(L.T("User"), _user, _userErr);
        _userLabel = (TextBlock)_userRow.Children[0];
        _domainRow = Field(L.T("Domain"), _domain);
        Grid.SetColumn(_domainRow, 2);
        who.Children.Add(_userRow); who.Children.Add(_domainRow);
        left.Children.Add(who);

        _authRow = Field(L.T("Identity"), _auth);
        left.Children.Add(_authRow);
        _credRow = Field(L.T("Saved credential"), _cred, _credErr);
        _credRow.Children.Add(_credNote);
        left.Children.Add(_credRow);
        _aliasRow = Field(L.T("Alias for the new credential"), _credAlias);
        left.Children.Add(_aliasRow);
        var keyGrid = new Grid();
        keyGrid.ColumnDefinitions.Add(new ColumnDefinition());
        keyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var browse = new Button { Content = L.T("Browse…"), Style = Res<Style>("Btn.Secondary"), Margin = new Thickness(8, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var ofd = new OpenFileDialog { Title = L.T("SSH private key"), Filter = L.T("All files|*.*"), CheckFileExists = true,
                InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh") };
            if (ofd.ShowDialog(this) == true) _keyPath.Text = ofd.FileName;
        };
        Grid.SetColumn(browse, 1);
        keyGrid.Children.Add(_keyPath); keyGrid.Children.Add(browse);
        _keyRow = Field(L.T("Private key file (only the path is saved)"), keyGrid);
        left.Children.Add(_keyRow);
        _secretRow = Field(L.T("Password"), _secret);
        _secretLabel = (TextBlock)_secretRow.Children[0];
        left.Children.Add(_secretRow);

        // RDP
        _rdpRow = new StackPanel();
        _rdpRow.Children.Add(Field(L.T("Display"), _resolution));
        var redirect = new WrapPanel();
        foreach (var c in new[] { _nla, _clip, _drives, _printers }) { c.Margin = new Thickness(0, 2, 20, 2); redirect.Children.Add(c); }
        _rdpRow.Children.Add(Field(L.T("Security and redirection (drives are off by default)"), redirect));
        left.Children.Add(_rdpRow);
        _pathRow = Field(L.T("Path"), _path);
        left.Children.Add(_pathRow);

        // Organization
        var org = new Grid();
        org.ColumnDefinitions.Add(new ColumnDefinition());
        org.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        org.ColumnDefinitions.Add(new ColumnDefinition());
        var envF = Field(L.T("Environment"), _env);
        var siteF = Field(L.T("Site"), _site);
        Grid.SetColumn(siteF, 2);
        org.Children.Add(envF); org.Children.Add(siteF);
        System.Windows.Automation.AutomationProperties.SetName(_folder, L.T("Folder"));
        right.Children.Add(Field(L.T("Folder"), _folder));
        System.Windows.Automation.AutomationProperties.SetName(_os, L.T("Operating system"));
        _os.ItemsSource = new[] { OsAuto }.Concat(OsDetection.Presets).ToList();
        var osField = Field(L.T("Operating system"), _os);
        osField.Children.Add(_osHint);
        right.Children.Add(osField);
        right.Children.Add(org);
        right.Children.Add(Field(L.T("Tags"), _tags));
        var notes = Field(L.T("Operation notes"), _notes);
        notes.Children.Add(Text(L.T("Do not write passwords or keys in the notes: use the identity."), "T.Small", 0));
        right.Children.Add(notes);

        var sumCard = new Border { Style = Res<Style>("Card"), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 4, 0, 0), Child = _summary };
        right.Children.Add(Field(L.T("Effective summary"), sumCard));

        foreach (var tb in new[] { _host, _port, _name, _user, _domain, _credAlias, _keyPath, _path })
            tb.TextChanged += (_, _) => UpdateSummary();
        _auth.SelectionChanged += (_, _) => { UpdateAuthRows(); UpdateSummary(); };
        _cred.SelectionChanged += (_, _) => { UpdateAuthRows(); UpdateSummary(); };
        _space.SelectionChanged += (_, _) => { LoadSites(); LoadFolders(); UpdateSummary(); };
        foreach (var c in new[] { _nla, _clip, _drives, _printers, _ctrlH, _echo }) { c.Checked += (_, _) => UpdateSummary(); c.Unchecked += (_, _) => UpdateSummary(); }
        foreach (var cb in new[] { _comPort, _baud, _dataBits, _parity, _stopBits, _flow, _newLine, _tls, _dbReadOnly })
            cb.SelectionChanged += (_, _) => UpdateSummary();
        _comPort.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateSummary()));
        _baud.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateSummary()));
        _engine.SelectionChanged += (_, _) => OnEngineChanged();
        _dbName.TextChanged += (_, _) => UpdateSummary();
        _instance.TextChanged += (_, _) => UpdateSummary();
        return scroll;
    }

    // ───────────── serial port and database ─────────────

    private StackPanel BuildSerialRow()
    {
        _serialRow = new StackPanel();
        var portGrid = new Grid();
        portGrid.ColumnDefinitions.Add(new ColumnDefinition());
        portGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var refresh = new Button { Content = L.T("Refresh"), Style = Res<Style>("Btn.Secondary"), Margin = new Thickness(8, 0, 0, 0), ToolTip = L.T("Look for ports again (for example, after plugging in the USB adapter)") };
        refresh.Click += (_, _) => LoadComPorts();
        Grid.SetColumn(refresh, 1);
        portGrid.Children.Add(_comPort); portGrid.Children.Add(refresh);
        System.Windows.Automation.AutomationProperties.SetName(_comPort, L.T("Serial port"));
        var portField = Field(L.T("Serial port"), portGrid, _comErr);
        portField.Children.Add(_comHint);
        _serialRow.Children.Add(portField);

        _baud.ItemsSource = SerialSettings.BaudRates.Select(b => b.ToString()).ToList();
        _dataBits.ItemsSource = new[] { 8, 7, 6, 5 };
        _parity.ItemsSource = new List<Choice<SerialParity>> { new(SerialParity.None, L.T("None")), new(SerialParity.Even, L.T("Even")), new(SerialParity.Odd, L.T("Odd")), new(SerialParity.Mark, L.T("Mark")), new(SerialParity.Space, L.T("Space")) };
        _stopBits.ItemsSource = new List<Choice<SerialStopBits>> { new(SerialStopBits.One, "1"), new(SerialStopBits.OnePointFive, "1,5"), new(SerialStopBits.Two, "2") };
        _flow.ItemsSource = new List<Choice<SerialFlowControl>> { new(SerialFlowControl.None, L.T("No flow control")), new(SerialFlowControl.XonXoff, "XON/XOFF (software)"), new(SerialFlowControl.RtsCts, "RTS/CTS (hardware)") };
        _newLine.ItemsSource = new List<Choice<SerialNewLine>> { new(SerialNewLine.Cr, L.T("CR (usual)")), new(SerialNewLine.CrLf, "CR + LF"), new(SerialNewLine.Lf, "LF") };

        var line = new Grid();
        for (var i = 0; i < 7; i++) line.ColumnDefinitions.Add(new ColumnDefinition { Width = i % 2 == 1 ? new GridLength(12) : new GridLength(1, GridUnitType.Star) });
        void Put(UIElement e, int col) { Grid.SetColumn(e, col); line.Children.Add(e); }
        Put(Field(L.T("Speed (baud)"), _baud), 0);
        Put(Field(L.T("Data bits"), _dataBits), 2);
        Put(Field(L.T("Parity"), _parity), 4);
        Put(Field(L.T("Stop bits"), _stopBits), 6);
        _serialRow.Children.Add(line);

        var line2 = new Grid();
        line2.ColumnDefinitions.Add(new ColumnDefinition());
        line2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        line2.ColumnDefinitions.Add(new ColumnDefinition());
        var flowF = Field(L.T("Flow control"), _flow);
        var nlF = Field(L.T("Enter sends"), _newLine);
        Grid.SetColumn(nlF, 2);
        line2.Children.Add(flowF); line2.Children.Add(nlF);
        _serialRow.Children.Add(line2);
        var opts = new WrapPanel();
        foreach (var c in new[] { _ctrlH, _echo }) { c.Margin = new Thickness(0, 2, 20, 2); opts.Children.Add(c); }
        _ctrlH.ToolTip = L.T("For older devices that do not erase with the Backspace key.");
        _echo.ToolTip = L.T("Shows what you type if the device does not echo it.");
        _serialRow.Children.Add(Field(L.T("Keyboard"), opts));
        return _serialRow;
    }

    private void LoadComPorts()
    {
        var keep = _comPort.Text;
        IReadOnlyList<Setplecs.Windows.Serial.SerialPortInfo> ports;
        try { ports = Setplecs.Windows.Serial.SerialPortCatalog.List(); } catch { ports = []; }
        _comPort.ItemsSource = ports.Select(p => p.PortName).ToList();
        _comHint.Text = ports.Count == 0
            ? L.T("No COM ports found. Plug in the cable or USB adapter and press “Refresh”; you can also type the name.")
            : string.Join(" · ", ports.Select(p => p.Display));
        _comPort.Text = !string.IsNullOrWhiteSpace(keep) ? keep : ports.FirstOrDefault()?.PortName ?? "";
    }

    private StackPanel BuildDatabaseRow()
    {
        _dbRow = new StackPanel();
        _engine.ItemsSource = Enum.GetValues<DatabaseEngine>().Select(e => new Choice<DatabaseEngine>(e, DatabaseSettings.EngineName(e))).ToList();
        _tls.ItemsSource = new List<Choice<DatabaseTls>>
        {
            new(DatabaseTls.Required, L.T("Required (recommended)")), new(DatabaseTls.Preferred, L.T("If the server supports it")), new(DatabaseTls.Disabled, L.T("No encryption (lab only)")),
        };
        _dbReadOnly.ItemsSource = new List<Choice<bool?>> { new(null, L.T("Depends on the environment (yes in Production)")), new(true, L.T("Always")), new(false, L.T("Never")) };
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        var eng = Field(L.T("Engine"), _engine);
        var db = Field(L.T("Initial database"), _dbName);
        Grid.SetColumn(db, 2);
        g.Children.Add(eng); g.Children.Add(db);
        _dbRow.Children.Add(g);
        _instanceRow = Field(L.T("Named instance (SQL Server)"), _instance);
        ((TextBlock)_instanceRow.Children[0]).ToolTip = L.T("With an instance, the SQL Browser service (UDP 1434) provides the port and the one in the profile is ignored.");
        _dbRow.Children.Add(_instanceRow);
        var g2 = new Grid();
        g2.ColumnDefinitions.Add(new ColumnDefinition());
        g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        g2.ColumnDefinitions.Add(new ColumnDefinition());
        var tlsF = Field(L.T("TLS encryption"), _tls);
        tlsF.Children.Add(_tlsHint);
        var roF = Field(L.T("Read-only"), _dbReadOnly);
        Grid.SetColumn(roF, 2);
        g2.Children.Add(tlsF); g2.Children.Add(roF);
        _dbRow.Children.Add(g2);
        _tls.SelectionChanged += (_, _) => _tlsHint.Text = (_tls.SelectedItem as Choice<DatabaseTls>)?.Value switch
        {
            DatabaseTls.Disabled => L.T("The password and data may travel unprotected. Use it only in a lab."),
            _ => L.T("If Windows does not trust the server certificate, you will be shown its fingerprint so you can trust it, as with RDP."),
        };
        return _dbRow;
    }

    private DatabaseEngine CurrentEngine => (_engine.SelectedItem as Choice<DatabaseEngine>)?.Value ?? DatabaseEngine.SqlServer;

    private static readonly string[] DefaultPorts = ["22", "3389", "443", "1433", "5432", "3306", "0"];

    private void OnEngineChanged()
    {
        if (_port is null || _instanceRow is null) return;
        if (CurrentProtocol == Protocol.Database && (string.IsNullOrWhiteSpace(_port.Text) || DefaultPorts.Contains(_port.Text.Trim())))
            _port.Text = DatabaseSettings.DefaultPort(CurrentEngine).ToString();
        _instanceRow.Visibility = CurrentEngine == DatabaseEngine.SqlServer ? Visibility.Visible : Visibility.Collapsed;
        OnProtocolChanged(CurrentProtocol);
    }

    private SerialSettings ReadSerial() => new()
    {
        BaudRate = int.TryParse(_baud.Text.Trim(), out var b) ? b : 0,
        DataBits = _dataBits.SelectedItem is int d ? d : 8,
        Parity = (_parity.SelectedItem as Choice<SerialParity>)?.Value ?? SerialParity.None,
        StopBits = (_stopBits.SelectedItem as Choice<SerialStopBits>)?.Value ?? SerialStopBits.One,
        FlowControl = (_flow.SelectedItem as Choice<SerialFlowControl>)?.Value ?? SerialFlowControl.None,
        NewLine = (_newLine.SelectedItem as Choice<SerialNewLine>)?.Value ?? SerialNewLine.Cr,
        BackspaceSendsCtrlH = _ctrlH.IsChecked == true,
        LocalEcho = _echo.IsChecked == true,
    };

    private DatabaseSettings ReadDatabase(DatabaseSettings? existing) => new()
    {
        Engine = CurrentEngine,
        Database = NullIfEmpty(_dbName.Text),
        Instance = CurrentEngine == DatabaseEngine.SqlServer ? NullIfEmpty(_instance.Text) : null,
        Tls = (_tls.SelectedItem as Choice<DatabaseTls>)?.Value ?? DatabaseTls.Required,
        ReadOnly = (_dbReadOnly.SelectedItem as Choice<bool?>)?.Value,
        CommandTimeoutSeconds = existing?.CommandTimeoutSeconds ?? 60,
        MaxRows = existing?.MaxRows ?? 1000,
    };

    private void LoadSerial(SerialSettings s, string? port)
    {
        LoadComPorts();
        if (!string.IsNullOrWhiteSpace(port)) _comPort.Text = port;
        _baud.Text = s.BaudRate.ToString();
        _dataBits.SelectedItem = s.DataBits;
        _parity.SelectedItem = ((IEnumerable<Choice<SerialParity>>)_parity.ItemsSource).First(c => c.Value == s.Parity);
        _stopBits.SelectedItem = ((IEnumerable<Choice<SerialStopBits>>)_stopBits.ItemsSource).First(c => c.Value == s.StopBits);
        _flow.SelectedItem = ((IEnumerable<Choice<SerialFlowControl>>)_flow.ItemsSource).First(c => c.Value == s.FlowControl);
        _newLine.SelectedItem = ((IEnumerable<Choice<SerialNewLine>>)_newLine.ItemsSource).First(c => c.Value == s.NewLine);
        _ctrlH.IsChecked = s.BackspaceSendsCtrlH;
        _echo.IsChecked = s.LocalEcho;
    }

    private void LoadDatabase(DatabaseSettings s)
    {
        _engine.SelectedItem = ((IEnumerable<Choice<DatabaseEngine>>)_engine.ItemsSource).First(c => c.Value == s.Engine);
        _dbName.Text = s.Database ?? "";
        _instance.Text = s.Instance ?? "";
        _tls.SelectedItem = ((IEnumerable<Choice<DatabaseTls>>)_tls.ItemsSource).First(c => c.Value == s.Tls);
        _dbReadOnly.SelectedItem = ((IEnumerable<Choice<bool?>>)_dbReadOnly.ItemsSource).First(c => c.Value == s.ReadOnly);
    }

    private void Load(Guid? spaceId, ConnectTarget? prefill)
    {
        _space.ItemsSource = _spaces;
        _space.Visibility = _spaces.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _newSpace.Visibility = _spaces.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        _space.SelectedItem = _spaces.FirstOrDefault(s => s.Id == (_asset?.SpaceId ?? prefill?.SpaceId ?? spaceId)) ?? _spaces.FirstOrDefault();
        if (_asset != null) _space.IsEnabled = false; // moving between spaces is not part of V1

        _resolution.ItemsSource = new[] { L.T("Fit to tab"), "1280x800", "1600x900", "1920x1080" };
        var envs = AppServices.Current.Inventory.GetAssets().Select(a => a.Environment).Concat(Environments.Presets)
            .Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.CurrentCultureIgnoreCase).Order().ToList();
        _env.ItemsSource = envs;

        LoadSerial(_profile?.Serial ?? prefill?.Serial ?? new SerialSettings(), _profile?.Protocol == Protocol.Serial ? _profile.Path : prefill?.Path);
        LoadDatabase(_profile?.Db ?? prefill?.Db ?? new DatabaseSettings());
        var proto = _profile?.Protocol ?? prefill?.Protocol ?? Protocol.Ssh;
        _proto[proto].IsChecked = true;
        OnProtocolChanged(proto);

        if (_asset != null && _profile != null)
        {
            _host.Text = _asset.Host; _name.Text = _asset.Name; _port.Text = _profile.Port.ToString();
            _user.Text = _profile.UserName ?? ""; _domain.Text = _profile.Domain ?? "";
            _env.Text = _asset.Environment; _tags.Text = string.Join(", ", _asset.Tags); _notes.Text = _asset.Notes ?? "";
            _path.Text = _profile.Protocol == Protocol.Serial ? "" : _profile.Path ?? "";
            if (_profile.Protocol == Protocol.Serial) _port.Text = "";
            _site.Text = _asset.SiteId is { } sid ? AppServices.Current.Inventory.GetSites(_asset.SpaceId).FirstOrDefault(s => s.Id == sid)?.Name ?? "" : "";
            SelectAuth(_profile.AuthMode, _profile.CredentialId);
            _os.Text = _asset.OsManual && _asset.OsName is { } mos ? mos : OsAuto;
            if (!_asset.OsManual && _asset.OsName is { } dos)
                (_osHint.Text, _osHint.Visibility) = (L.F($"Detected: {dos}") + (_asset.OsDetectedUtc is { } d ? L.F($" ({d.ToLocalTime():yyyy-MM-dd})") : "") + L.T(". Choose or type another one to set it."), Visibility.Visible);
            var r = _profile.Rdp;
            _nla.IsChecked = r.UseNla; _clip.IsChecked = r.RedirectClipboard; _drives.IsChecked = r.RedirectDrives; _printers.IsChecked = r.RedirectPrinters;
            _resolution.SelectedItem = r.Resolution == "fit" ? L.T("Fit to tab") : r.Resolution;
            // Profile in use: changes affect future connections.
            var t = AppServices.Current.BuildTarget(_asset, _profile);
            if (AppServices.Current.Sessions.FindEquivalent(t).Count > 0)
                ((StackPanel)((ScrollViewer)Body!).Content).Children.Insert(0, Text(L.T("This profile has open sessions. Changes will apply to future connections; open sessions do not change."), "T.FieldError"));
        }
        else if (prefill != null)
        {
            _host.Text = prefill.Host; _port.Text = prefill.Port.ToString(); _user.Text = prefill.UserName ?? ""; _domain.Text = prefill.Domain ?? "";
            _name.Text = prefill.DisplayName == prefill.Host ? "" : prefill.DisplayName;
            _env.Text = string.IsNullOrEmpty(prefill.Environment) ? Environments.Production : prefill.Environment;
            SelectAuth(prefill.AuthMode, prefill.CredentialId);
            _resolution.SelectedIndex = 0;
        }
        else
        {
            _env.Text = Environments.Production;
            _resolution.SelectedIndex = 0;
        }
        LoadSites();
        LoadFolders();
        UpdateSummary();
    }

    /// <summary>Folders of the chosen space, indented by level. Keeps the chosen one if it still exists in that space.</summary>
    private void LoadFolders()
    {
        var space = _space.SelectedItem as Space;
        var keep = _folder.SelectedItem is FolderItem current ? current.Id : _initialFolder;
        var items = new List<FolderItem> { new(null, L.T("No folder (space root)")) };
        if (space != null)
            items.AddRange(AppServices.Current.Inventory.GetFolderTree(space.Id).Flatten()
                .Select(x => new FolderItem(x.Folder.Id, new string(' ', x.Depth * 4) + x.Folder.Name)));
        _folder.ItemsSource = items;
        _folder.SelectedItem = items.FirstOrDefault(i => i.Id == keep) ?? items[0];
    }

    private void LoadSites()
    {
        var space = _space.SelectedItem as Space;
        var keep = _site.Text;
        _site.ItemsSource = space is null ? [] : AppServices.Current.Inventory.GetSites(space.Id).Select(s => s.Name).ToList();
        _site.Text = keep;
    }

    // During Load, changing the space triggers UpdateSummary before the protocol is selected: SSH is assumed until then.
    private Protocol CurrentProtocol =>
        _proto.Where(kv => kv.Value.IsChecked == true).Select(kv => (Protocol?)kv.Key).FirstOrDefault() ?? Protocol.Ssh;

    private void OnProtocolChanged(Protocol p)
    {
        if (_port is null) return;
        if (string.IsNullOrWhiteSpace(_port.Text) || DefaultPorts.Contains(_port.Text.Trim()))
            _port.Text = p == Protocol.Database ? DatabaseSettings.DefaultPort(CurrentEngine).ToString() : p == Protocol.Serial ? "" : ConnectionProfile.DefaultPort(p).ToString();
        var isSsh = p is Protocol.Ssh or Protocol.Sftp;
        var serial = p == Protocol.Serial;
        var noAuth = p is Protocol.Https or Protocol.Serial;
        _domainRow.Visibility = p == Protocol.Rdp ? Visibility.Visible : Visibility.Hidden;
        _userRow.Visibility = noAuth ? Visibility.Collapsed : Visibility.Visible;
        _authRow.Visibility = noAuth ? Visibility.Collapsed : Visibility.Visible;
        _rdpRow.Visibility = p == Protocol.Rdp ? Visibility.Visible : Visibility.Collapsed;
        _serialRow.Visibility = serial ? Visibility.Visible : Visibility.Collapsed;
        _dbRow.Visibility = p == Protocol.Database ? Visibility.Visible : Visibility.Collapsed;
        _instanceRow.Visibility = p == Protocol.Database && CurrentEngine == DatabaseEngine.SqlServer ? Visibility.Visible : Visibility.Collapsed;
        _portField.Visibility = serial ? Visibility.Collapsed : Visibility.Visible;
        _hostLabel.Text = serial ? L.T("Management IP address (optional)") : L.T("IP address or DNS name");
        _userLabel.Text = p == Protocol.Database ? L.T("Database user") : L.T("User");
        _pathRow.Visibility = p is Protocol.Https or Protocol.Sftp ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)_pathRow.Children[0]).Text = p == Protocol.Https ? L.T("Path of the administration URL") : L.T("Initial remote folder (optional)");
        var current = (_auth.SelectedItem as AuthItem)?.Mode ?? AuthMode.Ask;
        var items = new List<AuthItem> { new(AuthMode.Ask, L.T("Always ask")), new(AuthMode.Password, L.T("Saved password")) };
        if (isSsh) { items.Add(new(AuthMode.PrivateKey, L.T("Private key"))); items.Add(new(AuthMode.Interactive, L.T("Interactive server challenge"))); }
        if (p == Protocol.Database && CurrentEngine == DatabaseEngine.SqlServer) items.Add(new(AuthMode.Windows, L.T("Windows user (integrated authentication)")));
        _auth.ItemsSource = items;
        _auth.SelectedItem = items.FirstOrDefault(i => i.Mode == current) ?? items[0];
        UpdateAuthRows();
        UpdateSummary();
    }

    private void SelectAuth(AuthMode mode, Guid? credId)
    {
        _auth.SelectedItem = (_auth.ItemsSource as IEnumerable<AuthItem>)?.FirstOrDefault(i => i.Mode == mode);
        UpdateAuthRows();
        if (credId is { } id) _cred.SelectedItem = (_cred.ItemsSource as IEnumerable<CredItem>)?.FirstOrDefault(c => c.Credential?.Id == id);
        UpdateAuthRows();
    }

    private void UpdateAuthRows()
    {
        if (_credRow is null) return;
        var mode = (_auth.SelectedItem as AuthItem)?.Mode ?? AuthMode.Ask;
        var https = CurrentProtocol is Protocol.Https or Protocol.Serial;
        var usesCred = !https && mode is AuthMode.Password or AuthMode.PrivateKey;
        if (_userRow != null && CurrentProtocol == Protocol.Database)
            _userRow.Visibility = mode == AuthMode.Windows ? Visibility.Collapsed : Visibility.Visible;
        var kind = mode == AuthMode.PrivateKey ? CredentialKind.PrivateKey : CredentialKind.Password;
        if (usesCred)
        {
            var sel = (_cred.SelectedItem as CredItem)?.Credential?.Id;
            var items = new List<CredItem> { new(null, L.T("New credential…")) };
            items.AddRange(_credentials.Where(c => c.Kind == kind).Select(c => new CredItem(c, string.IsNullOrEmpty(c.UserName) ? c.Alias : $"{c.Alias} ({c.UserName})")));
            if (!(_cred.ItemsSource is List<CredItem> old && old.Count == items.Count && old.Zip(items).All(z => z.First.Credential?.Id == z.Second.Credential?.Id)))
            {
                _cred.ItemsSource = items;
                _cred.SelectedItem = items.FirstOrDefault(i => i.Credential?.Id == sel) ?? (items.Count > 1 ? items[1] : items[0]);
            }
        }
        var existing = (_cred.SelectedItem as CredItem)?.Credential;
        _credRow.Visibility = usesCred ? Visibility.Visible : Visibility.Collapsed;
        _aliasRow.Visibility = usesCred && existing is null ? Visibility.Visible : Visibility.Collapsed;
        _keyRow.Visibility = usesCred && mode == AuthMode.PrivateKey && existing is null ? Visibility.Visible : Visibility.Collapsed;
        _secretRow.Visibility = usesCred ? Visibility.Visible : Visibility.Collapsed;
        _secretLabel.Text = mode == AuthMode.PrivateKey
            ? existing is null ? L.T("Passphrase (optional; if left empty you will be asked when connecting)") : L.T("New passphrase (empty = no change)")
            : existing is null ? L.T("Password") : L.T("New password (empty = no change)");
        if (existing != null)
        {
            var uses = AppServices.Current.Inventory.GetProfilesUsingCredential(existing.Id).Count(p => p.Id != _profile?.Id);
            var stored = AppServices.Current.Secrets.Exists(existing.SecretRef);
            _credNote.Text = (stored ? L.T("Secret saved in Windows Credential Manager. ") : L.T("No saved secret: you will be asked when connecting. "))
                             + (uses > 0 ? L.F($"Shared with {uses} other profile(s): changing the password affects them.") : "");
            _credNote.Visibility = Visibility.Visible;
        }
        else _credNote.Visibility = Visibility.Collapsed;
    }

    private void UpdateSummary()
    {
        if (_summary is null || _auth is null) return;
        var p = CurrentProtocol;
        var host = string.IsNullOrWhiteSpace(_host.Text) ? L.T("‹address›") : _host.Text.Trim();
        var user = _user.Text.Trim();
        var who = p == Protocol.Https ? "" : string.IsNullOrEmpty(user) ? L.T("‹user›@") : (p == Protocol.Rdp && !string.IsNullOrWhiteSpace(_domain.Text) ? $"{_domain.Text.Trim()}\\{user}@" : $"{user}@");
        var space = (_space.SelectedItem as Space)?.Name ?? (_newSpace.Text.Length > 0 ? _newSpace.Text : L.T("‹space›"));
        var mode = (_auth.SelectedItem as AuthItem)?.Mode ?? AuthMode.Ask;
        var cred = (_cred.SelectedItem as CredItem)?.Credential;
        if (p == Protocol.Serial)
        {
            var s = ReadSerial();
            var sp = (_space.SelectedItem as Space)?.Name ?? (_newSpace.Text.Length > 0 ? _newSpace.Text : L.T("‹space›"));
            var flow = (_flow.SelectedItem as Choice<SerialFlowControl>)?.Text ?? "";
            _summary.Text = L.F($"COM · {(string.IsNullOrWhiteSpace(_comPort.Text) ? L.T("‹port›") : _comPort.Text.Trim())} · {s.Short} · flow control {flow.ToLowerInvariant()}\nSpace {sp} · no credentials (the device asks for them on the console)");
            return;
        }
        var identity = p == Protocol.Https ? L.T("default browser") : mode switch
        {
            AuthMode.Windows => L.T("Windows user"),
            AuthMode.Ask => L.T("always ask"),
            AuthMode.Interactive => L.T("interactive challenge"),
            AuthMode.Password => cred is null ? L.F($"password “{(_credAlias.Text.Length > 0 ? _credAlias.Text : L.T("new"))}”") : L.F($"password “{cred.Alias}”"),
            AuthMode.PrivateKey => cred is null ? L.F($"key {Path.GetFileName(_keyPath.Text)}") : L.F($"key “{cred.Alias}”"),
            _ => "",
        };
        var extra = p == Protocol.Rdp
            ? L.F($"\nNLA {(_nla.IsChecked == true ? L.T("yes") : "no")} · clipboard {(_clip.IsChecked == true ? L.T("yes") : "no")} · drives {(_drives.IsChecked == true ? L.T("yes") : "no")} · printers {(_printers.IsChecked == true ? L.T("yes") : "no")}")
            : p == Protocol.Database
            ? L.F($"\n{DatabaseSettings.EngineName(CurrentEngine)}{(string.IsNullOrWhiteSpace(_dbName.Text) ? "" : L.F($" · database {_dbName.Text.Trim()}"))} · TLS {((_tls.SelectedItem as Choice<DatabaseTls>)?.Text ?? "").ToLowerInvariant()} · read-only: {((_dbReadOnly.SelectedItem as Choice<bool?>)?.Text ?? "").ToLowerInvariant()}")
            : "";
        if (p == Protocol.Database && mode == AuthMode.Windows) who = "";
        _summary.Text = L.F($"{ProtocolText.Short(p, CurrentEngine)} · {who}{host}:{_port.Text.Trim()}\nSpace {space} · identity: {identity} · direct route{extra}");
    }

    // ───────────── validation and saving ─────────────

    private bool Validate(out HostValidation host, out int port)
    {
        var ok = true;
        var p = CurrentProtocol;
        var serial = p == Protocol.Serial;
        // A serial console needs no address (device not configured yet); if one is typed, it is validated all the same.
        host = serial && string.IsNullOrWhiteSpace(_host.Text) ? new HostValidation(true, null, null, "") : EndpointValidator.ValidateHost(_host.Text);
        if (serial && host.Normalized.Length == 0 && _asset != null
            && AppServices.Current.Inventory.GetProfiles(_asset.Id).Any(x => x.Id != _profile?.Id && x.Protocol != Protocol.Serial))
            host = new HostValidation(false, L.T("This device has other network profiles: the address is required."), null, "");
        Show(_hostErr, host.Ok ? null : host.Error); ok &= host.Ok;
        port = 0;
        var pe = serial ? null : EndpointValidator.ValidatePort(_port.Text, out port);
        Show(_portErr, pe); ok &= pe is null;
        var windowsAuth = p == Protocol.Database && (_auth.SelectedItem as AuthItem)?.Mode == AuthMode.Windows;
        var ue = p is Protocol.Https or Protocol.Serial || windowsAuth ? null
            : EndpointValidator.ValidateUser(_user.Text, required: p is Protocol.Ssh or Protocol.Sftp or Protocol.Database);
        Show(_userErr, ue); ok &= ue is null;
        string? comE = null;
        if (serial)
        {
            var name = _comPort.Text.Trim();
            if (name.Length == 0) comE = L.T("Choose or type the serial port (for example, COM3).");
            else if (name.Any(char.IsWhiteSpace) || name.IndexOfAny([';', '|', '&', '"', '<', '>']) >= 0) comE = L.T("Invalid port name.");
            else comE = ReadSerial().Validate();
        }
        Show(_comErr, comE); ok &= comE is null;
        string? se = null;
        if (_spaces.Count == 0 && string.IsNullOrWhiteSpace(_newSpace.Text)) se = L.T("Enter the space name.");
        Show(_spaceErr, se); ok &= se is null;
        string? ce = null;
        var mode = (_auth.SelectedItem as AuthItem)?.Mode ?? AuthMode.Ask;
        var newCred = (_cred.SelectedItem as CredItem)?.Credential is null;
        if (p is not (Protocol.Https or Protocol.Serial) && newCred && mode is AuthMode.Password or AuthMode.PrivateKey && Outcome != EditorOutcome.ConnectOnce)
        {
            if (string.IsNullOrWhiteSpace(_credAlias.Text)) ce = L.T("Enter an alias for the credential.");
            else if (mode == AuthMode.PrivateKey && !File.Exists(_keyPath.Text.Trim())) ce = L.T("Private key file not found.");
            else if (mode == AuthMode.Password && _secret.Password.Length == 0) ce = L.T("Type the password or choose “Always ask”.");
        }
        Show(_credErr, ce); ok &= ce is null;
        return ok;
    }

    private static void Show(TextBlock t, string? msg) { t.Text = msg ?? ""; t.Visibility = msg is null ? Visibility.Collapsed : Visibility.Visible; }

    private void Commit(EditorOutcome outcome)
    {
        Outcome = outcome;
        if (!Validate(out var host, out var port)) return;
        var inv = AppServices.Current.Inventory;
        var proto = CurrentProtocol;
        var space = _space.SelectedItem as Space;
        if (space is null)
        {
            space = new Space { Name = _newSpace.Text.Trim() };
            inv.SaveSpace(space);
        }
        var mode = proto is Protocol.Https or Protocol.Serial ? AuthMode.Ask : (_auth.SelectedItem as AuthItem)?.Mode ?? AuthMode.Ask;
        var serialSettings = ReadSerial();
        var dbSettings = ReadDatabase(_profile?.Db);
        var comPort = proto == Protocol.Serial ? _comPort.Text.Trim().ToUpperInvariant() : null;
        var pathValue = proto == Protocol.Serial ? comPort : proto == Protocol.Database ? null : NullIfEmpty(_path.Text);
        var userValue = proto == Protocol.Serial || (proto == Protocol.Database && mode == AuthMode.Windows) ? null : NullIfEmpty(_user.Text);
        var existingCred = (_cred.SelectedItem as CredItem)?.Credential;
        var rdp = new RdpSettings
        {
            UseNla = _nla.IsChecked == true, RedirectClipboard = _clip.IsChecked == true, RedirectDrives = _drives.IsChecked == true,
            RedirectPrinters = _printers.IsChecked == true,
            Resolution = _resolution.SelectedItem as string is { } res && res.Contains('x') ? res : "fit",
        };
        var displayName = !string.IsNullOrWhiteSpace(_name.Text) ? _name.Text.Trim()
            : host.Normalized.Length > 0 ? host.Normalized : L.F($"Console {comPort}");

        if (outcome == EditorOutcome.ConnectOnce)
        {
            // A one-time connection stores no secrets: the password is asked for when connecting.
            var oneOffMode = mode == AuthMode.Password && existingCred is null ? AuthMode.Ask : mode;
            OneOffTarget = new ConnectTarget
            {
                SpaceId = space.Id, DisplayName = displayName, Environment = _env.Text.Trim(), Protocol = proto,
                Host = host.Normalized, Port = port, UserName = userValue, Domain = NullIfEmpty(_domain.Text),
                AuthMode = oneOffMode, CredentialId = existingCred?.Id,
                KeyPath = existingCred?.KeyPath ?? (mode == AuthMode.PrivateKey ? NullIfEmpty(_keyPath.Text) : null),
                Path = pathValue, Rdp = rdp, Serial = serialSettings, Db = dbSettings,
            };
            DialogResult = true;
            return;
        }

        // Credential
        Guid? credId = null;
        if (proto is not (Protocol.Https or Protocol.Serial) && mode is AuthMode.Password or AuthMode.PrivateKey)
        {
            var secrets = AppServices.Current.Secrets;
            if (existingCred is null)
            {
                var c = new Credential
                {
                    Alias = _credAlias.Text.Trim(), Kind = mode == AuthMode.PrivateKey ? CredentialKind.PrivateKey : CredentialKind.Password,
                    UserName = NullIfEmpty(_user.Text), Domain = NullIfEmpty(_domain.Text),
                    KeyPath = mode == AuthMode.PrivateKey ? _keyPath.Text.Trim() : null,
                };
                inv.SaveCredential(c);
                if (_secret.Password.Length > 0) secrets.Write(c.SecretRef, c.UserName ?? "", _secret.Password);
                credId = c.Id;
            }
            else
            {
                credId = existingCred.Id;
                if (_secret.Password.Length > 0)
                {
                    var uses = inv.GetProfilesUsingCredential(existingCred.Id).Count(p => p.Id != _profile?.Id);
                    if (uses > 0 && Ask(L.T("Shared credential"), L.F($"“{existingCred.Alias}” is used by {uses} other profile(s). The new secret will apply to all of them."), L.T("Update for all")) != 0)
                        return;
                    secrets.Write(existingCred.SecretRef, existingCred.UserName ?? "", _secret.Password);
                }
            }
        }

        Site? site = string.IsNullOrWhiteSpace(_site.Text) ? null : inv.EnsureSite(space.Id, _site.Text);
        var asset = _asset ?? new Asset { SpaceId = space.Id };
        asset.Name = displayName;
        asset.Host = host.Normalized;
        asset.SiteId = site?.Id;
        asset.FolderId = (_folder.SelectedItem as FolderItem)?.Id;
        // Operating system: “Automatic” (or empty) leaves it to detection; any other value is fixed.
        var osText = OsDetection.Normalize(_os.Text);
        if (osText is null || osText == OsAuto) asset.OsManual = false;
        else { asset.OsName = osText; asset.OsManual = true; }
        asset.Environment = _env.Text.Trim();
        asset.Tags = _tags.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        asset.Notes = NullIfEmpty(_notes.Text);
        inv.SaveAsset(asset);

        var profile = _profile ?? new ConnectionProfile { AssetId = asset.Id };
        profile.Protocol = proto;
        profile.Port = port;
        profile.UserName = userValue;
        profile.Domain = proto == Protocol.Rdp ? NullIfEmpty(_domain.Text) : null;
        profile.AuthMode = mode;
        profile.CredentialId = credId;
        profile.Path = pathValue;
        profile.Rdp = rdp;
        profile.Serial = serialSettings;
        profile.Db = dbSettings;
        inv.SaveProfile(profile);

        SavedAsset = asset;
        SavedProfile = profile;
        AppServices.Current.Record(AppServices.Current.BuildTarget(asset, profile), L.T("Inventory"), _profile is null ? L.T("Profile created") : L.T("Profile modified"));
        DialogResult = true;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
