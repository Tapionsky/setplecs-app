namespace Setplecs.Core.Ssh;

/// <summary>
/// Password or passphrase that the user typed when opening an SSH session, held only in memory to open
/// additional connections from the same tab (the SFTP panel) without asking again. It is never written to disk,
/// logs or database, and it is wiped when the tab is closed (<see cref="Dispose"/>).
/// Answers to challenges (TOTP, one-time codes) are never held.
/// </summary>
public sealed class SessionSecret : IDisposable
{
    private char[]? _value;

    public SecretKind Kind { get; }

    public SessionSecret(SecretKind kind, string value)
    {
        Kind = kind;
        _value = value.ToCharArray();
    }

    public bool IsDisposed => _value is null;

    /// <summary>Value to hand to SSH.NET (which needs a string). Null if already wiped.</summary>
    internal string? Reveal() => _value is { } v ? new string(v) : null;

    public void Dispose()
    {
        if (_value is { } v) Array.Clear(v);
        _value = null;
    }
}
