using System.Text;
using Setplecs.Core.Security;

namespace Setplecs.Core.Tests;

public sealed class TotpTests
{
    private static readonly byte[] Rfc = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(20000000000L, "65353130")]
    public void Rfc6238Vectors(long unix, string expected) =>
        Assert.Equal(expected, Totp.Code(Rfc, Totp.StepAt(DateTime.UnixEpoch.AddSeconds(unix)), 8));

    [Fact]
    public void Verify_AcceptsOneStepOfDrift_AndRejectsReplay()
    {
        var now = DateTime.UnixEpoch.AddSeconds(1_700_000_000);
        var step = Totp.StepAt(now);
        Assert.Equal(step - 1, Totp.Verify(Rfc, Totp.Code(Rfc, step - 1), now, long.MinValue));
        Assert.Equal(step + 1, Totp.Verify(Rfc, Totp.Code(Rfc, step + 1), now, long.MinValue));
        Assert.Null(Totp.Verify(Rfc, Totp.Code(Rfc, step - 2), now, long.MinValue));
        Assert.Null(Totp.Verify(Rfc, Totp.Code(Rfc, step), now, lastUsedStep: step)); // already used
        Assert.Equal(step, Totp.Verify(Rfc, Totp.Code(Rfc, step)[..3] + " " + Totp.Code(Rfc, step)[3..], now, long.MinValue));
        Assert.Null(Totp.Verify(Rfc, "12345", now, long.MinValue));
        Assert.Null(Totp.Verify(Rfc, null, now, long.MinValue));
    }

    [Fact]
    public void Base32_RoundTrip_AndLenientInput()
    {
        var data = Enumerable.Range(0, 20).Select(i => (byte)(i * 13)).ToArray();
        var text = Base32.Encode(data);
        Assert.Equal(32, text.Length);
        Assert.Equal(data, Base32.Decode(text));
        Assert.Equal(data, Base32.Decode(string.Join("-", text.Chunk(4).Select(c => new string(c))).ToLowerInvariant()));
        Assert.Null(Base32.Decode("ABC1"));
        Assert.Contains("secret=" + Base32.Encode(Rfc), Totp.OtpAuthUri(Rfc, "user"));
    }
}

public sealed class VaultTests
{
    private const string Password = "a long password 2026";
    private static readonly DateTime T0 = DateTime.UnixEpoch.AddSeconds(1_800_000_000);

    private static string CodeAt(byte[] secret, DateTime t) => Totp.Code(secret, Totp.StepAt(t));

    private static (Vault Vault, InMemorySecretStore Store, Vault.Enrollment E) Enrolled()
    {
        var store = new InMemorySecretStore();
        var v = new Vault(store);
        var e = v.BeginEnrollment(Password);
        Assert.True(v.CompleteEnrollment(e, CodeAt(e.TotpSecret, T0), T0));
        return (v, store, e);
    }

    [Fact]
    public void Enrollment_RequiresValidCode_AndStrongPassword()
    {
        var store = new InMemorySecretStore();
        var v = new Vault(store);
        Assert.Throws<ArgumentException>(() => v.BeginEnrollment("corta"));
        Assert.Throws<ArgumentException>(() => v.BeginEnrollment("aaaaaaaaaaaaaaaa"));
        var e = v.BeginEnrollment(Password);
        var wrong = ((int.Parse(CodeAt(e.TotpSecret, T0)) + 1) % 1_000_000).ToString("000000");
        Assert.False(v.CompleteEnrollment(e, wrong, T0));
        Assert.False(v.IsConfigured);
        Assert.False(store.Exists(Vault.HeaderRef)); // nothing saved until the code is confirmed
        Assert.Matches("^([A-Z2-7]{4}-){7}[A-Z2-7]{4}$", e.RecoveryKey);
        Assert.True(v.CompleteEnrollment(e, CodeAt(e.TotpSecret, T0), T0));
        Assert.True(v.IsConfigured && v.IsUnlocked);
    }

