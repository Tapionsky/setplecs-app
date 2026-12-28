using System.Text;
using Setplecs.Core.Data;
using Setplecs.Core.Model;
using Setplecs.Core.Persistence;

namespace Setplecs.Core.Tests;

public sealed class DatabaseTests
{
    [Theory]
    [InlineData("SELECT * FROM customers")]
    [InlineData("select replace(name, 'a', 'b') from t")]
    [InlineData("WITH x AS (SELECT 1 AS n) SELECT n FROM x")]
    [InlineData("SELECT 'DELETE FROM t' AS text")]
    [InlineData("SELECT 1 -- DROP TABLE t\n")]
    [InlineData("SELECT 1 /* UPDATE t SET a=1 */")]
    [InlineData("SELECT [update] FROM [delete]")]
    [InlineData("SELECT \"insert\" FROM t")]
    [InlineData("SHOW TABLES")]
    [InlineData("EXPLAIN SELECT 1")]
    [InlineData("SELECT $$DROP TABLE x$$")]
    [InlineData("SET NOCOUNT ON; SELECT 1")]
    public void ReadOnly_AllowsQueries(string sql) => Assert.Null(SqlScript.FirstBlockedKeyword(sql));

    [Theory]
    [InlineData("DELETE FROM t", "DELETE")]
    [InlineData("update t set a = 1", "UPDATE")]
    [InlineData("SELECT * INTO copy FROM t", "INTO")]
    [InlineData("SELECT 1; DROP TABLE t", "DROP")]
    [InlineData("WITH x AS (SELECT 1) DELETE FROM t", "DELETE")]
    [InlineData("EXEC xp_cmdshell 'dir'", "EXEC")]
    [InlineData("TRUNCATE TABLE t", "TRUNCATE")]
    [InlineData("SELECT 'a\\'; DELETE FROM t; -- '", "DELETE")] // the backslash does not extend the string
    [InlineData("SELECT 1--1\nDELETE FROM t", "DELETE")]
    [InlineData("SET SESSION CHARACTERISTICS AS TRANSACTION READ WRITE", "READ WRITE")]
    [InlineData("set default_transaction_read_only = off", "READ WRITE")]
    [InlineData("REPLACE INTO t VALUES (1)", "REPLACE")]
    [InlineData("COMMIT", "COMMIT")]
    public void ReadOnly_BlocksWrites(string sql, string keyword) => Assert.Equal(keyword, SqlScript.FirstBlockedKeyword(sql));

    [Fact]
    public void SplitBatches_OnGoLines_OnlySqlServer()
    {
        var sql = "SELECT 1\nGO\nSELECT 'GO'\n  go 2 \nSELECT 3\n-- GO\nGO";
        var b = SqlScript.SplitBatches(sql, DatabaseEngine.SqlServer);
        Assert.Equal(3, b.Count);
        Assert.Contains("SELECT 'GO'", b[1]);
        Assert.Contains("-- GO", b[2]);
        Assert.Single(SqlScript.SplitBatches(sql, DatabaseEngine.PostgreSql));
        Assert.Empty(SqlScript.SplitBatches("  \n", DatabaseEngine.MySql));
    }

    [Fact]
    public void Csv_QuotesAndNeutralizesFormulas()
    {
        var set = new DbResultSet([new("name", "text"), new("note", "text"), new("n", "int")],
            [["Pérez; Juan", "=HYPERLINK(\"x\")", "-5"], [null, "says \"hello\"", "7"]], false);
        var w = new StringWriter();
        DbCsv.Write(set, w);
        var lines = w.ToString().Split(Environment.NewLine);
        Assert.Equal("name;note;n", lines[0]);
        Assert.Equal("\"Pérez; Juan\";'=HYPERLINK(\"\"x\"\");-5".Replace("'=HYPERLINK(\"\"x\"\")", "\"'=HYPERLINK(\"\"x\"\")\""), lines[1]);
        Assert.Equal(";\"says \"\"hello\"\"\";7", lines[2]);
    }

    [Fact]
    public void ValueFormatter_IsCultureInvariant()
    {
        Assert.Null(DbValueFormatter.Format(DBNull.Value));
        Assert.Equal("1.5", DbValueFormatter.Format(1.5m));
        Assert.Equal("2026-12-08", DbValueFormatter.Format(new DateTime(2026, 12, 8)));
        Assert.Equal("2026-12-08 10:30:00", DbValueFormatter.Format(new DateTime(2026, 12, 8, 10, 30, 0)));
        Assert.Equal("0x0102", DbValueFormatter.Format(new byte[] { 1, 2 }));
        Assert.StartsWith("0x", DbValueFormatter.Format(new byte[200]));
        Assert.EndsWith("(200 bytes)", DbValueFormatter.Format(new byte[200]));
        Assert.Equal("true", DbValueFormatter.Format(true));
    }

