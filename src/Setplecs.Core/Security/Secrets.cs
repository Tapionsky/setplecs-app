using System.Collections.Concurrent;

namespace Setplecs.Core.Security;

/// <summary>
/// The user's native secret store. On Windows: Credential Manager (CredWrite/CredRead).
/// Profiles only store the reference; the secret never touches SQLite, traces or exports.
/// </summary>
public interface ISecretStore
{
    /// <summary>Visible name of the provider (for Settings and diagnostics).</summary>
    string ProviderName { get; }
    void Write(string reference, string userName, string secret);
    /// <summary>Returns null if it does not exist.</summary>
    string? Read(string reference);
    void Delete(string reference);
    bool Exists(string reference);
}

/// <summary>In-memory store for tests and development tools. Lost on closing.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<string, string> _d = new();
    public string ProviderName => L.T("Memory (development only)");
    public void Write(string reference, string userName, string secret) => _d[reference] = secret;
    public string? Read(string reference) => _d.TryGetValue(reference, out var s) ? s : null;
    public void Delete(string reference) => _d.TryRemove(reference, out _);
    public bool Exists(string reference) => _d.ContainsKey(reference);
    public IReadOnlyCollection<string> Keys => _d.Keys.ToList();
}
