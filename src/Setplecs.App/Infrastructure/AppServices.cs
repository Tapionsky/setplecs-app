using Setplecs.Core.Model;
using Setplecs.Core.Persistence;
using Setplecs.Core.Security;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;
using Setplecs.Windows.Security;

namespace Setplecs.App.Infrastructure;

/// <summary>Locations of user data. No administrator privileges.</summary>
public static class AppPaths
{
    /// <summary>%LOCALAPPDATA%\Setplecs (or SETPLECS_DATA_DIR for tests / portable mode).</summary>
    public static string DataDir { get; } =
        Environment.GetEnvironmentVariable("SETPLECS_DATA_DIR") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Setplecs");

    public static string Database => Path.Combine(DataDir, "setplecs.db");
    public static string Backups => Path.Combine(DataDir, "backups");
    public static string Logs => Path.Combine(DataDir, "logs");
    public static string WebView2 => Path.Combine(DataDir, "WebView2");
    /// <summary>Public SQL Server certificates pinned by the user (not secrets).</summary>
    public static string Certificates => Path.Combine(DataDir, "certs");
    /// <summary>Logs of serial console sessions that the user chooses to save.</summary>
    public static string SerialLogs => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Setplecs", L.T("COM logs"));
    public static string TerminalAssets => Path.Combine(AppContext.BaseDirectory, "Assets", "terminal");
}

/// <summary>Application services (composed by hand, no container).</summary>
public sealed class AppServices
{
    public static AppServices Current { get; private set; } = null!;

    public Database Db { get; }
    public InventoryStore Inventory { get; }
    public TrustStore Trust { get; }
    public ISecretStore Secrets { get; }
    /// <summary>Setplecs vault (master password + TOTP). While it is off, <see cref="Secrets"/> behaves like the native store.</summary>
    public Vault Vault { get; }
    public VaultSecretStore VaultStore { get; }

