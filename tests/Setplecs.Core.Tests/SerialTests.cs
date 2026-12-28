using System.Text;
using System.Threading.Channels;
using Setplecs.Core.Model;
using Setplecs.Core.Serial;
using Setplecs.Core.Sessions;

namespace Setplecs.Core.Tests;

/// <summary>Simulated serial port: what “the device writes” is queued; what the session sends is recorded.</summary>
internal sealed class FakeSerialLink : ISerialLink
{
    public readonly Channel<byte[]> FromDevice = Channel.CreateUnbounded<byte[]>();
    public readonly MemoryStream ToDevice = new();
    public readonly List<(DateTime At, byte[] Data)> Writes = [];
    public int Breaks;
    public bool Open = true;
    public Stream Stream { get; }
    public bool IsOpen => Open;

    public FakeSerialLink() => Stream = new LinkStream(this);

    /// <summary>Simulates removing the USB adapter: the read fails with an I/O error.</summary>
    public void Unplug() { Open = false; FromDevice.Writer.TryComplete(new IOException("The device is not connected.")); }

    public Task SendBreakAsync(TimeSpan duration, CancellationToken ct) { Interlocked.Increment(ref Breaks); return Task.CompletedTask; }
    public void Dispose() { Open = false; FromDevice.Writer.TryComplete(); }

    public string Sent { get { lock (ToDevice) return Encoding.ASCII.GetString(ToDevice.ToArray()); } }

    private sealed class LinkStream(FakeSerialLink link) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try
            {
                var chunk = await link.FromDevice.Reader.ReadAsync(ct);
                chunk.CopyTo(buffer);
                return chunk.Length;
            }
            catch (ChannelClosedException ex) when (ex.InnerException is IOException io) { throw io; }
            catch (ChannelClosedException) { return 0; }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            lock (link.ToDevice) { link.ToDevice.Write(buffer.Span); link.Writes.Add((DateTime.UtcNow, buffer.ToArray())); }
            return ValueTask.CompletedTask;
        }

        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => WriteAsync(buffer.AsMemory(offset, count)).AsTask().Wait();
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

internal sealed class FakeSerialFactory(Func<string, SerialSettings, ISerialLink> open) : ISerialLinkFactory
{
    public string? OpenedPort;
    public SerialSettings? OpenedWith;
    public ISerialLink Open(string portName, SerialSettings settings) { OpenedPort = portName; OpenedWith = settings; return open(portName, settings); }
}

public sealed class SerialTests
{
    private static ConnectTarget Target(SerialSettings? s = null, string port = "COM3") => new()
    {
        SpaceId = Guid.NewGuid(), DisplayName = "sw-core", Protocol = Protocol.Serial, Host = "", Port = 0, Path = port, Serial = s ?? new SerialSettings(),
    };

