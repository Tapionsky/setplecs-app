using Setplecs.Core.Model;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

[Trait("Category", "Lab")]
public sealed class SessionSecretTests
{
    [Fact]
    public void Dispose_ClearsTheValue()
    {
        var s = new SessionSecret(SecretKind.Password, "secreto");
        Assert.Equal("secreto", s.Reveal());
        s.Dispose();
        Assert.True(s.IsDisposed);
        Assert.Null(s.Reveal());
    }

    [Fact]
    public async Task Sftp_ReusesTypedPassword_WithoutAskingAgain_AndForgetsItOnClose()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(Lab.Password); // only one: if SFTP asked again, it would get null and fail
        var term = new SshTerminalSession(env.Connector, env.Target());
        Assert.True(await term.ConnectAsync(80, 24, TestContext.Current.CancellationToken), $"{term.LastError}: {term.LastMessage}");
        var secret = term.ReusableSecret;
        Assert.NotNull(secret);
        Assert.Equal(SecretKind.Password, secret.Kind);

        await using (var sftp = new SftpSession(env.Connector, env.Target()))
        {
            Assert.True(await sftp.ConnectAsync(TestContext.Current.CancellationToken, reuse: secret), $"{sftp.LastError}: {sftp.LastMessage}");
            Assert.Equal(SessionState.Connected, sftp.State);
        }
        Assert.Single(env.Ui.SecretRequests);   // the password was asked for only once
        Assert.Single(env.Ui.HostKeyPrompts);   // and so was the fingerprint

        await term.DisposeAsync();
        Assert.True(secret.IsDisposed);         // closing the tab wipes it from memory
        Assert.Null(term.ReusableSecret);
    }

    [Fact]
    public async Task SlowPassword_Within30Seconds_StillConnects()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(Lab.Password);
        env.Ui.SecretDelay = TimeSpan.FromSeconds(20); // more than the normal timeout (15 s), less than the prompt timeout (30 s)
        await using var term = new SshTerminalSession(env.Connector, env.Target());
        Assert.True(await term.ConnectAsync(80, 24, TestContext.Current.CancellationToken), $"{term.LastError}: {term.LastMessage}");
        Assert.Equal(TimeSpan.FromSeconds(30), SshConnector.PromptTimeout);
    }

    [Fact]
    public async Task Sftp_ReusesKeyPassphrase()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(Lab.KeyPassphrase);
        var target = env.Target(mode: AuthMode.PrivateKey, keyPath: Lab.KeyPath());
        await using var term = new SshTerminalSession(env.Connector, target);
        Assert.True(await term.ConnectAsync(80, 24, TestContext.Current.CancellationToken), $"{term.LastError}: {term.LastMessage}");
        Assert.Equal(SecretKind.KeyPassphrase, term.ReusableSecret?.Kind);

        await using var sftp = new SftpSession(env.Connector, target);
        Assert.True(await sftp.ConnectAsync(TestContext.Current.CancellationToken, reuse: term.ReusableSecret), $"{sftp.LastError}: {sftp.LastMessage}");
        Assert.Single(env.Ui.SecretRequests);
    }

    [Fact]
    public async Task StoredCredential_IsNotRetained_AndWrongPasswordIsNotKept()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        var cred = new Credential { Alias = "lab", Kind = CredentialKind.Password, UserName = Lab.User };
        env.Inventory.SaveCredential(cred);
        env.Secrets.Write(cred.SecretRef, Lab.User, Lab.Password);
        await using (var stored = new SshTerminalSession(env.Connector, env.Target(mode: AuthMode.Password, credentialId: cred.Id)))
        {
            Assert.True(await stored.ConnectAsync(80, 24, TestContext.Current.CancellationToken));
            Assert.Null(stored.ReusableSecret); // already in the store: not duplicated in memory
        }

        env.Ui.Secrets.Enqueue("wrong-password");
        await using var wrong = new SshTerminalSession(env.Connector, env.Target());
        Assert.False(await wrong.ConnectAsync(80, 24, TestContext.Current.CancellationToken));
        Assert.Null(wrong.ReusableSecret);
    }
}