    /// <summary>With another data folder (SETPLECS_DATA_DIR) the vault is a different one: turning it on in tests does not affect the real one.</summary>
    private static string VaultHeaderRef()
    {
        var def = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Setplecs");
        var dir = Path.GetFullPath(AppPaths.DataDir).TrimEnd('\\');
        if (string.Equals(dir, Path.GetFullPath(def).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return Vault.HeaderRef;
        var h = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dir.ToUpperInvariant())))[..12];
        return $"{Vault.HeaderRef}/{h}";
    }
    /// <summary>Store entries managed by Setplecs (to encrypt or decrypt them in bulk).</summary>
    public IEnumerable<(string Reference, string UserName)> CredentialRefs() =>
        Inventory.GetCredentials().Select(c => (c.SecretRef, c.UserName ?? ""));
    public SessionRegistry Sessions { get; } = new();
    public IConnectInteraction Interaction { get; }
    public SshConnector Ssh { get; }
    public AppLog Log { get; }

    public event Action? InventoryChanged;

    private AppServices()
    {
        Directory.CreateDirectory(AppPaths.DataDir);
        Log = new AppLog(AppPaths.Logs);
        Db = new Database(AppPaths.Database);
        Db.Migrate();
        Inventory = new InventoryStore(Db);
        Trust = new TrustStore(Db);
        var native = new WindowsCredentialStore();
        Vault = new Vault(native, VaultHeaderRef());
        VaultStore = new VaultSecretStore(native, Vault);
        Secrets = VaultStore;
        Interaction = new WpfConnectInteraction();
        var verifier = new HostKeyVerifier(Trust, Interaction, SpaceName);
        Ssh = new SshConnector(Secrets, verifier, Interaction);
        RdpIdentity = new Setplecs.Core.Rdp.RdpServerIdentity(verifier);
        Databases = new Setplecs.Core.Data.DatabaseConnector(Secrets, verifier, Interaction, AppPaths.Certificates);
    }

    /// <summary>Database connections: secrets, certificate pinning and questions to the user.</summary>
    public Setplecs.Core.Data.DatabaseConnector Databases { get; }

    /// <summary>Checks the RDP certificate before asking for the password (pinned per space and destination).</summary>
    public Setplecs.Core.Rdp.RdpServerIdentity RdpIdentity { get; }

    public static AppServices Initialize() => Current = new AppServices();

    public string SpaceName(Guid id) => Inventory.GetSpaces(true).FirstOrDefault(s => s.Id == id)?.Name ?? "—";

    public void NotifyInventoryChanged() => Ui.Post(() => InventoryChanged?.Invoke());

    /// <summary>Snapshot of the effective values for one attempt.</summary>
    public ConnectTarget BuildTarget(Asset asset, ConnectionProfile p)
    {
        Credential? cred = p.CredentialId is { } cid ? Inventory.GetCredential(cid) : null;
        return new ConnectTarget
        {
            SpaceId = asset.SpaceId, AssetId = asset.Id, ProfileId = p.Id, DisplayName = asset.Name, Environment = asset.Environment,
            Protocol = p.Protocol, Host = asset.Host, Port = p.Port,
            UserName = p.UserName ?? cred?.UserName, Domain = p.Domain ?? cred?.Domain,
            AuthMode = p.AuthMode, CredentialId = cred?.Id, KeyPath = cred?.KeyPath, Path = p.Path,
            Rdp = p.Rdp, Serial = p.Serial, Db = p.Db,
        };
    }

    // ───────────── detected operating system ─────────────

    public const string ReadOsReleaseSetting = "ssh.readOsRelease";

    /// <summary>Read /etc/os-release after signing in over SSH (on unless the user turns it off in Settings).</summary>
    public bool ReadOsReleaseEnabled => Inventory.GetSetting(ReadOsReleaseSetting) != "0";

    /// <summary>Records a detected system for the target's device (does nothing without a saved device).</summary>
    public void RecordOs(ConnectTarget t, string? os, bool precise, string source)
    {
        if (t.AssetId is not { } aid || string.IsNullOrWhiteSpace(os)) return;
        try
        {
            if (Inventory.RecordDetectedOs(aid, os, precise))
            {
                Log.Write($"Operating system of “{t.DisplayName}” detected ({source}): {Setplecs.Core.Inventory.OsDetection.Normalize(os)}");
                NotifyInventoryChanged();
            }
        }
        catch (Exception ex) { Log.Write($"Could not record the operating system: {ex.Message}"); }
    }

    /// <summary>After connecting over SSH: family from the banner and, where applicable and allowed, exact name from os-release.</summary>
    public async Task DetectOsAfterSshAsync(ConnectTarget t, SshTerminalSession s)
    {
        if (t.AssetId is null) return;
        var banner = s.ServerIdentification;
        RecordOs(t, Setplecs.Core.Inventory.OsDetection.FromSshBanner(banner), precise: false, L.T("SSH banner"));
        if (!ReadOsReleaseEnabled || !Setplecs.Core.Inventory.OsDetection.AllowsOsRelease(banner)) return;
        var release = await s.ReadOsReleaseAsync().ConfigureAwait(false);
        var os = Setplecs.Core.Inventory.OsDetection.FromOsRelease(release);
        Ui.Post(() => RecordOs(t, os, precise: true, "/etc/os-release"));
    }

    public void Record(ConnectTarget t, string kind, string result, string? detail = null)
    {
        try
        {
            Inventory.AddHistory(new HistoryEntry { SpaceId = t.SpaceId, AssetId = t.AssetId, ProfileId = t.ProfileId, Kind = kind, Result = result, Detail = detail });
        }
        catch (Exception ex) { Log.Write($"Could not record history: {ex.Message}"); }
    }
}

/// <summary>Local technical log with no secrets or console contents.</summary>
public sealed class AppLog
{
    private readonly string _file;
    private readonly object _lock = new();

    public AppLog(string dir)
    {
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, $"setplecs-{DateTime.Now:yyyyMMdd}.log");
        // Retention: 14 days.
        foreach (var f in Directory.GetFiles(dir, "setplecs-*.log"))
            if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) try { File.Delete(f); } catch { }
    }

    public void Write(string line)
    {
        lock (_lock)
        {
            try { File.AppendAllText(_file, $"{DateTime.Now:O} {line}{Environment.NewLine}"); } catch { }
        }
    }
}
