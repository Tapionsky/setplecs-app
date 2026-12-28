using System.Collections.ObjectModel;
using System.IO;
using Setplecs.App.Infrastructure;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.App.ViewModels;

public sealed class RemoteEntryViewModel(RemoteEntry e) : ObservableObject
{
    public RemoteEntry Entry { get; } = e;
    public string Name => Entry.Name;
    public bool IsDirectory => Entry.Kind == RemoteEntryKind.Directory;
    public string IconKey => Entry.Kind switch { RemoteEntryKind.Directory => "I.Folder", RemoteEntryKind.Symlink => "I.Link", _ => "I.File" };
    public string SizeText => Entry.Kind == RemoteEntryKind.File && Entry.Size is { } s ? Infrastructure.BytesToText.Format(s) : "";
    public string ModifiedText => Entry.ModifiedUtc is { } m ? m.ToLocalTime().ToString(L.T("yyyy-MM-dd HH:mm")) : "";
    public string Permissions => Entry.Permissions ?? "";
    public string AccessibleName => $"{(IsDirectory ? L.T("Folder") : Entry.Kind == RemoteEntryKind.Symlink ? L.T("Link") : L.T("File"))} {Name} {SizeText}";
}

public sealed class TransferJobViewModel(TransferJob job) : ObservableObject
{
    public TransferJob Job { get; private set; } = job;
    public Guid Id => Job.Id;
    public string FileName => Job.FileName;
    public string DirectionIcon => Job.Direction == TransferDirection.Upload ? "I.ArrowUp" : "I.ArrowDown";
    public string Detail => Job.Direction == TransferDirection.Upload ? $"→ {Job.DestinationPath}" : $"→ {Job.DestinationPath}";
    public double ProgressValue => (Job.Progress ?? 0) * 100;
    public bool IsIndeterminate => Job.State == TransferState.Running && Job.Progress is null;
    public bool IsActive => Job.IsActive;
    public bool CanRetry => Job.State is TransferState.Failed or TransferState.Interrupted or TransferState.Cancelled;
    public bool IsFailed => Job.State is TransferState.Failed or TransferState.Interrupted;
    public string StateText => Job.State switch
    {
        TransferState.Queued => L.T("Queued"),
        TransferState.Running => Job.TotalBytes is { } t ? L.F($"{BytesToText.Format(Job.BytesDone)} of {BytesToText.Format(t)}") : BytesToText.Format(Job.BytesDone),
        TransferState.Completed => Job.Sha256 is { } h ? L.F($"Completed · {BytesToText.Format(Job.BytesDone)} · SHA-256 {h[..12]}…") : L.T("Completed"),
        TransferState.Skipped => L.F($"Skipped · {Job.Reason}"),
        TransferState.Cancelled => L.F($"Canceled · {Job.Reason}"),
        TransferState.Interrupted => L.F($"Interrupted · {Job.Reason}"),
        TransferState.Failed => $"Error · {Job.Reason}",
        _ => Job.State.ToString(),
    };
    public string AccessibleName => $"{FileName}: {StateText}";

    public void Refresh()
    {
        Raise(nameof(ProgressValue)); Raise(nameof(IsIndeterminate)); Raise(nameof(IsActive)); Raise(nameof(CanRetry));
        Raise(nameof(IsFailed)); Raise(nameof(StateText)); Raise(nameof(AccessibleName));
    }
}

/// <summary>SFTP browser of a tab: listing, operations and transfer queue.</summary>
public sealed class SftpPanelViewModel : ObservableObject
{
    private readonly SshTabViewModel _tab;
    private CancellationTokenSource? _listCts;

    public ObservableCollection<RemoteEntryViewModel> Entries { get; } = [];
    public ObservableCollection<TransferJobViewModel> Jobs { get; } = [];
    private List<RemoteEntry> _all = [];

    public SftpPanelViewModel(SshTabViewModel tab) { _tab = tab; }

