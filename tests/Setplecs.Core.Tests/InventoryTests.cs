using Setplecs.Core.Model;
using Setplecs.Core.Persistence;

namespace Setplecs.Core.Tests;

public sealed class InventoryTests
{
    [Fact]
    public void TwoSpaces_SameIp_AreIndependent()
    {
        using var env = new TestEnv();
        var a = new Space { Name = "Customer A" }; var b = new Space { Name = "Customer B" };
        env.Inventory.SaveSpace(a); env.Inventory.SaveSpace(b);
        var ra = new Asset { SpaceId = a.Id, Name = "router", Host = "192.168.1.1" };
        var rb = new Asset { SpaceId = b.Id, Name = "router", Host = "192.168.1.1" };
        env.Inventory.SaveAsset(ra); env.Inventory.SaveAsset(rb);
        env.Inventory.SaveProfile(new ConnectionProfile { AssetId = ra.Id, Protocol = Protocol.Ssh, Port = 22, UserName = "admin" });
        env.Inventory.SaveProfile(new ConnectionProfile { AssetId = rb.Id, Protocol = Protocol.Ssh, Port = 22, UserName = "admin" });

        ra.Name = "router-a"; ra.Notes = "editado"; env.Inventory.SaveAsset(ra);
        Assert.Equal("router", env.Inventory.GetAsset(rb.Id)!.Name);
        Assert.Equal(2, env.Inventory.GetAssets().Count(x => x.Host == "192.168.1.1"));

        env.Trust.Add(new TrustEntry { SpaceId = a.Id, Protocol = Protocol.Ssh, Host = "192.168.1.1", Port = 22, Algorithm = "ssh-ed25519", Fingerprint = "SHA256:x" });
        Assert.Single(env.Trust.Find(a.Id, Protocol.Ssh, "192.168.1.1", 22));
        Assert.Empty(env.Trust.Find(b.Id, Protocol.Ssh, "192.168.1.1", 22));
    }

    [Fact]
    public void Persisted_ProfileSurvivesReopen_AndSecretIsNotInDatabase()
    {
        using var env = new TestEnv();
        var asset = new Asset { SpaceId = env.Space.Id, Name = "srv", Host = "srv.lab", Tags = ["linux", "web"] };
        env.Inventory.SaveAsset(asset);
        var cred = new Credential { Alias = "admin lab", Kind = CredentialKind.Password, UserName = "admin" };
        env.Inventory.SaveCredential(cred);
        env.Secrets.Write(cred.SecretRef, "admin", "Secret-That-Must-Not-Appear-123");
        var p = new ConnectionProfile { AssetId = asset.Id, Protocol = Protocol.Rdp, Port = 3389, UserName = "admin", Domain = "LAB",
            AuthMode = AuthMode.Password, CredentialId = cred.Id };
        p.Rdp.RedirectDrives = false; p.Rdp.Resolution = "1280x800";
        env.Inventory.SaveProfile(p);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var reopened = new InventoryStore(new Database(env.Db.FilePath));
        reopened.Db.Migrate();
        var p2 = Assert.Single(reopened.GetProfiles(asset.Id));
        Assert.Equal("1280x800", p2.Rdp.Resolution);
        Assert.Equal(cred.Id, p2.CredentialId);
        Assert.Equal(["linux", "web"], reopened.GetAsset(asset.Id)!.Tags);

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(env.Dir))
            Assert.DoesNotContain("Secret-That-Must-Not-Appear", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(f)));
    }

    [Fact]
    public void DeletingCredential_ListsAffectedProfiles_AndSwitchesThemToAsk()
    {
        using var env = new TestEnv();
        var asset = new Asset { SpaceId = env.Space.Id, Name = "srv", Host = "10.0.0.1" };
        env.Inventory.SaveAsset(asset);
        var cred = new Credential { Alias = "compartida", Kind = CredentialKind.Password };
        env.Inventory.SaveCredential(cred);
        var p1 = new ConnectionProfile { AssetId = asset.Id, Protocol = Protocol.Ssh, Port = 22, AuthMode = AuthMode.Password, CredentialId = cred.Id };
        var p2 = new ConnectionProfile { AssetId = asset.Id, Protocol = Protocol.Sftp, Port = 22, AuthMode = AuthMode.Password, CredentialId = cred.Id };
        env.Inventory.SaveProfile(p1); env.Inventory.SaveProfile(p2);

        env.Inventory.DeleteProfile(p1.Id);
        Assert.NotNull(env.Inventory.GetCredential(cred.Id)); // deleting a profile does not delete the credential

        var affected = env.Inventory.DeleteCredential(cred.Id);
        Assert.Equal(p2.Id, Assert.Single(affected).Id);
        var after = env.Inventory.GetProfile(p2.Id)!;
        Assert.Null(after.CredentialId);
        Assert.Equal(AuthMode.Ask, after.AuthMode);
    }

    [Fact]
    public void MigrationRefusesNewerSchema()
    {
        using var env = new TestEnv();
        using (var c = env.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO schema_info(version) VALUES (99)";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<InvalidOperationException>(() => env.Db.Migrate());
    }
}
