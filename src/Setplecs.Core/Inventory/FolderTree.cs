using Setplecs.Core.Model;

namespace Setplecs.Core.Inventory;

/// <summary>Queries over the folder tree of a space (without database access).</summary>
public sealed class FolderTree
{
    public const string PathSeparator = " / ";

    private readonly Dictionary<Guid, Folder> _byId;
    private readonly ILookup<Guid?, Folder> _children;

    public FolderTree(IEnumerable<Folder> folders)
    {
        _byId = folders.ToDictionary(f => f.Id);
        _children = _byId.Values.ToLookup(f => f.ParentId);
    }

    public IReadOnlyCollection<Folder> All => _byId.Values;
    public Folder? Get(Guid id) => _byId.GetValueOrDefault(id);

    /// <summary>Direct children in order (manual order, then name). parentId null = root of the space.</summary>
    public IReadOnlyList<Folder> Children(Guid? parentId) =>
        _children[parentId].OrderBy(f => f.SortOrder).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Ancestors from the root up to and including the folder. Tolerates data with cycles (it stops).</summary>
    public IReadOnlyList<Folder> Chain(Guid id)
    {
        var chain = new List<Folder>();
        var seen = new HashSet<Guid>();
        for (Guid? cur = id; cur is { } c && _byId.TryGetValue(c, out var f) && seen.Add(c); cur = f.ParentId)
            chain.Add(f);
        chain.Reverse();
        return chain;
    }

    /// <summary>“Head office / Firewalls”. Null if the folder does not exist.</summary>
    public string? PathOf(Guid? id) => id is { } i && _byId.ContainsKey(i) ? string.Join(PathSeparator, Chain(i).Select(f => f.Name)) : null;

    public int Depth(Guid id) => Chain(id).Count;

    /// <summary>The folder and all its descendants.</summary>
    public HashSet<Guid> Subtree(Guid id)
    {
        var set = new HashSet<Guid>();
        var stack = new Stack<Guid>([id]);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!set.Add(cur)) continue;
            foreach (var ch in _children[cur]) stack.Push(ch.Id);
        }
        return set;
    }

    /// <summary>Levels below the folder (0 if it has no subfolders).</summary>
    public int Height(Guid id)
    {
        var kids = _children[id].ToList();
        return kids.Count == 0 ? 0 : 1 + kids.Max(k => Height(k.Id));
    }

    /// <summary>Flat list in tree order, with its depth (0 = root), for pickers.</summary>
    public IReadOnlyList<(Folder Folder, int Depth)> Flatten()
    {
        var list = new List<(Folder, int)>();
        void Walk(Guid? parent, int depth)
        {
            foreach (var f in Children(parent)) { list.Add((f, depth)); Walk(f.Id, depth + 1); }
        }
        Walk(null, 0);
        return list;
    }

    public bool SiblingNameExists(Guid? parentId, string name, Guid? exceptId = null) =>
        _children[parentId].Any(f => f.Id != exceptId && string.Equals(f.Name.Trim(), name.Trim(), StringComparison.CurrentCultureIgnoreCase));

    /// <summary>Free name among siblings: “Firewalls”, “Firewalls (2)”, …</summary>
    public string FreeName(Guid? parentId, string name, Guid? exceptId = null)
    {
        if (!SiblingNameExists(parentId, name, exceptId)) return name;
        for (var i = 2; ; i++)
        {
            var candidate = $"{name} ({i})";
            if (!SiblingNameExists(parentId, candidate, exceptId)) return candidate;
        }
    }
}