    [Fact]
    public void Header_ContainsNoPlaintext()
    {
        var (_, store, e) = Enrolled();
        var header = store.Read(Vault.HeaderRef)!;
        Assert.DoesNotContain(Password, header);
        Assert.DoesNotContain(Base32.Encode(e.TotpSecret), header);
        Assert.DoesNotContain(Convert.ToBase64String(e.TotpSecret), header);
    }

    [Fact]
    public void Unlock_ChecksPasswordThenCode_AndRejectsReusedCode()
    {
        var (v, store, e) = Enrolled();
        v.Lock();
        var reopened = new Vault(store); // as when restarting the app
        Assert.True(reopened.IsConfigured);
        Assert.False(reopened.IsUnlocked);
        var t1 = T0.AddMinutes(5);
        Assert.Equal(UnlockResult.WrongPassword, reopened.Unlock("another long password", CodeAt(e.TotpSecret, t1), t1));
        Assert.Equal(UnlockResult.WrongCode, reopened.Unlock(Password, "000001", t1));
        Assert.False(reopened.IsUnlocked);
        Assert.Equal(UnlockResult.WrongCode, reopened.Unlock(Password, CodeAt(e.TotpSecret, T0), T0)); // the setup one was already used
        Assert.Equal(UnlockResult.Ok, reopened.Unlock(Password, CodeAt(e.TotpSecret, t1), t1));
        reopened.Lock();
        Assert.Equal(UnlockResult.WrongCode, new Vault(store).Unlock(Password, CodeAt(e.TotpSecret, t1), t1)); // replay
    }

    [Fact]
    public void SecretStore_EncryptsAtRest_AndHidesWhileLocked()
    {
        var (v, inner, e) = Enrolled();
        var store = new VaultSecretStore(inner, v);
        store.Write("Setplecs/cred/a", "root", "s3cret-ssh");
        Assert.StartsWith("sv1:", inner.Read("Setplecs/cred/a"));
        Assert.DoesNotContain("s3cret", inner.Read("Setplecs/cred/a"));
        Assert.Equal("s3cret-ssh", store.Read("Setplecs/cred/a"));

        v.Lock();
        Assert.Null(store.Read("Setplecs/cred/a"));
        Assert.True(store.Exists("Setplecs/cred/a"));
        Assert.Throws<VaultLockedException>(() => store.Write("Setplecs/cred/b", "x", "y"));

        var t1 = T0.AddMinutes(1);
        Assert.Equal(UnlockResult.Ok, v.Unlock(Password, CodeAt(e.TotpSecret, t1), t1));
        Assert.Equal("s3cret-ssh", store.Read("Setplecs/cred/a"));
    }

    [Fact]
    public void SecretStore_DetectsTampering_AndMovedEntries()
    {
        var (v, inner, _) = Enrolled();
        var store = new VaultSecretStore(inner, v);
        store.Write("Setplecs/cred/a", "root", "uno");
        var sealedA = inner.Read("Setplecs/cred/a")!;
        inner.Write("Setplecs/cred/b", "root", sealedA); // copied to another entry: must not decrypt
        Assert.Null(store.Read("Setplecs/cred/b"));
        var bytes = Convert.FromBase64String(sealedA[4..]);
        bytes[^1] ^= 1;
        inner.Write("Setplecs/cred/a", "root", "sv1:" + Convert.ToBase64String(bytes));
        Assert.Null(store.Read("Setplecs/cred/a"));
        Assert.Throws<ArgumentException>(() => store.Read(Vault.HeaderRef));
        Assert.Throws<ArgumentException>(() => store.Write(Vault.HeaderRef + "/other", "x", "y"));
        Assert.Throws<ArgumentException>(() => new Vault(inner, "Setplecs/cred/x"));
        Assert.False(store.Exists(Vault.HeaderRef));
    }

