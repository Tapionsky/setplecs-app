using System.Windows;
using Setplecs.App.Infrastructure;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;
using Setplecs.Core.Serial;
using Setplecs.Core.Data;

namespace Setplecs.App.ViewModels;

/// <summary>Open work item in the tab strip. Keeps its own ID and destination.</summary>
public abstract class TabViewModel : ObservableObject
{
    public Guid TabId { get; } = Guid.NewGuid();
    private string _title = "";
    public string Title { get => _title; set => Set(ref _title, value); }
    public abstract string IconKey { get; }
    public virtual bool CanClose => true;
    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    // ── split view (set by MainViewModel.UpdatePanes) ──
    private bool _isShown;
    /// <summary>Shown in the session area (active tab, or assigned to a visible pane).</summary>
    public bool IsShown { get => _isShown; set => Set(ref _isShown, value); }
    private int _cellIndex = -1;
    /// <summary>Pane (0-3) in which it is drawn; -1 = takes the whole area.</summary>
    public int CellIndex { get => _cellIndex; set => Set(ref _cellIndex, value); }
    private bool _isActiveCell;
    public bool IsActiveCell { get => _isActiveCell; set => Set(ref _isActiveCell, value); }
    private bool _isSplit;
    /// <summary>Split view active: the pane header is shown.</summary>
    public bool IsSplit { get => _isSplit; set => Set(ref _isSplit, value); }
    private bool _isZoomed;
    public bool IsZoomed { get => _isZoomed; set => Set(ref _isZoomed, value); }
    private string _cellBadge = "";
    /// <summary>Number of the pane in the tab (“1”…“4”), empty if it is in none.</summary>
    public string CellBadge { get => _cellBadge; set { if (Set(ref _cellBadge, value)) Raise(nameof(HasCellBadge)); } }
    public bool HasCellBadge => _cellBadge.Length > 0;
    /// <summary>Secondary text of the pane header.</summary>
    public virtual string CellSubtitle => "";

    /// <summary>Returns false if the user cancels closing.</summary>
    public virtual Task<bool> CloseAsync() => Task.FromResult(true);
}

/// <summary>Empty pane of the split view (placeholder; it is not a tab).</summary>
public sealed class EmptyCellViewModel(int index) : ObservableObject
{
    public int Index { get; } = index;
    public int CellIndex => Index;
    public string Title => L.F($"Pane {Index + 1} is free");
    private bool _isShown;
    public bool IsShown { get => _isShown; set => Set(ref _isShown, value); }
    private bool _isActiveCell;
    public bool IsActiveCell { get => _isActiveCell; set => Set(ref _isActiveCell, value); }
    private IReadOnlyList<TabViewModel> _choices = [];
    /// <summary>Open tabs that are not in any pane.</summary>
    public IReadOnlyList<TabViewModel> Choices { get => _choices; set { Set(ref _choices, value); Raise(nameof(HasChoices)); } }
    public bool HasChoices => _choices.Count > 0;
}

/// <summary>Session tab with an observed state.</summary>
public abstract class SessionTabViewModel : TabViewModel
{
    protected SessionTabViewModel(ConnectTarget target, bool remembered)
    {
        Target = target;
        Title = target.DisplayName;
        Remembered = remembered;
        StateText = remembered ? Loc.T("State.Remembered") : Loc.T("State.Idle");
    }

    public ConnectTarget Target { get; protected set; }
    public Guid SessionId { get; } = Guid.NewGuid();
    /// <summary>Restored when the application opens: it is not authenticated until the user connects.</summary>
    public bool Remembered { get; private set; }
    public bool IsUnsaved => Target.ProfileId is null;
    /// <summary>Connect as soon as the view has a real size. Remembered tabs do not connect on their own.</summary>
    public bool AutoConnect { get; set; }

    private SessionState _state = SessionState.Idle;
    public SessionState State
    {
        get => _state;
        protected set
        {
            if (!Set(ref _state, value)) return;
            Raise(nameof(IsConnected)); Raise(nameof(IsBusy)); Raise(nameof(CanConnect)); Raise(nameof(PrimaryActionText));
            AppServices.Current.Sessions.UpdateState(SessionId, value);
        }
    }
    private SessionError _error;
    public SessionError Error { get => _error; protected set => Set(ref _error, value); }
    private string _stateText = "";
    public string StateText { get => _stateText; protected set => Set(ref _stateText, value); }
    private string? _message;
    public string? Message { get => _message; protected set { Set(ref _message, value); Raise(nameof(HasMessage)); } }
    public bool HasMessage => !string.IsNullOrEmpty(Message);
    /// <summary>Specific text of the last error (empty if there is no error).</summary>
    public virtual string FailureText => Error == SessionError.None ? "" : ErrorText.For(Error, Message);
    public bool HasFailure => Error is not (SessionError.None or SessionError.ClosedByUser);
    public bool HostKeyChanged => Error == SessionError.HostKeyChanged;

