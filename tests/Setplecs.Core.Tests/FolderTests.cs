using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Setplecs.Core.Inventory;
using Setplecs.Core.Model;
using Setplecs.Core.Persistence;
using Setplecs.Core.Portability;

namespace Setplecs.Core.Tests;

public sealed class FolderTests
{
    private static Asset NewAsset(TestEnv env, string name, Guid? folderId = null, Guid? spaceId = null)
    {
        var a = new Asset { SpaceId = spaceId ?? env.Space.Id, Name = name, Host = $"{name}.local", FolderId = folderId };
        env.Inventory.SaveAsset(a);
        env.Inventory.SaveProfile(new ConnectionProfile { AssetId = a.Id, Protocol = Protocol.Ssh, Port = 22 });
        return a;
    }

    private static InventorySearch Search(TestEnv env)
    {
        var inv = env.Inventory;
        return new InventorySearch(inv.GetSpaces(), inv.GetAllSites(), inv.GetAssets(), inv.GetProfiles(), inv.GetAllFolders());
    }

    [Fact]
    public void Color_IsSaved_Validated_ResetToDefault_AndSurvivesBackup()
    {
        using var env = new TestEnv();
        var inv = env.Inventory;
        var linux = inv.CreateFolder(env.Space.Id, null, "Linux");
        var sub = inv.CreateFolder(env.Space.Id, linux.Id, "Web");
        Assert.Null(linux.Color);

        inv.SetFolderColor(linux.Id, "4c9aff");
        Assert.Equal("#4C9AFF", inv.GetFolders(env.Space.Id).Single(f => f.Id == linux.Id).Color);
        Assert.Null(inv.GetFolders(env.Space.Id).Single(f => f.Id == sub.Id).Color); // not inherited
        Assert.Equal("Blue", FolderColors.NameOf("#4C9AFF"));

        Assert.Throws<ArgumentException>(() => inv.SetFolderColor(linux.Id, "red"));
        Assert.Throws<ArgumentException>(() => inv.SetFolderColor(linux.Id, "#12345"));
        Assert.Throws<ArgumentException>(() => inv.SetFolderColor(Guid.NewGuid(), "#FFFFFF"));
        Assert.Equal("#4C9AFF", inv.GetFolders(env.Space.Id).Single(f => f.Id == linux.Id).Color); // unchanged after an error

        // Renaming or moving does not lose the color; the backup keeps it.
        inv.RenameFolder(linux.Id, "Servidores Linux");
        inv.SetFolderColor(sub.Id, "#3FB950");
        var zip = Path.Combine(env.Dir, "backup.zip");
        Backup.Create(env.Db, zip, "test");
        using var dst = new TestEnv();
        Backup.Restore(dst.Db, zip, Path.Combine(dst.Dir, "backups"), null);
        var restored = dst.Inventory.GetAllFolders();
        Assert.Equal("#4C9AFF", restored.Single(f => f.Id == linux.Id).Color);
        Assert.Equal("#3FB950", restored.Single(f => f.Id == sub.Id).Color);

        inv.SetFolderColor(linux.Id, null);
        Assert.Null(inv.GetFolders(env.Space.Id).Single(f => f.Id == linux.Id).Color);
    }

    [Fact]
    public void Create_Rename_RejectInvalidAndDuplicateNames()
    {
        using var env = new TestEnv();
        var inv = env.Inventory;
        var office = inv.CreateFolder(env.Space.Id, null, "  Head office ");
        Assert.Equal("Head office", office.Name);
        var fw = inv.CreateFolder(env.Space.Id, office.Id, "Firewalls");

        Assert.Throws<ArgumentException>(() => inv.CreateFolder(env.Space.Id, null, "head OFFICE")); // same level, case-insensitive
        Assert.Throws<ArgumentException>(() => inv.CreateFolder(env.Space.Id, null, "   "));
        Assert.Throws<ArgumentException>(() => inv.CreateFolder(env.Space.Id, null, "A/B"));
        Assert.Throws<ArgumentException>(() => inv.CreateFolder(env.Space.Id, null, new string('x', 101)));
        inv.CreateFolder(env.Space.Id, office.Id, "Switches");
        inv.CreateFolder(env.Space.Id, null, "Firewalls"); // same name at another level: allowed

        Assert.Throws<ArgumentException>(() => inv.RenameFolder(fw.Id, "switches"));
        inv.RenameFolder(fw.Id, "Cortafuegos");
        Assert.Equal("Head office / Cortafuegos", inv.GetFolderTree(env.Space.Id).PathOf(fw.Id));
    }

