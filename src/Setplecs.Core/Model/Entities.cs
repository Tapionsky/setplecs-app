namespace Setplecs.Core.Model;

/// <summary>Protocol of a connection profile.</summary>
public enum Protocol { Ssh, Sftp, Rdp, Https, Serial, Database }

/// <summary>How the identity is obtained when connecting.</summary>
public enum AuthMode
{
    /// <summary>Always ask (no secret is stored).</summary>
    Ask,
    /// <summary>Password referenced in the native store.</summary>
    Password,
    /// <summary>Private key (path) with an optional passphrase in the native store.</summary>
    PrivateKey,
    /// <summary>Interactive challenge from the server (keyboard-interactive).</summary>
    Interactive,
    /// <summary>Windows user that Setplecs runs as (SQL Server, integrated authentication). No secret.</summary>
    Windows,
}

public enum CredentialKind { Password, PrivateKey }

/// <summary>Space per customer. Immutable ID; the name can change.</summary>
public sealed class Space
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public bool Archived { get; set; }
    public bool IsDemo { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
}

public sealed class Site
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid SpaceId { get; init; }
    public string Name { get; set; } = "";
}

/// <summary>Inventory device. Belongs to a space; the IP is never a key.</summary>
/// <summary>
/// Folder to organize devices within a space. Tree by ParentId (null = root of the space).
/// It is identified by Id: renaming or moving it does not change the devices' references.
/// </summary>
public sealed class Folder
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid SpaceId { get; init; }
    public Guid? ParentId { get; set; }
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    /// <summary>Folder color (“#RRGGBB”); null = the theme's default.</summary>
    public string? Color { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>Folder colors: palette legible on the dark theme, and validation of the saved value.</summary>
public static class FolderColors
{
    public static readonly IReadOnlyList<(string Name, string Hex)> Palette =
    [
        (L.T("Red"), "#E5534B"), (L.T("Orange"), "#F0883E"), (L.T("Yellow"), "#E3B341"), (L.T("Green"), "#3FB950"), (L.T("Turquoise"), "#2BB5A6"),
        (L.T("Blue"), "#4C9AFF"), (L.T("Indigo"), "#8B7CF6"), (L.T("Pink"), "#E85AAD"), (L.T("Gray"), "#8B949E"),
    ];

    /// <summary>“#RRGGBB” in upper case, null for the default. Any other value is rejected.</summary>
    public static string? Normalize(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return null;
        var c = color.Trim().ToUpperInvariant();
        if (!c.StartsWith('#')) c = "#" + c;
        if (c.Length != 7 || !c.Skip(1).All(Uri.IsHexDigit)) throw new ArgumentException(L.F($"Invalid color: “{color}”. Use the #RRGGBB format."));
        return c;
    }

    public static string NameOf(string? hex) =>
        hex is null ? L.T("Default") : Palette.FirstOrDefault(p => p.Hex == hex).Name ?? hex;
}

public sealed class Asset
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid SpaceId { get; init; }
    public Guid? SiteId { get; set; }
    public string Name { get; set; } = "";
    public string? Alias { get; set; }
    public string Host { get; set; } = "";
    public string Environment { get; set; } = Environments.Production;
    public string? Notes { get; set; }
    /// <summary>Folder of the space where the device is; null = root of the space (“No folder”).</summary>
    public Guid? FolderId { get; set; }
    /// <summary>Operating system (“Ubuntu 24.04 LTS”, “Windows”…), chosen by hand or detected. Null = unknown.</summary>
    public string? OsName { get; set; }
    /// <summary>true = the user chose it: automatic detection does not change it.</summary>
    public bool OsManual { get; set; }
    /// <summary>Last automatic detection (null if never detected).</summary>
    public DateTime? OsDetectedUtc { get; set; }
    public bool Favorite { get; set; }
    public bool Archived { get; set; }
    public List<string> Tags { get; set; } = [];
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public static class Environments
{
    public static string Production => L.T("Production");
    public static string Lab => L.T("Lab");
    public static string[] Presets => [Production, Lab];

    /// <summary>
    /// The environment is stored as text, so production is recognized in both languages: changing the language must never
    /// turn off the read-only protection of production databases.
    /// </summary>
    public static bool IsProduction(string? environment) =>
        string.Equals(environment, "Production", StringComparison.CurrentCultureIgnoreCase)
        || string.Equals(environment, "Producción", StringComparison.CurrentCultureIgnoreCase);
}

/// <summary>Connection profile of an asset.</summary>
public sealed class ConnectionProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid AssetId { get; init; }
    public Protocol Protocol { get; set; }
    public int Port { get; set; }
    public string? UserName { get; set; }
    public string? Domain { get; set; }
    public AuthMode AuthMode { get; set; } = AuthMode.Ask;
    public Guid? CredentialId { get; set; }
    /// <summary>Initial remote path (SFTP), URL (HTTPS) or serial port (“COM3”).</summary>
    public string? Path { get; set; }
    public RdpSettings Rdp { get; set; } = new();
    /// <summary>Serial port settings (only <see cref="Protocol.Serial"/>; the port name goes in <see cref="Path"/>).</summary>
    public SerialSettings Serial { get; set; } = new();
    /// <summary>Database engine and options (only <see cref="Protocol.Database"/>).</summary>
    public DatabaseSettings Db { get; set; } = new();
    public int SettingsVersion { get; set; } = 1;
    public DateTime? LastUsedUtc { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public static int DefaultPort(Protocol p) => p switch
    {
        Protocol.Ssh or Protocol.Sftp => 22,
        Protocol.Rdp => 3389,
        Protocol.Https => 443,
        Protocol.Database => DatabaseSettings.DefaultPort(DatabaseEngine.SqlServer),
        _ => 0,
    };

    /// <summary>Serial profiles do not use a TCP port (0 is stored).</summary>
    public static bool UsesTcpPort(Protocol p) => p != Protocol.Serial;
}

/// <summary>Short visible name of the protocol (tree badge, filters, headers).</summary>
public static class ProtocolText
{
    public static string Short(Protocol p, DatabaseEngine engine = DatabaseEngine.SqlServer) => p switch
    {
        Protocol.Serial => "COM",
        Protocol.Database => engine switch { DatabaseEngine.PostgreSql => "PGSQL", DatabaseEngine.MySql => "MYSQL", _ => "MSSQL" },
        _ => p.ToString().ToUpperInvariant(),
    };

    public static string Short(ConnectionProfile p) => Short(p.Protocol, p.Db.Engine);
}

public enum SerialParity { None, Odd, Even, Mark, Space }
public enum SerialStopBits { One, OnePointFive, Two }
public enum SerialFlowControl { None, XonXoff, RtsCts }
/// <summary>What Enter sends: CR (usual on network consoles), CR+LF or LF.</summary>
public enum SerialNewLine { Cr, CrLf, Lf }

/// <summary>Serial port settings. By default 9600 8N1 without flow control (Cisco, HPE, Fortinet consoles…).</summary>
public sealed class SerialSettings
{
    public static readonly int[] BaudRates = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200, 230400, 460800, 921600];

    public int BaudRate { get; set; } = 9600;
    public int DataBits { get; set; } = 8;
    public SerialParity Parity { get; set; } = SerialParity.None;
    public SerialStopBits StopBits { get; set; } = SerialStopBits.One;
    public SerialFlowControl FlowControl { get; set; } = SerialFlowControl.None;
    public SerialNewLine NewLine { get; set; } = SerialNewLine.Cr;
    /// <summary>Backspace sends ^H (0x08) instead of DEL (0x7F). Some old devices only understand ^H.</summary>
    public bool BackspaceSendsCtrlH { get; set; }
    /// <summary>Show what is typed (for devices that do not echo).</summary>
    public bool LocalEcho { get; set; }

    /// <summary>Usual short notation: “9600 8N1”.</summary>
    public string Short => $"{BaudRate} {DataBits}{Parity switch { SerialParity.Odd => 'O', SerialParity.Even => 'E', SerialParity.Mark => 'M', SerialParity.Space => 'S', _ => 'N' }}{StopBits switch { SerialStopBits.Two => "2", SerialStopBits.OnePointFive => "1,5", _ => "1" }}";

    /// <summary>Error text, or null if the values are valid.</summary>
    public string? Validate()
    {
        if (BaudRate is < 50 or > 4_000_000) return L.T("Speed out of range (50-4,000,000 baud).");
        if (DataBits is < 5 or > 8) return L.T("Data bits must be between 5 and 8.");
        return null;
    }
}

