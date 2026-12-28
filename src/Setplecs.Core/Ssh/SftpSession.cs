using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;
using Setplecs.Core.Sessions;

namespace Setplecs.Core.Ssh;

public enum RemoteEntryKind { Directory, File, Symlink, Other }

public sealed record RemoteEntry(
    string Name, string FullPath, RemoteEntryKind Kind, long? Size, string? Permissions, DateTime? ModifiedUtc, bool Hidden);

/// <summary>
/// SFTP browser. Opens its own SSH connection (SSH.NET does not share a channel with the shell), inheriting
/// destination, user and trust policy. If the subsystem does not exist, the error is limited to this panel.
/// </summary>
public sealed class SftpSession : IAsyncDisposable
{
    public ConnectTarget Target { get; }
    public SessionState State { get; private set; } = SessionState.Idle;
    public SessionError LastError { get; private set; }
    public string? LastMessage { get; private set; }
    public string HomeDirectory { get; private set; } = "/";
    public bool SupportsPosixRename { get; private set; }
    /// <summary>Fingerprint verification result of the last attempt (for the verified replacement panel).</summary>
    public HostKeyCheck? LastHostKey { get; private set; }

    public event Action<SftpSession, SessionState, SessionError, string?>? StateChanged;

    private readonly SshConnector _connector;
    private SftpClient? _client;
    private readonly SemaphoreSlim _ops = new(1, 1);

    public SftpSession(SshConnector connector, ConnectTarget target)
    {
        _connector = connector;
        Target = target;
    }

    internal SftpClient Client => _client ?? throw new InvalidOperationException(L.T("The files panel is not connected."));

    /// <param name="reuse">Secret from the terminal of the same tab (in memory only), so as not to ask again.</param>
    public async Task<bool> ConnectAsync(CancellationToken ct = default, SessionSecret? reuse = null)
    {
        await DisposeClientAsync().ConfigureAwait(false);
        var ctx = new SshAttemptContext { OnPhase = s => Set(s, SessionError.None, null), Reuse = reuse };
        Set(SessionState.Connecting, SessionError.None, null);
        SftpClient? client = null;
        try
        {
            client = await Task.Run(() => _connector.CreateSftpClient(Target, ctx, ct), ct).ConfigureAwait(false);
            await Task.Run(() => SshConnector.ConnectAsync(client, Target, ctx, ct), ct).ConfigureAwait(false);
            LastHostKey = ctx.HostKey;
            _client = client;
            HomeDirectory = client.WorkingDirectory;
            // posix-rename extension check: we try it when finishing transfers and degrade if it fails.
            SupportsPosixRename = true;
            client.ErrorOccurred += (_, _) => Set(SessionState.Disconnected, SessionError.ConnectionLost, L.T("The SFTP connection was lost."));
            ctx.Typed?.Dispose();
            Set(SessionState.Connected, SessionError.None, null);
            return true;
        }
        catch (Exception ex)
        {
            client?.Dispose();
            ctx.Typed?.Dispose();
            var c = ex as SshConnectException ?? SshConnector.Classify(ex, Target, ctx, ct);
            LastHostKey = c.HostKey ?? ctx.HostKey;
            // SSH.NET reports the missing subsystem as SshException after authenticating.
            var inner = c.InnerException ?? ex;
            if (c.Error is SessionError.Other or SessionError.ProtocolError && ctx.TransportEstablished && ctx.HostKey?.Accept == true
                && inner is SshException && inner is not SshAuthenticationException)
                c = new SshConnectException(SessionError.SubsystemUnavailable,
                    L.T("The server does not offer the SFTP subsystem. The terminal is still available."), ex);
            Set(SessionState.Failed, c.Error, c.Message);
            return false;
        }
    }

    public async Task<IReadOnlyList<RemoteEntry>> ListAsync(string path, CancellationToken ct = default)
    {
        await _ops.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = new List<RemoteEntry>();
            await foreach (var f in Client.ListDirectoryAsync(path, ct).ConfigureAwait(false))
            {
                if (f.Name is "." or "..") continue;
                list.Add(ToEntry(f));
            }
            return list
                .OrderBy(e => e.Kind == RemoteEntryKind.Directory ? 0 : 1)
                .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch (Exception ex) { throw Translate(ex, path); }
        finally { _ops.Release(); }
    }

    public async Task<RemoteEntry?> StatAsync(string path, CancellationToken ct = default)
    {
        try
        {
            if (!await Client.ExistsAsync(path, ct).ConfigureAwait(false)) return null;
            var f = await Client.GetAsync(path, ct).ConfigureAwait(false);
            return ToEntry(f);
        }
        catch (SftpPathNotFoundException) { return null; }
    }

    public async Task CreateDirectoryAsync(string path, CancellationToken ct = default)
    {
        try { await Client.CreateDirectoryAsync(path, ct).ConfigureAwait(false); }
        catch (Exception ex) { throw Translate(ex, path); }
    }

    public async Task RenameAsync(string from, string to, CancellationToken ct = default)
    {
        try
        {
            if (await Client.ExistsAsync(to, ct).ConfigureAwait(false))
                throw new SftpOperationException(SftpFailure.AlreadyExists, L.F($"“{to}” already exists."));
            await Client.RenameFileAsync(from, to, ct).ConfigureAwait(false);
        }
        catch (SftpOperationException) { throw; }
        catch (Exception ex) { throw Translate(ex, from); }
    }

