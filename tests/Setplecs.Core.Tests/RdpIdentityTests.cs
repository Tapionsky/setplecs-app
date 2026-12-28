using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Setplecs.Core.Model;
using Setplecs.Core.Rdp;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

/// <summary>Minimal RDP server: answers the X.224 negotiation and, where applicable, the TLS handshake. Loopback only.</summary>
public sealed class FakeRdpServer : IAsyncDisposable
{
    public enum Mode { Tls, LegacyOnly, SslNotAllowed, NotRdp }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public int Port { get; }
    public Mode Behaviour { get; set; } = Mode.Tls;
    public X509Certificate2 Certificate { get; set; } = NewCertificate("CN=test-pc");

    public FakeRdpServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(Loop);
    }

    /// <summary>Self-signed certificate like the one Windows generates for Remote Desktop.</summary>
    public static X509Certificate2 NewCertificate(string subject)
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var c = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddMonths(6));
        // SChannel does not use ephemeral keys: re-imported from PFX.
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pfx), null);
    }

    private async Task Loop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { return; }
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                var s = client.GetStream();
                var req = new byte[19];
                await s.ReadExactlyAsync(req, _cts.Token);
                switch (Behaviour)
                {
                    case Mode.NotRdp:
                        await s.WriteAsync("SSH-2.0-OpenSSH_9.9\r\n"u8.ToArray(), _cts.Token);
                        return;
                    case Mode.LegacyOnly:
                        await s.WriteAsync(new byte[] { 0x03, 0x00, 0x00, 0x0B, 0x06, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00 }, _cts.Token);
                        return;
                    case Mode.SslNotAllowed:
                        await s.WriteAsync(new byte[] { 0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00, 0x03, 0x00, 0x08, 0x00, 0x02, 0x00, 0x00, 0x00 }, _cts.Token);
                        return;
                }
                // RDP_NEG_RSP: CredSSP (PROTOCOL_HYBRID) chosen; then TLS.
                await s.WriteAsync(new byte[] { 0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00, 0x02, 0x00, 0x08, 0x00, 0x02, 0x00, 0x00, 0x00 }, _cts.Token);
                using var ssl = new SslStream(s);
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = Certificate }, _cts.Token);
                // The client closes after reading the certificate.
                try { _ = await ssl.ReadAsync(new byte[1], _cts.Token); } catch { }
            }
            catch { /* the client may cut off at any time */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}