public enum DatabaseEngine { SqlServer, PostgreSql, MySql }

/// <summary>Encryption of the channel to the database server.</summary>
public enum DatabaseTls
{
    /// <summary>Encryption required; certificate verified by Windows or pinned in “Trusted servers”.</summary>
    Required,
    /// <summary>Encrypt if the server offers it (same certificate checks when encrypting).</summary>
    Preferred,
    /// <summary>No encryption: the password and data travel in the clear. Only for labs.</summary>
    Disabled,
}

/// <summary>Settings of a database connection. Never contains secrets.</summary>
public sealed class DatabaseSettings
{
    public DatabaseEngine Engine { get; set; } = DatabaseEngine.SqlServer;
    /// <summary>Initial database (empty = the user's default).</summary>
    public string? Database { get; set; }
    public DatabaseTls Tls { get; set; } = DatabaseTls.Required;
    /// <summary>null = according to the environment (read-only in Production); true/false = chosen by the user.</summary>
    public bool? ReadOnly { get; set; }
    /// <summary>SQL Server named instance (“SQLEXPRESS”). With an instance the port is ignored: SQL Browser resolves it (UDP 1434).</summary>
    public string? Instance { get; set; }
    public int CommandTimeoutSeconds { get; set; } = 60;
    public int MaxRows { get; set; } = 1000;

