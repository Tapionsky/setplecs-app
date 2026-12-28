using System.IO.Ports;
using System.Threading.Channels;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;

namespace Setplecs.Core.Serial;

/// <summary>Link to an open serial port. Allows testing the session without hardware.</summary>
public interface ISerialLink : IDisposable
{
    Stream Stream { get; }
    bool IsOpen { get; }
    /// <summary>Holds the line in the break state for the given time.</summary>
    Task SendBreakAsync(TimeSpan duration, CancellationToken ct);
}

/// <summary>Opens serial links. The real implementation uses System.IO.Ports.</summary>
public interface ISerialLinkFactory
{
    ISerialLink Open(string portName, SerialSettings settings);
}

/// <summary>Real port with System.IO.Ports (SerialPort).</summary>
public sealed class SystemSerialLinkFactory : ISerialLinkFactory
{
    public ISerialLink Open(string portName, SerialSettings s)
    {
        var port = new SerialPort(portName, s.BaudRate, ToParity(s.Parity), s.DataBits, ToStopBits(s.StopBits))
        {
            Handshake = s.FlowControl switch
            {
                SerialFlowControl.XonXoff => Handshake.XOnXOff,
                SerialFlowControl.RtsCts => Handshake.RequestToSend,
                _ => Handshake.None,
            },
            // With hardware flow control RTS is managed by the driver; without it, DTR and RTS are raised so that
            // USB adapters and consoles that wait for the signal start transmitting.
            DtrEnable = true,
            RtsEnable = s.FlowControl != SerialFlowControl.RtsCts,
            ReadTimeout = SerialPort.InfiniteTimeout,
            WriteTimeout = 5000,
            ReadBufferSize = 64 * 1024,
        };
        port.Open();
        return new Link(port);
    }

    private static Parity ToParity(SerialParity p) => p switch
    {
        SerialParity.Odd => Parity.Odd,
        SerialParity.Even => Parity.Even,
        SerialParity.Mark => Parity.Mark,
        SerialParity.Space => Parity.Space,
        _ => Parity.None,
    };

    private static StopBits ToStopBits(SerialStopBits s) => s switch
    {
        SerialStopBits.Two => StopBits.Two,
        SerialStopBits.OnePointFive => StopBits.OnePointFive,
        _ => StopBits.One,
    };

    private sealed class Link(SerialPort port) : ISerialLink
    {
        public Stream Stream => port.BaseStream;
        public bool IsOpen => port.IsOpen;

        public async Task SendBreakAsync(TimeSpan duration, CancellationToken ct)
        {
            port.BreakState = true;
            try { await Task.Delay(duration, ct).ConfigureAwait(false); }
            finally { try { port.BreakState = false; } catch (InvalidOperationException) { } catch (IOException) { } }
        }

        public void Dispose()
        {
            try { if (port.IsOpen) port.Close(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            port.Dispose();
        }
    }
}

/// <summary>
/// Serial port (COM) console. No authentication of its own: the device asks for user and password in the console itself.
/// The output is delivered as undecoded bytes, as in SSH. “Connected” is raised when the port opens, which is all
/// that can be checked: a serial console does not confirm that there is a device on the other side until it writes.
/// </summary>
public sealed class SerialTerminalSession : IAsyncDisposable
{
    public ConnectTarget Target { get; }
    public SessionState State { get; private set; } = SessionState.Idle;
    public SessionError LastError { get; private set; }
    public string? LastMessage { get; private set; }
    /// <summary>Bytes received in the current attempt (to know whether the device has replied).</summary>
    public long BytesReceived => Interlocked.Read(ref _received);

    /// <summary>Raised from background threads.</summary>
    public event Action<SerialTerminalSession, SessionState, SessionError, string?>? StateChanged;
    /// <summary>Device output (and local echo if it is on). Raised from a background thread.</summary>
    public event Action<SerialTerminalSession, byte[]>? Output;

    /// <summary>Length of the Break: 300 ms is enough for ROMMON (Cisco) and password recovery on most devices.</summary>
    public static readonly TimeSpan BreakDuration = TimeSpan.FromMilliseconds(300);

    private readonly ISerialLinkFactory _factory;
    private ISerialLink? _link;
    private CancellationTokenSource? _cts;
    private Task? _reader;
    private Stream? _log;
    private long _received;
    private readonly object _gate = new();
    private Channel<byte[]>? _outbox;

    public SerialTerminalSession(ConnectTarget target, ISerialLinkFactory? factory = null)
    {
        if (target.Protocol != Protocol.Serial) throw new ArgumentException(L.T("The destination is not a serial console."), nameof(target));
        Target = target;
        _factory = factory ?? new SystemSerialLinkFactory();
    }

