using System.Collections.Concurrent;
using Setplecs.Core.Model;
using Setplecs.Core.Persistence;

namespace Setplecs.Core.Ssh;

public enum HostKeyOutcome { Known, NewTrusted, Rejected, Changed }

public sealed record HostKeyCheck(
    HostKeyOutcome Outcome, string Host, int Port, string Algorithm, string PresentedFingerprint,
    IReadOnlyList<TrustEntry> Registered)
{
    public bool Accept => Outcome is HostKeyOutcome.Known or HostKeyOutcome.NewTrusted;
}

/// <summary>
/// Server identity verification isolated per space and logical destination.
/// Simultaneous connections to a new destination are serialized: the second attempt waits for the decision of the first
/// one and reuses it (consistent decision).
/// </summary>
public sealed class HostKeyVerifier(TrustStore store, IConnectInteraction ui, Func<Guid, string> spaceName)
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new();

    public static string FormatSha256(string base64NoPadding) =>
        base64NoPadding.StartsWith("SHA256:", StringComparison.Ordinal) ? base64NoPadding : "SHA256:" + base64NoPadding;

    public HostKeyCheck Verify(Guid spaceId, Protocol protocol, string host, int port, string route,
        string algorithm, string fingerprint, int keyLength, CancellationToken ct, string? details = null)
    {
        var key = $"{spaceId}|{protocol}|{TrustStore.NormalizeHost(host)}|{port}";
        var gate = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        gate.Wait(ct);
        try
        {
            var entries = store.Find(spaceId, protocol, host, port);
            // The fingerprint identifies the key regardless of the negotiated signature algorithm
            // (the same RSA key can be presented as rsa-sha2-256 or rsa-sha2-512).
            var match = entries.FirstOrDefault(e => e.Fingerprint == fingerprint);
            if (match != null)
            {
                store.MarkSeen(match.Id);
                return new HostKeyCheck(HostKeyOutcome.Known, host, port, algorithm, fingerprint, entries);
            }
            if (entries.Count > 0)
            {
                // The destination already has a trusted identity and the key presented matches none of them,
                // whether of the same algorithm or another: stop without asking (a man in the middle could force
                // another algorithm to make it look like a new destination).
                return new HostKeyCheck(HostKeyOutcome.Changed, host, port, algorithm, fingerprint, entries);
            }

            var prompt = new HostKeyPrompt(spaceId, spaceName(spaceId), protocol, host, port, route, algorithm, fingerprint, keyLength, entries, details);
            var decision = ui.ConfirmNewHostKeyAsync(prompt, ct).GetAwaiter().GetResult();
            if (decision == HostKeyDecision.TrustAndSave)
            {
                store.Add(new TrustEntry
                {
                    SpaceId = spaceId, Protocol = protocol, Host = host, Port = port, Algorithm = algorithm, Fingerprint = fingerprint,
                });
                return new HostKeyCheck(HostKeyOutcome.NewTrusted, host, port, algorithm, fingerprint, entries);
            }
            return new HostKeyCheck(HostKeyOutcome.Rejected, host, port, algorithm, fingerprint, entries);
        }
        finally
        {
            gate.Release();
        }
    }
}