    public static int DefaultPort(DatabaseEngine e) => e switch
    {
        DatabaseEngine.PostgreSql => 5432,
        DatabaseEngine.MySql => 3306,
        _ => 1433,
    };

    public static string EngineName(DatabaseEngine e) => e switch
    {
        DatabaseEngine.PostgreSql => "PostgreSQL",
        DatabaseEngine.MySql => "MySQL / MariaDB",
        _ => "SQL Server",
    };

    /// <summary>Effective read-only: what the user chose or, if they did not choose, according to the device's environment.</summary>
    public bool EffectiveReadOnly(string? environment) => ReadOnly ?? Environments.IsProduction(environment);
}

/// <summary>RDP settings versioned with the profile. Drives off by default.</summary>
public sealed class RdpSettings
{
    public bool RedirectClipboard { get; set; } = true;
    public bool RedirectDrives { get; set; }
    public bool RedirectPrinters { get; set; }
    /// <summary>"fit" adjusts to the tab size; or fixed values 1280x800, 1920x1080.</summary>
    public string Resolution { get; set; } = "fit";
    public bool SmartSizing { get; set; } = true;
    public int ColorDepth { get; set; } = 32;
    /// <summary>NLA/CredSSP. If the server requires NLA and it is turned off, the connection fails with an explicit reason.</summary>
    public bool UseNla { get; set; } = true;
}

/// <summary>Visible metadata of a credential. The secret lives in the native store under <see cref="SecretRef"/>.</summary>
public sealed class Credential
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Alias { get; set; } = "";
    public CredentialKind Kind { get; set; }
    public string? UserName { get; set; }
    public string? Domain { get; set; }
    /// <summary>Path to the private key (reference only; the file is not copied).</summary>
    public string? KeyPath { get; set; }
    /// <summary>Target name in the native store. Never contains the secret.</summary>
    public string SecretRef => $"Setplecs/cred/{Id:N}";
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

public enum TrustStatus { Trusted, Replaced }

/// <summary>Trusted server identity, isolated per space and logical destination.</summary>
public sealed class TrustEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid SpaceId { get; init; }
    public Protocol Protocol { get; init; }
    public string Host { get; init; } = "";
    public int Port { get; init; }
    public string Algorithm { get; init; } = "";
    /// <summary>Format "SHA256:unpadded-base64" (as in OpenSSH).</summary>
    public string Fingerprint { get; init; } = "";
    public TrustStatus Status { get; set; } = TrustStatus.Trusted;
    public DateTime FirstSeenUtc { get; init; } = DateTime.UtcNow;
    public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
    public DateTime? ReplacedUtc { get; set; }
}

public sealed class HistoryEntry
{
    public long Id { get; init; }
    public Guid? SpaceId { get; init; }
    public Guid? AssetId { get; init; }
    public Guid? ProfileId { get; init; }
    public string Kind { get; init; } = "";
    public string? Result { get; init; }
    public string? Detail { get; init; }
    public DateTime AtUtc { get; init; } = DateTime.UtcNow;
}
