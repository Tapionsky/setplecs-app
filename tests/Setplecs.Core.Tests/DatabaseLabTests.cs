using System.Net.Sockets;
using Setplecs.Core.Data;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

/// <summary>
/// Real lab servers with a self-signed TLS certificate. Skipped if they do not answer.
/// PostgreSQL at SETPLECS_PG_LAB (127.0.0.1:55432 by default) and MySQL/MariaDB at SETPLECS_MYSQL_LAB (127.0.0.1:53306),
/// with the “erp” database, the “customers” table and the “v_customers” view, and the user setplecs / SetplecsDb-2026.
/// </summary>
public static class DbLab
{
    public const string User = "setplecs";
    public const string Password = "SetplecsDb-2026";

    public static (string Host, int Port) Pg => Parse("SETPLECS_PG_LAB", 55432);
    public static (string Host, int Port) My => Parse("SETPLECS_MYSQL_LAB", 53306);

    private static (string, int) Parse(string env, int port)
    {
        var v = Environment.GetEnvironmentVariable(env);
        if (string.IsNullOrEmpty(v)) return ("127.0.0.1", port);
        var i = v.LastIndexOf(':');
        return i > 0 ? (v[..i], int.Parse(v[(i + 1)..])) : (v, port);
    }

    public static void Require(DatabaseEngine e)
    {
        var (h, p) = e == DatabaseEngine.PostgreSql ? Pg : My;
        bool up;
        try { using var c = new TcpClient(); up = c.ConnectAsync(h, p).Wait(1000) && c.Connected; } catch { up = false; }
        Assert.SkipUnless(up, $"Lab server for {DatabaseSettings.EngineName(e)} not available at {h}:{p}.");
    }
}

public sealed class DatabaseLabTests
{
    private static ConnectTarget Target(TestEnv env, DatabaseEngine e, DatabaseTls tls = DatabaseTls.Required, bool? readOnly = null,
        string? db = "erp", int maxRows = 1000, string environment = "Lab")
    {
        var (h, p) = e == DatabaseEngine.PostgreSql ? DbLab.Pg : DbLab.My;
        return new ConnectTarget
        {
            SpaceId = env.Space.Id, DisplayName = "bd-lab", Environment = environment, Protocol = Protocol.Database, Host = h, Port = p,
            UserName = DbLab.User, AuthMode = AuthMode.Ask,
            Db = new DatabaseSettings { Engine = e, Database = db, Tls = tls, ReadOnly = readOnly, MaxRows = maxRows },
        };
    }

    private static DatabaseConnector Connector(TestEnv env) =>
        new(env.Secrets, new HostKeyVerifier(env.Trust, env.Ui, _ => "Tests"), env.Ui, Path.Combine(env.Dir, "certs"));

    public static TheoryData<DatabaseEngine> Engines => [DatabaseEngine.PostgreSql, DatabaseEngine.MySql];

