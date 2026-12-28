using System.Threading.Channels;
using Renci.SshNet;
using Renci.SshNet.Common;
using Setplecs.Core.Sessions;

namespace Setplecs.Core.Ssh;

/// <summary>
/// Interactive shell with a real PTY. The UI receives bytes in batches (undecoded UTF-8: the terminal
/// reassembles sequences split between chunks). Each attempt has its own ID; late results
/// from an earlier attempt are discarded.
/// </summary>
public sealed class SshTerminalSession : IAsyncDisposable
{
    public Guid SessionId { get; } = Guid.NewGuid();
    public ConnectTarget Target { get; }
    public SessionState State { get; private set; } = SessionState.Idle;
    public SessionError LastError { get; private set; }
    public string? LastMessage { get; private set; }
    public HostKeyCheck? LastHostKey { get; private set; }
    public Guid CurrentAttemptId { get; private set; }
    public string? ServerIdentification { get; private set; }

    private SessionSecret? _secret;
    /// <summary>
    /// Password or passphrase typed when opening this session (in memory only), to open the SFTP panel or reconnect
    /// the same tab without asking again. Null if it was read from the credential store or nothing had to be typed.
    /// </summary>
    public SessionSecret? ReusableSecret => _secret is { IsDisposed: false } s ? s : null;

    /// <summary>State, error and message. Raised from background threads.</summary>
    public event Action<SshTerminalSession, SessionState, SessionError, string?>? StateChanged;
    /// <summary>Grouped output (up to ~64 KiB or 16 ms per batch). Raised from a background thread.</summary>
    public event Action<SshTerminalSession, byte[]>? Output;

    private readonly SshConnector _connector;
    private SshClient? _client;
    private ShellStream? _shell;
    private CancellationTokenSource? _attemptCts;
    private Channel<byte[]>? _out;
    private uint _cols = 120, _rows = 30;
    private readonly object _gate = new();

    public const string TerminalType = "xterm-256color";

    public SshTerminalSession(SshConnector connector, ConnectTarget target)
    {
        _connector = connector;
        Target = target;
    }

