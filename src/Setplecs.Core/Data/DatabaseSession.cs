using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Setplecs.Core.Model;
using Setplecs.Core.Rdp;
using Setplecs.Core.Security;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Data;

public sealed class DbConnectException(SessionError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public SessionError Error { get; } = error;
}

/// <summary>Dependencies shared by the database sessions.</summary>
public sealed class DatabaseConnector(ISecretStore secrets, HostKeyVerifier verifier, IConnectInteraction ui, string certificateDir)
{
    /// <summary>Algorithm used to pin the fingerprint: SHA-256 of the public key of the server's TLS certificate.</summary>
    public const string TrustAlgorithm = "db-tls-spki-sha256";
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    internal ISecretStore Secrets => secrets;
    internal HostKeyVerifier Verifier => verifier;
    internal IConnectInteraction Ui => ui;
    /// <summary>Pinned public SQL Server certificates (SqlClient compares them with the one presented by the server).</summary>
    internal string CertificateDir => certificateDir;
}

/// <summary>
/// Connection to a database server (SQL Server, PostgreSQL or MySQL/MariaDB) for the query tab.
/// Verifies the TLS certificate before sending the password (Windows, or pinned per space as in RDP) and applies
/// read-only mode. The password typed when connecting stays only in memory, to switch databases without asking again.
/// </summary>
public sealed class DatabaseSession : IAsyncDisposable
{
    public ConnectTarget Target { get; }
    public DatabaseEngine Engine => Target.Db.Engine;
    public SessionState State { get; private set; } = SessionState.Idle;
    public SessionError LastError { get; private set; }
    public string? LastMessage { get; private set; }
    public HostKeyCheck? LastCertificateCheck { get; private set; }
    public RdpCertificateInfo? LastCertificate { get; private set; }
    public string? ServerVersion { get; private set; }
    public string? CurrentDatabase { get; private set; }
    /// <summary>Read-only active. It is set when connecting from the profile and the environment; the user can change it.</summary>
    public bool ReadOnly { get; set; }
    public bool IsExecuting => _executing != 0;

    public event Action<DatabaseSession, SessionState, SessionError, string?>? StateChanged;

    private readonly DatabaseConnector _c;
    private DbConnection? _conn;
    private NpgsqlDataSource? _pgSource;
    private SessionSecret? _secret;
    private string? _pinnedCertPath;
    private readonly List<string> _messages = [];
    private int _executing;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DatabaseSession(DatabaseConnector connector, ConnectTarget target)
    {
        if (target.Protocol != Protocol.Database) throw new ArgumentException(L.T("The destination is not a database."), nameof(target));
        _c = connector;
        Target = target;
        ReadOnly = target.Db.EffectiveReadOnly(target.Environment);
        CurrentDatabase = string.IsNullOrWhiteSpace(target.Db.Database) ? null : target.Db.Database.Trim();
    }