    [Theory, MemberData(nameof(Engines))]
    public async Task SelfSignedCertificate_AskedOnce_ThenKnown(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using (var s = new DatabaseSession(Connector(env), Target(env, e)))
        {
            Assert.True(await s.ConnectAsync(), s.LastMessage);
            Assert.Equal(SessionState.Connected, s.State);
            Assert.False(string.IsNullOrEmpty(s.ServerVersion));
            Assert.Equal(HostKeyOutcome.NewTrusted, s.LastCertificateCheck!.Outcome);
        }
        var prompt = Assert.Single(env.Ui.HostKeyPrompts);
        Assert.Equal(Protocol.Database, prompt.Protocol);
        Assert.StartsWith("SHA256:", prompt.Fingerprint);
        Assert.Contains("dblab.local", prompt.Details);

        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var again = new DatabaseSession(Connector(env), Target(env, e));
        Assert.True(await again.ConnectAsync(), again.LastMessage);
        Assert.Single(env.Ui.HostKeyPrompts);
        Assert.Equal(HostKeyOutcome.Known, again.LastCertificateCheck!.Outcome);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task RejectedCertificate_PasswordIsNeverAsked(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.HostKeyAnswer = HostKeyDecision.Reject;
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, e));
        Assert.False(await s.ConnectAsync());
        Assert.Equal(SessionError.HostKeyRejected, s.LastError);
        Assert.Empty(env.Ui.SecretRequests);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task ChangedCertificate_Blocks(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        var t = Target(env, e);
        env.Trust.Add(new TrustEntry { SpaceId = env.Space.Id, Protocol = Protocol.Database, Host = t.Host, Port = t.Port, Algorithm = DatabaseConnector.TrustAlgorithm, Fingerprint = "SHA256:otro" });
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), t);
        Assert.False(await s.ConnectAsync());
        Assert.Equal(SessionError.HostKeyChanged, s.LastError);
        Assert.Empty(env.Ui.HostKeyPrompts);
        Assert.Empty(env.Ui.SecretRequests);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task WrongPassword_IsAuthRejected(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue("incorrecta");
        await using var s = new DatabaseSession(Connector(env), Target(env, e));
        Assert.False(await s.ConnectAsync());
        Assert.Equal(SessionError.AuthRejected, s.LastError);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task CancelledPassword_IsAuthCancelled(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        await using var s = new DatabaseSession(Connector(env), Target(env, e));
        Assert.False(await s.ConnectAsync());
        Assert.Equal(SessionError.AuthCancelled, s.LastError);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task StoredCredential_IsUsedWithoutAsking(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        var cred = new Credential { Alias = "bd", Kind = CredentialKind.Password, UserName = DbLab.User };
        env.Inventory.SaveCredential(cred);
        env.Secrets.Write(cred.SecretRef, DbLab.User, DbLab.Password);
        var t = Target(env, e) with { AuthMode = AuthMode.Password, CredentialId = cred.Id };
        await using var s = new DatabaseSession(Connector(env), t);
        Assert.True(await s.ConnectAsync(), s.LastMessage);
        Assert.Empty(env.Ui.SecretRequests);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task Query_ResultsAndExplorer(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, e));
        Assert.True(await s.ConnectAsync(), s.LastMessage);

        var r = await s.ExecuteAsync("SELECT id, name, joined FROM customers ORDER BY id", CancellationToken.None);
        var set = Assert.Single(r.ResultSets);
        Assert.Equal(["id", "name", "joined"], set.Columns.Select(c => c.Name));
        Assert.Equal(["1", "Pérez; Juan", "2026-01-02"], set.Rows[0]);
        Assert.Null(set.Rows[1][1]);

        Assert.Contains("erp", await s.ListDatabasesAsync());
        var objs = await s.ListObjectsAsync();
        Assert.Contains(objs, o => o.Name == "customers" && !o.IsView);
        Assert.Contains(objs, o => o.Name == "v_customers" && o.IsView);
        var cols = await s.ListColumnsAsync(objs.First(o => o.Name == "customers"));
        Assert.Equal(["id", "name", "joined"], cols.Select(c => c.Name));
        Assert.False(cols[0].Nullable);

        var preview = await s.ExecuteAsync(s.PreviewQuery(objs.First(o => o.Name == "customers")), CancellationToken.None);
        Assert.Equal(2, preview.ResultSets[0].Rows.Count);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task MaxRows_Truncates(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, e, maxRows: 10));
        Assert.True(await s.ConnectAsync(), s.LastMessage);
        var sql = e == DatabaseEngine.PostgreSql ? "SELECT g FROM generate_series(1, 50) g"
            : "WITH RECURSIVE n(g) AS (SELECT 1 UNION ALL SELECT g + 1 FROM n WHERE g < 50) SELECT g FROM n";
        var r = await s.ExecuteAsync(sql, CancellationToken.None);
        Assert.Equal(10, r.ResultSets[0].Rows.Count);
        Assert.True(r.ResultSets[0].Truncated);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task ReadOnly_BlocksWrites_AndProductionDefaultsToIt(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, e, environment: Environments.Production));
        Assert.True(s.ReadOnly);
        Assert.True(await s.ConnectAsync(), s.LastMessage);
        var ex = await Assert.ThrowsAsync<DbConnectException>(() => s.ExecuteAsync("UPDATE customers SET name = 'x'", CancellationToken.None));
        Assert.Equal(SessionError.InvalidInput, ex.Error);
        var ok = await s.ExecuteAsync("SELECT COUNT(*) FROM customers", CancellationToken.None);
        Assert.True(ok.RolledBack);
        Assert.Equal("2", ok.ResultSets[0].Rows[0][0]);
    }

    [Fact]
    public async Task ReadOnly_ServerRejectsWritesTheGuardDoesNotSee_Postgres()
    {
        DbLab.Require(DatabaseEngine.PostgreSql);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, DatabaseEngine.PostgreSql, readOnly: true));
        Assert.True(await s.ConnectAsync(), s.LastMessage);
        // A function that writes, called from a SELECT: the parser does not see it; the server rejects it.
        var ex = await Assert.ThrowsAsync<DbConnectException>(() => s.ExecuteAsync("SELECT nextval('seq_lab')", CancellationToken.None));
        Assert.Equal(SessionError.DatabaseError, ex.Error);
        Assert.Contains("read-only", ex.Message, StringComparison.OrdinalIgnoreCase);
        // The session is still usable after the error.
        Assert.Equal(2, (await s.ExecuteAsync("SELECT * FROM customers", CancellationToken.None)).ResultSets[0].Rows.Count);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task ReadWrite_ChangesAreCommitted(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, e, readOnly: false));
        Assert.True(await s.ConnectAsync(), s.LastMessage);
        var id = Random.Shared.Next(1000, 1_000_000);
        var ins = await s.ExecuteAsync($"INSERT INTO customers(id, name) VALUES ({id}, 'temporary')", CancellationToken.None);
        Assert.Equal(1, ins.RecordsAffected);
        Assert.False(ins.RolledBack);
        var del = await s.ExecuteAsync($"DELETE FROM customers WHERE id = {id}", CancellationToken.None);
        Assert.Equal(1, del.RecordsAffected);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task SyntaxError_IsDatabaseError_AndSessionSurvives(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, e));
        Assert.True(await s.ConnectAsync(), s.LastMessage);
        var ex = await Assert.ThrowsAsync<DbConnectException>(() => s.ExecuteAsync("SELEC 1", CancellationToken.None));
        Assert.Equal(SessionError.DatabaseError, ex.Error);
        Assert.Equal(SessionState.Connected, s.State);
        Assert.Single((await s.ExecuteAsync("SELECT 1", CancellationToken.None)).ResultSets);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task Cancel_StopsLongQuery(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, e));
        Assert.True(await s.ConnectAsync(), s.LastMessage);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<DbConnectException>(() => s.ExecuteAsync(e == DatabaseEngine.PostgreSql ? "SELECT pg_sleep(20)" : "SELECT SLEEP(20)", cts.Token));
        Assert.Equal(SessionError.Cancelled, ex.Error);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ChangeDatabase_Postgres_DoesNotAskAgain()
    {
        DbLab.Require(DatabaseEngine.PostgreSql);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, DatabaseEngine.PostgreSql, db: null));
        Assert.True(await s.ConnectAsync(), s.LastMessage);
        Assert.Equal("postgres", s.CurrentDatabase);
        await s.ChangeDatabaseAsync("erp");
        Assert.Equal("erp", s.CurrentDatabase);
        Assert.Single(env.Ui.SecretRequests);
        Assert.Equal(2, (await s.ExecuteAsync("SELECT * FROM customers", CancellationToken.None)).ResultSets[0].Rows.Count);
    }

    [Theory, MemberData(nameof(Engines))]
    public async Task TlsDisabled_ConnectsWithoutCertificatePrompt(DatabaseEngine e)
    {
        DbLab.Require(e);
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(DbLab.Password);
        await using var s = new DatabaseSession(Connector(env), Target(env, e, tls: DatabaseTls.Disabled));
        Assert.True(await s.ConnectAsync(), s.LastMessage);
        Assert.Empty(env.Ui.HostKeyPrompts);
    }
}