    public string PortName => (Target.Path ?? "").Trim();

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        await CloseAsync(SessionError.None, null, emit: false).ConfigureAwait(false);
        if (PortName.Length == 0) { Set(SessionState.Failed, SessionError.InvalidInput, L.T("No serial port was given.")); return false; }
        if (Target.Serial.Validate() is { } invalid) { Set(SessionState.Failed, SessionError.InvalidInput, invalid); return false; }
        Set(SessionState.Connecting, SessionError.None, null);
        ISerialLink link;
        try
        {
            // Opening a port can take time (USB drivers): off the UI thread.
            link = await Task.Run(() => _factory.Open(PortName, Target.Serial), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var (e, m) = Classify(ex, PortName);
            Set(SessionState.Failed, e, m);
            return false;
        }
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // What is typed leaves in order through a single queue (keys cannot overtake each other).
        var outbox = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        lock (_gate) { _link = link; _cts = cts; _outbox = outbox; Interlocked.Exchange(ref _received, 0); }
        Set(SessionState.Connected, SessionError.None, null);
        _reader = Task.Run(() => ReadLoopAsync(link, cts.Token));
        _ = Task.Run(() => WriteLoopAsync(link, outbox.Reader, cts.Token));
        return true;
    }

    /// <summary>Translates opening exceptions into errors with specific text.</summary>
    public static (SessionError Error, string Message) Classify(Exception ex, string port) => ex switch
    {
        UnauthorizedAccessException => (SessionError.SerialPortBusy,
            L.F($"{port} is in use by another application (PuTTY, another tab…) or Windows does not allow it to be opened. Close it and try again.")),
        FileNotFoundException or DirectoryNotFoundException => (SessionError.SerialPortMissing,
            L.F($"Port {port} does not exist. Check that the USB adapter is plugged in and the port number in Device Manager.")),
        ArgumentException => (SessionError.InvalidInput, L.F($"“{port}” is not a valid serial port name (for example, COM3).")),
        IOException io when io.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase)
                         || io.Message.Contains("not exist", StringComparison.OrdinalIgnoreCase) => (SessionError.SerialPortMissing,
            L.F($"Port {port} does not exist. Check that the USB adapter is plugged in and the port number in Device Manager.")),
        IOException io => (SessionError.Other, L.F($"Could not open {port}: {io.Message}")),
        OperationCanceledException => (SessionError.Cancelled, L.T("Attempt canceled.")),
        _ => (SessionError.Other, L.F($"Could not open {port}: {ex.Message}")),
    };