    // ───────────── connection ─────────────

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        await CloseAsync(emit: false).ConfigureAwait(false);
        LastCertificateCheck = null;
        LastCertificate = null;
        try
        {
            Set(SessionState.Connecting, SessionError.None, null);
            var conn = await Task.Run(() => OpenAsync(CurrentDatabase, ct), ct).ConfigureAwait(false);
            _conn = conn;
            ServerVersion = conn.ServerVersion;
            CurrentDatabase = conn.Database;
            Set(SessionState.Connected, SessionError.None, null);
            return true;
        }
        catch (Exception ex)
        {
            // A certificate rejected or changed inside the driver arrives as a generic TLS error: the real reason is reported.
            var e = LastCertificateCheck switch
            {
                { Outcome: HostKeyOutcome.Changed } => new DbConnectException(SessionError.HostKeyChanged,
                    L.T("The server certificate has changed from the one registered in this space. The connection was stopped before sending the password."), ex),
                { Accept: false } => new DbConnectException(SessionError.HostKeyRejected, L.T("The server certificate was not trusted. No credentials were sent."), ex),
                _ => Classify(ex, ct),
            };
            Set(SessionState.Failed, e.Error, e.Message);
            return false;
        }
    }

    private async Task<DbConnection> OpenAsync(string? database, CancellationToken ct)
    {
        // The password is asked for after verifying the certificate: in SQL Server after the TLS probe; in PostgreSQL and
        // MySQL the drivers themselves ask for it when the server requests it, over the already verified TLS channel.
        Set(SessionState.Negotiating, SessionError.None, null);
        DbConnection conn = Engine switch
        {
            DatabaseEngine.SqlServer => await BuildSqlServerAsync(database, ct).ConfigureAwait(false),
            DatabaseEngine.PostgreSql => BuildPostgres(database, ct),
            _ => BuildMySql(database, ct),
        };
        try
        {
            await conn.OpenAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        if (conn is SqlConnection sql) sql.InfoMessage += (_, e) => { lock (_messages) _messages.Add(e.Message); };
        if (conn is NpgsqlConnection pg) pg.Notice += (_, e) => { lock (_messages) _messages.Add($"{e.Notice.Severity}: {e.Notice.MessageText}"); };
        return conn;
    }

    /// <summary>Password for the drivers that ask for it with a synchronous function (background thread, never the UI one).</summary>
    private string PasswordNow(CancellationToken ct)
    {
        Set(SessionState.Authenticating, SessionError.None, null);
        using var ss = ResolvePasswordAsync(previousFailed: false, ct).GetAwaiter().GetResult();
        return ss is null ? "" : Unsecure(ss);
    }

    /// <summary>Password according to the profile identity: store, the one from this tab, or ask. Null with Windows.</summary>
    private async Task<SecureString?> ResolvePasswordAsync(bool previousFailed, CancellationToken ct)
    {
        var t = Target;
        if (t.AuthMode == AuthMode.Windows)
        {
            if (Engine != DatabaseEngine.SqlServer) throw new DbConnectException(SessionError.InvalidInput, L.T("Windows authentication is only available for SQL Server."));
            return null;
        }
        if (string.IsNullOrWhiteSpace(t.UserName)) throw new DbConnectException(SessionError.InvalidInput, L.T("Enter the database user in the profile."));
        string? value = null;
        if (!previousFailed && _secret is { IsDisposed: false } kept) value = kept.Reveal();
        if (value is null && t.AuthMode == AuthMode.Password && t.CredentialId is { } cid)
            value = _c.Secrets.Read($"Setplecs/cred/{cid:N}");
        if (value is null)
        {
            value = await _c.Ui.AskSecretAsync(new SecretRequest(SecretKind.Password, t.Host, t.Port, t.UserName, null, previousFailed), ct).ConfigureAwait(false);
            if (value is null) throw new DbConnectException(SessionError.AuthCancelled, L.T("Authentication canceled by the user."));
            _secret?.Dispose();
            _secret = new SessionSecret(SecretKind.Password, value);
        }
        var ss = new SecureString();
        foreach (var ch in value) ss.AppendChar(ch);
        ss.MakeReadOnly();
        return ss;
    }

    private async Task<DbConnection> BuildSqlServerAsync(string? database, CancellationToken ct)
    {
        var t = Target;
        var s = t.Db;
        var instance = string.IsNullOrWhiteSpace(s.Instance) ? null : s.Instance.Trim();
        var csb = new SqlConnectionStringBuilder
        {
            DataSource = instance is null ? $"tcp:{t.Host},{t.Port}" : $"tcp:{t.Host}\\{instance}",
            ApplicationName = "Setplecs",
            ConnectTimeout = (int)DatabaseConnector.ConnectTimeout.TotalSeconds,
            CommandTimeout = s.CommandTimeoutSeconds,
            Pooling = false,
            PersistSecurityInfo = false,
            MultipleActiveResultSets = false,
        };
        if (!string.IsNullOrEmpty(database)) csb.InitialCatalog = database;
        if (t.AuthMode == AuthMode.Windows) csb.IntegratedSecurity = true;

        if (s.Tls == DatabaseTls.Disabled)
        {
            // Lab: the sign-in is still encrypted with the server's certificate, without verifying it.
            csb.Encrypt = SqlConnectionEncryptOption.Optional;
            csb.TrustServerCertificate = true;
        }
        else
        {
            var port = t.Port;
            if (instance != null)
                port = await SqlBrowser.ResolvePortAsync(t.Host, instance, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false)
                       ?? throw new DbConnectException(SessionError.Refused, L.F($"The SQL Browser service on {t.Host} did not provide the port of instance “{instance}” (UDP 1434 blocked or no such instance). Enter the port in the profile and leave the instance empty."));
            var probe = await TdsCertificateProbe.ProbeAsync(t.Host, port, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (probe.Outcome == TdsProbeOutcome.EncryptionNotSupported && s.Tls == DatabaseTls.Preferred)
            {
                csb.Encrypt = SqlConnectionEncryptOption.Optional;
            }
            else
            {
                if (probe.Outcome != TdsProbeOutcome.Ok || probe.Raw is null) throw ProbeError(probe);
                using var raw = probe.Raw;
                var info = probe.Certificate!;
                LastCertificate = info;
                csb.Encrypt = SqlConnectionEncryptOption.Mandatory;
                csb.TrustServerCertificate = false;
                if (!info.TrustedByWindows)
                {
                    VerifyPinned(info, ct);
                    // SqlClient does not accept a validation function of our own: it compares with the pinned certificate.
                    Directory.CreateDirectory(_c.CertificateDir);
                    var file = Path.Combine(_c.CertificateDir, $"{Convert.ToHexString(raw.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256))[..32]}.cer");
                    if (!File.Exists(file)) await File.WriteAllBytesAsync(file, raw.Export(X509ContentType.Cert), ct).ConfigureAwait(false);
                    _pinnedCertPath = file;
                    csb.ServerCertificate = file;
                }
            }
        }
        // Certificate already verified (or encryption deliberately off): now, the password.
        var password = await ResolvePasswordAsync(previousFailed: false, ct).ConfigureAwait(false);
        var conn = new SqlConnection(csb.ConnectionString);
        if (password != null) conn.Credential = new SqlCredential(t.UserName!, password);
        return conn;
    }

    private static DbConnectException ProbeError(TdsProbeResult p) => p.Outcome switch
    {
        TdsProbeOutcome.EncryptionNotSupported => new(SessionError.CertificateRejected,
            L.T("The server does not support encryption: it has no certificate configured. Configure one in SQL Server or, only in a lab, choose “No encryption” in the profile.")),
        TdsProbeOutcome.DnsFailed => new(SessionError.DnsFailed, p.Message),
        TdsProbeOutcome.Refused => new(SessionError.Refused, p.Message),
        TdsProbeOutcome.Timeout => new(SessionError.Timeout, p.Message),
        TdsProbeOutcome.Unreachable => new(SessionError.NetworkUnreachable, p.Message),
        TdsProbeOutcome.Cancelled => new(SessionError.Cancelled, p.Message),
        _ => new(SessionError.ProtocolError, p.Message),
    };

    private DbConnection BuildPostgres(string? database, CancellationToken ct)
    {
        if (Target.AuthMode == AuthMode.Windows) throw new DbConnectException(SessionError.InvalidInput, L.T("Windows authentication is only available for SQL Server."));
        var t = Target;
        var csb = new NpgsqlConnectionStringBuilder
        {
            Host = t.Host, Port = t.Port, Username = t.UserName,
            Database = string.IsNullOrEmpty(database) ? "postgres" : database,
            ApplicationName = "Setplecs",
            Timeout = (int)DatabaseConnector.ConnectTimeout.TotalSeconds,
            CommandTimeout = t.Db.CommandTimeoutSeconds,
            Pooling = false,
            PersistSecurityInfo = false,
            SslMode = t.Db.Tls switch { DatabaseTls.Disabled => SslMode.Disable, DatabaseTls.Preferred => SslMode.Prefer, _ => SslMode.Require },
        };
        var b = new NpgsqlDataSourceBuilder(csb.ConnectionString);
        if (t.Db.Tls != DatabaseTls.Disabled)
            b.UseSslClientAuthenticationOptionsCallback(o => o.RemoteCertificateValidationCallback = (_, cert, chain, errors) => ValidateTls(cert, chain, errors, ct));
        b.UsePasswordProvider(_ => PasswordNow(ct), async (_, c) =>
        {
            Set(SessionState.Authenticating, SessionError.None, null);
            using var ss = await ResolvePasswordAsync(previousFailed: false, c).ConfigureAwait(false);
            return ss is null ? "" : Unsecure(ss);
        });
        // The previous source is released by the caller once the connection has been replaced (the current one still belongs to it).
        _pgSource = b.Build();
        return _pgSource.CreateConnection();
    }

    private DbConnection BuildMySql(string? database, CancellationToken ct)
    {
        if (Target.AuthMode == AuthMode.Windows) throw new DbConnectException(SessionError.InvalidInput, L.T("Windows authentication is only available for SQL Server."));
        var t = Target;
        var csb = new MySqlConnectionStringBuilder
        {
            Server = t.Host, Port = (uint)t.Port, UserID = t.UserName,
            ApplicationName = "Setplecs",
            ConnectionTimeout = (uint)DatabaseConnector.ConnectTimeout.TotalSeconds,
            DefaultCommandTimeout = (uint)t.Db.CommandTimeoutSeconds,
            Pooling = false,
            PersistSecurityInfo = false,
            AllowPublicKeyRetrieval = false,
            AllowUserVariables = true,
            SslMode = t.Db.Tls switch { DatabaseTls.Disabled => MySqlSslMode.None, DatabaseTls.Preferred => MySqlSslMode.Preferred, _ => MySqlSslMode.Required },
        };
        if (!string.IsNullOrEmpty(database)) csb.Database = database;
        var conn = new MySqlConnection(csb.ConnectionString);
        if (t.Db.Tls != DatabaseTls.Disabled) conn.RemoteCertificateValidationCallback = (_, cert, chain, errors) => ValidateTls(cert, chain, errors, ct);
        conn.ProvidePasswordCallback = _ => PasswordNow(ct);
        return conn;
    }

    private static string Unsecure(SecureString s) => new System.Net.NetworkCredential("", s).Password;

    /// <summary>Certificate trusted by Windows (correct name and chain), or pinned in this space.</summary>
    private bool ValidateTls(X509Certificate? cert, X509Chain? chain, SslPolicyErrors errors, CancellationToken ct)
    {
        if (cert is null) return false;
        using var c2 = new X509Certificate2(cert);
        var flags = X509ChainStatusFlags.NoError;
        if (chain != null) foreach (var st in chain.ChainStatus) flags |= st.Status;
        var info = RdpCertificateProbe.Describe(c2, errors, flags);
        LastCertificate = info;
        if (errors == SslPolicyErrors.None) return true;
        try { VerifyPinned(info, ct); return true; }
        catch (DbConnectException) { return false; }
    }

    private void VerifyPinned(RdpCertificateInfo info, CancellationToken ct)
    {
        var t = Target;
        var check = _c.Verifier.Verify(t.SpaceId, Protocol.Database, t.Host, t.Port, t.Route, DatabaseConnector.TrustAlgorithm,
            info.KeyFingerprint, info.KeyLength, ct, info.Describe());
        LastCertificateCheck = check;
        if (check.Outcome == HostKeyOutcome.Changed)
            throw new DbConnectException(SessionError.HostKeyChanged, L.T("The server certificate has changed from the one registered in this space. The connection was stopped before sending the password."));
        if (!check.Accept)
            throw new DbConnectException(SessionError.HostKeyRejected, L.T("The server certificate was not trusted. No credentials were sent."));
    }

    // ───────────── queries ─────────────

    /// <summary>
    /// Runs the text. In read-only mode: it is rejected if it contains write statements, and it runs in a transaction that
    /// is always rolled back (read-only for the server in PostgreSQL and MySQL).
    /// </summary>
    public async Task<DbExecution> ExecuteAsync(string sql, CancellationToken ct)
    {
        if (_conn is null || State != SessionState.Connected) throw new DbConnectException(SessionError.ConnectionLost, L.T("There is no connection to the server."));
        if (ReadOnly && SqlScript.FirstBlockedKeyword(sql) is { } kw)
            throw new DbConnectException(SessionError.InvalidInput, L.F($"Read-only mode: “{kw}” may modify data or the server. Turn off “Read-only” in the toolbar if you really want to run it."));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        Interlocked.Exchange(ref _executing, 1);
        lock (_messages) _messages.Clear();
        var sw = Stopwatch.StartNew();
        var sets = new List<DbResultSet>();
        var affected = 0;
        DbTransaction? tx = null;
        try
        {
            if (ReadOnly) tx = await BeginReadOnlyAsync(_conn, ct).ConfigureAwait(false);
            foreach (var batch in SqlScript.SplitBatches(sql, Engine))
            {
                await using var cmd = _conn.CreateCommand();
                cmd.CommandText = batch;
                cmd.CommandTimeout = Target.Db.CommandTimeoutSeconds;
                cmd.Transaction = tx;
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                do
                {
                    if (r.FieldCount > 0) sets.Add(await ReadSetAsync(r, Target.Db.MaxRows, ct).ConfigureAwait(false));
                } while (await r.NextResultAsync(ct).ConfigureAwait(false));
                if (r.RecordsAffected > 0) affected += r.RecordsAffected;
            }
            if (tx != null) await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            List<string> msgs;
            lock (_messages) msgs = [.. _messages];
            if (_conn.Database is { Length: > 0 } db) CurrentDatabase = db;
            return new DbExecution(sets, affected, sw.Elapsed, msgs, tx != null);
        }
        catch (Exception ex)
        {
            if (tx != null) { try { await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false); } catch { } }
            var e = Classify(ex, ct);
            if (_conn.State is ConnectionState.Broken or ConnectionState.Closed)
            {
                await CloseAsync(emit: false).ConfigureAwait(false);
                Set(SessionState.Disconnected, SessionError.ConnectionLost, L.T("The connection to the database server was lost."));
            }
            throw e;
        }
        finally
        {
            if (tx != null) await tx.DisposeAsync().ConfigureAwait(false);
            Interlocked.Exchange(ref _executing, 0);
            _gate.Release();
        }
    }

    private async Task<DbTransaction> BeginReadOnlyAsync(DbConnection conn, CancellationToken ct)
    {
        var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        var set = Engine switch
        {
            DatabaseEngine.PostgreSql => "SET TRANSACTION READ ONLY",
            _ => null,
        };
        if (Engine == DatabaseEngine.MySql)
        {
            // MySQL does not allow changing the mode once started: it is closed and opened again as read-only.
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            await tx.DisposeAsync().ConfigureAwait(false);
            await using (var c = conn.CreateCommand()) { c.CommandText = "SET SESSION TRANSACTION READ ONLY"; await c.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
            tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
        }
        if (set != null)
        {
            await using var c = conn.CreateCommand();
            c.CommandText = set;
            c.Transaction = tx;
            await c.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        return tx;
    }

    private static async Task<DbResultSet> ReadSetAsync(DbDataReader r, int maxRows, CancellationToken ct)
    {
        var cols = new List<DbColumn>(r.FieldCount);
        for (var i = 0; i < r.FieldCount; i++)
        {
            var name = r.GetName(i);
            cols.Add(new DbColumn(string.IsNullOrEmpty(name) ? L.F($"(column {i + 1})") : name, SafeTypeName(r, i)));
        }
        var rows = new List<string?[]>();
        var truncated = false;
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            if (rows.Count >= maxRows) { truncated = true; break; }
            var row = new string?[r.FieldCount];
            for (var i = 0; i < r.FieldCount; i++)
            {
                object? v;
                try { v = r.IsDBNull(i) ? null : r.GetValue(i); }
                catch (Exception ex) when (ex is InvalidCastException or OverflowException or NotSupportedException) { v = $"‹{ex.GetType().Name}›"; }
                row[i] = DbValueFormatter.Format(v);
            }
            rows.Add(row);
        }
        return new DbResultSet(cols, rows, truncated);
    }

    private static string SafeTypeName(DbDataReader r, int i) { try { return r.GetDataTypeName(i); } catch { return ""; } }

    // ───────────── browser ─────────────

    public async Task<IReadOnlyList<string>> ListDatabasesAsync(CancellationToken ct = default)
    {
        var sql = Engine switch
        {
            DatabaseEngine.SqlServer => "SELECT name FROM sys.databases WHERE state = 0 AND HAS_DBACCESS(name) = 1 ORDER BY name",
            DatabaseEngine.PostgreSql => "SELECT datname FROM pg_database WHERE NOT datistemplate AND datallowconn ORDER BY 1",
            _ => "SELECT SCHEMA_NAME FROM information_schema.SCHEMATA ORDER BY 1",
        };
        var rows = await QueryAsync(sql, null, ct).ConfigureAwait(false);
        return rows.Select(r => r[0] ?? "").Where(s => s.Length > 0).ToList();
    }

    public async Task<IReadOnlyList<DbObject>> ListObjectsAsync(CancellationToken ct = default)
    {
        var sql = Engine switch
        {
            DatabaseEngine.SqlServer => "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES ORDER BY TABLE_SCHEMA, TABLE_NAME",
            DatabaseEngine.PostgreSql => "SELECT table_schema, table_name, table_type FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog','information_schema') ORDER BY 1, 2",
            _ => "SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() ORDER BY 2",
        };
        var rows = await QueryAsync(sql, null, ct).ConfigureAwait(false);
        return rows.Select(r => new DbObject(Engine == DatabaseEngine.MySql ? "" : r[0] ?? "", r[1] ?? "", (r[2] ?? "").Contains("VIEW", StringComparison.OrdinalIgnoreCase))).ToList();
    }

    public async Task<IReadOnlyList<DbColumnInfo>> ListColumnsAsync(DbObject o, CancellationToken ct = default)
    {
        var sql = Engine switch
        {
            DatabaseEngine.SqlServer => "SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE, CHARACTER_MAXIMUM_LENGTH FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t ORDER BY ORDINAL_POSITION",
            DatabaseEngine.PostgreSql => "SELECT column_name, data_type, is_nullable, character_maximum_length FROM information_schema.columns WHERE table_schema = @s AND table_name = @t ORDER BY ordinal_position",
            _ => "SELECT COLUMN_NAME, COLUMN_TYPE, IS_NULLABLE, NULL FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @t ORDER BY ORDINAL_POSITION",
        };
        var rows = await QueryAsync(sql, [("@s", o.Schema), ("@t", o.Name)], ct).ConfigureAwait(false);
        return rows.Select(r =>
        {
            var type = r[1] ?? "";
            if (r[3] is { } len && len != "-1" && Engine != DatabaseEngine.MySql) type += $"({len})";
            else if (r[3] == "-1") type += "(max)";
            return new DbColumnInfo(r[0] ?? "", type, string.Equals(r[2], "YES", StringComparison.OrdinalIgnoreCase));
        }).ToList();
    }

    /// <summary>Query text to see the first rows of a table, with the identifiers properly quoted.</summary>
    public string PreviewQuery(DbObject o, int rows = 100) => Engine switch
    {
        DatabaseEngine.SqlServer => $"SELECT TOP ({rows}) * FROM {QuoteSqlServer(o.Schema)}.{QuoteSqlServer(o.Name)};",
        DatabaseEngine.PostgreSql => $"SELECT * FROM {QuotePg(o.Schema)}.{QuotePg(o.Name)} LIMIT {rows};",
        _ => $"SELECT * FROM {QuoteMy(o.Name)} LIMIT {rows};",
    };

    internal static string QuoteSqlServer(string id) => "[" + id.Replace("]", "]]") + "]";
    internal static string QuotePg(string id) => "\"" + id.Replace("\"", "\"\"") + "\"";
    internal static string QuoteMy(string id) => "`" + id.Replace("`", "``") + "`";

    /// <summary>Switches database. In PostgreSQL it opens a new connection (without asking for the password again).</summary>
    public async Task ChangeDatabaseAsync(string database, CancellationToken ct = default)
    {
        if (_conn is null) return;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Engine == DatabaseEngine.PostgreSql)
            {
                var oldSource = _pgSource;
                DbConnection conn;
                _reopening = true;
                try { conn = await Task.Run(() => OpenAsync(database, ct), ct).ConfigureAwait(false); }
                catch
                {
                    if (!ReferenceEquals(_pgSource, oldSource)) { _pgSource?.Dispose(); _pgSource = oldSource; }
                    throw;
                }
                finally { _reopening = false; }
                await _conn.DisposeAsync().ConfigureAwait(false);
                _conn = conn;
                if (oldSource != null && !ReferenceEquals(oldSource, _pgSource)) await oldSource.DisposeAsync().ConfigureAwait(false);
            }
            else await _conn.ChangeDatabaseAsync(database, ct).ConfigureAwait(false);
            CurrentDatabase = _conn.Database;
        }
        catch (Exception ex) { throw Classify(ex, ct); }
        finally { _gate.Release(); }
    }

    private async Task<List<string?[]>> QueryAsync(string sql, (string, string)[]? args, CancellationToken ct)
    {
        if (_conn is null) throw new DbConnectException(SessionError.ConnectionLost, L.T("There is no connection to the server."));
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = Target.Db.CommandTimeoutSeconds;
            foreach (var (n, v) in args ?? [])
            {
                if (!sql.Contains(n, StringComparison.Ordinal)) continue;
                var p = cmd.CreateParameter();
                p.ParameterName = n;
                p.Value = v;
                cmd.Parameters.Add(p);
            }
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var set = await ReadSetAsync(r, 100_000, ct).ConfigureAwait(false);
            return set.Rows.ToList();
        }
        catch (Exception ex) { throw Classify(ex, ct); }
        finally { _gate.Release(); }
    }

    // ───────────── errors and closing ─────────────

    public static DbConnectException Classify(Exception ex, CancellationToken ct)
    {
        for (var i = ex; i != null; i = i.InnerException) if (i is DbConnectException d) return d;
        if (ex is OperationCanceledException || ct.IsCancellationRequested) return new(SessionError.Cancelled, L.T("Query canceled."), ex);
        switch (ex)
        {
            case SqlException s when s.Number is 18456 or 18452 or 18470 or 18486 or 18487 or 18488:
                return new(SessionError.AuthRejected, L.F($"User or password rejected by SQL Server. {s.Message}"), ex);
            case SqlException { Number: -2 } s:
                return new(SessionError.Timeout, L.T("Timed out. ") + s.Message, ex);
            case SqlException s when s.Number is 53 or 40 or 2 or -1 or 10060 or 10061 or 11001:
                return new(SessionError.Refused, L.F($"Could not connect to SQL Server: {s.Message}"), ex);
            case SqlException s when s.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase):
                return new(SessionError.CertificateRejected, L.F($"The server certificate is not valid. {s.Message}"), ex);
            case SqlException s:
                return new(SessionError.DatabaseError, L.F($"Error {s.Number} (line {s.LineNumber}): {s.Message}"), ex);
            case PostgresException p when p.SqlState is "28P01" or "28000":
                return new(SessionError.AuthRejected, L.F($"User or password rejected by PostgreSQL. {p.MessageText}"), ex);
            case PostgresException p:
                return new(SessionError.DatabaseError, $"{p.SqlState}: {p.MessageText}" + (p.Position > 0 ? L.F($" (position {p.Position})") : "") + (string.IsNullOrEmpty(p.Hint) ? "" : L.F($"\nHint: {p.Hint}")), ex);
            case MySqlException m when m.ErrorCode is MySqlErrorCode.AccessDenied:
                return new(SessionError.AuthRejected, L.F($"User or password rejected by MySQL. {m.Message}"), ex);
            case MySqlException m when m.ErrorCode == MySqlErrorCode.UnableToConnectToHost && m.InnerException is not SocketException:
                return new(SessionError.Refused, L.F($"Could not connect to the MySQL server. {m.Message}"), ex);
            case MySqlException m when m.InnerException is null or MySqlException:
                return new(SessionError.DatabaseError, $"Error {m.Number}: {m.Message}", ex);
        }
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is AuthenticationException) return new(SessionError.CertificateRejected, L.T("TLS encryption with the server could not be established: certificate rejected or not valid."), ex);
            if (e is SocketException se)
                return se.SocketErrorCode switch
                {
                    SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => new(SessionError.DnsFailed, L.T("The server name could not be resolved."), ex),
                    SocketError.ConnectionRefused => new(SessionError.Refused, L.T("The server refused the connection on that port."), ex),
                    SocketError.TimedOut => new(SessionError.Timeout, L.T("Timed out connecting to the server."), ex),
                    SocketError.NetworkUnreachable or SocketError.HostUnreachable => new(SessionError.NetworkUnreachable, L.T("Network or device unreachable."), ex),
                    _ => new(SessionError.Other, L.F($"Network error: {se.SocketErrorCode}."), ex),
                };
            if (e is TimeoutException) return new(SessionError.Timeout, L.T("Timed out."), ex);
        }
        return new(SessionError.Other, ex.Message, ex);
    }

    public Task DisconnectAsync() => CloseAsync(emit: true);

    private async Task CloseAsync(bool emit)
    {
        var conn = _conn;
        _conn = null;
        if (conn != null) { try { await conn.DisposeAsync().ConfigureAwait(false); } catch { } }
        if (_pgSource != null) { await _pgSource.DisposeAsync().ConfigureAwait(false); _pgSource = null; }
        if (conn != null && emit) Set(SessionState.Disconnected, SessionError.ClosedByUser, L.T("Connection closed."));
    }

    private volatile bool _reopening;

    private void Set(SessionState s, SessionError e, string? m)
    {
        // When reopening to switch database the session is still connected: the intermediate phases are not raised.
        if (_reopening && s is SessionState.Negotiating or SessionState.Authenticating) return;
        State = s; LastError = e; LastMessage = m;
        StateChanged?.Invoke(this, s, e, m);
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync(emit: false).ConfigureAwait(false);
        _secret?.Dispose();
        _secret = null;
        _gate.Dispose();
    }
}