    private static async Task Until(Func<bool> cond, int ms = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond()) { if (sw.ElapsedMilliseconds > ms) throw new TimeoutException(); await Task.Delay(10); }
    }

    [Fact]
    public void Short_Notation_And_Endpoint()
    {
        var s = new SerialSettings { BaudRate = 115200, Parity = SerialParity.Even, StopBits = SerialStopBits.Two, DataBits = 7 };
        Assert.Equal("115200 7E2", s.Short);
        Assert.Equal("9600 8N1", new SerialSettings().Short);
        var t = Target();
        Assert.Equal("COM3", t.Endpoint);
        Assert.Equal("COM3 · 9600 8N1", t.UserAtEndpoint);
    }

    [Theory]
    [InlineData(SerialNewLine.Cr, false, "ab\r\x7f", "ab\r\x7f")]
    [InlineData(SerialNewLine.CrLf, false, "ab\r", "ab\r\n")]
    [InlineData(SerialNewLine.Lf, false, "ab\r", "ab\n")]
    [InlineData(SerialNewLine.Cr, true, "a\x7f", "a\b")]
    public void TranslateInput(SerialNewLine nl, bool ctrlH, string input, string expected)
    {
        var o = SerialTerminalSession.TranslateInput(Encoding.ASCII.GetBytes(input), new SerialSettings { NewLine = nl, BackspaceSendsCtrlH = ctrlH });
        Assert.Equal(expected, Encoding.ASCII.GetString(o));
    }

    [Fact]
    public void SplitLines_KeepsCrLfTogether()
    {
        var parts = SerialTerminalSession.SplitLines(Encoding.ASCII.GetBytes("conf t\r\nhostname x\rend")).Select(Encoding.ASCII.GetString).ToList();
        Assert.Equal(["conf t\r\n", "hostname x\r", "end"], parts);
    }

    [Fact]
    public async Task Connect_ReceivesOutput_SendsInOrder_AndBreak()
    {
        var link = new FakeSerialLink();
        var factory = new FakeSerialFactory((_, _) => link);
        await using var s = new SerialTerminalSession(Target(new SerialSettings { BaudRate = 115200 }), factory);
        var output = new MemoryStream();
        s.Output += (_, b) => { lock (output) output.Write(b); };
        Assert.True(await s.ConnectAsync());
        Assert.Equal(SessionState.Connected, s.State);
        Assert.Equal("COM3", factory.OpenedPort);
        Assert.Equal(115200, factory.OpenedWith!.BaudRate);

        link.FromDevice.Writer.TryWrite(Encoding.ASCII.GetBytes("Switch>"));
        await Until(() => { lock (output) return output.Length == 7; });
        Assert.Equal(7, s.BytesReceived);

        foreach (var ch in "show version\r") s.Send([(byte)ch]);
        await Until(() => link.Sent == "show version\r");

        Assert.True(await s.SendBreakAsync());
        Assert.Equal(1, link.Breaks);
    }

    [Fact]
    public async Task MultiLinePaste_IsPacedLineByLine()
    {
        var link = new FakeSerialLink();
        await using var s = new SerialTerminalSession(Target(), new FakeSerialFactory((_, _) => link));
        await s.ConnectAsync();
        s.Send(Encoding.ASCII.GetBytes("conf t\rinterface g1/0/1\rdescription uplink\r"));
        await Until(() => link.Writes.Count >= 3);
        var gaps = link.Writes.Zip(link.Writes.Skip(1), (a, b) => b.At - a.At).ToList();
        Assert.All(gaps, g => Assert.True(g >= SerialTerminalSession.LinePacing - TimeSpan.FromMilliseconds(15), $"pausa {g.TotalMilliseconds} ms"));
    }

    [Fact]
    public async Task LocalEcho_ShowsTypedText()
    {
        var link = new FakeSerialLink();
        await using var s = new SerialTerminalSession(Target(new SerialSettings { LocalEcho = true }), new FakeSerialFactory((_, _) => link));
        var output = new StringBuilder();
        s.Output += (_, b) => { lock (output) output.Append(Encoding.ASCII.GetString(b)); };
        await s.ConnectAsync();
        s.Send("ab\r"u8.ToArray());
        await Until(() => { lock (output) return output.ToString() == "ab\r\n"; });
    }

    [Fact]
    public async Task Unplug_EmitsConnectionLost_AndReconnectWorks()
    {
        var links = new Queue<FakeSerialLink>([new FakeSerialLink(), new FakeSerialLink()]);
        var first = links.Peek();
        await using var s = new SerialTerminalSession(Target(), new FakeSerialFactory((_, _) => links.Dequeue()));
        var states = new List<(SessionState, SessionError)>();
        s.StateChanged += (_, st, e, _) => { lock (states) states.Add((st, e)); };
        await s.ConnectAsync();
        first.Unplug();
        await Until(() => s.State == SessionState.Disconnected);
        Assert.Equal(SessionError.ConnectionLost, s.LastError);
        Assert.Contains("COM3", s.LastMessage);

        Assert.True(await s.ConnectAsync());
        Assert.Equal(SessionState.Connected, s.State);
    }

    [Fact]
    public async Task Disconnect_ByUser_IsNotAnError()
    {
        var link = new FakeSerialLink();
        await using var s = new SerialTerminalSession(Target(), new FakeSerialFactory((_, _) => link));
        await s.ConnectAsync();
        await s.DisconnectAsync();
        Assert.Equal(SessionState.Disconnected, s.State);
        Assert.Equal(SessionError.ClosedByUser, s.LastError);
        Assert.False(link.Open);
        s.Send("x"u8.ToArray()); // no effect after closing
        Assert.Equal("", link.Sent);
    }

    [Theory]
    [InlineData(typeof(UnauthorizedAccessException), SessionError.SerialPortBusy)]
    [InlineData(typeof(FileNotFoundException), SessionError.SerialPortMissing)]
    [InlineData(typeof(ArgumentException), SessionError.InvalidInput)]
    public async Task OpenErrors_AreClassified(Type exType, SessionError expected)
    {
        var factory = new FakeSerialFactory((_, _) => throw (Exception)Activator.CreateInstance(exType)!);
        await using var s = new SerialTerminalSession(Target(port: "COM9"), factory);
        Assert.False(await s.ConnectAsync());
        Assert.Equal(SessionState.Failed, s.State);
        Assert.Equal(expected, s.LastError);
        Assert.Contains("COM9", s.LastMessage);
    }

    [Fact]
    public async Task InvalidSettings_FailWithoutOpening()
    {
        var factory = new FakeSerialFactory((_, _) => new FakeSerialLink());
        await using var s = new SerialTerminalSession(Target(new SerialSettings { DataBits = 9 }), factory);
        Assert.False(await s.ConnectAsync());
        Assert.Equal(SessionError.InvalidInput, s.LastError);
        Assert.Null(factory.OpenedPort);
    }

    [Fact]
    public async Task Log_WritesDeviceOutputToFile()
    {
        var link = new FakeSerialLink();
        var file = Path.Combine(Path.GetTempPath(), $"setplecs-serial-{Guid.NewGuid():N}.log");
        try
        {
            await using (var s = new SerialTerminalSession(Target(), new FakeSerialFactory((_, _) => link)))
            {
                await s.ConnectAsync();
                s.StartLog(file);
                Assert.True(s.IsLogging);
                link.FromDevice.Writer.TryWrite("Router#show clock\r\n"u8.ToArray());
                await Until(() => s.BytesReceived > 0);
                await Task.Delay(50);
                s.StopLog();
            }
            Assert.Equal("Router#show clock\r\n", File.ReadAllText(file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void SerialProfile_RoundTrip_WithoutHost()
    {
        using var env = new TestEnv();
        var asset = new Asset { SpaceId = env.Space.Id, Name = "switch nuevo", Host = "" };
        env.Inventory.SaveAsset(asset);
        var p = new ConnectionProfile
        {
            AssetId = asset.Id, Protocol = Protocol.Serial, Port = 1234, Path = "COM4",
            Serial = new SerialSettings { BaudRate = 115200, FlowControl = SerialFlowControl.RtsCts, NewLine = SerialNewLine.CrLf, BackspaceSendsCtrlH = true },
        };
        env.Inventory.SaveProfile(p);
        var back = env.Inventory.GetProfile(p.Id)!;
        Assert.Equal(Protocol.Serial, back.Protocol);
        Assert.Equal(0, back.Port); // a serial profile does not use a TCP port
        Assert.Equal("COM4", back.Path);
        Assert.Equal(115200, back.Serial.BaudRate);
        Assert.Equal(SerialFlowControl.RtsCts, back.Serial.FlowControl);
        Assert.Equal(SerialNewLine.CrLf, back.Serial.NewLine);
        Assert.True(back.Serial.BackspaceSendsCtrlH);
        Assert.Equal("", env.Inventory.GetAsset(asset.Id)!.Host);
        Assert.Equal("COM", ProtocolText.Short(back));
    }

    [Fact]
    public void SerialProfile_RequiresPortName()
    {
        using var env = new TestEnv();
        var asset = new Asset { SpaceId = env.Space.Id, Name = "sw", Host = "" };
        env.Inventory.SaveAsset(asset);
        Assert.Throws<ArgumentException>(() => env.Inventory.SaveProfile(new ConnectionProfile { AssetId = asset.Id, Protocol = Protocol.Serial }));
    }

    [Fact]
    public void Registry_DistinguishesSerialPorts()
    {
        var reg = new SessionRegistry();
        var a = Target(port: "COM3") with { SpaceId = Guid.Empty };
        reg.Register(new OpenSessionInfo { SessionId = Guid.NewGuid(), Target = a });
        Assert.Single(reg.FindEquivalent(a with { Path = "com3" }));
        Assert.Empty(reg.FindEquivalent(a with { Path = "COM4" }));
    }
}