    [Fact]
    public void Move_RejectsCycles_ForeignSpaces_AndDepthOverflow()
    {
        using var env = new TestEnv();
        var inv = env.Inventory;
        var a = inv.CreateFolder(env.Space.Id, null, "A");
        var b = inv.CreateFolder(env.Space.Id, a.Id, "B");
        var c = inv.CreateFolder(env.Space.Id, b.Id, "C");

        Assert.Throws<ArgumentException>(() => inv.MoveFolder(a.Id, c.Id)); // inside its descendant
        Assert.Throws<ArgumentException>(() => inv.MoveFolder(a.Id, a.Id));

        var other = new Space { Name = "Another customer" };
        inv.SaveSpace(other);
        var foreign = inv.CreateFolder(other.Id, null, "Ajena");
        Assert.Throws<ArgumentException>(() => inv.MoveFolder(a.Id, foreign.Id));

        inv.MoveFolder(c.Id, null);
        Assert.Null(inv.GetFolderTree(env.Space.Id).Get(c.Id)!.ParentId);

        // Chain of MaxFolderDepth levels: not one more fits.
        Guid? parent = null;
        var chain = new List<Folder>();
        for (var i = 0; i < InventoryStore.MaxFolderDepth; i++) { var f = inv.CreateFolder(env.Space.Id, parent, $"N{i}"); chain.Add(f); parent = f.Id; }
        Assert.Throws<ArgumentException>(() => inv.CreateFolder(env.Space.Id, parent, "Demasiado"));
        Assert.Throws<ArgumentException>(() => inv.MoveFolder(a.Id, chain[^2].Id)); // A has one level below: it would go over
    }

    [Fact]
    public void Delete_NeverDeletesAssets_MovesContentUp_AndRenamesClashes()
    {
        using var env = new TestEnv();
        var inv = env.Inventory;
        var office = inv.CreateFolder(env.Space.Id, null, "Office");
        var fw = inv.CreateFolder(env.Space.Id, office.Id, "Firewalls");
        inv.CreateFolder(env.Space.Id, office.Id, "Switches");
        var innerSwitches = inv.CreateFolder(env.Space.Id, fw.Id, "Switches"); // will clash when moved up
        var innerFw = inv.CreateFolder(env.Space.Id, fw.Id, "Firewalls");      // same name as the one being deleted: no clash
        var a1 = NewAsset(env, "fw1", fw.Id);
        var a2 = NewAsset(env, "fw2", fw.Id);
        var a3 = NewAsset(env, "suelto", office.Id);

        var r = inv.DeleteFolder(fw.Id);

        Assert.Equal(office.Id, r.MovedTo);
        Assert.Equal(2, r.AssetsMoved);
        Assert.Equal(2, r.FoldersMoved);
        Assert.Single(r.RenamedFolders);
        var tree = inv.GetFolderTree(env.Space.Id);
        Assert.Null(tree.Get(fw.Id));
        Assert.Equal("Office / Switches (2)", tree.PathOf(innerSwitches.Id));
        Assert.Equal("Office / Firewalls", tree.PathOf(innerFw.Id));
        Assert.All(new[] { a1, a2, a3 }, a => Assert.Equal(office.Id, inv.GetAsset(a.Id)!.FolderId));
        Assert.Equal(3, inv.GetAssets(env.Space.Id).Count);

        inv.DeleteFolder(office.Id); // now everything to the root
        Assert.All(inv.GetAssets(env.Space.Id), a => Assert.Null(a.FolderId));
        Assert.Equal(3, inv.GetAssets(env.Space.Id).Count);
    }

    [Fact]
    public void Assets_CannotUseFoldersOfAnotherSpace()
    {
        using var env = new TestEnv();
        var inv = env.Inventory;
        var other = new Space { Name = "Another customer" };
        inv.SaveSpace(other);
        var foreign = inv.CreateFolder(other.Id, null, "Ajena");
        var a = NewAsset(env, "pc");
        Assert.Throws<ArgumentException>(() => inv.MoveAssets([a.Id], foreign.Id));
        a.FolderId = foreign.Id;
        Assert.Throws<ArgumentException>(() => inv.SaveAsset(a));
        Assert.Null(inv.GetAsset(a.Id)!.FolderId);

        var mine = inv.CreateFolder(env.Space.Id, null, "Mine");
        Assert.Equal(1, inv.MoveAssets([a.Id], mine.Id));
        Assert.Equal(mine.Id, inv.GetAsset(a.Id)!.FolderId);
        Assert.Equal(1, inv.MoveAssets([a.Id], null));
        Assert.Null(inv.GetAsset(a.Id)!.FolderId);
    }

    [Fact]
    public void Search_FiltersByFolder_WithAndWithoutSubfolders_AndFindsByFolderName()
    {
        using var env = new TestEnv();
        var inv = env.Inventory;
        var office = inv.CreateFolder(env.Space.Id, null, "Head office");
        var fw = inv.CreateFolder(env.Space.Id, office.Id, "Firewalls");
        NewAsset(env, "router", office.Id);
        NewAsset(env, "fortigate", fw.Id);
        NewAsset(env, "nas");
        var s = Search(env);
        var sp = env.Space.Id;

        Assert.Equal(3, s.Query(new InventoryFilter(SpaceId: sp)).Count);
        Assert.Equal(2, s.Query(new InventoryFilter(SpaceId: sp, FolderScope: FolderScope.Folder, FolderId: office.Id)).Count);
        Assert.Single(s.Query(new InventoryFilter(SpaceId: sp, FolderScope: FolderScope.Folder, FolderId: office.Id, IncludeSubfolders: false)));
        Assert.Equal("nas", Assert.Single(s.Query(new InventoryFilter(SpaceId: sp, FolderScope: FolderScope.Unfiled))).Asset.Name);

        var byName = Assert.Single(s.Query(new InventoryFilter("firewalls", sp)));
        Assert.Equal("fortigate", byName.Asset.Name);
        Assert.Equal("Head office / Firewalls", byName.FolderPath);
    }

