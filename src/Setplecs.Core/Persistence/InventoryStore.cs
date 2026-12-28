using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Setplecs.Core.Model;

namespace Setplecs.Core.Persistence;

/// <summary>Local inventory repository. All queries are parameterized.</summary>
public sealed partial class InventoryStore(Database db)
{
    public Database Db { get; } = db;

    // ───────────── Spaces ─────────────

    public IReadOnlyList<Space> GetSpaces(bool includeArchived = false)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,name,archived,is_demo,created_utc FROM spaces"
            + (includeArchived ? "" : " WHERE archived=0") + " ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<Space>();
        while (r.Read())
            list.Add(new Space
            {
                Id = Guid.Parse(r.GetString(0)), Name = r.GetString(1), Archived = r.GetInt64(2) != 0,
                IsDemo = r.GetInt64(3) != 0, CreatedUtc = ParseUtc(r.GetString(4)),
            });
        return list;
    }

    public void SaveSpace(Space s)
    {
        if (string.IsNullOrWhiteSpace(s.Name)) throw new ArgumentException(L.T("The space needs a name."));
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO spaces(id,name,archived,is_demo,created_utc) VALUES($id,$n,$a,$d,$c)
            ON CONFLICT(id) DO UPDATE SET name=$n, archived=$a, is_demo=$d
            """;
        cmd.Parameters.AddWithValue("$id", s.Id.ToString());
        cmd.Parameters.AddWithValue("$n", s.Name.Trim());
        cmd.Parameters.AddWithValue("$a", s.Archived ? 1 : 0);
        cmd.Parameters.AddWithValue("$d", s.IsDemo ? 1 : 0);
        cmd.Parameters.AddWithValue("$c", Utc(s.CreatedUtc));
        cmd.ExecuteNonQuery();
    }

    // ───────────── Sites ─────────────

    public IReadOnlyList<Site> GetSites(Guid spaceId)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,name FROM sites WHERE space_id=$s ORDER BY name COLLATE NOCASE";
        cmd.Parameters.AddWithValue("$s", spaceId.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<Site>();
        while (r.Read()) list.Add(new Site { Id = Guid.Parse(r.GetString(0)), SpaceId = spaceId, Name = r.GetString(1) });
        return list;
    }

    public IReadOnlyList<Site> GetAllSites()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,space_id,name FROM sites ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<Site>();
        while (r.Read()) list.Add(new Site { Id = Guid.Parse(r.GetString(0)), SpaceId = Guid.Parse(r.GetString(1)), Name = r.GetString(2) });
        return list;
    }

    /// <summary>Returns the site with that name in the space, creating it if it does not exist.</summary>
    public Site EnsureSite(Guid spaceId, string name)
    {
        name = name.Trim();
        var existing = GetSites(spaceId).FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing != null) return existing;
        var site = new Site { SpaceId = spaceId, Name = name };
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO sites(id,space_id,name) VALUES($id,$s,$n)";
        cmd.Parameters.AddWithValue("$id", site.Id.ToString());
        cmd.Parameters.AddWithValue("$s", spaceId.ToString());
        cmd.Parameters.AddWithValue("$n", name);
        cmd.ExecuteNonQuery();
        return site;
    }

    // ───────────── Assets ─────────────

    public IReadOnlyList<Asset> GetAssets(Guid? spaceId = null, bool includeArchived = false)
    {
        using var c = Db.Open();
        var tags = LoadTags(c);
        using var cmd = c.CreateCommand();
        var where = new List<string>();
        if (spaceId is { } sid) { where.Add("space_id=$s"); cmd.Parameters.AddWithValue("$s", sid.ToString()); }
        if (!includeArchived) where.Add("archived=0");
        cmd.CommandText = "SELECT id,space_id,site_id,name,alias,host,environment,notes,folder_id,favorite,archived,created_utc,updated_utc,os_name,os_manual,os_detected_utc FROM assets"
            + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "") + " ORDER BY name COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<Asset>();
        while (r.Read())
        {
            var id = Guid.Parse(r.GetString(0));
            list.Add(new Asset
            {
                Id = id, SpaceId = Guid.Parse(r.GetString(1)),
                SiteId = r.IsDBNull(2) ? null : Guid.Parse(r.GetString(2)),
                Name = r.GetString(3), Alias = NullStr(r, 4), Host = r.GetString(5),
                Environment = NullStr(r, 6) ?? "", Notes = NullStr(r, 7),
                FolderId = r.IsDBNull(8) ? null : Guid.Parse(r.GetString(8)),
                Favorite = r.GetInt64(9) != 0, Archived = r.GetInt64(10) != 0,
                CreatedUtc = ParseUtc(r.GetString(11)), UpdatedUtc = ParseUtc(r.GetString(12)),
                OsName = NullStr(r, 13), OsManual = r.GetInt64(14) != 0,
                OsDetectedUtc = r.IsDBNull(15) ? null : ParseUtc(r.GetString(15)),
                Tags = tags.TryGetValue(id, out var t) ? t : [],
            });
        }
        return list;
    }

    public Asset? GetAsset(Guid id) => GetAssets(null, true).FirstOrDefault(a => a.Id == id);

    public void SaveAsset(Asset a)
    {
        if (string.IsNullOrWhiteSpace(a.Name)) throw new ArgumentException(L.T("The device needs a name."));
        // Only a new device accessed through a serial console (unconfigured switch) can be left without an address:
        // the editor requires the address for any network profile.
        a.Host ??= "";
        a.UpdatedUtc = DateTime.UtcNow;
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        if (a.FolderId is { } fid && FolderSpace(c, tx, fid) != a.SpaceId)
            throw new ArgumentException(L.T("The folder does not exist or belongs to another space."));
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO assets(id,space_id,site_id,name,alias,host,environment,notes,folder_id,favorite,archived,created_utc,updated_utc,os_name,os_manual,os_detected_utc)
                VALUES($id,$s,$site,$n,$al,$h,$e,$no,$f,$fav,$ar,$c,$u,$os,$osm,$osd)
                ON CONFLICT(id) DO UPDATE SET site_id=$site,name=$n,alias=$al,host=$h,environment=$e,notes=$no,folder_id=$f,
                  favorite=$fav,archived=$ar,updated_utc=$u,os_name=$os,os_manual=$osm,os_detected_utc=$osd
                """;
            cmd.Parameters.AddWithValue("$os", (object?)Inventory.OsDetection.Normalize(a.OsName) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$osm", a.OsManual && !string.IsNullOrWhiteSpace(a.OsName) ? 1 : 0);
            cmd.Parameters.AddWithValue("$osd", a.OsDetectedUtc is { } od ? Utc(od) : DBNull.Value);
            cmd.Parameters.AddWithValue("$id", a.Id.ToString());
            cmd.Parameters.AddWithValue("$s", a.SpaceId.ToString());
            cmd.Parameters.AddWithValue("$site", (object?)a.SiteId?.ToString() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$n", a.Name.Trim());
            cmd.Parameters.AddWithValue("$al", (object?)a.Alias ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$h", a.Host.Trim());
            cmd.Parameters.AddWithValue("$e", a.Environment ?? "");
            cmd.Parameters.AddWithValue("$no", (object?)a.Notes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$f", (object?)a.FolderId?.ToString() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$fav", a.Favorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$ar", a.Archived ? 1 : 0);
            cmd.Parameters.AddWithValue("$c", Utc(a.CreatedUtc));
            cmd.Parameters.AddWithValue("$u", Utc(a.UpdatedUtc));
            cmd.ExecuteNonQuery();
        }
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM asset_tags WHERE asset_id=$id";
            del.Parameters.AddWithValue("$id", a.Id.ToString());
            del.ExecuteNonQuery();
        }
        foreach (var tag in a.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            using var ins = c.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO asset_tags(asset_id,tag) VALUES($id,$t)";
            ins.Parameters.AddWithValue("$id", a.Id.ToString());
            ins.Parameters.AddWithValue("$t", tag);
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// Records a detected operating system. It never changes one chosen by hand, and an approximate detection does not replace
    /// a more specific one (<see cref="Inventory.OsDetection.ShouldReplace"/>). Returns true if the name changed.
    /// </summary>
    public bool RecordDetectedOs(Guid assetId, string? detected, bool precise)
    {
        var name = Inventory.OsDetection.Normalize(detected);
        if (name is null) return false;
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        string? current; bool manual;
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT os_name, os_manual FROM assets WHERE id=$id";
            q.Parameters.AddWithValue("$id", assetId.ToString());
            using var r = q.ExecuteReader();
            if (!r.Read()) return false;
            current = NullStr(r, 0); manual = r.GetInt64(1) != 0;
        }
        if (manual) return false;
        var replace = Inventory.OsDetection.ShouldReplace(current, name, precise);
        using (var u = c.CreateCommand())
        {
            u.Transaction = tx;
            u.CommandText = replace ? "UPDATE assets SET os_name=$n, os_detected_utc=$t WHERE id=$id" : "UPDATE assets SET os_detected_utc=$t WHERE id=$id";
            u.Parameters.AddWithValue("$n", name);
            u.Parameters.AddWithValue("$t", Utc(DateTime.UtcNow));
            u.Parameters.AddWithValue("$id", assetId.ToString());
            u.ExecuteNonQuery();
        }
        tx.Commit();
        return replace;
    }

    public void DeleteAsset(Guid id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM assets WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();
    }

    private static Dictionary<Guid, List<string>> LoadTags(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT asset_id, tag FROM asset_tags ORDER BY tag";
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<Guid, List<string>>();
        while (r.Read())
        {
            var id = Guid.Parse(r.GetString(0));
            if (!d.TryGetValue(id, out var l)) d[id] = l = [];
            l.Add(r.GetString(1));
        }
        return d;
    }

    // ───────────── Profiles ─────────────

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false };

    public IReadOnlyList<ConnectionProfile> GetProfiles(Guid? assetId = null)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,asset_id,protocol,port,user_name,domain,auth_mode,credential_id,path,settings_json,settings_version,last_used_utc,created_utc,updated_utc FROM profiles"
            + (assetId is null ? "" : " WHERE asset_id=$a") + " ORDER BY created_utc";
        if (assetId is { } aid) cmd.Parameters.AddWithValue("$a", aid.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<ConnectionProfile>();
        while (r.Read())
        {
            var p = new ConnectionProfile
            {
                Id = Guid.Parse(r.GetString(0)), AssetId = Guid.Parse(r.GetString(1)),
                Protocol = Enum.Parse<Protocol>(r.GetString(2)), Port = r.GetInt32(3),
                UserName = NullStr(r, 4), Domain = NullStr(r, 5), AuthMode = Enum.Parse<AuthMode>(r.GetString(6)),
                CredentialId = r.IsDBNull(7) ? null : Guid.Parse(r.GetString(7)), Path = NullStr(r, 8),
                SettingsVersion = r.GetInt32(10),
                LastUsedUtc = r.IsDBNull(11) ? null : ParseUtc(r.GetString(11)),
                CreatedUtc = ParseUtc(r.GetString(12)), UpdatedUtc = ParseUtc(r.GetString(13)),
            };
            ReadSettings(p, r.GetString(9));
            list.Add(p);
        }
        return list;
    }

    /// <summary>
    /// settings_json stores the protocol's own settings: RDP, serial or database. Damaged JSON leaves the
    /// default values instead of preventing the inventory from opening.
    /// </summary>
    private static void ReadSettings(ConnectionProfile p, string json)
    {
        try
        {
            switch (p.Protocol)
            {
                case Protocol.Serial: p.Serial = JsonSerializer.Deserialize<SerialSettings>(json, JsonOpts) ?? new(); break;
                case Protocol.Database: p.Db = JsonSerializer.Deserialize<DatabaseSettings>(json, JsonOpts) ?? new(); break;
                default: p.Rdp = JsonSerializer.Deserialize<RdpSettings>(json, JsonOpts) ?? new(); break;
            }
        }
        catch (JsonException) { }
    }

    private static string WriteSettings(ConnectionProfile p) => p.Protocol switch
    {
        Protocol.Serial => JsonSerializer.Serialize(p.Serial, JsonOpts),
        Protocol.Database => JsonSerializer.Serialize(p.Db, JsonOpts),
        _ => JsonSerializer.Serialize(p.Rdp, JsonOpts),
    };

    public ConnectionProfile? GetProfile(Guid id) => GetProfiles().FirstOrDefault(p => p.Id == id);

    public void SaveProfile(ConnectionProfile p)
    {
        if (ConnectionProfile.UsesTcpPort(p.Protocol) && p.Port is < 1 or > 65535) throw new ArgumentException(L.T("Port out of range (1-65535)."));
        if (p.Protocol == Protocol.Serial)
        {
            if (string.IsNullOrWhiteSpace(p.Path)) throw new ArgumentException(L.T("Enter the serial port (for example, COM3)."));
            if (p.Serial.Validate() is { } se) throw new ArgumentException(se);
            p.Port = 0;
        }
        p.UpdatedUtc = DateTime.UtcNow;
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO profiles(id,asset_id,protocol,port,user_name,domain,auth_mode,credential_id,path,settings_json,settings_version,last_used_utc,created_utc,updated_utc)
            VALUES($id,$a,$pr,$po,$u,$d,$am,$cr,$pa,$sj,$sv,$lu,$c,$up)
            ON CONFLICT(id) DO UPDATE SET protocol=$pr,port=$po,user_name=$u,domain=$d,auth_mode=$am,credential_id=$cr,path=$pa,
              settings_json=$sj,settings_version=$sv,last_used_utc=$lu,updated_utc=$up
            """;
        cmd.Parameters.AddWithValue("$id", p.Id.ToString());
        cmd.Parameters.AddWithValue("$a", p.AssetId.ToString());
        cmd.Parameters.AddWithValue("$pr", p.Protocol.ToString());
        cmd.Parameters.AddWithValue("$po", p.Port);
        cmd.Parameters.AddWithValue("$u", (object?)p.UserName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$d", (object?)p.Domain ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$am", p.AuthMode.ToString());
        cmd.Parameters.AddWithValue("$cr", (object?)p.CredentialId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pa", (object?)p.Path ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sj", WriteSettings(p));
        cmd.Parameters.AddWithValue("$sv", p.SettingsVersion);
        cmd.Parameters.AddWithValue("$lu", p.LastUsedUtc is { } lu ? Utc(lu) : DBNull.Value);
        cmd.Parameters.AddWithValue("$c", Utc(p.CreatedUtc));
        cmd.Parameters.AddWithValue("$up", Utc(p.UpdatedUtc));
        cmd.ExecuteNonQuery();
    }

    public void TouchProfile(Guid id)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE profiles SET last_used_utc=$t WHERE id=$id";
        cmd.Parameters.AddWithValue("$t", Utc(DateTime.UtcNow));
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();
    }

    public void DeleteProfile(Guid id)
    {
        // Deleting a profile never deletes the shared credential.
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM profiles WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();
    }

    // ───────────── Credentials (metadata) ─────────────

    public IReadOnlyList<Credential> GetCredentials()
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,alias,kind,user_name,domain,key_path,created_utc,updated_utc FROM credentials ORDER BY alias COLLATE NOCASE";
        using var r = cmd.ExecuteReader();
        var list = new List<Credential>();
        while (r.Read())
            list.Add(new Credential
            {
                Id = Guid.Parse(r.GetString(0)), Alias = r.GetString(1), Kind = Enum.Parse<CredentialKind>(r.GetString(2)),
                UserName = NullStr(r, 3), Domain = NullStr(r, 4), KeyPath = NullStr(r, 5),
                CreatedUtc = ParseUtc(r.GetString(6)), UpdatedUtc = ParseUtc(r.GetString(7)),
            });
        return list;
    }

    public Credential? GetCredential(Guid id) => GetCredentials().FirstOrDefault(c => c.Id == id);

    public void SaveCredential(Credential cr)
    {
        if (string.IsNullOrWhiteSpace(cr.Alias)) throw new ArgumentException(L.T("The credential needs an alias."));
        cr.UpdatedUtc = DateTime.UtcNow;
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO credentials(id,alias,kind,user_name,domain,key_path,created_utc,updated_utc) VALUES($id,$al,$k,$u,$d,$kp,$c,$up)
            ON CONFLICT(id) DO UPDATE SET alias=$al,kind=$k,user_name=$u,domain=$d,key_path=$kp,updated_utc=$up
            """;
        cmd.Parameters.AddWithValue("$id", cr.Id.ToString());
        cmd.Parameters.AddWithValue("$al", cr.Alias.Trim());
        cmd.Parameters.AddWithValue("$k", cr.Kind.ToString());
        cmd.Parameters.AddWithValue("$u", (object?)cr.UserName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$d", (object?)cr.Domain ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$kp", (object?)cr.KeyPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$c", Utc(cr.CreatedUtc));
        cmd.Parameters.AddWithValue("$up", Utc(cr.UpdatedUtc));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Profiles that reference a credential (to inform before changing or deleting it).</summary>
    public IReadOnlyList<ConnectionProfile> GetProfilesUsingCredential(Guid credentialId)
        => GetProfiles().Where(p => p.CredentialId == credentialId).ToList();

    /// <summary>Deletes the credential's metadata; the affected profiles switch to “Ask”.</summary>
    public IReadOnlyList<ConnectionProfile> DeleteCredential(Guid credentialId)
    {
        var affected = GetProfilesUsingCredential(credentialId);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        using (var up = c.CreateCommand())
        {
            up.Transaction = tx;
            up.CommandText = "UPDATE profiles SET credential_id=NULL, auth_mode='Ask', updated_utc=$t WHERE credential_id=$id";
            up.Parameters.AddWithValue("$id", credentialId.ToString());
            up.Parameters.AddWithValue("$t", Utc(DateTime.UtcNow));
            up.ExecuteNonQuery();
        }
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM credentials WHERE id=$id";
            del.Parameters.AddWithValue("$id", credentialId.ToString());
            del.ExecuteNonQuery();
        }
        tx.Commit();
        return affected;
    }

    // ───────────── History ─────────────

    public void AddHistory(HistoryEntry h)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO history(space_id,asset_id,profile_id,kind,result,detail,at_utc) VALUES($s,$a,$p,$k,$r,$d,$t)";
        cmd.Parameters.AddWithValue("$s", (object?)h.SpaceId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$a", (object?)h.AssetId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$p", (object?)h.ProfileId?.ToString() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$k", h.Kind);
        cmd.Parameters.AddWithValue("$r", (object?)h.Result ?? DBNull.Value);
        // The detail is limited so as not to carry long output or sensitive data.
        cmd.Parameters.AddWithValue("$d", h.Detail is null ? DBNull.Value : h.Detail.Length > 300 ? h.Detail[..300] : h.Detail);
        cmd.Parameters.AddWithValue("$t", Utc(h.AtUtc));
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<HistoryEntry> GetHistory(Guid? spaceId = null, int limit = 500)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,space_id,asset_id,profile_id,kind,result,detail,at_utc FROM history"
            + (spaceId is null ? "" : " WHERE space_id=$s") + " ORDER BY id DESC LIMIT $l";
        if (spaceId is { } s) cmd.Parameters.AddWithValue("$s", s.ToString());
        cmd.Parameters.AddWithValue("$l", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<HistoryEntry>();
        while (r.Read())
            list.Add(new HistoryEntry
            {
                Id = r.GetInt64(0), SpaceId = r.IsDBNull(1) ? null : Guid.Parse(r.GetString(1)),
                AssetId = r.IsDBNull(2) ? null : Guid.Parse(r.GetString(2)),
                ProfileId = r.IsDBNull(3) ? null : Guid.Parse(r.GetString(3)),
                Kind = r.GetString(4), Result = NullStr(r, 5), Detail = NullStr(r, 6), AtUtc = ParseUtc(r.GetString(7)),
            });
        return list;
    }

    public int PurgeHistory(Guid? spaceId = null, DateTime? olderThanUtc = null)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        var where = new List<string>();
        if (spaceId is { } s) { where.Add("space_id=$s"); cmd.Parameters.AddWithValue("$s", s.ToString()); }
        if (olderThanUtc is { } o) { where.Add("at_utc<$o"); cmd.Parameters.AddWithValue("$o", Utc(o)); }
        cmd.CommandText = "DELETE FROM history" + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "");
        return cmd.ExecuteNonQuery();
    }

    // ───────────── Preferences ─────────────

    public string? GetSetting(string key)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM settings WHERE key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetSetting(string key, string? value)
    {
        using var c = Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO settings(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=$v";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", (object?)value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    // ───────────── utilities ─────────────

    internal static string Utc(DateTime d) => d.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    internal static DateTime ParseUtc(string s) => DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
    private static string? NullStr(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
}