    public bool IsConnected => State == SessionState.Connected;
    public bool IsBusy => State is SessionState.Connecting or SessionState.Negotiating or SessionState.Authenticating or SessionState.Reconnecting;
    public bool CanConnect => State is SessionState.Idle or SessionState.Disconnected or SessionState.Failed;
    public string PrimaryActionText => State == SessionState.Idle ? Loc.T("Session.Connect") : Loc.T("Session.Reconnect");

    public string EnvironmentText => Target.Environment;
    public string EndpointText => Target.UserAtEndpoint;
    public override string CellSubtitle => $"{ProtocolText.Short(Target.Protocol, Target.Db.Engine)} · {Target.UserAtEndpoint}";

    protected void ApplyState(SessionState s, SessionError e, string? msg)
    {
        State = s;
        Error = e;
        Message = msg;
        Raise(nameof(FailureText)); Raise(nameof(HasFailure)); Raise(nameof(HostKeyChanged));
        StateText = s switch
        {
            SessionState.Connecting => Loc.T("State.Connecting"),
            SessionState.Negotiating => Loc.T("State.Negotiating"),
            SessionState.Authenticating => Loc.T("State.Authenticating"),
            SessionState.Connected => Loc.T("State.Connected"),
            SessionState.Reconnecting => Loc.T("State.Reconnecting"),
            SessionState.Disconnected => Loc.T("State.Disconnected"),
            SessionState.Failed => Loc.T("State.Failed"),
            _ => Remembered ? Loc.T("State.Remembered") : Loc.T("State.Idle"),
        };
        if (s is SessionState.Connected) Remembered = false;
        // The session registry follows the real state: green dot in the tree and selector of open sessions.
        AppServices.Current.Sessions.UpdateState(SessionId, s);
        if (s is SessionState.Connected or SessionState.Failed or SessionState.Disconnected)
            AppServices.Current.Record(Target, Target.Protocol.ToString(), s.ToString(), e == SessionError.None ? null : e.ToString());
    }

    public void Register() => AppServices.Current.Sessions.Register(new OpenSessionInfo { SessionId = SessionId, Target = Target, State = State });
    public void Unregister() => AppServices.Current.Sessions.Unregister(SessionId);

    /// <summary>After “Save connection” on a one-time connection: the target now has a profile.</summary>
    public void AttachProfile(ConnectTarget saved)
    {
        Target = saved;
        Unregister();
        Register();
        Raise(nameof(IsUnsaved));
        Raise(nameof(Target));
    }
}

public sealed class ConnectionsTabViewModel(ConnectionsViewModel inner) : TabViewModel
{
    public ConnectionsViewModel Inner { get; } = inner;
    public override string IconKey => "I.Grid";
    public override bool CanClose => false;
}

/// <summary>SSH + SFTP tab. The terminal and the browser are independent connections.</summary>
public sealed class SshTabViewModel : SessionTabViewModel
{
    public SshTerminalSession Terminal { get; private set; }
    public SftpSession? Sftp { get; private set; }
    public TransferQueue? Transfers { get; private set; }
    public bool FilesOnly { get; }
    public override string IconKey => FilesOnly ? "I.Folder" : "I.Terminal";

    public SshTabViewModel(ConnectTarget target, bool remembered, bool filesOnly = false) : base(target, remembered)
    {
        FilesOnly = filesOnly;
        Terminal = NewTerminal();
        Files = new SftpPanelViewModel(this);
        _showFiles = filesOnly;
    }

    public SftpPanelViewModel Files { get; }
    private bool _showFiles;
    /// <summary>Files panel visible next to the terminal.</summary>
    public bool ShowFiles { get => _showFiles; set { if (Set(ref _showFiles, value)) Raise(nameof(ShowTerminal)); } }
    public bool ShowTerminal => !FilesOnly;
    public string HeaderEndpointText => (FilesOnly ? "SFTP · " : "SSH · ") + Target.UserAtEndpoint;