    [Fact]
    public void SealAll_AndUnsealAll_MigrateExistingSecrets()
    {
        var inner = new InMemorySecretStore();
        inner.Write("Setplecs/cred/a", "root", "old");
        var v = new Vault(inner);
        var store = new VaultSecretStore(inner, v);
        Assert.Equal("old", store.Read("Setplecs/cred/a")); // without vault: as is
        var e = v.BeginEnrollment(Password);
        Assert.True(v.CompleteEnrollment(e, CodeAt(e.TotpSecret, T0), T0));
        Assert.Equal("old", store.Read("Setplecs/cred/a")); // still unencrypted, it can be read
        var refs = new[] { ("Setplecs/cred/a", "root"), ("Setplecs/cred/inexistente", "x") };
        Assert.Equal(1, store.SealAll(refs));
        Assert.StartsWith("sv1:", inner.Read("Setplecs/cred/a"));
        Assert.Equal(0, store.SealAll(refs));

        Assert.Equal(1, store.UnsealAllAndRemove(refs));
        Assert.Equal("old", inner.Read("Setplecs/cred/a"));
        Assert.False(v.IsConfigured);
        Assert.False(inner.Exists(Vault.HeaderRef));
    }

    [Fact]
    public void Recovery_UnlocksAndReEnrollKeepsSecrets()
    {
        var (v, inner, e) = Enrolled();
        var store = new VaultSecretStore(inner, v);
        store.Write("Setplecs/cred/a", "root", "valor");
        v.Lock();
        Assert.False(v.UnlockWithRecovery("AAAA-BBBB"));
        Assert.False(v.UnlockWithRecovery(Base32.Encode(new byte[20])));
        Assert.True(v.UnlockWithRecovery(e.RecoveryKey.ToLowerInvariant()));
        Assert.Equal("valor", store.Read("Setplecs/cred/a"));

        var t1 = T0.AddMinutes(10);
        var re = v.BeginReEnrollment("new password for 2027");
        Assert.True(v.CompleteEnrollment(re, CodeAt(re.TotpSecret, t1), t1));
        v.Lock();
        var t2 = t1.AddMinutes(1);
        Assert.Equal(UnlockResult.WrongPassword, v.Unlock(Password, CodeAt(re.TotpSecret, t2), t2));
        Assert.Equal(UnlockResult.WrongCode, v.Unlock("new password for 2027", CodeAt(e.TotpSecret, t2), t2)); // old phone
        Assert.Equal(UnlockResult.Ok, v.Unlock("new password for 2027", CodeAt(re.TotpSecret, t2), t2));
        Assert.Equal("valor", store.Read("Setplecs/cred/a"));
        v.Lock();
        Assert.False(v.UnlockWithRecovery(e.RecoveryKey));
        Assert.True(v.UnlockWithRecovery(re.RecoveryKey));
    }

    [Fact]
    public void ChangePassword_RequiresCurrent()
    {
        var (v, _, e) = Enrolled();
        Assert.False(v.ChangePassword("long and wrong 1", "new password 12345"));
        Assert.True(v.ChangePassword(Password, "new password 12345"));
        v.Lock();
        var t1 = T0.AddMinutes(2);
        Assert.Equal(UnlockResult.WrongPassword, v.Unlock(Password, CodeAt(e.TotpSecret, t1), t1));
        Assert.Equal(UnlockResult.Ok, v.Unlock("new password 12345", CodeAt(e.TotpSecret, t1), t1));
    }
}

public sealed class PasswordGeneratorTests
{
    [Fact]
    public void Generate_HasRequestedLengthAndAllGroups()
    {
        for (var i = 0; i < 50; i++)
        {
            var p = PasswordGenerator.Generate(16);
            Assert.Equal(16, p.Length);
            Assert.Contains(p, char.IsLower);
            Assert.Contains(p, char.IsUpper);
            Assert.Contains(p, char.IsDigit);
            Assert.Contains(p, c => !char.IsLetterOrDigit(c));
            Assert.DoesNotContain(p, c => "0O1lI".Contains(c));
        }
        Assert.DoesNotContain(PasswordGenerator.Generate(30, symbols: false), c => !char.IsLetterOrDigit(c));
        Assert.NotEqual(PasswordGenerator.Generate(), PasswordGenerator.Generate());
    }
}