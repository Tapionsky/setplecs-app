using System.Text;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

/// <summary>
/// Integration tests against the Docker lab (real protocol, not simulated).
/// Skipped if the lab is not running.
/// </summary>
[Trait("Category", "Lab")]
public sealed class SshLabTests
{
    private static async Task<SshTerminalSession> OpenPassword(TestEnv env, uint cols = 100, uint rows = 30)
    {
        env.Ui.Secrets.Enqueue(Lab.Password);
        var s = new SshTerminalSession(env.Connector, env.Target());
        var ok = await s.ConnectAsync(cols, rows, TestContext.Current.CancellationToken);
        Assert.True(ok, $"{s.LastError}: {s.LastMessage}");
        return s;
    }

    [Fact]
    public async Task Password_FirstTrustExplicit_ThenKnown_AndPtyWorks()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        await using var s = await OpenPassword(env);
        Assert.Equal(SessionState.Connected, s.State);
        var prompt = Assert.Single(env.Ui.HostKeyPrompts);
        Assert.StartsWith("SHA256:", prompt.Fingerprint);
        Assert.Equal(Lab.FullPort, prompt.Port);
        // The password was asked for after verifying the identity.
        Assert.Single(env.Ui.SecretRequests);

        var o = new OutputCollector(s);
        s.Send("echo TERM=$TERM; stty size\n"u8);
        var text = await o.WaitFor("30 100");
        Assert.Contains("TERM=xterm-256color", text);

        // Resizing: the PTY follows the size.
        o.Clear();
        s.Resize(132, 40);
        await Task.Delay(200);
        s.Send("stty size\n"u8);
        await o.WaitFor("40 132");

        // UTF-8 in both directions.
        o.Clear();
        s.Send(Encoding.UTF8.GetBytes("printf 'X%sX\\n' 'ñandú € 漢字'\n"));
        await o.WaitFor("Xñandú € 漢字X");

