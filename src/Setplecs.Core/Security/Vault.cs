using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Setplecs.Core.Security;

public enum UnlockResult { Ok, WrongPassword, WrongCode, NotConfigured }

/// <summary>
/// Setplecs vault. A random data key (AES-256-GCM) encrypts each secret before storing it in the native
/// store (Credential Manager). The data key is stored wrapped twice: with a key derived from the
/// master password (PBKDF2-SHA256) and with the recovery key. The TOTP seed for access is encrypted with the data
/// key. The header contains only encrypted material and is also kept in the native store (<see cref="HeaderRef"/>).
/// On locking, the data key is wiped from memory.
/// </summary>
public sealed class Vault
{
    public const string HeaderRef = "Setplecs/vault";
    public const int Iterations = 600_000;
    public const int MinPasswordLength = 12;
    internal const string SecretPrefix = "sv1:";

    private readonly ISecretStore _store;
    private byte[]? _dek;
    private Header? _header;

    /// <param name="headerRef">Header entry; with test data (another data folder) a different one is used so as not to touch the real vault.</param>
    public Vault(ISecretStore nativeStore, string headerRef = HeaderRef)
    {
        if (!IsReservedRef(headerRef)) throw new ArgumentException(L.T("The header must be under ") + HeaderRef);
        _store = nativeStore; Reference = headerRef; _header = LoadHeader();
    }

    /// <summary>Native store entry with the header of this vault.</summary>
    public string Reference { get; }

    internal static bool IsReservedRef(string reference) => reference.StartsWith(HeaderRef, StringComparison.Ordinal);

    public bool IsConfigured => _header != null;
    public bool IsUnlocked => _dek != null;
    public event Action? LockStateChanged;

    // ───────────── setup ─────────────

    /// <summary>Data of a setup (or a new setup after recovery) waiting for the first TOTP code to be confirmed.</summary>
    public sealed class Enrollment
    {
        internal Enrollment(byte[] dek, string password, byte[] totp, byte[] recovery) { Dek = dek; Password = password; TotpSecret = totp; RecoveryBytes = recovery; }
        internal byte[] Dek { get; }
        internal string Password { get; }
        public byte[] TotpSecret { get; }
        internal byte[] RecoveryBytes { get; }
        internal long? ConfirmedStep { get; set; }
        public bool IsCodeConfirmed => ConfirmedStep != null;
        /// <summary>Recovery key for the user (shown only once): 8 groups of 4 characters.</summary>
        public string RecoveryKey => string.Join("-", Enumerable.Range(0, 8).Select(i => Base32.Encode(RecoveryBytes).Substring(i * 4, 4)));
        public string TotpSecretText => string.Join(" ", Enumerable.Range(0, 8).Select(i => Base32.Encode(TotpSecret).Substring(i * 4, 4)));
        public string OtpAuthUri(string account) => Totp.OtpAuthUri(TotpSecret, account);
    }

    public static void ValidatePassword(string password)
    {
        if (password.Length < MinPasswordLength) throw new ArgumentException(L.F($"The master password must have at least {MinPasswordLength} characters."));
        if (password.Distinct().Count() < 5) throw new ArgumentException(L.T("The master password is too repetitive."));
    }

    /// <summary>Prepares a new setup (new data key). Stores nothing until <see cref="CompleteEnrollment"/>.</summary>
    public Enrollment BeginEnrollment(string password)
    {
        if (IsConfigured) throw new InvalidOperationException(L.T("The vault is already on."));
        ValidatePassword(password);
        return new Enrollment(RandomNumberGenerator.GetBytes(32), password, RandomNumberGenerator.GetBytes(Totp.SecretBytes), RandomNumberGenerator.GetBytes(20));
    }

    /// <summary>After recovering access: new password, new TOTP seed and new recovery key, same data key.</summary>
    public Enrollment BeginReEnrollment(string newPassword)
    {
        if (_dek is null) throw new InvalidOperationException(L.T("The vault is locked."));
        ValidatePassword(newPassword);
        return new Enrollment((byte[])_dek.Clone(), newPassword, RandomNumberGenerator.GetBytes(Totp.SecretBytes), RandomNumberGenerator.GetBytes(20));
    }