    [Fact]
    public void Tds_Prelogin_RequestsEncryption_AndParsesAnswer()
    {
        var req = TdsCertificateProbe.PreloginRequest();
        Assert.Equal(0x12, req[0]);
        Assert.Equal(req.Length, (req[2] << 8) | req[3]);
        Assert.Equal(0x01, req[^1]); // ENCRYPT_ON
        // Reply: VERSION at 11 (6 bytes) and ENCRYPTION at 17 (1 byte) = ENCRYPT_REQ
        byte[] answer = [0x00, 0x00, 0x0B, 0x00, 0x06, 0x01, 0x00, 0x11, 0x00, 0x01, 0xFF, 16, 0, 0, 0, 0, 0, 0x03];
        Assert.Equal((byte)0x03, TdsCertificateProbe.ParseEncryption(answer));
        Assert.Null(TdsCertificateProbe.ParseEncryption([0xFF]));
    }

    [Fact]
    public void SqlBrowser_ParsesTcpPort()
    {
        var text = "ServerName;SRV01;InstanceName;SQLEXPRESS;IsClustered;No;Version;16.0.1000.6;tcp;49721;;";
        var buf = new byte[3 + text.Length];
        buf[0] = 0x05; buf[1] = (byte)text.Length; buf[2] = 0;
        Encoding.ASCII.GetBytes(text, 0, text.Length, buf, 3);
        Assert.Equal(49721, SqlBrowser.ParsePort(buf));
        Assert.Null(SqlBrowser.ParsePort([0x05, 0, 0, (byte)'x']));
    }

    [Fact]
    public void ReadOnly_DefaultsByEnvironment()
    {
        var s = new DatabaseSettings();
        Assert.True(s.EffectiveReadOnly(Environments.Production));
        Assert.False(s.EffectiveReadOnly(Environments.Lab));
        s.ReadOnly = false;
        Assert.False(s.EffectiveReadOnly(Environments.Production));
        s.ReadOnly = true;
        Assert.True(s.EffectiveReadOnly(Environments.Lab));
    }

    [Fact]
    public void Quoting_EscapesIdentifiers()
    {
        Assert.Equal("[a]]b]", DatabaseSession.QuoteSqlServer("a]b"));
        Assert.Equal("\"a\"\"b\"", DatabaseSession.QuotePg("a\"b"));
        Assert.Equal("`a``b`", DatabaseSession.QuoteMy("a`b"));
    }

    [Fact]
    public void DatabaseProfile_RoundTrip_NoSecretInSettings()
    {
        using var env = new TestEnv();
        var asset = new Asset { SpaceId = env.Space.Id, Name = "sql01", Host = "sql01.lab" };
        env.Inventory.SaveAsset(asset);
        var cred = new Credential { Alias = "sa lab", Kind = CredentialKind.Password, UserName = "sa" };
        env.Inventory.SaveCredential(cred);
        env.Secrets.Write(cred.SecretRef, "sa", "Database-Secret-That-Must-Not-Appear");
        var p = new ConnectionProfile
        {
            AssetId = asset.Id, Protocol = Protocol.Database, Port = 5432, UserName = "sa", AuthMode = AuthMode.Password, CredentialId = cred.Id,
            Db = new DatabaseSettings { Engine = DatabaseEngine.PostgreSql, Database = "erp", Tls = DatabaseTls.Preferred, ReadOnly = true, MaxRows = 500 },
        };
        env.Inventory.SaveProfile(p);
        var back = env.Inventory.GetProfile(p.Id)!;
        Assert.Equal(DatabaseEngine.PostgreSql, back.Db.Engine);
        Assert.Equal("erp", back.Db.Database);
        Assert.Equal(DatabaseTls.Preferred, back.Db.Tls);
        Assert.True(back.Db.ReadOnly);
        Assert.Equal(500, back.Db.MaxRows);
        Assert.Equal("PGSQL", ProtocolText.Short(back));
        var raw = File.ReadAllBytes(env.Db.FilePath);
        Assert.DoesNotContain("Secreto-BD", Encoding.UTF8.GetString(raw));
    }

    [Fact]
    public void RdpProfile_StillReadsItsSettings()
    {
        using var env = new TestEnv();
        var asset = new Asset { SpaceId = env.Space.Id, Name = "w", Host = "w.lab" };
        env.Inventory.SaveAsset(asset);
        var p = new ConnectionProfile { AssetId = asset.Id, Protocol = Protocol.Rdp, Port = 3389 };
        p.Rdp.Resolution = "1920x1080";
        env.Inventory.SaveProfile(p);
        Assert.Equal("1920x1080", env.Inventory.GetProfile(p.Id)!.Rdp.Resolution);
    }

    [Fact]
    public void Schema_IsVersion5()
    {
        using var env = new TestEnv();
        Assert.Equal(5, Database.SchemaVersion);
    }
}