        // Second connection to the same destination: known identity, no new question.
        await using var s2 = await OpenPassword(env);
        Assert.Single(env.Ui.HostKeyPrompts);
        Assert.Equal(HostKeyOutcome.Known, s2.LastHostKey?.Outcome);
    }

    [Fact]
    public async Task FullScreenApps_UseAlternateScreen_AndExitCleanly()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        await using var s = await OpenPassword(env);
        var o = new OutputCollector(s);

        s.Send("vi /tmp/setplecs-test.txt\n"u8);
        await o.WaitFor("\u001b[?1049h"); // alternate screen
        s.Send("ihello setplecs\u001b:wq\r"u8);
        o.Clear();
        s.Send("cat /tmp/setplecs-test.txt\n"u8);
        await o.WaitFor("hello setplecs");

        o.Clear();
        s.Send("htop\n"u8);
        await o.WaitFor("\u001b[?1049h");
        s.Resize(90, 25);
        await Task.Delay(300);
        s.Send("q"u8);
        await o.WaitFor("\u001b[?1049l");

        // Ctrl+C interrupts (byte 0x03), it does not copy.
        o.Clear();
        s.Send("sleep 30; echo NOT-INTERRUPTED\n"u8);
        await Task.Delay(300);
        s.Send([0x03]);
        s.Send("echo TRAS-CTRL-C\n"u8);
        var text = await o.WaitFor("TRAS-CTRL-C\r\n");
        Assert.DoesNotContain("\nNOT-INTERRUPTED", text); // only the echo of the command appears, not its output
    }

    [Fact]
    public async Task PrivateKey_WithPassphrase_AskedAndRetriedOnWrongPassphrase()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue("frase-incorrecta");
        env.Ui.Secrets.Enqueue(Lab.KeyPassphrase);
        await using var s = new SshTerminalSession(env.Connector, env.Target(mode: AuthMode.PrivateKey, keyPath: Lab.KeyPath()));
        Assert.True(await s.ConnectAsync(80, 24, TestContext.Current.CancellationToken), $"{s.LastError}: {s.LastMessage}");
        Assert.Equal(2, env.Ui.SecretRequests.Count);
        Assert.Contains(env.Ui.SecretRequests, r => r.PreviousAttemptFailed);
        Assert.All(env.Ui.SecretRequests, r => Assert.Equal(SecretKind.KeyPassphrase, r.Kind));
    }

    [Fact]
    public async Task RsaKey_WithStoredPassphrase_ConnectsWithoutPrompt()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        var cred = new Credential { Alias = "lab rsa", Kind = CredentialKind.PrivateKey, KeyPath = Lab.KeyPath("lab_rsa") };
        env.Inventory.SaveCredential(cred);
        env.Secrets.Write(cred.SecretRef, Lab.User, Lab.KeyPassphrase);
        await using var s = new SshTerminalSession(env.Connector,
            env.Target(mode: AuthMode.PrivateKey, keyPath: cred.KeyPath, credentialId: cred.Id));
        Assert.True(await s.ConnectAsync(80, 24, TestContext.Current.CancellationToken), $"{s.LastError}: {s.LastMessage}");
        Assert.Empty(env.Ui.SecretRequests);
    }

    [Fact]
    public async Task KeyboardInteractive_PasswordAndTotpChallenge()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Challenge = p => p.Questions.Select(q =>
            q.Text.Contains("Verification", StringComparison.OrdinalIgnoreCase) ? Lab.Totp() : Lab.MfaPassword).ToList();
        await using var s = new SshTerminalSession(env.Connector, env.Target(user: Lab.MfaUser, mode: AuthMode.Interactive));
        Assert.True(await s.ConnectAsync(80, 24, TestContext.Current.CancellationToken), $"{s.LastError}: {s.LastMessage}");
        Assert.Contains(env.Ui.ChallengePrompts, p => p.Questions.Any(q => q.Text.Contains("Verification", StringComparison.OrdinalIgnoreCase)));
        var o = new OutputCollector(s);
        s.Send("whoami\n"u8);
        await o.WaitFor("mfa");
    }

    [Fact]
    public async Task WrongPassword_IsClassifiedAsAuthRejected()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue("bad-password");
        env.Ui.Challenge = _ => ["bad-password"];
        await using var s = new SshTerminalSession(env.Connector, env.Target());
        Assert.False(await s.ConnectAsync(80, 24, TestContext.Current.CancellationToken));
        Assert.Equal(SessionState.Failed, s.State);
        Assert.Equal(SessionError.AuthRejected, s.LastError);
    }

    [Fact]
    public async Task CancelledChallenge_IsClassifiedAsAuthCancelled()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Challenge = _ => null;
        await using var s = new SshTerminalSession(env.Connector, env.Target(user: Lab.MfaUser, mode: AuthMode.Interactive));
        Assert.False(await s.ConnectAsync(80, 24, TestContext.Current.CancellationToken));
        Assert.Equal(SessionError.AuthCancelled, s.LastError);
    }

    [Fact]
    public async Task RejectedHostKey_StopsBeforeAuthentication()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.HostKeyAnswer = HostKeyDecision.Reject;
        await using var s = new SshTerminalSession(env.Connector, env.Target());
        Assert.False(await s.ConnectAsync(80, 24, TestContext.Current.CancellationToken));
        Assert.Equal(SessionError.HostKeyRejected, s.LastError);
        Assert.Empty(env.Ui.SecretRequests); // the password was not asked for
        Assert.Empty(env.Trust.GetAll());
    }

    [Fact]
    public async Task ChangedHostKey_StopsAndShowsBothFingerprints_ThenVerifiedReplacementWorks()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        // Record a different fingerprint to simulate a change of the server key.
        await using (var s0 = await OpenPassword(env)) { }
        var real = Assert.Single(env.Trust.GetAll());
        env.Trust.Replace(env.Space.Id, Protocol.Ssh, real.Host, real.Port, real.Algorithm, "SHA256:earlier-test-fingerprint");

        await using var s = new SshTerminalSession(env.Connector, env.Target());
        Assert.False(await s.ConnectAsync(80, 24, TestContext.Current.CancellationToken));
        Assert.Equal(SessionError.HostKeyChanged, s.LastError);
        var hk = Assert.IsType<HostKeyCheck>(s.LastHostKey);
        Assert.Equal(real.Fingerprint, hk.PresentedFingerprint);
        Assert.Equal("SHA256:earlier-test-fingerprint", Assert.Single(hk.Registered).Fingerprint);
        Assert.Single(env.Ui.HostKeyPrompts); // a change does not ask: it stops

        // Explicit verified replacement.
        env.Trust.Replace(env.Space.Id, Protocol.Ssh, hk.Host, hk.Port, hk.Algorithm, hk.PresentedFingerprint);
        await using var s2 = await OpenPassword(env);
        Assert.Equal(HostKeyOutcome.Known, s2.LastHostKey?.Outcome);
        Assert.Equal(3, env.Trust.GetAll().Count); // history: two replaced + one current
    }

    [Fact]
    public async Task TrustIsIsolatedPerSpace()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        await using (var a = await OpenPassword(env)) { }
        var other = new Space { Name = "Customer B" };
        env.Inventory.SaveSpace(other);
        env.Ui.Secrets.Enqueue(Lab.Password);
        await using var b = new SshTerminalSession(env.Connector, env.Target(spaceId: other.Id));
        Assert.True(await b.ConnectAsync(80, 24, TestContext.Current.CancellationToken));
        Assert.Equal(2, env.Ui.HostKeyPrompts.Count); // space B asks for its own trust
        Assert.Equal(HostKeyOutcome.NewTrusted, b.LastHostKey?.Outcome);
    }

    [Fact]
    public async Task SimultaneousConnectionsToNewHost_GetOneCoherentDecision()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.HostKeyDelay = TimeSpan.FromMilliseconds(400);
        for (var i = 0; i < 3; i++) env.Ui.Secrets.Enqueue(Lab.Password);
        var sessions = Enumerable.Range(0, 3).Select(_ => new SshTerminalSession(env.Connector, env.Target())).ToList();
        var results = await Task.WhenAll(sessions.Select(s => s.ConnectAsync(80, 24, TestContext.Current.CancellationToken)));
        Assert.All(results, Assert.True);
        Assert.Single(env.Ui.HostKeyPrompts);
        Assert.Single(env.Trust.GetAll());
        foreach (var s in sessions) await s.DisposeAsync();
    }

    [Fact]
    public async Task NetworkFailures_AreClassified()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        await using var dns = new SshTerminalSession(env.Connector, env.Target(host: "no-existe.setplecs.invalid", port: 22));
        Assert.False(await dns.ConnectAsync(80, 24));
        Assert.Equal(SessionError.DnsFailed, dns.LastError);

        await using var refused = new SshTerminalSession(env.Connector, env.Target(port: 2299));
        Assert.False(await refused.ConnectAsync(80, 24));
        Assert.Equal(SessionError.Refused, refused.LastError);
    }

    [Fact]
    public async Task Cancel_DuringConnect_LateResultDoesNotOverrideNewAttempt()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.HostKeyDelay = TimeSpan.FromMilliseconds(800);
        env.Ui.Secrets.Enqueue(Lab.Password);
        env.Ui.Secrets.Enqueue(Lab.Password);
        await using var s = new SshTerminalSession(env.Connector, env.Target());
        using var cts = new CancellationTokenSource(200);
        var first = s.ConnectAsync(80, 24, cts.Token);
        await Task.Delay(300);
        var second = s.ConnectAsync(80, 24);
        Assert.True(await second, $"{s.LastError}: {s.LastMessage}");
        Assert.False(await first);
        Assert.Equal(SessionState.Connected, s.State);
    }

    [Fact]
    public async Task ClosedSession_RejectsInput_AndReportsDisconnected()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        await using var s = await OpenPassword(env);
        var states = new List<SessionState>();
        s.StateChanged += (_, st, _, _) => states.Add(st);
        s.Send("exit\n"u8);
        for (var i = 0; i < 50 && s.State == SessionState.Connected; i++) await Task.Delay(100);
        Assert.Equal(SessionState.Disconnected, s.State);
        Assert.False(s.Send("echo tarde\n"u8));
    }
}
