using System.Net.Sockets;
using Renci.SshNet;
using Renci.SshNet.Common;
using Setplecs.Core.Model;
using Setplecs.Core.Security;
using Setplecs.Core.Sessions;

namespace Setplecs.Core.Ssh;

/// <summary>Context of an attempt: keeps what was observed to classify the result.</summary>
public sealed class SshAttemptContext
{
    public Guid AttemptId { get; } = Guid.NewGuid();
    public HostKeyCheck? HostKey { get; internal set; }
    public bool AuthCancelled { get; internal set; }
    public bool TransportEstablished { get; internal set; }
    public string? ServerIdentification { get; internal set; }
    public Action<SessionState>? OnPhase { get; init; }
    /// <summary>Secret from an already open session of the same tab: used instead of asking (SFTP after the terminal).</summary>
    public SessionSecret? Reuse { get; init; }
    /// <summary>Password or passphrase that the user typed in this attempt (to reuse it in the same tab).</summary>
    public SessionSecret? Typed { get; internal set; }
    internal void Phase(SessionState s) => OnPhase?.Invoke(s);
}

public sealed class SshConnectException(SessionError error, string message, Exception? inner = null, HostKeyCheck? hostKey = null)
    : Exception(message, inner)
{
    public SessionError Error { get; } = error;
    public HostKeyCheck? HostKey { get; } = hostKey;
}

