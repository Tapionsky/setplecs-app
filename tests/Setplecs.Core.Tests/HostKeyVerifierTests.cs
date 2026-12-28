using Setplecs.Core.Model;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

/// <summary>Fingerprint verification without network: different algorithms for an already trusted destination.</summary>
public class HostKeyVerifierTests
{
    private const string Host = "srv.ejemplo";
    private const int Port = 22;

    private static HostKeyCheck Verify(TestEnv env, string algorithm, string fingerprint) =>
        new HostKeyVerifier(env.Trust, env.Ui, _ => "Tests")
            .Verify(env.Space.Id, Protocol.Ssh, Host, Port, Host, algorithm, fingerprint, 256, TestContext.Current.CancellationToken);

    [Fact]
    public void OtherAlgorithm_WithKnownTarget_BlocksWithoutAsking()
    {
        using var env = new TestEnv();
        var first = Verify(env, "ssh-ed25519", "SHA256:aaaa");
        Assert.Equal(HostKeyOutcome.NewTrusted, first.Outcome);
        Assert.Single(env.Ui.HostKeyPrompts);

        var other = Verify(env, "ecdsa-sha2-nistp256", "SHA256:bbbb");
        Assert.Equal(HostKeyOutcome.Changed, other.Outcome);
        Assert.False(other.Accept);
        Assert.Single(env.Ui.HostKeyPrompts); // not presented as “first time”
        Assert.Contains(other.Registered, e => e.Fingerprint == "SHA256:aaaa");
    }

    [Fact]
    public void SameKey_DifferentSignatureAlgorithm_IsKnown()
    {
        using var env = new TestEnv();
        Assert.Equal(HostKeyOutcome.NewTrusted, Verify(env, "rsa-sha2-512", "SHA256:rsa").Outcome);
        var again = Verify(env, "rsa-sha2-256", "SHA256:rsa");
        Assert.Equal(HostKeyOutcome.Known, again.Outcome);
        Assert.Single(env.Ui.HostKeyPrompts);
    }

    [Fact]
    public void OtherAlgorithm_AfterVerifiedReplacement_IsKnown()
    {
        using var env = new TestEnv();
        Verify(env, "ssh-ed25519", "SHA256:aaaa");
        Assert.Equal(HostKeyOutcome.Changed, Verify(env, "ecdsa-sha2-nistp256", "SHA256:bbbb").Outcome);
        env.Trust.Replace(env.Space.Id, Protocol.Ssh, Host, Port, "ecdsa-sha2-nistp256", "SHA256:bbbb");
        Assert.Equal(HostKeyOutcome.Known, Verify(env, "ecdsa-sha2-nistp256", "SHA256:bbbb").Outcome);
    }
}