/// <summary>SQL Browser service (UDP 1434): TCP port of a named instance.</summary>
public static class SqlBrowser
{
    public static async Task<int?> ResolvePortAsync(string host, string instance, TimeSpan timeout, CancellationToken ct)
    {
        using var udp = new UdpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var req = new byte[1 + instance.Length + 1];
            req[0] = 0x04; // CLNT_UCAST_INST
            System.Text.Encoding.ASCII.GetBytes(instance, 0, instance.Length, req, 1);
            await udp.SendAsync(req, host, 1434, cts.Token).ConfigureAwait(false);
            var res = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
            return ParsePort(res.Buffer);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException) { return null; }
    }

    /// <summary>SVR_RESP reply: “ServerName;X;InstanceName;Y;...;tcp;1433;...”.</summary>
    internal static int? ParsePort(byte[] buffer)
    {
        if (buffer.Length < 4 || buffer[0] != 0x05) return null;
        var text = System.Text.Encoding.ASCII.GetString(buffer, 3, buffer.Length - 3);
        var parts = text.Split(';');
        for (var i = 0; i + 1 < parts.Length; i++)
            if (parts[i].Equals("tcp", StringComparison.OrdinalIgnoreCase) && int.TryParse(parts[i + 1], out var p) && p is > 0 and < 65536) return p;
        return null;
    }
}
