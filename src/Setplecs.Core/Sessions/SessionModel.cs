using System.Collections.Concurrent;
using Setplecs.Core.Model;

namespace Setplecs.Core.Sessions;

/// <summary>
/// Observed phases of a session. “Connected” is only raised with evidence from session control
/// (open shell in SSH, OnLoginComplete in RDP), never because a socket is open.
/// </summary>
public enum SessionState
{
    Idle,
    /// <summary>Resolution and transport connection (TCP).</summary>
    Connecting,
    /// <summary>Protocol negotiation and server identity verification.</summary>
    Negotiating,
    /// <summary>User authentication in progress.</summary>
    Authenticating,
    /// <summary>Interactive session confirmed.</summary>
    Connected,
    /// <summary>Automatic reconnection in progress (RDP).</summary>
    Reconnecting,
    /// <summary>Closed by the user or the server after having been connected.</summary>
    Disconnected,
    /// <summary>The attempt did not reach an interactive session.</summary>
    Failed,
}

/// <summary>Classified error; the interface translates it into specific text.</summary>
public enum SessionError
{
    None,
    InvalidInput,
    DnsFailed,
    Refused,
    Timeout,
    NetworkUnreachable,
    HostKeyRejected,
    HostKeyChanged,
    CertificateRejected,
    AuthRejected,
    AuthCancelled,
    KeyFileError,
    KeyPassphrase,
    SubsystemUnavailable,
    ConnectionLost,
    ClosedByServer,
    ClosedByUser,
    Cancelled,
    ProtocolError,
    ComponentMissing,
    /// <summary>Serial port in use by another application (or no permission).</summary>
    SerialPortBusy,
    /// <summary>The serial port does not exist (USB adapter disconnected or wrong name).</summary>
    SerialPortMissing,
    /// <summary>The database server rejected the query or the connection with an error of its own engine.</summary>
    DatabaseError,
    Other,
}

/// <summary>
/// Snapshot of the effective values of a connection attempt.
/// Taken when connecting: later changes to the profile do not affect the attempt in progress.
/// </summary>
public sealed record ConnectTarget
{
    public required Guid SpaceId { get; init; }
    public Guid? AssetId { get; init; }
    public Guid? ProfileId { get; init; }
    public required string DisplayName { get; init; }
    public string Environment { get; init; } = "";
    public required Protocol Protocol { get; init; }
    public required string Host { get; init; }
    public required int Port { get; init; }
    public string? UserName { get; init; }
    public string? Domain { get; init; }
    public AuthMode AuthMode { get; init; } = AuthMode.Ask;
    public Guid? CredentialId { get; init; }
    public string? KeyPath { get; init; }
    public string? Path { get; init; }
    public RdpSettings Rdp { get; init; } = new();
    public SerialSettings Serial { get; init; } = new();
    public DatabaseSettings Db { get; init; } = new();
    /// <summary>Logical route (direct / future bastion). Part of the identity of an open session.</summary>
    public string Route { get; init; } = L.T("direct");

    /// <summary>Readable destination: “host:port”, or the serial port (“COM3”) for serial consoles.</summary>
    public string Endpoint => Protocol == Protocol.Serial ? (Path ?? "COM?")
        : Host.Contains(':') && !Host.StartsWith('[') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    public string UserAtEndpoint => Protocol == Protocol.Serial ? $"{Endpoint} · {Serial.Short}"
        : string.IsNullOrEmpty(UserName) ? Endpoint : $"{UserName}@{Endpoint}";
}

/// <summary>Registered open session (in memory). A saved row never proves that it is still connected.</summary>
public sealed class OpenSessionInfo
{
    public required Guid SessionId { get; init; }
    public required ConnectTarget Target { get; init; }
    public SessionState State { get; set; }
    public DateTime OpenedUtc { get; init; } = DateTime.UtcNow;
}

/// <summary>Registry of open sessions for “Go to session” / “Open another session”.</summary>
public sealed class SessionRegistry
{
    private readonly ConcurrentDictionary<Guid, OpenSessionInfo> _sessions = new();

    public event Action? Changed;

    public void Register(OpenSessionInfo s) { _sessions[s.SessionId] = s; Changed?.Invoke(); }
    public void Unregister(Guid sessionId) { if (_sessions.TryRemove(sessionId, out _)) Changed?.Invoke(); }
    public void UpdateState(Guid sessionId, SessionState st)
    {
        if (_sessions.TryGetValue(sessionId, out var s)) { s.State = st; Changed?.Invoke(); }
    }

    public IReadOnlyList<OpenSessionInfo> All => _sessions.Values.OrderBy(s => s.OpenedUtc).ToList();

    /// <summary>Sessions with the same profile, identity and route (criterion for “Go to session”).</summary>
    public IReadOnlyList<OpenSessionInfo> FindEquivalent(ConnectTarget t) =>
        All.Where(s => s.Target.SpaceId == t.SpaceId
                       && s.Target.Protocol == t.Protocol
                       && (t.ProfileId is null ? s.Target.ProfileId is null : s.Target.ProfileId == t.ProfileId)
                       && string.Equals(s.Target.Host, t.Host, StringComparison.OrdinalIgnoreCase)
                       && s.Target.Port == t.Port
                       && string.Equals(s.Target.Protocol == Protocol.Serial ? s.Target.Path : null, t.Protocol == Protocol.Serial ? t.Path : null, StringComparison.OrdinalIgnoreCase)
                       && string.Equals(s.Target.UserName ?? "", t.UserName ?? "", StringComparison.Ordinal)
                       && s.Target.Route == t.Route)
           .ToList();

    public IReadOnlyList<OpenSessionInfo> FindByAsset(Guid assetId) =>
        All.Where(s => s.Target.AssetId == assetId).ToList();
}
