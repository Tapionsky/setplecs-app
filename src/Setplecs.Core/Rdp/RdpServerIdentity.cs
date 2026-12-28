using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Rdp;

public enum RdpProbeOutcome { Ok, NoTls, NegotiationFailure, DnsFailed, Refused, Timeout, Unreachable, ProtocolError, Cancelled }

/// <summary>TLS certificate presented by an RDP server. Contains no secrets.</summary>
public sealed record RdpCertificateInfo(
    string KeyFingerprint, string KeyAlgorithm, int KeyLength, string ThumbprintSha1,
    string Subject, string Issuer, DateTime NotBefore, DateTime NotAfter, bool TrustedByWindows, string? TrustProblem)
{
    /// <summary>Text to show to the user next to the fingerprint.</summary>
    public string Describe() =>
        L.F($"Certificate: {Subject}\nIssuer: {Issuer}\nValid: {NotBefore:yyyy-MM-dd} – {NotAfter:yyyy-MM-dd}\n") +
        L.F($"Certificate fingerprint (SHA-1, the one shown by Windows): {ThumbprintSha1}\n") +
        (TrustedByWindows ? L.T("Windows trusts this certificate.") : L.F($"Windows does not trust this certificate: {TrustProblem}"));
}

public sealed record RdpProbeResult(RdpProbeOutcome Outcome, string Message, uint SelectedProtocol = 0, RdpCertificateInfo? Certificate = null);

/// <summary>
/// Reads the TLS certificate of an RDP server before the Windows control connects.
/// With NLA, the control (mstscax.dll) does not hand the server key to its container (OnReceivedTSPublicKey is
/// not raised), so Setplecs obtains it by itself: X.224 negotiation requesting TLS/CredSSP
/// (MS-RDPBCGR 2.2.1.1/2.2.1.2), TLS handshake and close. No credentials or user data are sent.
/// </summary>
public static class RdpCertificateProbe
{
    /// <summary>Algorithm under which the fingerprint is recorded as trusted: SHA-256 of the public key (SubjectPublicKeyInfo).</summary>
    public const string TrustAlgorithm = "rdp-tls-spki-sha256";

    private const uint ProtocolSsl = 0x1, ProtocolHybrid = 0x2;

    public static async Task<RdpProbeResult> ProbeAsync(string host, int port, TimeSpan timeout, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            var net = tcp.GetStream();

            // TPKT (4) + X.224 Connection Request (7) + RDP_NEG_REQ (8): TLS and CredSSP.
            byte[] request =
            [
                0x03, 0x00, 0x00, 0x13,
                0x0E, 0xE0, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x01, 0x00, 0x08, 0x00, (byte)(ProtocolSsl | ProtocolHybrid), 0x00, 0x00, 0x00,
            ];
            await net.WriteAsync(request, cts.Token).ConfigureAwait(false);

            var tpkt = new byte[4];
            await net.ReadExactlyAsync(tpkt, cts.Token).ConfigureAwait(false);
            if (tpkt[0] != 0x03) return new(RdpProbeOutcome.ProtocolError, L.T("The service did not respond like a Remote Desktop server."));
            var length = BinaryPrimitives.ReadUInt16BigEndian(tpkt.AsSpan(2));
            if (length is < 11 or > 512) return new(RdpProbeOutcome.ProtocolError, L.T("Invalid RDP negotiation response."));
            var body = new byte[length - 4];
            await net.ReadExactlyAsync(body, cts.Token).ConfigureAwait(false);
            // X.224 Connection Confirm: LI, 0xD0, dst-ref(2), src-ref(2), class; then RDP_NEG_RSP or RDP_NEG_FAILURE.
            if ((body[1] & 0xF0) != 0xD0) return new(RdpProbeOutcome.ProtocolError, L.T("Invalid RDP negotiation response."));
            if (body.Length < 7 + 8)
                return new(RdpProbeOutcome.NoTls, L.T("The server only supports legacy RDP security, without TLS: its identity cannot be verified."));
            var neg = body.AsSpan(7);
            var value = BinaryPrimitives.ReadUInt32LittleEndian(neg[4..]);
            if (neg[0] == 0x03)
                return value == 2 // SSL_NOT_ALLOWED_BY_SERVER
                    ? new(RdpProbeOutcome.NoTls, L.T("The server only supports legacy RDP security, without TLS: its identity cannot be verified."))
                    : new(RdpProbeOutcome.NegotiationFailure, L.F($"The server rejected the security negotiation (code {value})."));
            if (neg[0] != 0x02) return new(RdpProbeOutcome.ProtocolError, L.T("Invalid RDP negotiation response."));
            if ((value & (ProtocolSsl | ProtocolHybrid)) == 0)
                return new(RdpProbeOutcome.NoTls, L.T("The server chose legacy RDP security, without TLS: its identity cannot be verified."), value);

            X509Certificate2? cert = null;
            SslPolicyErrors errors = SslPolicyErrors.None;
            X509ChainStatusFlags chainFlags = X509ChainStatusFlags.NoError;
            using var ssl = new SslStream(net, leaveInnerStreamOpen: false, (_, c, chain, e) =>
            {
                // Only observed: Setplecs decides whether to trust it later, with the user.
                if (c != null) cert = new X509Certificate2(c);
                errors = e;
                if (chain != null) foreach (var s in chain.ChainStatus) chainFlags |= s.Status;
                return true;
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.None, // whichever the system allows
            }, cts.Token).ConfigureAwait(false);
            if (cert is null) return new(RdpProbeOutcome.ProtocolError, L.T("The server did not present a certificate."), value);
            using (cert) return new(RdpProbeOutcome.Ok, L.T("Certificate read."), value, Describe(cert, errors, chainFlags));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(RdpProbeOutcome.Cancelled, "Cancelado.");
        }
        catch (OperationCanceledException)
        {
            return new(RdpProbeOutcome.Timeout, L.F($"No reply from {host}:{port} in {timeout.TotalSeconds:0} s."));
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => new(RdpProbeOutcome.DnsFailed, L.F($"Could not resolve “{host}”.")),
                SocketError.ConnectionRefused => new(RdpProbeOutcome.Refused, L.F($"{host}:{port} refused the connection (port closed).")),
                SocketError.TimedOut => new(RdpProbeOutcome.Timeout, L.F($"No reply from {host}:{port}.")),
                SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown => new(RdpProbeOutcome.Unreachable, L.F($"{host} is not reachable from this network.")),
                _ => new(RdpProbeOutcome.ProtocolError, L.F($"Network error: {ex.SocketErrorCode}.")),
            };
        }
        catch (Exception ex) when (ex is IOException or AuthenticationException or EndOfStreamException)
        {
            return new(RdpProbeOutcome.ProtocolError, L.F($"The TLS handshake with the server was not completed: {ex.Message}"));
        }
    }

    public static string SpkiFingerprint(X509Certificate2 cert) =>
        "SHA256:" + Convert.ToBase64String(SHA256.HashData(cert.PublicKey.ExportSubjectPublicKeyInfo())).TrimEnd('=');

    /// <summary>Certificate data to show and pin (also used by database connections).</summary>
    public static RdpCertificateInfo Describe(X509Certificate2 cert, SslPolicyErrors errors, X509ChainStatusFlags chain)
    {
        var oid = cert.PublicKey.Oid.Value;
        var (alg, bits) = oid switch
        {
            "1.2.840.113549.1.1.1" => ("RSA", cert.GetRSAPublicKey()?.KeySize ?? 0),
            "1.2.840.10045.2.1" => ("ECDSA", cert.GetECDsaPublicKey()?.KeySize ?? 0),
            _ => (cert.PublicKey.Oid.FriendlyName ?? oid ?? "?", 0),
        };
        string? problem = null;
        if (errors != SslPolicyErrors.None)
        {
            var parts = new List<string>();
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) parts.Add(L.T("the name does not match the destination"));
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
                parts.Add(chain.HasFlag(X509ChainStatusFlags.UntrustedRoot) || chain.HasFlag(X509ChainStatusFlags.PartialChain)
                    ? L.T("unrecognized issuer (self-signed or unknown CA)") : L.F($"invalid chain ({chain})"));
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) parts.Add(L.T("no certificate"));
            problem = string.Join("; ", parts);
        }
        return new RdpCertificateInfo(SpkiFingerprint(cert), alg, bits, cert.Thumbprint, cert.Subject, cert.Issuer,
            cert.NotBefore, cert.NotAfter, errors == SslPolicyErrors.None, problem);
    }
}