    private SshTerminalSession NewTerminal()
    {
        var t = new SshTerminalSession(AppServices.Current.Ssh, Target);
        t.StateChanged += (_, s, e, m) => Ui.Post(() =>
        {
            if (FilesOnly) return;
            var justConnected = s == SessionState.Connected && State != SessionState.Connected;
            if (justConnected)
            {
                var detect = AppServices.Current.DetectOsAfterSshAsync(Target, t); // in the background; does not block the session
                Metrics.Start(t);
            }
            else if (s != SessionState.Connected) Metrics.Stop();
            ApplyState(s, e, m);
            // In split view the pane is narrow: the panel does not open by itself (it opens with “SFTP files” without asking for the password again).
            if (justConnected && AutoOpenFiles && !IsSplit) OpenFilesPanel();
        });
        return t;
    }

    public const string AutoSftpSetting = "ssh.autoSftp";
    /// <summary>Open the SFTP browser when connecting (on unless turned off in Settings).</summary>
    public static bool AutoOpenFiles => AppServices.Current.Inventory.GetSetting(AutoSftpSetting) != "0";

    /// <summary>Shows the files panel and connects it (with the terminal's secret, without asking for it again).</summary>
    private void OpenFilesPanel()
    {
        if (!ShowFiles) ShowFiles = true; // the view connects the panel when it is checked
        else if (!Files.Connected) { var open = Files.OpenAsync(); }
    }

    /// <summary>Host performance (CPU, memory and disks) while the SSH session is connected.</summary>
    public HostMetricsViewModel Metrics { get; } = new();

    /// <summary>Same state for files-only tabs (the state is set by the SFTP connection).</summary>
    public void ApplyFilesState(SessionState s, SessionError e, string? m)
    {
        ApplyState(s, e, m);
    }

    /// <summary>The view subscribes to the output; reconnecting creates a new attempt in the same session.</summary>
    public async Task ConnectAsync(uint cols, uint rows)
    {
        if (FilesOnly) { await OpenFilesAsync(); return; }
        await Terminal.ConnectAsync(cols, rows);
    }

    public async Task<bool> OpenFilesAsync()
    {
        if (Sftp is null)
        {
            Sftp = new SftpSession(AppServices.Current.Ssh, Target);
            Sftp.StateChanged += (_, s, e, m) => Ui.Post(() =>
            {
                Raise(nameof(Sftp));
                if (FilesOnly) ApplyFilesState(s, e, m);
            });
            Transfers = new TransferQueue(Sftp);
            Raise(nameof(Transfers));
        }
        // With the terminal open, the panel uses the same secret (in memory only) instead of asking for it again.
        return await Sftp.ConnectAsync(reuse: FilesOnly ? null : Terminal.ReusableSecret);
    }

    public async Task DisconnectAsync()
    {
        if (!FilesOnly) await Terminal.DisconnectAsync();
        if (Sftp != null && (FilesOnly || Transfers?.HasActive != true)) await Sftp.DisconnectAsync();
    }

    public override async Task<bool> CloseAsync()
    {
        if (Transfers?.HasActive == true)
        {
            var active = Transfers.Jobs.Count(j => j.IsActive);
            var choice = SetplecsDialog.Ask(L.T("Transfers in progress"),
                L.F($"There are {active} active or queued transfer(s) in {Target.DisplayName}. If you close the tab they will be canceled: ") +
                L.T("partial downloads are deleted from the local disk and partial uploads are deleted from the server when the connection allows it."),
                L.T("Cancel transfers and close"));
            if (choice != 0) return false;
        }
        Metrics.Stop();
        if (Transfers != null) await Transfers.DisposeAsync();
        if (Sftp != null) await Sftp.DisposeAsync();
        await Terminal.DisposeAsync();
        Unregister();
        return true;
    }
}

/// <summary>RDP tab. The native controller is created by the view on the STA thread.</summary>
public sealed class RdpTabViewModel(ConnectTarget target, bool remembered) : SessionTabViewModel(target, remembered)
{
    public override string IconKey => "I.Monitor";
    private bool _isFullScreen;
    public bool IsFullScreen { get => _isFullScreen; set => Set(ref _isFullScreen, value); }
    public string RemoteUserText => Loc.F("Rdp.RemoteUser", string.IsNullOrEmpty(Target.Domain) ? Target.UserName : $"{Target.Domain}\\{Target.UserName}");
    public string RdpEndpointText => $"RDP · {Target.Endpoint}";