    /// <summary>Checks the first code from the authenticator app (stores nothing yet).</summary>
    public static bool ConfirmCode(Enrollment e, string code, DateTime? nowUtc = null)
    {
        if (Totp.Verify(e.TotpSecret, code, nowUtc ?? DateTime.UtcNow, long.MinValue) is not { } step) return false;
        e.ConfirmedStep = step;
        return true;
    }

    /// <summary>Checks the code and saves the vault in a single step.</summary>
    public bool CompleteEnrollment(Enrollment e, string code, DateTime? nowUtc = null) => ConfirmCode(e, code, nowUtc) && CompleteEnrollment(e);

    /// <summary>Saves the vault (code already confirmed and recovery key written down). It is left unlocked.</summary>
    public bool CompleteEnrollment(Enrollment e)
    {
        if (e.ConfirmedStep is not { } step) return false;
        var salt = RandomNumberGenerator.GetBytes(16);
        using var kek = new DerivedKey(e.Password, salt, Iterations);
        var h = new Header
        {
            Version = 1, Salt = salt, Iterations = Iterations,
            DekByPassword = Seal(kek.Bytes, e.Dek, "dek/password"),
            DekByRecovery = Seal(RecoveryKek(e.RecoveryBytes), e.Dek, "dek/recovery"),
            TotpSecret = Seal(e.Dek, e.TotpSecret, "totp"),
            LastTotpStep = step,
        };
        SaveHeader(h);
        _dek = (byte[])e.Dek.Clone();
        LockStateChanged?.Invoke();
        return true;
    }

    // ───────────── unlocking ─────────────

    /// <summary>Master password and TOTP code. A code already used is rejected.</summary>
    public UnlockResult Unlock(string password, string code, DateTime? nowUtc = null)
    {
        var h = _header;
        if (h is null) return UnlockResult.NotConfigured;
        byte[] dek;
        using (var kek = new DerivedKey(password, h.Salt, h.Iterations))
        {
            try { dek = Open(kek.Bytes, h.DekByPassword, "dek/password"); }
            catch (CryptographicException) { return UnlockResult.WrongPassword; }
        }
        var secret = Open(dek, h.TotpSecret, "totp");
        if (Totp.Verify(secret, code, nowUtc ?? DateTime.UtcNow, h.LastTotpStep) is not { } step)
        {
            CryptographicOperations.ZeroMemory(dek); CryptographicOperations.ZeroMemory(secret);
            return UnlockResult.WrongCode;
        }
        CryptographicOperations.ZeroMemory(secret);
        h.LastTotpStep = step;
        SaveHeader(h);
        _dek = dek;
        LockStateChanged?.Invoke();
        return UnlockResult.Ok;
    }

    /// <summary>Unlocks with the recovery key (lost password or phone). It must then be set up again.</summary>
    public bool UnlockWithRecovery(string recoveryKey)
    {
        var h = _header;
        if (h is null || Base32.Decode(recoveryKey) is not { Length: 20 } bytes) return false;
        try { _dek = Open(RecoveryKek(bytes), h.DekByRecovery, "dek/recovery"); }
        catch (CryptographicException) { return false; }
        LockStateChanged?.Invoke();
        return true;
    }

    /// <summary>Changes the master password (vault unlocked and current password correct). The TOTP seed does not change.</summary>
    public bool ChangePassword(string current, string newPassword)
    {
        var h = _header ?? throw new InvalidOperationException(L.T("The vault is not on."));
        if (_dek is null) throw new InvalidOperationException(L.T("The vault is locked."));
        ValidatePassword(newPassword);
        using (var old = new DerivedKey(current, h.Salt, h.Iterations))
        {
            try { CryptographicOperations.ZeroMemory(Open(old.Bytes, h.DekByPassword, "dek/password")); }
            catch (CryptographicException) { return false; }
        }
        var salt = RandomNumberGenerator.GetBytes(16);
        using var kek = new DerivedKey(newPassword, salt, Iterations);
        h.Salt = salt; h.Iterations = Iterations;
        h.DekByPassword = Seal(kek.Bytes, _dek, "dek/password");
        SaveHeader(h);
        return true;
    }

