using Setplecs.Core.Model;
using Setplecs.Core.Persistence;

namespace Setplecs.Core.Inventory;

/// <summary>
/// Illustrative data from the design references. Only loaded, at the user's request, into a “Demo” space.
/// The addresses are not assumed to belong to the local network.
/// </summary>
public static class DemoData
{
    public static Space Create(InventoryStore store)
    {
        var space = new Space { Name = "Demo", IsDemo = true };
        store.SaveSpace(space);
        var site = store.EnsureSite(space.Id, L.T("Headquarters"));
        void Add(string name, string host, Protocol p, int port, string user, string env, string? domain = null)
        {
            var a = new Asset { SpaceId = space.Id, SiteId = site.Id, Name = name, Host = host, Environment = env, Notes = L.T("Sample data (Demo).") };
            store.SaveAsset(a);
            store.SaveProfile(new ConnectionProfile { AssetId = a.Id, Protocol = p, Port = port, UserName = user, Domain = domain });
        }
        Add("srv-linux-01", "10.20.1.12", Protocol.Ssh, 22, "admin", Environments.Production);
        Add("srv-win-01", "10.20.1.24", Protocol.Rdp, 3389, L.T("operator"), Environments.Production);
        Add("nas-01", "10.20.1.30", Protocol.Sftp, 22, "admin", Environments.Production);
        Add("sw-core-01", "10.20.1.2", Protocol.Ssh, 22, "admin", Environments.Production);
        Add("lab-ubuntu", "10.30.1.15", Protocol.Ssh, 22, "admin", Environments.Lab);
        return space;
    }
}
