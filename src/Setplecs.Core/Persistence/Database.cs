using Microsoft.Data.Sqlite;

namespace Setplecs.Core.Persistence;

/// <summary>
/// Access to the local SQLite database. Transactional, numbered migrations.
/// Secrets are never stored here: only reference identifiers.
/// </summary>
public sealed class Database
{
    public const int SchemaVersion = 5;

    public string FilePath { get; }
    private readonly string _connectionString;

    public Database(string filePath)
    {
        FilePath = filePath;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(filePath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = filePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = true,
        }.ToString();
    }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    /// <summary>Applies pending migrations. Each one in its own transaction.</summary>
    public void Migrate()
    {
        using var c = Open();
        Exec(c, "CREATE TABLE IF NOT EXISTS schema_info(version INTEGER NOT NULL)");
        var current = Convert.ToInt32(Scalar(c, "SELECT COALESCE(MAX(version),0) FROM schema_info"));
        if (current > SchemaVersion)
            throw new InvalidOperationException(
                L.F($"The database has schema version {current}, newer than the one supported by this version of Setplecs ({SchemaVersion})."));

        for (var v = current + 1; v <= SchemaVersion; v++)
        {
            using var tx = c.BeginTransaction();
            foreach (var sql in Migrations[v])
                Exec(c, sql, tx);
            Exec(c, $"INSERT INTO schema_info(version) VALUES ({v})", tx);
            tx.Commit();
        }
        RestrictFilePermissions();
    }

    /// <summary>Consistent copy of the file (VACUUM INTO). Used as a safety copy before restoring.</summary>
    public void SnapshotTo(string destination)
    {
        if (File.Exists(destination)) File.Delete(destination);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "VACUUM INTO $p";
        cmd.Parameters.AddWithValue("$p", destination);
        cmd.ExecuteNonQuery();
    }

    private void RestrictFilePermissions()
    {
        // On Windows, %LOCALAPPDATA% already inherits an ACL limited to the user.
        // On Unix (development) we limit it to 0600.
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { /* best effort */ }
        }
    }

    internal static void Exec(SqliteConnection c, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    internal static object? Scalar(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static readonly Dictionary<int, string[]> Migrations = new()
    {
        [1] =
        [
            """
            CREATE TABLE spaces(
              id TEXT PRIMARY KEY, name TEXT NOT NULL, archived INTEGER NOT NULL DEFAULT 0,
              is_demo INTEGER NOT NULL DEFAULT 0, created_utc TEXT NOT NULL)
            """,
            """
            CREATE TABLE sites(
              id TEXT PRIMARY KEY, space_id TEXT NOT NULL REFERENCES spaces(id) ON DELETE CASCADE,
              name TEXT NOT NULL, UNIQUE(space_id, name))
            """,
            """
            CREATE TABLE assets(
              id TEXT PRIMARY KEY, space_id TEXT NOT NULL REFERENCES spaces(id) ON DELETE CASCADE,
              site_id TEXT REFERENCES sites(id) ON DELETE SET NULL,
              name TEXT NOT NULL, alias TEXT, host TEXT NOT NULL, environment TEXT, notes TEXT, folder TEXT,
              favorite INTEGER NOT NULL DEFAULT 0, archived INTEGER NOT NULL DEFAULT 0,
              created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL)
            """,
            "CREATE INDEX ix_assets_space ON assets(space_id)",
            """
            CREATE TABLE asset_tags(
              asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE, tag TEXT NOT NULL,
              PRIMARY KEY(asset_id, tag))
            """,
            """
            CREATE TABLE credentials(
              id TEXT PRIMARY KEY, alias TEXT NOT NULL, kind TEXT NOT NULL, user_name TEXT, domain TEXT,
              key_path TEXT, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL)
            """,
            """
            CREATE TABLE profiles(
              id TEXT PRIMARY KEY, asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
              protocol TEXT NOT NULL, port INTEGER NOT NULL, user_name TEXT, domain TEXT,
              auth_mode TEXT NOT NULL, credential_id TEXT REFERENCES credentials(id) ON DELETE SET NULL,
              path TEXT, settings_json TEXT NOT NULL DEFAULT '{}', settings_version INTEGER NOT NULL DEFAULT 1,
              last_used_utc TEXT, created_utc TEXT NOT NULL, updated_utc TEXT NOT NULL)
            """,
            "CREATE INDEX ix_profiles_asset ON profiles(asset_id)",
            """
            CREATE TABLE trust_entries(
              id TEXT PRIMARY KEY, space_id TEXT NOT NULL, protocol TEXT NOT NULL, host TEXT NOT NULL,
              port INTEGER NOT NULL, algorithm TEXT NOT NULL, fingerprint TEXT NOT NULL, status TEXT NOT NULL,
              first_seen_utc TEXT NOT NULL, last_seen_utc TEXT NOT NULL, replaced_utc TEXT)
            """,
            "CREATE INDEX ix_trust_lookup ON trust_entries(space_id, protocol, host, port)",
            """
            CREATE TABLE history(
              id INTEGER PRIMARY KEY AUTOINCREMENT, space_id TEXT, asset_id TEXT, profile_id TEXT,
              kind TEXT NOT NULL, result TEXT, detail TEXT, at_utc TEXT NOT NULL)
            """,
            "CREATE INDEX ix_history_space ON history(space_id, at_utc)",
            "CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT)",
        ],
        // 2: folders per space (tree). The text column assets.folder of version 1 was not used and remains unused.
        [2] =
        [
            """
            CREATE TABLE folders(
              id TEXT PRIMARY KEY, space_id TEXT NOT NULL REFERENCES spaces(id) ON DELETE CASCADE,
              parent_id TEXT REFERENCES folders(id), name TEXT NOT NULL,
              sort_order INTEGER NOT NULL DEFAULT 0, created_utc TEXT NOT NULL)
            """,
            "CREATE INDEX ix_folders_space ON folders(space_id)",
            "ALTER TABLE assets ADD COLUMN folder_id TEXT REFERENCES folders(id) ON DELETE SET NULL",
            "CREATE INDEX ix_assets_folder ON assets(folder_id)",
        ],
        // 3: operating system per device (manual or detected).
        [3] =
        [
            "ALTER TABLE assets ADD COLUMN os_name TEXT",
            "ALTER TABLE assets ADD COLUMN os_manual INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE assets ADD COLUMN os_detected_utc TEXT",
        ],
        // 4: folder color (#RRGGBB; null = the theme's default).
        [4] =
        [
            "ALTER TABLE folders ADD COLUMN color TEXT",
        ],
        // 5: serial port and database profiles (“Serial” and “Database” protocols, settings in settings_json).
        // It changes no table: it raises the version so that an earlier version of Setplecs does not open a database with
        // protocols it cannot read (it would fail when loading the inventory).
        [5] = [],
    };
}