    private string _path = "";
    public string CurrentPath { get => _path; set => Set(ref _path, value); }
    private string _pathInput = "";
    public string PathInput { get => _pathInput; set => Set(ref _pathInput, value); }
    private bool _showHidden;
    public bool ShowHidden { get => _showHidden; set { if (Set(ref _showHidden, value)) ApplyHidden(); } }
    private bool _loading;
    public bool Loading { get => _loading; private set => Set(ref _loading, value); }
    private string? _error;
    public string? Error { get => _error; private set { Set(ref _error, value); Raise(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(Error);
    private bool _connected;
    public bool Connected { get => _connected; private set { Set(ref _connected, value); Raise(nameof(CanOperate)); } }
    public bool CanOperate => Connected && !Loading;
    private string _status = L.T("Not connected");
    public string Status { get => _status; private set => Set(ref _status, value); }

    private int _selectedCount;
    public int SelectedCount { get => _selectedCount; set { if (Set(ref _selectedCount, value)) Raise(nameof(DownloadText)); } }
    private string? _singleName;
    public string? SingleSelectedName { get => _singleName; set { if (Set(ref _singleName, value)) Raise(nameof(DownloadText)); } }
    public string DownloadText => SelectedCount switch
    {
        0 => Loc.T("Sftp.DownloadNone"),
        1 => Loc.F("Sftp.Download1", SingleSelectedName),
        _ => Loc.F("Sftp.DownloadN", SelectedCount),
    };

    public bool HasJobs => Jobs.Count > 0;
    public bool HasFailedJobs => Jobs.Any(j => j.IsFailed);
    public string TransfersSummary
    {
        get
        {
            var active = Jobs.Count(j => j.IsActive);
            var failed = Jobs.Count(j => j.IsFailed);
            var done = Jobs.Count(j => j.Job.State == TransferState.Completed);
            return L.F($"{Loc.T("Sftp.Transfers")} · {active} active · {done} completed") + (failed > 0 ? L.F($" · {failed} with errors") : "");
        }
    }

    public static string DownloadDirectory
    {
        get
        {
            var configured = AppServices.Current.Inventory.GetSetting("sftp.downloadDir");
            if (!string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)) return configured;
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            return Directory.Exists(downloads) ? downloads : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }
    }

    // ───────────── connection and listing ─────────────

    public async Task OpenAsync()
    {
        if (Loading) return;
        Error = null;
        Status = Loc.T("State.Connecting");
        Loading = true;
        bool ok;
        try { ok = await _tab.OpenFilesAsync(); }
        finally { Loading = false; }
        if (!ok)
        {
            Connected = false;
            var s = _tab.Sftp!;
            Status = Loc.T("State.Failed");
            Error = s.LastError == SessionError.SubsystemUnavailable
                ? L.T("The server does not offer the SFTP subsystem. The SSH terminal is not affected.")
                : ErrorText.For(s.LastError, s.LastMessage);
            return;
        }
        Connected = true;
        Status = Loc.T("State.Connected");
        HookQueue();
        var start = string.IsNullOrWhiteSpace(_tab.Target.Path) ? _tab.Sftp!.HomeDirectory : _tab.Target.Path!;
        await NavigateAsync(start);
    }

    private bool _hooked;
    private void HookQueue()
    {
        if (_hooked || _tab.Transfers is null) return;
        _hooked = true;
        _tab.Transfers.JobChanged += j => Ui.Post(() => OnJobChanged(j));
        _tab.Transfers.ResolveConflict = job => Ui.Invoke(() => AskConflict(job));
        _tab.Sftp!.StateChanged += (_, st, err, msg) => Ui.Post(() =>
        {
            if (st is SessionState.Disconnected or SessionState.Failed)
            {
                Connected = false;
                Status = st == SessionState.Disconnected ? Loc.T("State.Disconnected") : Loc.T("State.Failed");
                if (err is not (SessionError.ClosedByUser or SessionError.None)) Error = ErrorText.For(err, msg);
            }
        });
    }

    private void OnJobChanged(TransferJob j)
    {
        var vm = Jobs.FirstOrDefault(x => x.Id == j.Id);
        if (vm is null) { Jobs.Insert(0, new TransferJobViewModel(j)); Raise(nameof(HasJobs)); }
        else vm.Refresh();
        Raise(nameof(HasFailedJobs)); Raise(nameof(TransfersSummary));
        // When an upload into the visible folder finishes, refresh the listing.
        if (j.State == TransferState.Completed && j.Direction == TransferDirection.Upload && SftpSession.Parent(j.DestinationPath) == CurrentPath)
            _ = RefreshAsync(quiet: true);
    }

    private ConflictPolicy AskConflict(TransferJob job)
    {
        var where = job.Direction == TransferDirection.Upload ? L.T("on the server") : L.T("in the local folder");
        var i = SetplecsDialog.Ask(L.T("The file already exists"),
            L.F($"“{job.FileName}” already exists {where}:\n{job.DestinationPath}\n\nNothing is overwritten without your confirmation."),
            L.T("Keep both (rename)"), L.T("Overwrite"), L.T("Skip"));
        return i switch { 0 => ConflictPolicy.Rename, 1 => ConflictPolicy.Overwrite, _ => ConflictPolicy.Skip };
    }

    public async Task NavigateAsync(string path)
    {
        if (_tab.Sftp is null || !Connected) return;
        _listCts?.Cancel();
        var cts = _listCts = new CancellationTokenSource();
        Loading = true;
        Error = null;
        try
        {
            var list = await _tab.Sftp.ListAsync(path, cts.Token);
            if (cts.IsCancellationRequested) return;
            _all = list.ToList();
            CurrentPath = path;
            PathInput = path;
            ApplyHidden();
        }
        catch (SftpOperationException ex)
        {
            if (cts.IsCancellationRequested) return;
            Error = ex.Failure switch
            {
                SftpFailure.NotFound => L.F($"Folder “{path}” does not exist."),
                SftpFailure.PermissionDenied => L.F($"No permission to open “{path}”."),
                SftpFailure.Disconnected => L.T("The SFTP connection was lost. Use “Reconnect files”."),
                _ => ex.Message,
            };
            PathInput = CurrentPath;
        }
        catch (OperationCanceledException) { }
        finally { if (_listCts == cts) Loading = false; Raise(nameof(CanOperate)); }
    }

    private void ApplyHidden()
    {
        Entries.Clear();
        foreach (var e in _all.Where(e => ShowHidden || !e.Hidden)) Entries.Add(new RemoteEntryViewModel(e));
    }

    public Task RefreshAsync(bool quiet = false) =>
        quiet ? RefreshQuietAsync() : NavigateAsync(string.IsNullOrEmpty(CurrentPath) ? "/" : CurrentPath);

    private bool _quietPending;
    private bool _quietAgain;

    /// <summary>
    /// Background reload after uploads complete: groups requests (500 ms), does not cancel a navigation in progress,
    /// does not clear the visible error and keeps the selection of items that have not changed.
    /// A request that arrives while another reload is running is not discarded: the listing is repeated at the end,
    /// so that the final result always includes the last completed upload.
    /// </summary>
    private async Task RefreshQuietAsync()
    {
        if (_quietPending) { _quietAgain = true; return; }
        _quietPending = true;
        try
        {
            do
            {
                _quietAgain = false;
                await Task.Delay(500);
                var path = CurrentPath;
                if (_tab.Sftp is null || !Connected) return;
                if (Loading) { _quietAgain = true; continue; } // the navigation in progress is not canceled: it is retried when it ends
                IReadOnlyList<RemoteEntry> list;
                try { list = await _tab.Sftp.ListAsync(path); }
                catch (SftpOperationException) { continue; } // a silent reload neither replaces errors nor notifies
                if (Loading || path != CurrentPath) continue;
                _all = list.ToList();
                SyncEntries();
            }
            while (_quietAgain);
        }
        finally { _quietPending = false; _quietAgain = false; }
    }

    /// <summary>Updates Entries without emptying it: reuses the rows that have not changed so the selection is not lost.</summary>
    private void SyncEntries()
    {
        var existing = new Dictionary<string, RemoteEntryViewModel>(StringComparer.Ordinal);
        foreach (var vm in Entries) existing.TryAdd(vm.Entry.FullPath, vm);
        var desired = _all.Where(e => ShowHidden || !e.Hidden)
            .Select(e => existing.TryGetValue(e.FullPath, out var vm) && vm.Entry == e ? vm : new RemoteEntryViewModel(e))
            .ToList();
        for (var i = 0; i < desired.Count; i++)
        {
            if (i < Entries.Count && ReferenceEquals(Entries[i], desired[i])) continue;
            var at = Entries.IndexOf(desired[i]);
            if (at > i) Entries.Move(at, i);
            else Entries.Insert(i, desired[i]);
        }
        while (Entries.Count > desired.Count) Entries.RemoveAt(Entries.Count - 1);
    }
    public Task UpAsync() => NavigateAsync(SftpSession.Parent(CurrentPath));

    public async Task OpenEntryAsync(RemoteEntryViewModel e)
    {
        if (e.IsDirectory) { await NavigateAsync(e.Entry.FullPath); return; }
        if (e.Entry.Kind == RemoteEntryKind.Symlink && _tab.Sftp != null)
        {
            // A link to a folder is opened as a folder (explicit navigation by the user).
            try
            {
                var st = await _tab.Sftp.StatAsync(e.Entry.FullPath);
                if (st?.Kind == RemoteEntryKind.Directory) { await NavigateAsync(e.Entry.FullPath); return; }
            }
            catch (SftpOperationException) { }
        }
        await DownloadAsync([e]);
    }

    // ───────────── operations ─────────────

    public async Task CreateFolderAsync()
    {
        if (_tab.Sftp is null || SetplecsDialog.Prompt(Loc.T("Sftp.NewFolder").TrimEnd('…'), L.T("Folder name"), "", L.F($"It will be created in {CurrentPath}")) is not { } name) return;
        if (!ValidName(name)) return;
        await Guard(async () => { await _tab.Sftp.CreateDirectoryAsync(SftpSession.Combine(CurrentPath, name)); await RefreshAsync(); });
    }

    public async Task RenameAsync(RemoteEntryViewModel e)
    {
        if (_tab.Sftp is null || SetplecsDialog.Prompt(L.T("Rename"), L.T("New name"), e.Name) is not { } name || name == e.Name) return;
        if (!ValidName(name)) return;
        await Guard(async () => { await _tab.Sftp.RenameAsync(e.Entry.FullPath, SftpSession.Combine(CurrentPath, name)); await RefreshAsync(); });
    }

    public async Task DeleteAsync(IReadOnlyList<RemoteEntryViewModel> items)
    {
        if (_tab.Sftp is null || items.Count == 0) return;
        var dirs = items.Count(i => i.IsDirectory);
        var what = items.Count == 1 ? $"«{items[0].Name}»" : L.F($"{items.Count} items");
        var msg = L.F($"{what} will be deleted from {CurrentPath} in {_tab.Target.UserAtEndpoint}. This cannot be undone.")
                  + (dirs > 0 ? L.T(" Folders are deleted with their contents; symbolic links are deleted without following them.") : "");
        if (SetplecsDialog.Ask(L.T("Delete on the server"), msg, L.T("Delete")) != 0) return;
        // If one item fails, the rest continue, and the listing is always reloaded.
        var deleted = 0;
        var failures = new List<string>();
        var lost = false;
        foreach (var i in items)
        {
            try { await _tab.Sftp.DeleteAsync(i.Entry); deleted++; }
            catch (SftpOperationException ex)
            {
                failures.Add($"«{i.Name}»: {ex.Message}");
                if (ex.Failure == SftpFailure.Disconnected) { lost = true; break; }
            }
            catch (Exception ex) { failures.Add($"«{i.Name}»: {ex.Message}"); }
        }
        if (!lost) await RefreshAsync();
        if (failures.Count > 0)
            Error = (items.Count > 1 ? L.F($"{deleted} of {items.Count} were deleted. ") : "") +
                    (lost ? L.T("The SFTP connection was lost. ") : "") +
                    L.T("Could not delete ") + string.Join("; ", failures.Take(3)) + (failures.Count > 3 ? L.F($" (and {failures.Count - 3} more)") : "") + ".";
    }

    public async Task DownloadAsync(IReadOnlyList<RemoteEntryViewModel> items, string? localDir = null)
    {
        if (_tab.Transfers is null || items.Count == 0) return;
        localDir ??= DownloadDirectory;
        await Guard(async () =>
        {
            foreach (var i in items)
                await _tab.Transfers.EnqueueDownloadAsync(i.Entry, localDir, ConflictPolicy.Ask, _tab.Target.UserAtEndpoint);
        });
    }

    public void Upload(IEnumerable<string> localPaths)
    {
        if (_tab.Transfers is null || !Connected) return;
        foreach (var p in localPaths) _tab.Transfers.EnqueueUpload(p, CurrentPath, ConflictPolicy.Ask, _tab.Target.UserAtEndpoint);
    }

    public void Cancel(TransferJobViewModel j) => _tab.Transfers?.Cancel(j.Id);
    public void Retry(TransferJobViewModel j)
    {
        if (_tab.Transfers?.Retry(j.Id) != null) { Jobs.Remove(j); Raise(nameof(HasFailedJobs)); Raise(nameof(TransfersSummary)); }
    }

    /// <summary>“Retry files only”: queues again only the files that failed or were interrupted.</summary>
    public void RetryFailed()
    {
        if (_tab.Transfers is null) return;
        var failed = Jobs.Where(j => j.IsFailed).ToList();
        foreach (var j in failed)
        {
            // Each retry is a new job (RetryOf) that starts from scratch; the original is no longer shown.
            if (_tab.Transfers.Retry(j.Id) != null) Jobs.Remove(j);
        }
        Raise(nameof(HasFailedJobs)); Raise(nameof(TransfersSummary));
    }

    public void ClearFinished()
    {
        foreach (var j in Jobs.Where(j => !j.IsActive && !j.IsFailed).ToList()) Jobs.Remove(j);
        Raise(nameof(HasJobs)); Raise(nameof(TransfersSummary));
    }

    private static bool ValidName(string name)
    {
        if (name is "." or ".." || name.Contains('/') || name.Contains('\0'))
        {
            SetplecsDialog.Info(L.T("Invalid name"), L.T("The name cannot contain “/” or be “.” or “..”."));
            return false;
        }
        return true;
    }

    private async Task Guard(Func<Task> op)
    {
        Error = null;
        try { await op(); }
        catch (SftpOperationException ex)
        {
            Error = ex.Failure switch
            {
                SftpFailure.PermissionDenied => L.F($"Permission denied. {ex.Message}"),
                SftpFailure.AlreadyExists => L.F($"An item with that name already exists. {ex.Message}"),
                SftpFailure.NotFound => L.F($"The item no longer exists. {ex.Message}"),
                SftpFailure.Disconnected => L.T("The SFTP connection was lost."),
                _ => ex.Message,
            };
        }
        catch (Exception ex) { Error = ex.Message; }
    }
}

/// <summary>Translates classified errors into specific, actionable text.</summary>
public static class ErrorText
{
    public static string For(SessionError e, string? detail) => e switch
    {
        SessionError.DnsFailed => L.T("The server name could not be resolved. Check the name or DNS (Diagnostics › DNS)."),
        SessionError.Refused => L.T("The server refused the connection on that port. Check the port and that the service is running."),
        SessionError.Timeout => L.T("Timed out. The device does not respond or a firewall is filtering the port."),
        SessionError.NetworkUnreachable => L.T("Network unreachable from this PC. Check the VPN, route or network adapter."),
        SessionError.HostKeyRejected => L.T("You rejected the server's identity. No credentials were sent."),
        SessionError.HostKeyChanged => L.T("The server's identity has changed from the registered one. The connection was stopped before authenticating."),
        SessionError.CertificateRejected => L.T("The server certificate was not accepted. No credentials were sent."),
        SessionError.AuthRejected => L.T("User or credential rejected by the server."),
        SessionError.AuthCancelled => L.T("Authentication canceled."),
        SessionError.KeyFileError => L.T("The private key could not be read. ") + detail,
        SessionError.KeyPassphrase => L.T("Wrong key passphrase."),
        SessionError.SubsystemUnavailable => L.T("The server does not offer SFTP."),
        SessionError.ConnectionLost => L.T("The connection to the server was lost."),
        SessionError.ClosedByServer => L.T("The server closed the session."),
        SessionError.ClosedByUser => L.T("Session closed."),
        SessionError.Cancelled => L.T("Attempt canceled."),
        SessionError.ComponentMissing => detail ?? L.T("A system component is missing."),
        SessionError.SerialPortBusy or SessionError.SerialPortMissing or SessionError.DatabaseError or SessionError.InvalidInput
            => detail ?? L.T("Connection error."),
        _ => string.IsNullOrWhiteSpace(detail) ? L.T("Connection error.") : detail!,
    };
}