    private async Task ReadLoopAsync(ISerialLink link, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var n = await link.Stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    // Some drivers return 0 without an error when the adapter is removed.
                    if (!link.IsOpen) break;
                    await Task.Delay(20, ct).ConfigureAwait(false);
                    continue;
                }
                Interlocked.Add(ref _received, n);
                var chunk = buf.AsSpan(0, n).ToArray();
                WriteLog(chunk);
                Output?.Invoke(this, chunk);
            }
        }
        catch (OperationCanceledException) { return; }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { return; }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Cable or USB adapter removed: the driver gives an I/O error.
        }
        if (ct.IsCancellationRequested) return;
        await CloseAsync(SessionError.ConnectionLost,
            L.F($"Communication with {PortName} was lost. Check the cable or USB adapter and press “Reconnect”."), emit: true, fromReader: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends what the user types. Translates Enter and Backspace according to the profile settings and, with local echo,
    /// also shows it in the terminal.
    /// </summary>
    public void Send(byte[] data)
    {
        Channel<byte[]>? outbox;
        lock (_gate) outbox = _outbox;
        if (outbox is null || State != SessionState.Connected || data.Length == 0) return;
        var bytes = TranslateInput(data, Target.Serial);
        if (Target.Serial.LocalEcho) Output?.Invoke(this, EchoOf(bytes));
        outbox.Writer.TryWrite(bytes);
    }

    private static async Task WriteLoopAsync(ISerialLink link, ChannelReader<byte[]> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var bytes in reader.ReadAllAsync(ct).ConfigureAwait(false))
            // A multi-line paste is sent line by line with a pause: at 9600 baud many network devices
            // lose characters if the configuration reaches them all at once.
            foreach (var part in SplitLines(bytes))
            {
                await link.Stream.WriteAsync(part, ct).ConfigureAwait(false);
                await link.Stream.FlushAsync(ct).ConfigureAwait(false);
                if (part.Length > 1 && part[^1] is (byte)'\r' or (byte)'\n') await Task.Delay(LinePacing, ct).ConfigureAwait(false);
            }
        }
        catch (Exception) { /* canceled on closing, or the reader detects the disconnection and reports it */ }
    }

    /// <summary>Pause between lines when pasting several.</summary>
    public static readonly TimeSpan LinePacing = TimeSpan.FromMilliseconds(40);

    /// <summary>Chunks that end in a line break (the last one may not). A single key goes whole.</summary>
    internal static IEnumerable<byte[]> SplitLines(byte[] data)
    {
        var start = 0;
        for (var i = 0; i < data.Length; i++)
        {
            if (data[i] != (byte)'\r' && data[i] != (byte)'\n') continue;
            if (data[i] == (byte)'\r' && i + 1 < data.Length && data[i + 1] == (byte)'\n') i++;
            yield return data[start..(i + 1)];
            start = i + 1;
        }
        if (start < data.Length) yield return data[start..];
    }

    /// <summary>Enter (terminal CR) according to the profile; Backspace DEL → ^H if the device needs it.</summary>
    public static byte[] TranslateInput(byte[] data, SerialSettings s)
    {
        if (s.NewLine == SerialNewLine.Cr && !s.BackspaceSendsCtrlH) return data;
        var o = new List<byte>(data.Length + 4);
        foreach (var b in data)
        {
            if (b == (byte)'\r')
            {
                switch (s.NewLine)
                {
                    case SerialNewLine.CrLf: o.Add((byte)'\r'); o.Add((byte)'\n'); break;
                    case SerialNewLine.Lf: o.Add((byte)'\n'); break;
                    default: o.Add(b); break;
                }
            }
            else if (b == 0x7F && s.BackspaceSendsCtrlH) o.Add(0x08);
            else o.Add(b);
        }
        return o.ToArray();
    }

    /// <summary>Readable local echo: a full line break, and backspace deletes the previous character.</summary>
    internal static byte[] EchoOf(byte[] sent)
    {
        var o = new List<byte>(sent.Length + 4);
        foreach (var b in sent)
        {
            if (b is (byte)'\r' or (byte)'\n') { if (o.Count == 0 || o[^1] != (byte)'\n') { o.Add((byte)'\r'); o.Add((byte)'\n'); } }
            else if (b is 0x7F or 0x08) { o.Add(0x08); o.Add((byte)' '); o.Add(0x08); }
            else o.Add(b);
        }
        return o.ToArray();
    }

    /// <summary>Break signal (ROMMON, password recovery, boot menu).</summary>
    public async Task<bool> SendBreakAsync()
    {
        ISerialLink? link;
        lock (_gate) link = _link;
        if (link is null || State != SessionState.Connected) return false;
        try { await link.SendBreakAsync(BreakDuration, CancellationToken.None).ConfigureAwait(false); return true; }
        catch (Exception) { return false; }
    }

    // ───────────── session log ─────────────

    public bool IsLogging { get { lock (_gate) return _log != null; } }
    public string? LogPath { get; private set; }

    /// <summary>
    /// Saves to a file everything the device shows (not what is typed, unless the device echoes it).
    /// The user turns it on; the file stays where they choose.
    /// </summary>
    public void StartLog(string path)
    {
        StopLog();
        var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        lock (_gate) { _log = fs; LogPath = path; }
    }

    public void StopLog()
    {
        Stream? old;
        lock (_gate) { old = _log; _log = null; }
        try { old?.Dispose(); } catch (IOException) { }
    }

    private void WriteLog(byte[] chunk)
    {
        lock (_gate)
        {
            if (_log is null) return;
            try { _log.Write(chunk); _log.Flush(); }
            catch (IOException) { try { _log.Dispose(); } catch { } _log = null; }
        }
    }

    // ───────────── closing ─────────────

    public Task DisconnectAsync() => CloseAsync(SessionError.ClosedByUser, L.F($"{PortName} closed."), emit: true);

    private async Task CloseAsync(SessionError reason, string? message, bool emit, bool fromReader = false)
    {
        ISerialLink? link; CancellationTokenSource? cts; Task? reader;
        lock (_gate) { link = _link; cts = _cts; reader = _reader; _outbox?.Writer.TryComplete(); _outbox = null; _link = null; _cts = null; _reader = null; }
        if (link is null) return;
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
        // Closing the port unblocks the pending read.
        await Task.Run(link.Dispose).ConfigureAwait(false);
        if (!fromReader && reader != null) { try { await reader.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { } }
        cts?.Dispose();
        if (emit) Set(SessionState.Disconnected, reason, message);
    }

    private void Set(SessionState s, SessionError e, string? m)
    {
        State = s; LastError = e; LastMessage = m;
        StateChanged?.Invoke(this, s, e, m);
    }

    public async ValueTask DisposeAsync()
    {
        StopLog();
        await CloseAsync(SessionError.ClosedByUser, null, emit: false).ConfigureAwait(false);
    }
}