/// <summary>
/// Builds SSH.NET SSH/SFTP clients from a <see cref="ConnectTarget"/> snapshot,
/// resolving secrets from the native store or asking the user, and applying identity verification.
/// </summary>
public sealed class SshConnector(ISecretStore secrets, HostKeyVerifier verifier, IConnectInteraction ui)
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>
    /// Time allowed when something must be asked of the user during the connection (password or challenge): the SSH.NET
    /// timeout keeps running while asking, so it is extended to give time to type.
    /// </summary>
    public static readonly TimeSpan PromptTimeout = TimeSpan.FromSeconds(30);
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(15);

    public SshClient CreateSshClient(ConnectTarget t, SshAttemptContext ctx, CancellationToken ct)
    {
        var ci = BuildConnectionInfo(t, ctx, ct, out var hook);
        var client = new SshClient(ci) { KeepAliveInterval = KeepAlive };
        hook(client);
        return client;
    }

    public SftpClient CreateSftpClient(ConnectTarget t, SshAttemptContext ctx, CancellationToken ct)
    {
        var ci = BuildConnectionInfo(t, ctx, ct, out var hook);
        var client = new SftpClient(ci) { KeepAliveInterval = KeepAlive, OperationTimeout = TimeSpan.FromSeconds(60) };
        hook(client);
        return client;
    }

    /// <summary>Connects with error classification. Must be called off the UI thread.</summary>
    public static async Task ConnectAsync(BaseClient client, ConnectTarget t, SshAttemptContext ctx, CancellationToken ct)
    {
        ctx.Phase(SessionState.Connecting);
        try
        {
            await client.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw Classify(ex, t, ctx, ct);
        }
    }

    public static SshConnectException Classify(Exception ex, ConnectTarget t, SshAttemptContext ctx, CancellationToken ct)
    {
        if (ex is SshConnectException sce) return sce;
        if (ctx.HostKey is { Outcome: HostKeyOutcome.Changed } hk)
            return new SshConnectException(SessionError.HostKeyChanged, L.T("The server key has changed from the registered one."), ex, hk);
        if (ctx.HostKey is { Outcome: HostKeyOutcome.Rejected } hr)
            return new SshConnectException(SessionError.HostKeyRejected, L.T("The server's identity was not trusted."), ex, hr);
        if (ex is OperationCanceledException || ct.IsCancellationRequested)
            return new SshConnectException(SessionError.Cancelled, L.T("Connection canceled."), ex);
        if (ex is SshAuthenticationException)
            return ctx.AuthCancelled
                ? new SshConnectException(SessionError.AuthCancelled, L.T("Authentication canceled by the user."), ex)
                : new SshConnectException(SessionError.AuthRejected, L.T("Authentication rejected by the server."), ex);
        if (ex is SshPassPhraseNullOrEmptyException)
            return new SshConnectException(SessionError.KeyPassphrase, L.T("The private key needs its passphrase."), ex);
        if (ex is SocketException se)
            return se.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain =>
                    new SshConnectException(SessionError.DnsFailed, L.F($"Could not resolve “{t.Host}”."), ex),
                SocketError.ConnectionRefused =>
                    new SshConnectException(SessionError.Refused, L.F($"{t.Endpoint} refused the TCP connection."), ex),
                SocketError.TimedOut =>
                    new SshConnectException(SessionError.Timeout, L.F($"Timed out connecting to {t.Endpoint}."), ex),
                SocketError.NetworkUnreachable or SocketError.HostUnreachable =>
                    new SshConnectException(SessionError.NetworkUnreachable, L.F($"Network or device unreachable: {t.Endpoint}."), ex),
                _ => new SshConnectException(SessionError.Other, L.F($"Network error: {se.SocketErrorCode}."), ex),
            };
        if (ex is SshOperationTimeoutException)
            return new SshConnectException(SessionError.Timeout,
                ctx.TransportEstablished ? L.T("The server did not complete the negotiation in time.") : L.F($"Timed out connecting to {t.Endpoint}."), ex);
        if (ex is SshConnectionException { DisconnectReason: Renci.SshNet.Messages.Transport.DisconnectReason.HostKeyNotVerifiable })
            return new SshConnectException(SessionError.HostKeyRejected, L.T("The server's identity was not trusted."), ex);
        if (ex is SshConnectionException)
            return new SshConnectException(SessionError.ProtocolError, L.T("The server closed the connection during the SSH negotiation."), ex);
        if (ex is SshException && ex.Message.Contains("passphrase", StringComparison.OrdinalIgnoreCase))
            return new SshConnectException(SessionError.KeyPassphrase, L.T("Wrong passphrase for the private key."), ex);
        if (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
            return new SshConnectException(SessionError.KeyFileError, L.T("The private key file could not be read."), ex);
        return new SshConnectException(SessionError.Other, ex.Message, ex);
    }

    private ConnectionInfo BuildConnectionInfo(ConnectTarget t, SshAttemptContext ctx, CancellationToken ct, out Action<BaseClient> hook)
    {
        if (string.IsNullOrWhiteSpace(t.UserName))
            throw new SshConnectException(SessionError.InvalidInput, L.T("The SSH user is missing."));

        string? knownPassword = null;
        var methods = new List<AuthenticationMethod>();
        var lazyPasswordIndex = -1;

        switch (t.AuthMode)
        {
            case AuthMode.Password:
                knownPassword = ReadCredentialSecret(t);
                if (knownPassword is null) lazyPasswordIndex = 0; // credential without a secret: ask after verifying identity
                methods.Add(new PasswordAuthenticationMethod(t.UserName, knownPassword ?? ""));
                break;
            case AuthMode.Ask:
                lazyPasswordIndex = 0;
                methods.Add(new PasswordAuthenticationMethod(t.UserName, ""));
                break;
            case AuthMode.PrivateKey:
                methods.Add(new PrivateKeyAuthenticationMethod(t.UserName, LoadPrivateKey(t, ctx, ct)));
                break;
            case AuthMode.Interactive:
                break;
        }

        var kbd = new KeyboardInteractiveAuthenticationMethod(t.UserName);
        var autoAnswered = false;
        kbd.AuthenticationPrompt += (_, e) =>
        {
            ctx.Phase(SessionState.Authenticating);
            // A single password prompt without echo is answered with the already known password (only once).
            if (!autoAnswered && knownPassword != null && e.Prompts.Count() == 1)
            {
                var p0 = e.Prompts.First();
                if (!p0.IsEchoed && LooksLikePassword(p0.Request))
                {
                    p0.Response = knownPassword;
                    autoAnswered = true;
                    return;
                }
            }
            var q = new ChallengePrompt(t.Host, t.Port, t.UserName, e.Instruction ?? "",
                e.Prompts.Select(p => new ChallengeQuestion(p.Request, p.IsEchoed)).ToList());
            var answers = ui.AnswerChallengeAsync(q, ct).GetAwaiter().GetResult();
            var i = 0;
            foreach (var p in e.Prompts)
            {
                if (answers is null) { ctx.AuthCancelled = true; p.Response = ""; }
                else p.Response = i < answers.Count ? answers[i] : "";
                i++;
            }
        };
        methods.Add(kbd);

        var methodArray = methods.ToArray();
        // If something has to be typed (password not saved, or interactive challenge), 30 s; if not, the normal timeout.
        var mayPrompt = lazyPasswordIndex >= 0 || t.AuthMode == AuthMode.Interactive;
        var ci = new ConnectionInfo(t.Host, t.Port, t.UserName, methodArray) { Timeout = mayPrompt && PromptTimeout > ConnectTimeout ? PromptTimeout : ConnectTimeout };

        hook = client =>
        {
            client.ServerIdentificationReceived += (_, e) =>
            {
                ctx.TransportEstablished = true;
                ctx.ServerIdentification = e.SshIdentification?.ToString();
                ctx.Phase(SessionState.Negotiating);
            };
            client.HostKeyReceived += (_, e) =>
            {
                var check = verifier.Verify(t.SpaceId, Protocol.Ssh, t.Host, t.Port, t.Route,
                    e.HostKeyName, HostKeyVerifier.FormatSha256(e.FingerPrintSHA256), e.KeyLength, ct);
                ctx.HostKey = check;
                e.CanTrust = check.Accept;
                if (!check.Accept) return;

                ctx.Phase(SessionState.Authenticating);
                // Deferred password: asked for only after verifying the server's identity.
                if (lazyPasswordIndex >= 0)
                {
                    var pwd = ctx.Reuse is { Kind: SecretKind.Password } reuse ? reuse.Reveal() : null;
                    if (pwd is null)
                    {
                        pwd = ui.AskSecretAsync(new SecretRequest(SecretKind.Password, t.Host, t.Port, t.UserName, null, false), ct)
                            .GetAwaiter().GetResult();
                        if (pwd is null) { ctx.AuthCancelled = true; return; }
                        ctx.Typed = new SessionSecret(SecretKind.Password, pwd);
                    }
                    knownPassword = pwd;
                    // ConnectionInfo keeps the array it receives; we replace the provisional method with the real one.
                    var list = ci.AuthenticationMethods;
                    if (list.Count > lazyPasswordIndex && list[lazyPasswordIndex] is PasswordAuthenticationMethod)
                        list[lazyPasswordIndex] = new PasswordAuthenticationMethod(t.UserName!, pwd);
                }
            };
        };
        return ci;
    }

    /// <summary>
    /// SSH.NET has no type of its own for “wrong passphrase”: depending on the key format it reports
    /// “check bytes do not match” (OpenSSH), “passphrase” or a cryptographic padding error (PEM).
    /// </summary>
    private static bool IsWrongPassphrase(Exception ex) =>
        ex is System.Security.Cryptography.CryptographicException
        || ex is SshException && (ex.Message.Contains("passphrase", StringComparison.OrdinalIgnoreCase)
                                  || ex.Message.Contains("check bytes", StringComparison.OrdinalIgnoreCase)
                                  || ex.Message.Contains("padding", StringComparison.OrdinalIgnoreCase));

    private static bool LooksLikePassword(string request)
    {
        var r = request.ToLowerInvariant();
        return r.Contains("password") || r.Contains("contraseña") || r.Contains("passwort") || r.Contains("mot de passe");
    }

    private string? ReadCredentialSecret(ConnectTarget t) =>
        t.CredentialId is { } id ? secrets.Read(new Credential { Id = id }.SecretRef) : null;

    private PrivateKeyFile LoadPrivateKey(ConnectTarget t, SshAttemptContext ctx, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(t.KeyPath))
            throw new SshConnectException(SessionError.KeyFileError, L.T("The profile uses a private key but does not specify the file."));
        if (!File.Exists(t.KeyPath))
            throw new SshConnectException(SessionError.KeyFileError, L.F($"Key file not found: {t.KeyPath}"));

        var stored = ReadCredentialSecret(t);
        try
        {
            return stored is null ? new PrivateKeyFile(t.KeyPath) : new PrivateKeyFile(t.KeyPath, stored);
        }
        catch (SshPassPhraseNullOrEmptyException) { }
        catch (Exception ex) when (stored != null && IsWrongPassphrase(ex)) { }
        catch (Exception ex)
        {
            throw new SshConnectException(SessionError.KeyFileError, L.T("The private key file could not be read."), ex);
        }

        // Passphrase already typed in this tab (open terminal): tried before asking again.
        if (ctx.Reuse is { Kind: SecretKind.KeyPassphrase } reuse && reuse.Reveal() is { } reused)
        {
            try { return new PrivateKeyFile(t.KeyPath, reused); }
            catch (Exception ex) when (ex is SshPassPhraseNullOrEmptyException || IsWrongPassphrase(ex)) { }
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var pass = ui.AskSecretAsync(new SecretRequest(SecretKind.KeyPassphrase, t.Host, t.Port, t.UserName, t.KeyPath, attempt > 0 || stored != null), ct)
                .GetAwaiter().GetResult();
            if (pass is null) throw new SshConnectException(SessionError.AuthCancelled, L.T("Passphrase canceled by the user."));
            try
            {
                var key = new PrivateKeyFile(t.KeyPath, pass);
                ctx.Typed = new SessionSecret(SecretKind.KeyPassphrase, pass);
                return key;
            }
            catch (Exception ex) when (ex is SshPassPhraseNullOrEmptyException || IsWrongPassphrase(ex)) { }
        }
        throw new SshConnectException(SessionError.KeyPassphrase, L.T("Wrong passphrase for the private key."));
    }
}
