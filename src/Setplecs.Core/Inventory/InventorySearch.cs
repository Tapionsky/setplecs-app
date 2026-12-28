using System.Globalization;
using System.Text;
using Setplecs.Core.Model;

namespace Setplecs.Core.Inventory;

/// <summary>Inventory row: a profile of an asset, with its context (space and site).</summary>
public sealed record InventoryRow(Space Space, Asset Asset, ConnectionProfile Profile, Site? Site)
{
    public string Key => Profile.Id.ToString();
    /// <summary>Path of the device's folder (“Head office / Firewalls”), or null if it is at the root.</summary>
    public string? FolderPath { get; init; }
    internal string SearchText { get; init; } = "";
}

/// <summary>Folder selected in the tree.</summary>
public enum FolderScope { All, Folder, Unfiled }

public sealed record InventoryFilter(
    string? Text = null, Guid? SpaceId = null, Guid? SiteId = null, string? Environment = null, Protocol? Protocol = null,
    bool FavoritesOnly = false, FolderScope FolderScope = FolderScope.All, Guid? FolderId = null, bool IncludeSubfolders = true,
    string? OperatingSystem = null);

/// <summary>
/// Local in-memory search (full inventory loaded). By alias, name, IP, host name, customer, site or tag.
/// By default it filters by the active space; without a space it searches globally.
/// </summary>
public sealed class InventorySearch
{
    private readonly List<InventoryRow> _rows;
    private readonly Dictionary<Guid, FolderTree> _trees;

    public InventorySearch(IEnumerable<Space> spaces, IEnumerable<Site> sites, IEnumerable<Asset> assets, IEnumerable<ConnectionProfile> profiles,
        IEnumerable<Folder>? folders = null)
    {
        var sp = spaces.ToDictionary(s => s.Id);
        var st = sites.ToDictionary(s => s.Id);
        _trees = (folders ?? []).GroupBy(f => f.SpaceId).ToDictionary(g => g.Key, g => new FolderTree(g));
        var byAsset = profiles.GroupBy(p => p.AssetId).ToDictionary(g => g.Key, g => g.ToList());
        _rows = [];
        foreach (var a in assets)
        {
            if (!sp.TryGetValue(a.SpaceId, out var space)) continue;
            Site? site = a.SiteId is { } sid && st.TryGetValue(sid, out var s) ? s : null;
            var folderPath = _trees.GetValueOrDefault(a.SpaceId)?.PathOf(a.FolderId);
            foreach (var p in byAsset.GetValueOrDefault(a.Id) ?? [])
            {
                var text = Normalize(string.Join(' ', new[] { a.Name, a.Alias, a.Host, space.Name, site?.Name, folderPath, a.OsName, a.Environment, p.Protocol.ToString(), ProtocolText.Short(p), p.Path, p.UserName }
                    .Concat(a.Tags).Where(x => !string.IsNullOrEmpty(x))));
                _rows.Add(new InventoryRow(space, a, p, site) { FolderPath = folderPath, SearchText = text });
            }
        }
    }

    public FolderTree TreeOf(Guid spaceId) => _trees.GetValueOrDefault(spaceId) ?? new FolderTree([]);

    public int Count => _rows.Count;

    public IReadOnlyList<InventoryRow> Query(InventoryFilter f)
    {
        var tokens = Normalize(f.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<InventoryRow> q = _rows;
        if (f.SpaceId is { } sid) q = q.Where(r => r.Space.Id == sid);
        if (f.SiteId is { } site) q = q.Where(r => r.Asset.SiteId == site);
        if (!string.IsNullOrEmpty(f.Environment)) q = q.Where(r => string.Equals(r.Asset.Environment, f.Environment, StringComparison.OrdinalIgnoreCase));
        if (f.Protocol is { } pr) q = q.Where(r => r.Profile.Protocol == pr);
        if (f.FavoritesOnly) q = q.Where(r => r.Asset.Favorite);
        if (!string.IsNullOrEmpty(f.OperatingSystem)) q = q.Where(r => string.Equals(r.Asset.OsName, f.OperatingSystem, StringComparison.OrdinalIgnoreCase));
        if (f.FolderScope == FolderScope.Unfiled)
            q = q.Where(r => r.FolderPath is null); // without a folder, or with a folder that no longer exists
        else if (f.FolderScope == FolderScope.Folder && f.FolderId is { } fid)
        {
            HashSet<Guid> ids = [fid];
            if (f.IncludeSubfolders) foreach (var t in _trees.Values) if (t.Get(fid) != null) ids = t.Subtree(fid);
            q = q.Where(r => r.Asset.FolderId is { } af && ids.Contains(af));
        }
        if (tokens.Length > 0) q = q.Where(r => tokens.All(t => r.SearchText.Contains(t, StringComparison.Ordinal)));
        return q.OrderBy(r => r.Asset.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(r => r.Profile.Protocol)
                .ThenBy(r => r.Space.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
    }

    /// <summary>Lower case without accents, to find “produccion” and “Producción” alike.</summary>
    public static string Normalize(string s)
    {
        var d = s.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString();
    }
}
