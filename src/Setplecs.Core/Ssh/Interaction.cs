using Setplecs.Core.Model;

namespace Setplecs.Core.Ssh;

public enum HostKeyDecision { Reject, TrustAndSave }

/// <summary>Data shown to the user on the first access to a destination.</summary>
public sealed record HostKeyPrompt(
    Guid SpaceId, string SpaceName, Protocol Protocol, string Host, int Port, string Route,
    string Algorithm, string Fingerprint, int KeyLength,
    /// <summary>Fingerprints already trusted for this destination with other algorithms (if any).</summary>
    IReadOnlyList<TrustEntry> OtherAlgorithms,
    /// <summary>Additional information for comparison (e.g. RDP certificate data). No secrets.</summary>
    string? Details = null);

public sealed record ChallengePrompt(string Host, int Port, string? UserName, string Instruction, IReadOnlyList<ChallengeQuestion> Questions);
public sealed record ChallengeQuestion(string Text, bool Echo);

public enum SecretKind { Password, KeyPassphrase }
public sealed record SecretRequest(SecretKind Kind, string Host, int Port, string? UserName, string? KeyPath, bool PreviousAttemptFailed);

/// <summary>
/// Bridge between the core and the interface for decisions that the user must make during a connection.
/// The answers are never logged or stored in the history.
/// </summary>
public interface IConnectInteraction
{
    Task<HostKeyDecision> ConfirmNewHostKeyAsync(HostKeyPrompt prompt, CancellationToken ct);
    /// <summary>Returns the answers in order, or null if the user cancels.</summary>
    Task<IReadOnlyList<string>?> AnswerChallengeAsync(ChallengePrompt prompt, CancellationToken ct);
    /// <summary>Returns the secret, or null if the user cancels.</summary>
    Task<string?> AskSecretAsync(SecretRequest request, CancellationToken ct);
}
