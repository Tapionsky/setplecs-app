using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using Setplecs.Core.Model;
using Setplecs.Core.Persistence;
using Setplecs.Core.Security;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

/// <summary>Docker lab data (lab/setup-lab.sh). Test values, not real secrets.</summary>
public static class Lab
{
    public static string Host => Environment.GetEnvironmentVariable("SETPLECS_LAB_HOST") ?? "127.0.0.1";
    public const int FullPort = 2222;
    public const int NoSftpPort = 2223;
    public const string User = "setplecs";
    public const string Password = "SetplecsLab-2026";
    public const string KeyPassphrase = "SetplecsKey-2026";
    public const string MfaUser = "mfa";
    public const string MfaPassword = "SetplecsMfa-2026";
    public const string TotpSecretBase32 = "JBSWY3DPEHPK3PXP";

    public static string RepoRoot
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "Setplecs.slnx"))) d = d.Parent;
            return d?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }

    public static string KeyPath(string name = "lab_ed25519") => Path.Combine(RepoRoot, "lab", "keys", name);

    private static bool? _available;
    public static bool Available
    {
        get
        {
            if (_available is { } a) return a;
            try
            {
                using var c = new TcpClient();
                _available = c.ConnectAsync(Host, FullPort).Wait(1500) && c.Connected;
            }
            catch { _available = false; }
            return _available.Value;
        }
    }

    public static void RequireLab() =>
        Assert.SkipUnless(Available, "SSH lab not available: run lab/setup-lab.sh");

    public static string Totp(DateTime? at = null)
    {
        var key = Base32Decode(TotpSecretBase32);
        var counter = (long)Math.Floor(((at ?? DateTime.UtcNow) - DateTime.UnixEpoch).TotalSeconds / 30);
        var msg = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian) Array.Reverse(msg);
        var hash = HMACSHA1.HashData(key, msg);
        var o = hash[^1] & 0xF;
        var code = ((hash[o] & 0x7F) << 24 | hash[o + 1] << 16 | hash[o + 2] << 8 | hash[o + 3]) % 1_000_000;
        return code.ToString("D6");
    }

    private static byte[] Base32Decode(string s)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bits = 0; var value = 0; var output = new List<byte>();
        foreach (var ch in s.TrimEnd('='))
        {
            value = (value << 5) | alphabet.IndexOf(char.ToUpperInvariant(ch));
            bits += 5;
            if (bits >= 8) { output.Add((byte)(value >> (bits - 8))); bits -= 8; }
        }
        return output.ToArray();
    }
}

/// <summary>Scripted interaction: records what is asked and answers as configured.</summary>
public sealed class ScriptedInteraction : IConnectInteraction
{
    public HostKeyDecision HostKeyAnswer { get; set; } = HostKeyDecision.TrustAndSave;
    public ConcurrentQueue<string?> Secrets { get; } = new();
    public Func<ChallengePrompt, IReadOnlyList<string>?>? Challenge { get; set; }
    public ConcurrentBag<HostKeyPrompt> HostKeyPrompts { get; } = [];
    public ConcurrentBag<ChallengePrompt> ChallengePrompts { get; } = [];
    public ConcurrentBag<SecretRequest> SecretRequests { get; } = [];
    public TimeSpan HostKeyDelay { get; set; } = TimeSpan.Zero;
    /// <summary>Time “the user takes” to type a secret.</summary>
    public TimeSpan SecretDelay { get; set; } = TimeSpan.Zero;

    public async Task<HostKeyDecision> ConfirmNewHostKeyAsync(HostKeyPrompt prompt, CancellationToken ct)
    {
        HostKeyPrompts.Add(prompt);
        if (HostKeyDelay > TimeSpan.Zero) await Task.Delay(HostKeyDelay, ct);
        return HostKeyAnswer;
    }

    public Task<IReadOnlyList<string>?> AnswerChallengeAsync(ChallengePrompt prompt, CancellationToken ct)
    {
        ChallengePrompts.Add(prompt);
        return Task.FromResult(Challenge?.Invoke(prompt));
    }

    public async Task<string?> AskSecretAsync(SecretRequest request, CancellationToken ct)
    {
        SecretRequests.Add(request);
        if (SecretDelay > TimeSpan.Zero) await Task.Delay(SecretDelay, ct);
        return Secrets.TryDequeue(out var s) ? s : null;
    }
}

/// <summary>Isolated environment: temporary database, in-memory secret store and SSH connector.</summary>
public sealed class TestEnv : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "setplecs-tests", Guid.NewGuid().ToString("N"));
    public Database Db { get; }
    public InventoryStore Inventory { get; }
    public TrustStore Trust { get; }
    public InMemorySecretStore Secrets { get; } = new();
    public ScriptedInteraction Ui { get; } = new();
    public SshConnector Connector { get; }
    public Space Space { get; }

    public TestEnv()
    {
        Directory.CreateDirectory(Dir);
        Db = new Database(Path.Combine(Dir, "setplecs.db"));
        Db.Migrate();
        Inventory = new InventoryStore(Db);
        Trust = new TrustStore(Db);
        Space = new Space { Name = "Tests" };
        Inventory.SaveSpace(Space);
        Connector = new SshConnector(Secrets, new HostKeyVerifier(Trust, Ui, id => "Tests"), Ui);
    }

    public ConnectTarget Target(int port = Lab.FullPort, string user = Lab.User, AuthMode mode = AuthMode.Ask,
        Guid? credentialId = null, string? keyPath = null, Guid? spaceId = null, string? host = null) => new()
    {
        SpaceId = spaceId ?? Space.Id, DisplayName = "lab", Protocol = Protocol.Ssh, Host = host ?? Lab.Host, Port = port,
        UserName = user, AuthMode = mode, CredentialId = credentialId, KeyPath = keyPath,
    };

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(Dir, true); } catch { }
    }
}

/// <summary>Collects the output of a session and lets tests wait for patterns.</summary>
public sealed class OutputCollector
{
    private readonly MemoryStream _ms = new();
    private readonly object _lock = new();

    public OutputCollector(SshTerminalSession s) => s.Output += (_, b) => { lock (_lock) _ms.Write(b); };

    public byte[] Bytes { get { lock (_lock) return _ms.ToArray(); } }
    public string Text => System.Text.Encoding.UTF8.GetString(Bytes);
    public void Clear() { lock (_lock) _ms.SetLength(0); }

    public async Task<string> WaitFor(string needle, int timeoutMs = 8000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var t = Text;
            if (t.Contains(needle, StringComparison.Ordinal)) return t;
            await Task.Delay(30);
        }
        throw new TimeoutException($"“{needle}” did not appear in the output. Received:\n{Text}");
    }
}
