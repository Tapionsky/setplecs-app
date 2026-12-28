using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Setplecs.Core.Persistence;
using Setplecs.Core.Security;

namespace Setplecs.Core.Portability;

public sealed record BackupManifest(string Format, int FormatVersion, int SchemaVersion, DateTime CreatedUtc, string AppVersion, string Machine,
    string DatabaseSha256, Dictionary<string, long> Counts, bool ContainsSecrets);

public sealed record RestoreReport(BackupManifest Manifest, string PreRestoreCopy, Dictionary<string, long> Counts, int CredentialsNeedingRelink);

/// <summary>
/// Consistent, versioned copy (inventory, tags, profiles, trust, preferences and history) in a .zip with a manifest.
/// It contains no secrets: credentials only carry a reference and must be linked again on another PC or user.
/// </summary>
public static class Backup
{
    public const string Format = "setplecs-backup";
    public const int FormatVersion = 1;
    public const string Extension = ".setplecs-backup";

    /// <summary>Tables copied in dependency order.</summary>
    internal static readonly string[] Tables = ["spaces", "sites", "folders", "assets", "asset_tags", "credentials", "profiles", "trust_entries", "history", "settings"];

    /// <summary>Schema version in which each table appears: an earlier backup does not have it (the migration creates it on restore).</summary>
    private static readonly Dictionary<string, int> TableSince = new() { ["folders"] = 2 };

    private static bool ExpectedIn(string table, int schemaVersion) => TableSince.GetValueOrDefault(table, 1) <= schemaVersion;

    /// <summary>
    /// Preferences specific to the PC that are not restored: a backup from another PC or user cannot set, for example,
    /// the folder where SFTP downloads are saved without asking.
    /// </summary>
    public static readonly IReadOnlyList<string> LocalSettings = ["sftp.downloadDir"];