    [Fact]
    public void CsvImport_CreatesFolderPaths_OnceAndOnlyOnce()
    {
        using var env = new TestEnv();
        const string csv = "name;host;protocol;folder\n" +
                           "fw1;10.0.0.1;ssh;Office/Firewalls\n" +
                           "fw2;10.0.0.2;ssh;office / firewalls\n" +
                           "sw1;10.0.0.3;ssh;Office/Switches\n" +
                           "nas;10.0.0.4;sftp;\n" +
                           "odd;10.0.0.5;ssh;Bad\u0001name\n";
        var r = Importers.ParseCsv(Encoding.UTF8.GetBytes(csv), "inv.csv");
        Assert.Contains(r.Warnings, w => w.Contains("folder"));
        Importers.Plan(r.Candidates, env.Inventory, env.Space.Id);
        Importers.Apply(r.Candidates, env.Inventory, env.Space.Id, DuplicateAction.Skip);

        var tree = env.Inventory.GetFolderTree(env.Space.Id);
        Assert.Equal(3, tree.All.Count); // Office, Firewalls, Switches
        var assets = env.Inventory.GetAssets(env.Space.Id).ToDictionary(a => a.Name);
        Assert.Equal("Office / Firewalls", tree.PathOf(assets["fw1"].FolderId));
        Assert.Equal(assets["fw1"].FolderId, assets["fw2"].FolderId);
        Assert.Equal("Office / Switches", tree.PathOf(assets["sw1"].FolderId));
        Assert.Null(assets["nas"].FolderId);
        Assert.Null(assets["odd"].FolderId);
    }

    [Fact]
    public void Backup_RoundTrip_KeepsFolders()
    {
        using var src = new TestEnv();
        var office = src.Inventory.CreateFolder(src.Space.Id, null, "Office");
        var fw = src.Inventory.CreateFolder(src.Space.Id, office.Id, "Firewalls");
        var a = NewAsset(src, "fw1", fw.Id);
        var zip = Path.Combine(src.Dir, "copy.setplecs-backup");
        var m = Backup.Create(src.Db, zip, "test");
        Assert.Equal(2, m.Counts["folders"]);

        using var dst = new TestEnv();
        Backup.Restore(dst.Db, zip, Path.Combine(dst.Dir, "backups"), null);
        var tree = dst.Inventory.GetFolderTree(src.Space.Id);
        Assert.Equal("Office / Firewalls", tree.PathOf(dst.Inventory.GetAsset(a.Id)!.FolderId));
    }

    [Fact]
    public void Backup_FromSchemaVersion1_IsAccepted_AndMigrated()
    {
        using var src = new TestEnv();
        var a = NewAsset(src, "antiguo");
        var snap = Path.Combine(src.Dir, "v1.db");
        src.Db.SnapshotTo(snap);
        // Turns the snapshot into a version 1 database (without folders).
        using (var c = new SqliteConnection($"Data Source={snap};Pooling=False"))
        {
            c.Open();
            foreach (var sql in new[]
                     {
                         "ALTER TABLE assets DROP COLUMN os_name", "ALTER TABLE assets DROP COLUMN os_manual", "ALTER TABLE assets DROP COLUMN os_detected_utc", // schema 3
                         "DROP INDEX ix_assets_folder", "ALTER TABLE assets DROP COLUMN folder_id", "DROP TABLE folders",                                       // schema 2
                         "DELETE FROM schema_info WHERE version>1",
                     })
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = sql;
                cmd.ExecuteNonQuery();
            }
        }
        var zip = Path.Combine(src.Dir, "v1.setplecs-backup");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(snap, "setplecs.db");
            string sha;
            using (var fs = File.OpenRead(snap)) sha = Convert.ToHexString(SHA256.HashData(fs));
            var manifest = new BackupManifest(Backup.Format, 1, 1, DateTime.UtcNow, "0.1.0", "otro", sha, Backup.Count(snap), false);
            using var s = z.CreateEntry("manifest.json").Open();
            JsonSerializer.Serialize(s, manifest);
        }

        Assert.Equal(1, Backup.Inspect(zip).SchemaVersion);
        using var dst = new TestEnv();
        dst.Inventory.CreateFolder(dst.Space.Id, null, "To be replaced");
        Backup.Restore(dst.Db, zip, Path.Combine(dst.Dir, "backups"), null);
        var restored = dst.Inventory.GetAsset(a.Id);
        Assert.NotNull(restored);
        Assert.Null(restored.FolderId);
        Assert.Empty(dst.Inventory.GetAllFolders());
    }
}