    /// <summary>Checks the master password (to confirm sensitive actions with the vault already open).</summary>
    public bool CheckPassword(string password)
    {
        var h = _header;
        if (h is null) return false;
        using var kek = new DerivedKey(password, h.Salt, h.Iterations);
        try { CryptographicOperations.ZeroMemory(Open(kek.Bytes, h.DekByPassword, "dek/password")); return true; }
        catch (CryptographicException) { return false; }
    }

    /// <summary>Mandatory wait after failures in a row: none up to 4; then 30 s, 1 min, 2 min… up to 15 min.</summary>
    public static TimeSpan BackoffAfter(int failures) =>
        failures < 5 ? TimeSpan.Zero : TimeSpan.FromSeconds(Math.Min(900, 30 * Math.Pow(2, Math.Min(10, failures - 5))));

    public void Lock()
    {
        if (_dek is null) return;
        CryptographicOperations.ZeroMemory(_dek);
        _dek = null;
        LockStateChanged?.Invoke();
    }

    /// <summary>Deletes the vault (the data key is lost). The caller must have decrypted the secrets first.</summary>
    internal void Remove()
    {
        _store.Delete(Reference);
        _header = null;
        Lock();
    }

    // ───────────── encryption of secrets ─────────────

    internal static bool IsSealed(string? stored) => stored?.StartsWith(SecretPrefix, StringComparison.Ordinal) == true;

    /// <summary>Encrypts a secret bound to its reference (it cannot be moved to another entry without failing).</summary>
    internal string Encrypt(string reference, string plaintext)
    {
        var dek = _dek ?? throw new VaultLockedException();
        return SecretPrefix + Convert.ToBase64String(Seal(dek, Encoding.UTF8.GetBytes(plaintext), "secret/" + reference));
    }

    internal string Decrypt(string reference, string stored)
    {
        var dek = _dek ?? throw new VaultLockedException();
        var bytes = Open(dek, Convert.FromBase64String(stored[SecretPrefix.Length..]), "secret/" + reference);
        try { return Encoding.UTF8.GetString(bytes); } finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    // ───────────── helpers ─────────────

    private sealed class Header
    {
        public int Version { get; set; }
        public byte[] Salt { get; set; } = [];
        public int Iterations { get; set; }
        public byte[] DekByPassword { get; set; } = [];
        public byte[] DekByRecovery { get; set; } = [];
        public byte[] TotpSecret { get; set; } = [];
        public long LastTotpStep { get; set; }
    }

    private Header? LoadHeader()
    {
        var json = _store.Read(Reference);
        if (string.IsNullOrEmpty(json)) return null;
        var h = JsonSerializer.Deserialize<Header>(json) ?? throw new InvalidDataException(L.T("Unreadable vault header."));
        if (h.Version != 1) throw new InvalidDataException(L.F($"Unsupported vault version ({h.Version})."));
        return h;
    }

    private void SaveHeader(Header h)
    {
        _store.Write(Reference, "setplecs-vault", JsonSerializer.Serialize(h));
        _header = h;
    }

    private static byte[] RecoveryKek(byte[] recovery) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, recovery, 32, salt: Encoding.ASCII.GetBytes("Setplecs recovery v1"), info: []);

    /// <summary>AES-256-GCM: nonce(12) ‖ ciphertext ‖ tag(16). <paramref name="context"/> is authenticated as associated data.</summary>
    private static byte[] Seal(byte[] key, byte[] plaintext, string context)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var output = new byte[12 + plaintext.Length + 16];
        nonce.CopyTo(output, 0);
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plaintext, output.AsSpan(12, plaintext.Length), output.AsSpan(12 + plaintext.Length, 16), Encoding.UTF8.GetBytes(context));
        return output;
    }

    private static byte[] Open(byte[] key, byte[] sealedData, string context)
    {
        if (sealedData.Length < 28) throw new CryptographicException(L.T("Incomplete encrypted data."));
        var plain = new byte[sealedData.Length - 28];
        using var gcm = new AesGcm(key, 16);
        gcm.Decrypt(sealedData.AsSpan(0, 12), sealedData.AsSpan(12, plain.Length), sealedData.AsSpan(12 + plain.Length, 16), plain, Encoding.UTF8.GetBytes(context));
        return plain;
    }

    /// <summary>Key derived from the master password; wiped from memory when done.</summary>
    private sealed class DerivedKey(string password, byte[] salt, int iterations) : IDisposable
    {
        public byte[] Bytes { get; } = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
        public void Dispose() => CryptographicOperations.ZeroMemory(Bytes);
    }
}

