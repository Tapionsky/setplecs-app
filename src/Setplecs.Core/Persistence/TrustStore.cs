using Setplecs.Core.Model;

namespace Setplecs.Core.Persistence;

/// <summary>Trusted server identities per space and logical destination (normalized host + port).</summary>
public sealed class TrustStore(Database db)
{
    public static string NormalizeHost(string host) => host.Trim().TrimEnd('.').ToLowerInvariant();

    public IReadOnlyList<TrustEntry> Find(Guid spaceId, Protocol protocol, string host, int port, bool includeReplaced = false)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,algorithm,fingerprint,status,first_seen_utc,last_seen_utc,replaced_utc FROM trust_entries "
            + "WHERE space_id=$s AND protocol=$p AND host=$h AND port=$po" + (includeReplaced ? "" : " AND status='Trusted'")
            + " ORDER BY first_seen_utc";
        cmd.Parameters.AddWithValue("$s", spaceId.ToString());
        cmd.Parameters.AddWithValue("$p", protocol.ToString());
        cmd.Parameters.AddWithValue("$h", NormalizeHost(host));
        cmd.Parameters.AddWithValue("$po", port);
        using var r = cmd.ExecuteReader();
        var list = new List<TrustEntry>();
        while (r.Read())
            list.Add(new TrustEntry
            {
                Id = Guid.Parse(r.GetString(0)), SpaceId = spaceId, Protocol = protocol, Host = NormalizeHost(host), Port = port,
                Algorithm = r.GetString(1), Fingerprint = r.GetString(2), Status = Enum.Parse<TrustStatus>(r.GetString(3)),
                FirstSeenUtc = InventoryStore.ParseUtc(r.GetString(4)), LastSeenUtc = InventoryStore.ParseUtc(r.GetString(5)),
                ReplacedUtc = r.IsDBNull(6) ? null : InventoryStore.ParseUtc(r.GetString(6)),
            });
        return list;
    }

    public IReadOnlyList<TrustEntry> GetAll(Guid? spaceId = null)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT id,space_id,protocol,host,port,algorithm,fingerprint,status,first_seen_utc,last_seen_utc,replaced_utc FROM trust_entries"
            + (spaceId is null ? "" : " WHERE space_id=$s") + " ORDER BY host, port";
        if (spaceId is { } s) cmd.Parameters.AddWithValue("$s", s.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<TrustEntry>();
        while (r.Read())
            list.Add(new TrustEntry
            {
                Id = Guid.Parse(r.GetString(0)), SpaceId = Guid.Parse(r.GetString(1)), Protocol = Enum.Parse<Protocol>(r.GetString(2)),
                Host = r.GetString(3), Port = r.GetInt32(4), Algorithm = r.GetString(5), Fingerprint = r.GetString(6),
                Status = Enum.Parse<TrustStatus>(r.GetString(7)),
                FirstSeenUtc = InventoryStore.ParseUtc(r.GetString(8)), LastSeenUtc = InventoryStore.ParseUtc(r.GetString(9)),
                ReplacedUtc = r.IsDBNull(10) ? null : InventoryStore.ParseUtc(r.GetString(10)),
            });
        return list;
    }

    public void Add(TrustEntry e)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO trust_entries(id,space_id,protocol,host,port,algorithm,fingerprint,status,first_seen_utc,last_seen_utc)
            VALUES($id,$s,$p,$h,$po,$a,$f,'Trusted',$t,$t)
            """;
        cmd.Parameters.AddWithValue("$id", e.Id.ToString());
        cmd.Parameters.AddWithValue("$s", e.SpaceId.ToString());
        cmd.Parameters.AddWithValue("$p", e.Protocol.ToString());
        cmd.Parameters.AddWithValue("$h", NormalizeHost(e.Host));
        cmd.Parameters.AddWithValue("$po", e.Port);
        cmd.Parameters.AddWithValue("$a", e.Algorithm);
        cmd.Parameters.AddWithValue("$f", e.Fingerprint);
        cmd.Parameters.AddWithValue("$t", InventoryStore.Utc(DateTime.UtcNow));
        cmd.ExecuteNonQuery();
    }

    public void MarkSeen(Guid id)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE trust_entries SET last_seen_utc=$t WHERE id=$id";
        cmd.Parameters.AddWithValue("$t", InventoryStore.Utc(DateTime.UtcNow));
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Verified replacement: the previous entry is kept as “Replaced” (traceability) and the new one is trusted.
    /// It must only be called after an explicit decision by the user, who has compared the new fingerprint.
    /// </summary>
    public void Replace(Guid spaceId, Protocol protocol, string host, int port, string algorithm, string newFingerprint)
    {
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        using (var up = c.CreateCommand())
        {
            up.Transaction = tx;
            up.CommandText = "UPDATE trust_entries SET status='Replaced', replaced_utc=$t WHERE space_id=$s AND protocol=$p AND host=$h AND port=$po AND algorithm=$a AND status='Trusted'";
            up.Parameters.AddWithValue("$t", InventoryStore.Utc(DateTime.UtcNow));
            up.Parameters.AddWithValue("$s", spaceId.ToString());
            up.Parameters.AddWithValue("$p", protocol.ToString());
            up.Parameters.AddWithValue("$h", NormalizeHost(host));
            up.Parameters.AddWithValue("$po", port);
            up.Parameters.AddWithValue("$a", algorithm);
            up.ExecuteNonQuery();
        }
        using (var ins = c.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO trust_entries(id,space_id,protocol,host,port,algorithm,fingerprint,status,first_seen_utc,last_seen_utc)
                VALUES($id,$s,$p,$h,$po,$a,$f,'Trusted',$t,$t)
                """;
            ins.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
            ins.Parameters.AddWithValue("$s", spaceId.ToString());
            ins.Parameters.AddWithValue("$p", protocol.ToString());
            ins.Parameters.AddWithValue("$h", NormalizeHost(host));
            ins.Parameters.AddWithValue("$po", port);
            ins.Parameters.AddWithValue("$a", algorithm);
            ins.Parameters.AddWithValue("$f", newFingerprint);
            ins.Parameters.AddWithValue("$t", InventoryStore.Utc(DateTime.UtcNow));
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void Delete(Guid id)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM trust_entries WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        cmd.ExecuteNonQuery();
    }
}