    /// <summary>Deletes a file, link or folder. Folders are walked without following symbolic links.</summary>
    public async Task DeleteAsync(RemoteEntry entry, CancellationToken ct = default)
    {
        try
        {
            if (entry.Kind == RemoteEntryKind.Directory)
            {
                foreach (var child in await ListAsync(entry.FullPath, ct).ConfigureAwait(false))
                    await DeleteAsync(child, ct).ConfigureAwait(false);
                await Client.DeleteDirectoryAsync(entry.FullPath, ct).ConfigureAwait(false);
            }
            else
            {
                await Client.DeleteFileAsync(entry.FullPath, ct).ConfigureAwait(false);
            }
        }
        catch (SftpOperationException) { throw; }
        catch (Exception ex) { throw Translate(ex, entry.FullPath); }
    }

    public static string Combine(string dir, string name) => dir.EndsWith('/') ? dir + name : dir + "/" + name;

    public static string Parent(string path)
    {
        if (path is "/" or "") return "/";
        var p = path.TrimEnd('/');
        var i = p.LastIndexOf('/');
        return i <= 0 ? "/" : p[..i];
    }

    internal static RemoteEntry ToEntry(ISftpFile f)
    {
        var kind = f.IsSymbolicLink ? RemoteEntryKind.Symlink
            : f.IsDirectory ? RemoteEntryKind.Directory
            : f.IsRegularFile ? RemoteEntryKind.File
            : RemoteEntryKind.Other;
        var a = f.Attributes;
        string perms = (kind switch { RemoteEntryKind.Directory => "d", RemoteEntryKind.Symlink => "l", _ => "-" })
            + (a.OwnerCanRead ? "r" : "-") + (a.OwnerCanWrite ? "w" : "-") + (a.OwnerCanExecute ? "x" : "-")
            + (a.GroupCanRead ? "r" : "-") + (a.GroupCanWrite ? "w" : "-") + (a.GroupCanExecute ? "x" : "-")
            + (a.OthersCanRead ? "r" : "-") + (a.OthersCanWrite ? "w" : "-") + (a.OthersCanExecute ? "x" : "-");
        return new RemoteEntry(f.Name, f.FullName, kind, kind == RemoteEntryKind.File ? f.Length : null, perms,
            f.LastWriteTimeUtc == default ? null : f.LastWriteTimeUtc, f.Name.StartsWith('.'));
    }

    internal static SftpOperationException Translate(Exception ex, string path) => ex switch
    {
        SftpOperationException s => s,
        SftpPermissionDeniedException => new SftpOperationException(SftpFailure.PermissionDenied, L.F($"Permission denied: {path}"), ex),
        SftpPathNotFoundException => new SftpOperationException(SftpFailure.NotFound, L.F($"Does not exist: {path}"), ex),
        SshConnectionException or ObjectDisposedException => new SftpOperationException(SftpFailure.Disconnected, L.T("The SFTP connection was closed."), ex),
        SshException se when se.Message.Contains("No space", StringComparison.OrdinalIgnoreCase)
            => new SftpOperationException(SftpFailure.DiskFull, L.T("The server has no space available."), ex),
        SshException se when se.Message.Contains("Failure", StringComparison.OrdinalIgnoreCase)
            => new SftpOperationException(SftpFailure.ServerFailure, L.F($"The server rejected the operation on {path} (possibly a non-empty folder, quota or space)."), ex),
        IOException io when IsDiskFull(io) => new SftpOperationException(SftpFailure.DiskFull, L.T("There is no space left on the local disk."), ex),
        UnauthorizedAccessException => new SftpOperationException(SftpFailure.PermissionDenied, L.F($"Local permission denied: {path}"), ex),
        OperationCanceledException => new SftpOperationException(SftpFailure.Cancelled, L.T("Operation canceled."), ex),
        _ => new SftpOperationException(SftpFailure.Other, ex.Message, ex),
    };

    private static bool IsDiskFull(IOException io) => (io.HResult & 0xFFFF) is 0x70 or 0x27 || io.Message.Contains("space", StringComparison.OrdinalIgnoreCase);

    private void Set(SessionState s, SessionError e, string? m)
    {
        if (State == s && LastError == e && LastMessage == m) return;
        State = s; LastError = e; LastMessage = m;
        StateChanged?.Invoke(this, s, e, m);
    }

    private async Task DisposeClientAsync()
    {
        var c = _client; _client = null;
        if (c is null) return;
        await Task.Run(() => { try { if (c.IsConnected) c.Disconnect(); } catch { } c.Dispose(); }).ConfigureAwait(false);
    }

    public async Task DisconnectAsync()
    {
        await DisposeClientAsync().ConfigureAwait(false);
        Set(SessionState.Disconnected, SessionError.ClosedByUser, null);
    }

    public async ValueTask DisposeAsync() => await DisposeClientAsync().ConfigureAwait(false);
}

public enum SftpFailure { NotFound, PermissionDenied, AlreadyExists, DiskFull, Disconnected, Cancelled, ServerFailure, IntegrityMismatch, Other }

public sealed class SftpOperationException(SftpFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public SftpFailure Failure { get; } = failure;
}