    public static BackupManifest Create(Database db, string destinationZip, string appVersion)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "setplecs-bk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var snap = Path.Combine(tmpDir, "setplecs.db");
            db.SnapshotTo(snap);
            var counts = Count(snap);
            var manifest = new BackupManifest(Format, FormatVersion, Database.SchemaVersion, DateTime.UtcNow, appVersion, Environment.MachineName,
                Sha256(snap), counts, ContainsSecrets: false);
            var tmpZip = destinationZip + ".part";
            if (File.Exists(tmpZip)) File.Delete(tmpZip);
            using (var zip = ZipFile.Open(tmpZip, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(snap, "setplecs.db", CompressionLevel.Optimal);
                var me = zip.CreateEntry("manifest.json");
                using var s = me.Open();
                JsonSerializer.Serialize(s, manifest, new JsonSerializerOptions { WriteIndented = true });
            }
            File.Move(tmpZip, destinationZip, overwrite: true);
            return manifest;
        }
        finally { TryDeleteDir(tmpDir); }
    }

    /// <summary>Validates a backup without applying it.</summary>
    public static BackupManifest Inspect(string zipPath)
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), "setplecs-rs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try { return Extract(zipPath, tmpDir, out _); }
        finally { TryDeleteDir(tmpDir); }
    }

    private static BackupManifest Extract(string zipPath, string tmpDir, out string dbPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var me = zip.GetEntry("manifest.json") ?? throw new InvalidDataException(L.T("The backup does not contain manifest.json: it is not a Setplecs backup."));
        BackupManifest manifest;
        using (var s = me.Open())
            manifest = JsonSerializer.Deserialize<BackupManifest>(s) ?? throw new InvalidDataException(L.T("Unreadable manifest."));
        if (manifest.Format != Format) throw new InvalidDataException(L.T("Unknown backup format."));
        if (manifest.FormatVersion > FormatVersion) throw new InvalidDataException(L.F($"The backup uses format {manifest.FormatVersion}, newer than the one supported by this version ({FormatVersion})."));
        if (manifest.SchemaVersion > Database.SchemaVersion) throw new InvalidDataException(L.F($"The backup has schema {manifest.SchemaVersion}, newer than this version's ({Database.SchemaVersion}). Update Setplecs."));
        var de = zip.GetEntry("setplecs.db") ?? throw new InvalidDataException(L.T("The backup does not contain the database."));
        if (de.Length > 2L * 1024 * 1024 * 1024) throw new InvalidDataException(L.T("Implausible database size."));
        dbPath = Path.Combine(tmpDir, "restore.db");
        de.ExtractToFile(dbPath, overwrite: true);
        if (!string.Equals(Sha256(dbPath), manifest.DatabaseSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.T("The SHA-256 of the database does not match the manifest: damaged or modified backup."));
        using (var c = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check";
            var r = cmd.ExecuteScalar() as string;
            if (r != "ok") throw new InvalidDataException(L.T("The database in the backup does not pass the integrity check."));
            foreach (var t in Tables.Where(t => ExpectedIn(t, manifest.SchemaVersion)))
            {
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$t";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("$t", t);
                if (Convert.ToInt32(cmd.ExecuteScalar()) != 1) throw new InvalidDataException(L.F($"Table “{t}” is missing from the backup."));
            }
        }
        return manifest;
    }

    /// <summary>
    /// Restores over the active database: validates, makes a safety copy and applies everything in a single transaction (or nothing).
    /// </summary>
    public static RestoreReport Restore(Database db, string zipPath, string backupsDir, ISecretStore? secrets)
    {
        Directory.CreateDirectory(backupsDir);
        var tmpDir = Path.Combine(Path.GetTempPath(), "setplecs-rs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var manifest = Extract(zipPath, tmpDir, out var restoreDb);
            // Brings the backup to the current schema before copying it.
            new Database(restoreDb).Migrate();
            SqliteConnection.ClearAllPools();

            var pre = Path.Combine(backupsDir, $"before-restore-{DateTime.Now:yyyyMMdd-HHmmss}.db");
            db.SnapshotTo(pre);

            using var c = db.Open();
            using (var att = c.CreateCommand())
            {
                att.CommandText = "ATTACH DATABASE $p AS r";
                att.Parameters.AddWithValue("$p", restoreDb);
                att.ExecuteNonQuery();
            }
            try
            {
                using var tx = c.BeginTransaction();
                using (var off = c.CreateCommand()) { off.Transaction = tx; off.CommandText = "PRAGMA defer_foreign_keys=ON"; off.ExecuteNonQuery(); }
                // Preferences specific to this PC (local paths) are kept and not taken from the backup.
                var localKeys = string.Join(",", LocalSettings.Select(k => "'" + k.Replace("'", "''") + "'"));
                foreach (var t in Tables.Reverse())
                {
                    using var del = c.CreateCommand();
                    del.Transaction = tx;
                    del.CommandText = t == "settings" ? $"DELETE FROM main.settings WHERE key NOT IN ({localKeys})" : $"DELETE FROM main.{t}";
                    del.ExecuteNonQuery();
                }
                foreach (var t in Tables)
                {
                    using var ins = c.CreateCommand();
                    ins.Transaction = tx;
                    var cols = Columns(c, tx, t);
                    ins.CommandText = $"INSERT INTO main.{t}({cols}) SELECT {cols} FROM r.{t}" + (t == "settings" ? $" WHERE key NOT IN ({localKeys})" : "");
                    ins.ExecuteNonQuery();
                }
                tx.Commit();
            }
            finally
            {
                using var det = c.CreateCommand();
                det.CommandText = "DETACH DATABASE r";
                try { det.ExecuteNonQuery(); } catch { }
            }
            SqliteConnection.ClearAllPools();

            var store = new InventoryStore(db);
            var relink = secrets is null ? 0 : store.GetCredentials().Count(cr => cr.Kind == Model.CredentialKind.Password && !secrets.Exists(cr.SecretRef));
            return new RestoreReport(manifest, pre, Count(db.FilePath), relink);
        }
        finally { TryDeleteDir(tmpDir); }
    }

    private static string Columns(SqliteConnection c, SqliteTransaction tx, string table)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA main.table_info({table})";
        var cols = new List<string>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) cols.Add("\"" + r.GetString(1) + "\"");
        return string.Join(",", cols);
    }

    public static Dictionary<string, long> Count(string dbFile)
    {
        var d = new Dictionary<string, long>();
        using var c = new SqliteConnection($"Data Source={dbFile};Mode=ReadOnly;Pooling=False");
        c.Open();
        foreach (var t in Tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$t";
            cmd.Parameters.AddWithValue("$t", t);
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) continue; // backup from an earlier schema
            cmd.Parameters.Clear();
            cmd.CommandText = $"SELECT COUNT(*) FROM {t}";
            d[t] = Convert.ToInt64(cmd.ExecuteScalar());
        }
        return d;
    }

    private static string Sha256(string file)
    {
        using var s = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(s));
    }

    private static void TryDeleteDir(string d)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(d, true); } catch { }
    }
}