public sealed record RdpIdentityResult(bool Accept, SessionError Error, string Message, RdpCertificateInfo? Certificate = null,
    IReadOnlyList<TrustEntry>? Registered = null);

/// <summary>
/// Decides whether to continue with the RDP control, before asking for the password:
/// - certificate trusted by Windows (corporate PKI and correct name): continues without pinning;
/// - otherwise, pinning per space and destination as in SSH: the first time it asks, if it changes it blocks.
/// In any doubt (no TLS, negotiation error) it does not continue.
/// </summary>
public sealed class RdpServerIdentity(HostKeyVerifier verifier)
{
    public static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    public async Task<RdpIdentityResult> CheckAsync(ConnectTarget t, CancellationToken ct = default) =>
        Decide(t, await RdpCertificateProbe.ProbeAsync(t.Host, t.Port, ProbeTimeout, ct).ConfigureAwait(false), ct);

    public RdpIdentityResult Decide(ConnectTarget t, RdpProbeResult probe, CancellationToken ct = default)
    {
        var error = probe.Outcome switch
        {
            RdpProbeOutcome.Ok => SessionError.None,
            RdpProbeOutcome.DnsFailed => SessionError.DnsFailed,
            RdpProbeOutcome.Refused => SessionError.Refused,
            RdpProbeOutcome.Timeout => SessionError.Timeout,
            RdpProbeOutcome.Unreachable => SessionError.NetworkUnreachable,
            RdpProbeOutcome.Cancelled => SessionError.Cancelled,
            RdpProbeOutcome.NoTls or RdpProbeOutcome.NegotiationFailure => SessionError.CertificateRejected,
            _ => SessionError.ProtocolError,
        };
        if (error != SessionError.None || probe.Certificate is not { } c) return new(false, error, probe.Message);

        if (c.TrustedByWindows) return new(true, SessionError.None, L.T("Certificate trusted by Windows."), c);

        var check = verifier.Verify(t.SpaceId, Protocol.Rdp, t.Host, t.Port, t.Route, RdpCertificateProbe.TrustAlgorithm,
            c.KeyFingerprint, c.KeyLength, ct, c.Describe());
        return check.Outcome switch
        {
            HostKeyOutcome.Known or HostKeyOutcome.NewTrusted => new(true, SessionError.None, L.T("Server key verified."), c, check.Registered),
            HostKeyOutcome.Changed => new(false, SessionError.HostKeyChanged,
                L.T("The RDP server key has changed from the one registered in this space. The connection was stopped before asking for the password."), c, check.Registered),
            _ => new(false, SessionError.HostKeyRejected, L.T("The server was not trusted. No credentials were sent."), c, check.Registered),
        };
    }
}