public sealed class VaultLockedException() : InvalidOperationException(L.T("The vault is locked: unlock Setplecs to use the saved passwords."));

/// <summary>
/// Secret store with the vault: with the vault on, it encrypts when writing and decrypts when reading (while unlocked).
/// When locked, a read returns null (the password will be asked for) and a write fails. Unencrypted secrets from before
/// the vault was turned on can still be read and are encrypted with <see cref="SealAll"/>.
/// </summary>
public sealed class VaultSecretStore(ISecretStore inner, Vault vault) : ISecretStore
{
    public Vault Vault { get; } = vault;
    public string ProviderName => inner.ProviderName + (Vault.IsConfigured ? L.T(" · encrypted with the Setplecs vault") : "");

    public void Write(string reference, string userName, string secret)
    {
        GuardHeader(reference);
        inner.Write(reference, userName, Vault.IsConfigured ? Vault.Encrypt(reference, secret) : secret);
    }

    public string? Read(string reference)
    {
        GuardHeader(reference);
        var raw = inner.Read(reference);
        if (!Vault.IsSealed(raw)) return raw;
        if (!Vault.IsUnlocked) return null;
        try { return Vault.Decrypt(reference, raw!); }
        catch (CryptographicException) { return null; } // damaged or moved from its entry: treated as missing
    }

    public void Delete(string reference) { GuardHeader(reference); inner.Delete(reference); }
    public bool Exists(string reference) => !Vault.IsReservedRef(reference) && inner.Exists(reference);

    /// <summary>Whether the entry is encrypted with the vault (without decrypting it).</summary>
    public bool IsEncrypted(string reference) => !Vault.IsReservedRef(reference) && Vault.IsSealed(inner.Read(reference));

    /// <summary>Encrypts the secrets that were not encrypted (when turning the vault on). Returns how many.</summary>
    public int SealAll(IEnumerable<(string Reference, string UserName)> refs)
    {
        var n = 0;
        foreach (var (r, u) in refs)
        {
            var raw = inner.Read(r);
            if (raw is null || Vault.IsSealed(raw)) continue;
            inner.Write(r, u, Vault.Encrypt(r, raw));
            n++;
        }
        return n;
    }

    /// <summary>Decrypts all secrets and deletes the vault (when turning it off). Requires the vault to be unlocked.</summary>
    public int UnsealAllAndRemove(IEnumerable<(string Reference, string UserName)> refs)
    {
        if (!Vault.IsUnlocked) throw new VaultLockedException();
        var n = 0;
        foreach (var (r, u) in refs)
        {
            var raw = inner.Read(r);
            if (!Vault.IsSealed(raw)) continue;
            inner.Write(r, u, Vault.Decrypt(r, raw!));
            n++;
        }
        Vault.Remove();
        return n;
    }

    private static void GuardHeader(string reference)
    {
        if (Vault.IsReservedRef(reference)) throw new ArgumentException(L.T("Reference reserved for the vault."));
    }
}

/// <summary>Random password generator (RandomNumberGenerator; without characters that get mixed up: 0/O, 1/l/I).</summary>
public static class PasswordGenerator
{
    private const string Lower = "abcdefghijkmnopqrstuvwxyz";
    private const string Upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string Digits = "23456789";
    private const string Symbols = "!#$%&*+-=?@_.:";

    public static string Generate(int length = 20, bool symbols = true)
    {
        if (length < 8) throw new ArgumentOutOfRangeException(nameof(length));
        var sets = symbols ? new[] { Lower, Upper, Digits, Symbols } : new[] { Lower, Upper, Digits };
        var all = string.Concat(sets);
        var chars = new char[length];
        // At least one character from each group, the rest from all of them, then shuffled.
        for (var i = 0; i < length; i++)
        {
            var set = i < sets.Length ? sets[i] : all;
            chars[i] = set[System.Security.Cryptography.RandomNumberGenerator.GetInt32(set.Length)];
        }
        for (var i = length - 1; i > 0; i--)
        {
            var j = System.Security.Cryptography.RandomNumberGenerator.GetInt32(i + 1);
            (chars[i], chars[j]) = (chars[j], chars[i]);
        }
        return new string(chars);
    }
}