    public void Apply(SessionState s, SessionError e, string? m) => ApplyState(s, e, m);

    public Func<Task>? DisposeView { get; set; }

    public override async Task<bool> CloseAsync()
    {
        if (DisposeView != null) await DisposeView();
        Unregister();
        return true;
    }
}

/// <summary>Serial console (COM) tab. No credentials: the device asks for them in the console itself.</summary>
public sealed class SerialTabViewModel : SessionTabViewModel
{
    public SerialTerminalSession Terminal { get; }
    public override string IconKey => "I.Serial";
    public string HeaderEndpointText => $"COM · {Target.UserAtEndpoint}";

    public SerialTabViewModel(ConnectTarget target, bool remembered) : base(target, remembered)
    {
        Terminal = new SerialTerminalSession(target);
        Terminal.StateChanged += (_, s, e, m) => Ui.Post(() => { ApplyState(s, e, m); Raise(nameof(IsLogging)); });
    }

    /// <summary>Losing the cable or adapter brings its own text (with the port).</summary>
    public override string FailureText => Error is SessionError.ConnectionLost && !string.IsNullOrEmpty(Message) ? Message! : base.FailureText;

    public Task<bool> ConnectAsync() => Terminal.ConnectAsync();
    public Task DisconnectAsync() => Terminal.DisconnectAsync();

    public bool IsLogging => Terminal.IsLogging;
    public string? LogPath => Terminal.LogPath;

    /// <summary>Starts saving the output in Documents\Setplecs\COM logs (one file per device and day).</summary>
    public string StartLog()
    {
        Directory.CreateDirectory(AppPaths.SerialLogs);
        var safe = string.Concat(Target.DisplayName.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        var path = Path.Combine(AppPaths.SerialLogs, $"{safe}-{Terminal.PortName}-{DateTime.Now:yyyyMMdd-HHmmss}.log");
        Terminal.StartLog(path);
        AppServices.Current.Record(Target, "Serial", L.T("Log started"));
        Raise(nameof(IsLogging)); Raise(nameof(LogPath));
        return path;
    }

    public void StopLog() { Terminal.StopLog(); Raise(nameof(IsLogging)); }

    public override async Task<bool> CloseAsync()
    {
        await Terminal.DisposeAsync();
        Unregister();
        return true;
    }
}

/// <summary>Database query tab.</summary>
public sealed class DatabaseTabViewModel : SessionTabViewModel
{
    public DatabaseSession Session { get; }
    public override string IconKey => "I.Database";
    public string EngineText => DatabaseSettings.EngineName(Target.Db.Engine);
    public string HeaderEndpointText => $"{EngineText} · {Target.UserAtEndpoint}";

    public DatabaseTabViewModel(ConnectTarget target, bool remembered) : base(target, remembered)
    {
        Session = new DatabaseSession(AppServices.Current.Databases, target);
        Session.StateChanged += (_, s, e, m) => Ui.Post(() => ApplyState(s, e, m));
    }

    public override string FailureText => Error is SessionError.DatabaseError or SessionError.AuthRejected or SessionError.CertificateRejected
                                          && !string.IsNullOrEmpty(Message) ? Message! : base.FailureText;

    public Task<bool> ConnectAsync() => Session.ConnectAsync();
    public Task DisconnectAsync() => Session.DisconnectAsync();

    /// <summary>Text in the editor (kept when switching tabs; not saved to disk).</summary>
    public string Script { get; set; } = "";

    public override async Task<bool> CloseAsync()
    {
        if (Session.IsExecuting && SetplecsDialog.Ask(L.T("Query in progress"), L.F($"A query is running in {Target.DisplayName}. If you close the tab it will be canceled."), L.T("Cancel and close")) != 0)
            return false;
        CancelRequested?.Invoke();
        await Session.DisposeAsync();
        Unregister();
        return true;
    }

    /// <summary>The view cancels the running query when it closes.</summary>
    public event Action? CancelRequested;
}

public sealed class ToolTabViewModel : TabViewModel
{
    public ToolTabViewModel(string toolKey, string title, string iconKey, object content)
    {
        ToolKey = toolKey; Title = title; _icon = iconKey; Content = content;
    }
    private readonly string _icon;
    public override string IconKey => _icon;
    public object Content { get; }
    public string ToolKey { get; }
}
