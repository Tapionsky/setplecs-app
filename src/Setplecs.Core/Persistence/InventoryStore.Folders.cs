using Microsoft.Data.Sqlite;
using Setplecs.Core.Inventory;
using Setplecs.Core.Model;

namespace Setplecs.Core.Persistence;

/// <summary>Result of deleting a folder: what was moved to the parent folder.</summary>
public sealed record FolderDeletion(Guid? MovedTo, int AssetsMoved, int FoldersMoved, IReadOnlyList<string> RenamedFolders);

public sealed partial class InventoryStore
{
    /// <summary>Maximum depth of the tree (avoids absurd trees; no reasonable organization reaches it).</summary>
    public const int MaxFolderDepth = 10;
    public const int MaxFolderNameLength = 100;

    public IReadOnlyList<Folder> GetFolders(Guid spaceId)
    {
        using var c = Db.Open();
        return ReadFolders(c, null, spaceId);
    }

    public IReadOnlyList<Folder> GetAllFolders()
    {
        using var c = Db.Open();
        return ReadFolders(c, null, null);
    }

    public FolderTree GetFolderTree(Guid spaceId) => new(GetFolders(spaceId));

    /// <summary>Normalizes and validates the name. “/” is reserved as the path separator (CSV import).</summary>
    public static string ValidateFolderName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) throw new ArgumentException(L.T("The folder needs a name."));
        if (n.Length > MaxFolderNameLength) throw new ArgumentException(L.F($"The folder name cannot be longer than {MaxFolderNameLength} characters."));
        if (n.Contains('/') || n.Contains('\\')) throw new ArgumentException(L.T("The folder name cannot contain “/” or “\\”."));
        if (n.Any(char.IsControl)) throw new ArgumentException(L.T("The folder name contains invalid characters."));
        return n;
    }

    public Folder CreateFolder(Guid spaceId, Guid? parentId, string name)
    {
        var n = ValidateFolderName(name);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var tree = new FolderTree(ReadFolders(c, tx, spaceId));
        if (parentId is { } pid)
        {
            if (tree.Get(pid) is null) throw new ArgumentException(L.T("The parent folder does not exist in this space."));
            if (tree.Depth(pid) + 1 > MaxFolderDepth) throw new ArgumentException(L.F($"No more than {MaxFolderDepth} folder levels are allowed."));
        }
        if (tree.SiblingNameExists(parentId, n)) throw new ArgumentException(L.F($"There is already a folder “{n}” at this level."));
        var f = new Folder { SpaceId = spaceId, ParentId = parentId, Name = n, SortOrder = tree.Children(parentId).Count };
        Insert(c, tx, f);
        tx.Commit();
        return f;
    }

    public void RenameFolder(Guid id, string name)
    {
        var n = ValidateFolderName(name);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var f = ReadFolder(c, tx, id) ?? throw new ArgumentException(L.T("The folder does not exist."));
        var tree = new FolderTree(ReadFolders(c, tx, f.SpaceId));
        if (tree.SiblingNameExists(f.ParentId, n, id)) throw new ArgumentException(L.F($"There is already a folder “{n}” at this level."));
        Exec(c, tx, "UPDATE folders SET name=$n WHERE id=$id", ("$n", n), ("$id", id.ToString()));
        tx.Commit();
    }

    /// <summary>Changes the color of a folder (null = default). Subfolders keep their own.</summary>
    public void SetFolderColor(Guid id, string? color)
    {
        var value = FolderColors.Normalize(color);
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        if (Exec(c, tx, "UPDATE folders SET color=$col WHERE id=$id", ("$col", (object?)value ?? DBNull.Value), ("$id", id.ToString())) == 0)
            throw new ArgumentException(L.T("The folder does not exist."));
        tx.Commit();
    }

    /// <summary>Moves a folder (with all its contents) under another in the same space, or to the root with null.</summary>
    public void MoveFolder(Guid id, Guid? newParentId)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var f = ReadFolder(c, tx, id) ?? throw new ArgumentException(L.T("The folder does not exist."));
        if (f.ParentId == newParentId) return;
        var tree = new FolderTree(ReadFolders(c, tx, f.SpaceId));
        if (newParentId is { } np)
        {
            if (tree.Get(np) is null) throw new ArgumentException(L.T("The destination folder does not exist in this space."));
            if (tree.Subtree(id).Contains(np)) throw new ArgumentException(L.T("A folder cannot be moved into itself or its subfolders."));
            if (tree.Depth(np) + 1 + tree.Height(id) > MaxFolderDepth) throw new ArgumentException(L.F($"No more than {MaxFolderDepth} folder levels are allowed."));
        }
        if (tree.SiblingNameExists(newParentId, f.Name, id)) throw new ArgumentException(L.F($"There is already a folder “{f.Name}” at the destination."));
        Exec(c, tx, "UPDATE folders SET parent_id=$p, sort_order=$o WHERE id=$id",
            ("$p", (object?)newParentId?.ToString() ?? DBNull.Value), ("$o", tree.Children(newParentId).Count), ("$id", id.ToString()));
        tx.Commit();
    }

    /// <summary>
    /// Deletes the folder. It never deletes devices: devices and subfolders move to the parent folder (or to the root).
    /// If a subfolder's name clashes at the destination, it is renamed (“Name (2)”).
    /// </summary>
    public FolderDeletion DeleteFolder(Guid id)
    {
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var f = ReadFolder(c, tx, id) ?? throw new ArgumentException(L.T("The folder does not exist."));
        var all = ReadFolders(c, tx, f.SpaceId).ToList();
        var renamed = new List<string>();
        var foldersMoved = 0;
        foreach (var child in all.Where(x => x.ParentId == id).OrderBy(x => x.SortOrder).ToList())
        {
            var tree = new FolderTree(all.Where(x => x.Id != id)); // the folder being deleted does not count as a sibling
            var name = tree.FreeName(f.ParentId, child.Name, child.Id);
            if (name != child.Name) renamed.Add($"«{child.Name}» → «{name}»");
            Exec(c, tx, "UPDATE folders SET parent_id=$p, name=$n WHERE id=$id",
                ("$p", (object?)f.ParentId?.ToString() ?? DBNull.Value), ("$n", name), ("$id", child.Id.ToString()));
            child.ParentId = f.ParentId; child.Name = name;
            foldersMoved++;
        }
        var assetsMoved = Exec(c, tx, "UPDATE assets SET folder_id=$p WHERE folder_id=$id",
            ("$p", (object?)f.ParentId?.ToString() ?? DBNull.Value), ("$id", id.ToString()));
        Exec(c, tx, "DELETE FROM folders WHERE id=$id", ("$id", id.ToString()));
        tx.Commit();
        return new FolderDeletion(f.ParentId, assetsMoved, foldersMoved, renamed);
    }

    /// <summary>Moves devices to a folder (null = root). They must all belong to the folder's space.</summary>
    public int MoveAssets(IEnumerable<Guid> assetIds, Guid? folderId)
    {
        var ids = assetIds.Distinct().ToList();
        if (ids.Count == 0) return 0;
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        Guid? space = folderId is { } fid ? FolderSpace(c, tx, fid) ?? throw new ArgumentException(L.T("The destination folder does not exist.")) : null;
        var moved = 0;
        foreach (var aid in ids)
        {
            var assetSpace = Scalar(c, tx, "SELECT space_id FROM assets WHERE id=$id", ("$id", aid.ToString())) as string;
            if (assetSpace is null) continue;
            if (space is { } s && Guid.Parse(assetSpace) != s)
                throw new ArgumentException(L.T("Devices cannot be moved to a folder in another space."));
            moved += Exec(c, tx, "UPDATE assets SET folder_id=$f, updated_utc=$u WHERE id=$id",
                ("$f", (object?)folderId?.ToString() ?? DBNull.Value), ("$u", Utc(DateTime.UtcNow)), ("$id", aid.ToString()));
        }
        tx.Commit();
        return moved;
    }

    /// <summary>Returns the folder for a path “A/B/C” of the space, creating the missing ones (import).</summary>
    public Folder EnsureFolderPath(Guid spaceId, string path)
    {
        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ValidateFolderName).ToList();
        if (parts.Count == 0) throw new ArgumentException(L.T("Empty folder path."));
        if (parts.Count > MaxFolderDepth) throw new ArgumentException(L.F($"No more than {MaxFolderDepth} folder levels are allowed."));
        using var c = Db.Open();
        using var tx = c.BeginTransaction();
        var all = ReadFolders(c, tx, spaceId).ToList();
        Folder? current = null;
        foreach (var part in parts)
        {
            var existing = all.FirstOrDefault(f => f.ParentId == current?.Id && string.Equals(f.Name, part, StringComparison.CurrentCultureIgnoreCase));
            if (existing is null)
            {
                existing = new Folder { SpaceId = spaceId, ParentId = current?.Id, Name = part, SortOrder = all.Count(f => f.ParentId == current?.Id) };
                Insert(c, tx, existing);
                all.Add(existing);
            }
            current = existing;
        }
        tx.Commit();
        return current!;
    }

    // ───────────── helpers ─────────────

    private static List<Folder> ReadFolders(SqliteConnection c, SqliteTransaction? tx, Guid? spaceId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id,space_id,parent_id,name,sort_order,created_utc,color FROM folders" + (spaceId is null ? "" : " WHERE space_id=$s");
        if (spaceId is { } s) cmd.Parameters.AddWithValue("$s", s.ToString());
        using var r = cmd.ExecuteReader();
        var list = new List<Folder>();
        while (r.Read())
            list.Add(new Folder
            {
                Id = Guid.Parse(r.GetString(0)), SpaceId = Guid.Parse(r.GetString(1)),
                ParentId = r.IsDBNull(2) ? null : Guid.Parse(r.GetString(2)),
                Name = r.GetString(3), SortOrder = r.GetInt32(4), CreatedUtc = ParseUtc(r.GetString(5)),
                Color = r.IsDBNull(6) ? null : r.GetString(6),
            });
        return list;
    }

    private static Folder? ReadFolder(SqliteConnection c, SqliteTransaction tx, Guid id)
    {
        var space = FolderSpace(c, tx, id);
        return space is null ? null : ReadFolders(c, tx, space).FirstOrDefault(f => f.Id == id);
    }

    private static Guid? FolderSpace(SqliteConnection c, SqliteTransaction tx, Guid id) =>
        Scalar(c, tx, "SELECT space_id FROM folders WHERE id=$id", ("$id", id.ToString())) is string s ? Guid.Parse(s) : null;

    private static void Insert(SqliteConnection c, SqliteTransaction tx, Folder f) =>
        Exec(c, tx, "INSERT INTO folders(id,space_id,parent_id,name,sort_order,created_utc,color) VALUES($id,$s,$p,$n,$o,$c,$col)",
            ("$id", f.Id.ToString()), ("$s", f.SpaceId.ToString()), ("$p", (object?)f.ParentId?.ToString() ?? DBNull.Value),
            ("$n", f.Name), ("$o", f.SortOrder), ("$c", Utc(f.CreatedUtc)), ("$col", (object?)FolderColors.Normalize(f.Color) ?? DBNull.Value));

    private static int Exec(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object Value)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        return cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection c, SqliteTransaction tx, string sql, params (string Name, object Value)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v);
        return cmd.ExecuteScalar();
    }
}