    /// <summary>Starts a new attempt. Does not replay input or pastes from earlier attempts.</summary>
    public async Task<bool> ConnectAsync(uint cols, uint rows, CancellationToken ct = default)
    {
        await CloseTransportAsync(SessionError.None, null, emit: false).ConfigureAwait(false);

        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        SshAttemptContext ctx = null!;
        ctx = new SshAttemptContext { OnPhase = s => SetStateIfCurrent(ctx.AttemptId, s, SessionError.None, null), Reuse = ReusableSecret };
        var attempt = ctx.AttemptId;
        lock (_gate)
        {
            _attemptCts = cts;
            _cols = Math.Max(cols, 10);
            _rows = Math.Max(rows, 4);
            CurrentAttemptId = attempt;
        }

        SetStateIfCurrent(attempt, SessionState.Connecting, SessionError.None, null);
        SshClient? client = null;
        try
        {
            client = await Task.Run(() => _connector.CreateSshClient(Target, ctx, cts.Token), cts.Token).ConfigureAwait(false);
            await Task.Run(() => SshConnector.ConnectAsync(client, Target, ctx, cts.Token), cts.Token).ConfigureAwait(false);
            ServerIdentification = ctx.ServerIdentification;
            LastHostKey = ctx.HostKey;

            var modes = new Dictionary<TerminalModes, uint> { [TerminalModes.ECHO] = 1, [TerminalModes.IUTF8] = 1 };
            var shell = client.CreateShellStream(TerminalType, _cols, _rows, 0, 0, 64 * 1024, modes);

            lock (_gate)
            {
                if (attempt != CurrentAttemptId || cts.IsCancellationRequested)
                {
                    shell.Dispose(); client.Dispose(); ctx.Typed?.Dispose();
                    return false; // stale attempt: does not touch the current state
                }
                // Signed in: what was typed in this attempt replaces the earlier value (e.g. changed password).
                if (ctx.Typed is { } typed && !ReferenceEquals(typed, _secret)) { _secret?.Dispose(); _secret = typed; }
                _client = client;
                _shell = shell;
                _out = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1024) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
            }
            client.ErrorOccurred += (_, e) => OnTransportLost(attempt, e.Exception);
            shell.Closed += (_, _) => OnTransportLost(attempt, null);

            _ = Task.Factory.StartNew(() => ReadLoop(attempt, shell, _out!.Writer), TaskCreationOptions.LongRunning);
            _ = Task.Run(() => PumpOutput(attempt, _out!.Reader));
            SetStateIfCurrent(attempt, SessionState.Connected, SessionError.None, null);
            return true;
        }
        catch (Exception ex)
        {
            client?.Dispose();
            ctx.Typed?.Dispose(); // a secret that never managed to sign in is not held
            var c = ex as SshConnectException ?? SshConnector.Classify(ex, Target, ctx, cts.Token);
            // If the server rejects the held secret (changed password), it is forgotten so as to ask again.
            if (c.Error is SessionError.AuthRejected or SessionError.KeyPassphrase) { _secret?.Dispose(); _secret = null; }
            LastHostKey = c.HostKey ?? ctx.HostKey;
            SetStateIfCurrent(attempt, SessionState.Failed, c.Error, c.Message);
            return false;
        }
    }

    /// <summary>
    /// Reads /etc/os-release through a separate exec channel (not through the user's terminal) with the fixed command
    /// <see cref="Inventory.OsDetection.OsReleaseCommand"/>. Returns null if there is no session, it fails or takes over 5 s.
    /// </summary>
    public Task<string?> ReadOsReleaseAsync() => RunFixedReadOnlyAsync(Inventory.OsDetection.OsReleaseCommand, requireSuccess: true);

    /// <summary>Performance reading (<see cref="HostMetrics.Command"/>) through a separate channel. Null if there is no session or it fails.</summary>
    public Task<string?> ReadMetricsAsync() => RunFixedReadOnlyAsync(HostMetrics.Command, requireSuccess: false);

    /// <summary>
    /// Runs one of Setplecs' fixed read-only commands through a separate exec channel (never through the user's
    /// terminal and never with data they entered). Output limited to 64 KiB and 5 s.
    /// </summary>
    private async Task<string?> RunFixedReadOnlyAsync(string command, bool requireSuccess)
    {
        var client = _client;
        if (State != SessionState.Connected || client is null || !client.IsConnected) return null;
        return await Task.Run(() =>
        {
            try
            {
                using var cmd = client.CreateCommand(command);
                cmd.CommandTimeout = TimeSpan.FromSeconds(5);
                var output = cmd.Execute();
                if ((requireSuccess && cmd.ExitStatus != 0) || string.IsNullOrWhiteSpace(output)) return null;
                return output.Length > 65536 ? output[..65536] : output;
            }
            catch { return null; }
        }).ConfigureAwait(false);
    }

    /// <summary>Sends user input. Rejects the input if the session is not connected.</summary>
    public bool Send(ReadOnlySpan<byte> data)
    {
        var shell = _shell;
        if (State != SessionState.Connected || shell is null) return false;
        try
        {
            shell.Write(data);
            shell.Flush();
            return true;
        }
        catch (Exception ex)
        {
            OnTransportLost(CurrentAttemptId, ex);
            return false;
        }
    }

    public void Resize(uint cols, uint rows, uint widthPx = 0, uint heightPx = 0)
    {
        if (cols < 2 || rows < 1) return;
        _cols = cols; _rows = rows;
        var shell = _shell;
        if (State != SessionState.Connected || shell is null) return;
        try { shell.ChangeWindowSize(cols, rows, widthPx, heightPx); } catch { /* the close will be reported by Closed */ }
    }

    public (uint Cols, uint Rows) Size => (_cols, _rows);

    /// <summary>Cancels an attempt in progress or closes the open session.</summary>
    public Task DisconnectAsync() => CloseTransportAsync(SessionError.ClosedByUser, L.T("Session closed by the user."), emit: true);

    private void ReadLoop(Guid attempt, ShellStream shell, ChannelWriter<byte[]> writer)
    {
        var buf = new byte[32 * 1024];
        try
        {
            while (true)
            {
                var n = shell.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                var chunk = buf.AsSpan(0, n).ToArray();
                while (!writer.TryWrite(chunk))
                {
                    if (!writer.WaitToWriteAsync().AsTask().GetAwaiter().GetResult()) return;
                }
            }
        }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { OnTransportLost(attempt, ex); return; }
        finally { writer.TryComplete(); }
        OnTransportLost(attempt, null);
    }

    private async Task PumpOutput(Guid attempt, ChannelReader<byte[]> reader)
    {
        const int max = 64 * 1024;
        var batch = new MemoryStream(max);
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (batch.Length < max && reader.TryRead(out var chunk)) batch.Write(chunk);
                if (batch.Length > 0 && attempt == CurrentAttemptId)
                    Output?.Invoke(this, batch.ToArray());
                var large = batch.Length >= 4096;
                batch.SetLength(0);
                // With heavy output it is grouped (max. ~60 batches/s); interactive input does not wait.
                if (large) await Task.Delay(16).ConfigureAwait(false);
            }
        }
        catch (ChannelClosedException) { }
    }

    private void OnTransportLost(Guid attempt, Exception? ex)
    {
        if (attempt != CurrentAttemptId) return;
        if (State is not SessionState.Connected) return;
        var msg = ex is null ? L.T("The server closed the session.") : L.T("The connection to the server was lost.");
        var err = ex is null ? SessionError.ClosedByServer : SessionError.ConnectionLost;
        SetStateIfCurrent(attempt, SessionState.Disconnected, err, msg);
        _ = CloseTransportAsync(err, msg, emit: false);
    }

    private async Task CloseTransportAsync(SessionError err, string? message, bool emit)
    {
        SshClient? client; ShellStream? shell; CancellationTokenSource? cts;
        (SessionState S, SessionError E, string? M)? notify = null;
        lock (_gate)
        {
            client = _client; shell = _shell; cts = _attemptCts;
            _client = null; _shell = null; _attemptCts = null;
            var wasActive = State is SessionState.Connecting or SessionState.Negotiating or SessionState.Authenticating or SessionState.Connected;
            // The state is set BEFORE closing the channel: otherwise the reader thread sees the close with the session still
            // “Connected” and attributes it to the server, and this close by the user ended up as “Attempt canceled”.
            if (emit && wasActive)
            {
                var connected = State == SessionState.Connected;
                notify = connected ? (SessionState.Disconnected, err, message) : (SessionState.Failed, SessionError.Cancelled, message);
                (State, LastError, LastMessage) = notify.Value;
            }
        }
        if (notify is { } n) StateChanged?.Invoke(this, n.S, n.E, n.M);
        try { cts?.Cancel(); } catch { }
        await Task.Run(() =>
        {
            try { shell?.Dispose(); } catch { }
            try { if (client?.IsConnected == true) client.Disconnect(); } catch { }
            try { client?.Dispose(); } catch { }
        }).ConfigureAwait(false);
    }

    private void SetStateIfCurrent(Guid attempt, SessionState s, SessionError e, string? msg)
    {
        lock (_gate)
        {
            if (attempt != CurrentAttemptId) return;
            if (State == s && e == SessionError.None && msg == null) return;
            State = s; LastError = e; LastMessage = msg;
        }
        StateChanged?.Invoke(this, s, e, msg);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseTransportAsync(SessionError.ClosedByUser, null, emit: false).ConfigureAwait(false);
        CurrentAttemptId = Guid.Empty;
        _secret?.Dispose();
        _secret = null;
    }
}