public sealed class RdpIdentityTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static ConnectTarget RdpTarget(TestEnv env, int port) => new()
    {
        SpaceId = env.Space.Id, DisplayName = "pc", Protocol = Protocol.Rdp, Host = "127.0.0.1", Port = port, UserName = "user",
    };

    [Fact]
    public async Task Probe_ReadsCertificate_WithoutCredentials()
    {
        await using var server = new FakeRdpServer();
        var r = await RdpCertificateProbe.ProbeAsync("127.0.0.1", server.Port, Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(RdpProbeOutcome.Ok, r.Outcome);
        Assert.Equal(2u, r.SelectedProtocol);
        var c = Assert.IsType<RdpCertificateInfo>(r.Certificate);
        Assert.Equal(RdpCertificateProbe.SpkiFingerprint(server.Certificate), c.KeyFingerprint);
        Assert.Equal(server.Certificate.Thumbprint, c.ThumbprintSha1);
        Assert.Equal("RSA", c.KeyAlgorithm);
        Assert.Equal(2048, c.KeyLength);
        Assert.False(c.TrustedByWindows); // self-signed and with a name other than 127.0.0.1
        Assert.Contains("unrecogni", c.TrustProblem);
    }

    [Theory]
    [InlineData(FakeRdpServer.Mode.LegacyOnly, RdpProbeOutcome.NoTls)]
    [InlineData(FakeRdpServer.Mode.SslNotAllowed, RdpProbeOutcome.NoTls)]
    [InlineData(FakeRdpServer.Mode.NotRdp, RdpProbeOutcome.ProtocolError)]
    public async Task Probe_WithoutTls_DoesNotProduceACertificate(FakeRdpServer.Mode mode, RdpProbeOutcome expected)
    {
        await using var server = new FakeRdpServer { Behaviour = mode };
        var r = await RdpCertificateProbe.ProbeAsync("127.0.0.1", server.Port, Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(expected, r.Outcome);
        Assert.Null(r.Certificate);
    }

    [Fact]
    public async Task Probe_ClosedPort_IsRefused()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var r = await RdpCertificateProbe.ProbeAsync("127.0.0.1", port, Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(RdpProbeOutcome.Refused, r.Outcome);
    }

    [Fact]
    public async Task Identity_FirstContactAsks_ThenKnown_ThenChangedKeyBlocks()
    {
        using var env = new TestEnv();
        await using var server = new FakeRdpServer();
        var identity = new RdpServerIdentity(new HostKeyVerifier(env.Trust, env.Ui, _ => "Tests"));
        var t = RdpTarget(env, server.Port);
        var ct = TestContext.Current.CancellationToken;

        var first = await identity.CheckAsync(t, ct);
        Assert.True(first.Accept);
        var prompt = Assert.Single(env.Ui.HostKeyPrompts);
        Assert.Equal(Protocol.Rdp, prompt.Protocol);
        Assert.Equal(RdpCertificateProbe.TrustAlgorithm, prompt.Algorithm);
        Assert.Contains(server.Certificate.Thumbprint, prompt.Details);

        var second = await identity.CheckAsync(t, ct);
        Assert.True(second.Accept);
        Assert.Single(env.Ui.HostKeyPrompts); // it does not ask again

        server.Certificate = FakeRdpServer.NewCertificate("CN=test-pc"); // same apparent identity, another key
        var changed = await identity.CheckAsync(t, ct);
        Assert.False(changed.Accept);
        Assert.Equal(SessionError.HostKeyChanged, changed.Error);
        Assert.Single(env.Ui.HostKeyPrompts); // a change is not asked about: it is blocked
        Assert.Contains(changed.Registered!, e => e.Fingerprint == first.Certificate!.KeyFingerprint);
    }

    [Fact]
    public async Task Identity_Rejected_StoresNothing_AndSpacesAreIsolated()
    {
        using var env = new TestEnv();
        await using var server = new FakeRdpServer();
        var identity = new RdpServerIdentity(new HostKeyVerifier(env.Trust, env.Ui, _ => "Tests"));
        var ct = TestContext.Current.CancellationToken;

        env.Ui.HostKeyAnswer = HostKeyDecision.Reject;
        var rejected = await identity.CheckAsync(RdpTarget(env, server.Port), ct);
        Assert.False(rejected.Accept);
        Assert.Equal(SessionError.HostKeyRejected, rejected.Error);
        Assert.Empty(env.Trust.Find(env.Space.Id, Protocol.Rdp, "127.0.0.1", server.Port));

        env.Ui.HostKeyAnswer = HostKeyDecision.TrustAndSave;
        Assert.True((await identity.CheckAsync(RdpTarget(env, server.Port), ct)).Accept);
        // Another space with the same destination: independent decision.
        var other = new Space { Name = "Customer B" };
        env.Inventory.SaveSpace(other);
        var before = env.Ui.HostKeyPrompts.Count;
        Assert.True((await identity.CheckAsync(RdpTarget(env, server.Port) with { SpaceId = other.Id }, ct)).Accept);
        Assert.Equal(before + 1, env.Ui.HostKeyPrompts.Count);
    }

    [Fact]
    public void Identity_NoTls_IsNotAccepted()
    {
        using var env = new TestEnv();
        var identity = new RdpServerIdentity(new HostKeyVerifier(env.Trust, env.Ui, _ => "Tests"));
        var r = identity.Decide(RdpTarget(env, 3389), new RdpProbeResult(RdpProbeOutcome.NoTls, "no TLS"));
        Assert.False(r.Accept);
        Assert.Equal(SessionError.CertificateRejected, r.Error);
        Assert.Empty(env.Ui.HostKeyPrompts);
    }
}
