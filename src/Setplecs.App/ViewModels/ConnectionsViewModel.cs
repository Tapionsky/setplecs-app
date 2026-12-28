using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Setplecs.App.Infrastructure;
using Setplecs.Core.Inventory;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;

namespace Setplecs.App.ViewModels;

public sealed class RowViewModel(InventoryRow row, bool showContext, bool showFolder = false) : ObservableObject
{
    public InventoryRow Row { get; } = row;
    /// <summary>Folder path under the name, when the row is not in the selected folder (subfolders or “All”).</summary>
    public bool ShowFolder { get; } = showFolder && !showContext && row.FolderPath != null;
    public string? FolderText => Row.FolderPath;
    public Guid ProfileId => Row.Profile.Id;
    public string Name => Row.Asset.Name;
    public string? Alias => Row.Asset.Alias;
    public string Host => Row.Asset.Host;
    public string ProtocolText => Core.Model.ProtocolText.Short(Row.Profile);
    public string Environment => Row.Asset.Environment;
    public bool HasEnvironment => !string.IsNullOrWhiteSpace(Environment);
    public string Context => (Row.Site is null ? Row.Space.Name : $"{Row.Space.Name} · {Row.Site.Name}")
                             + (Row.FolderPath is { } f ? $" · {f}" : "");
    public bool ShowContext { get; } = showContext;
    public bool Favorite => Row.Asset.Favorite;

    // Operating system: what was detected is shown dimmed, with the date in the tooltip.
    public string OsText => Row.Asset.OsName ?? "";
    public bool HasOs => !string.IsNullOrEmpty(Row.Asset.OsName);
    public bool OsIsDetected => HasOs && !Row.Asset.OsManual;
    public string? OsToolTip => !HasOs ? null
        : Row.Asset.OsManual ? L.T("Set manually")
        : Row.Asset.OsDetectedUtc is { } d ? L.F($"Detected automatically on {d.ToLocalTime():yyyy-MM-dd HH:mm}") : L.T("Detected automatically");
    /// <summary>Line in the details panel: customer, site, folder and system.</summary>
    public string DetailLine => HasOs ? $"{Context} · {OsText}" + (OsIsDetected ? L.T(" (detected)") : "") : Context;
    public string IconKey => Row.Profile.Protocol switch
    {
        Protocol.Rdp => "I.Monitor",
        Protocol.Sftp => "I.Folder",
        Protocol.Https => "I.Globe",
        Protocol.Serial => "I.Serial",
        Protocol.Database => "I.Database",
        _ => "I.Prompt",
    };
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrEmpty(Row.Profile.UserName))
                parts.Add(string.IsNullOrEmpty(Row.Profile.Domain) ? Row.Profile.UserName! : $"{Row.Profile.Domain}\\{Row.Profile.UserName}");
            if (Row.Profile.Protocol == Protocol.Serial)
            {
                parts.Add(Row.Profile.Path ?? "COM?");
                parts.Add(Row.Profile.Serial.Short);
                return string.Join("  ·  ", parts);
            }
            parts.Add(Host);
            parts.Add(Loc.F("Conn.Port", Row.Profile.Port));
            if (Row.Profile.Protocol == Protocol.Database && !string.IsNullOrWhiteSpace(Row.Profile.Db.Database)) parts.Add(Row.Profile.Db.Database!);
            return string.Join("  ·  ", parts);
        }
    }
    /// <summary>Details in a column; only those that have a value.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Facts
    {
        get
        {
            var p = Row.Profile;
            var serial = p.Protocol == Protocol.Serial;
            var user = string.IsNullOrEmpty(p.UserName) ? null : string.IsNullOrEmpty(p.Domain) ? p.UserName : $"{p.Domain}\\{p.UserName}";
            (string Key, string? Value)[] all =
            [
                (L.T("User"), user), (serial ? L.T("Serial port") : L.T("Address"), serial ? p.Path ?? "COM?" : Host),
                (serial ? L.T("Speed") : L.T("Port"), serial ? p.Serial.Short : p.Port.ToString()),
                (L.T("Database"), p.Protocol == Protocol.Database ? p.Db.Database : null),
                (L.T("Folder"), FolderText), (L.T("Site"), Row.Site?.Name), (L.T("Environment"), Environment),
            ];
            return [.. all.Where(f => !string.IsNullOrWhiteSpace(f.Value)).Select(f => KeyValuePair.Create(f.Key, f.Value!))];
        }
    }
    public string AccessibleName => $"{Name}, {Host}, {ProtocolText}" + (HasOs ? $", {OsText}" : "") + $", {Environment}, {Context}";
}

/// <summary>“Connections” view: inventory, search, filters and an inspector bound to the row by ID.</summary>
public sealed class ConnectionsViewModel : ObservableObject
{
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _debounce;
    private InventorySearch? _search;

    public ObservableCollection<RowViewModel> Rows { get; } = [];
    public ObservableCollection<OpenSessionInfo> SelectedSessions { get; } = [];
    public ObservableCollection<string> SiteOptions { get; } = [];
    public ObservableCollection<string> EnvironmentOptions { get; } = [];
    public ObservableCollection<string> OsOptions { get; } = [];
    public string[] ProtocolOptions { get; } = [L.T("All"), "SSH", "SFTP", "RDP", "HTTPS", "COM", L.T("Database")];

    public ConnectionsViewModel(MainViewModel main)
    {
        _main = main;
        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _debounce.Tick += (_, _) => { _debounce.Stop(); ApplyFilter(); };
        AppServices.Current.Sessions.Changed += () => Ui.Post(() => { RefreshInspector(); RefreshSessionDots(); });
        AppServices.Current.InventoryChanged += Reload;
    }

    private string _searchText = "";
    public string SearchText { get => _searchText; set { if (Set(ref _searchText, value)) Restart(); } }
    private bool _global;
    public bool GlobalSearch
    {
        get => _global;
        set
        {
            if (!Set(ref _global, value)) return;
            Raise(nameof(FoldersActive)); Raise(nameof(CurrentFolderId));
            ApplyFilter();
        }
    }
    private string _siteFilter = L.T("All");
    public string SiteFilter { get => _siteFilter; set { if (Set(ref _siteFilter, value)) ApplyFilter(); } }
    private string _envFilter = L.T("All");
    public string EnvironmentFilter { get => _envFilter; set { if (Set(ref _envFilter, value)) ApplyFilter(); } }
    private string _protoFilter = L.T("All");
    public string ProtocolFilter { get => _protoFilter; set { if (Set(ref _protoFilter, value)) ApplyFilter(); } }
    private string _osFilter = L.T("All");
    public string OsFilter { get => _osFilter; set { if (Set(ref _osFilter, value)) ApplyFilter(); } }
    public bool HasActiveFilters => SiteFilter != L.T("All") || EnvironmentFilter != L.T("All") || ProtocolFilter != L.T("All") || OsFilter != L.T("All") || GlobalSearch;

    private RowViewModel? _selected;
    public RowViewModel? Selected
    {
        get => _selected;
        set { if (Set(ref _selected, value)) { _selectedId = value?.ProfileId; RefreshInspector(); } }
    }
    private Guid? _selectedId;

    public bool HasSelection => Selected != null;
    public bool InventoryEmpty => _search is { Count: 0 };
    public bool NoResults => !InventoryEmpty && Rows.Count == 0;
    public bool HasRows => Rows.Count > 0;
    public bool HasOpenSession => SelectedSessions.Count > 0;
    public bool HasSeveralSessions => SelectedSessions.Count > 1;
    private OpenSessionInfo? _selectedSession;
    public OpenSessionInfo? SelectedSession { get => _selectedSession; set => Set(ref _selectedSession, value); }

    public string PrimaryActionText => Selected?.Row.Profile.Protocol == Protocol.Https ? Loc.T("Conn.Open")
        : HasOpenSession ? Loc.T("Conn.GoToSession") : Loc.T("Conn.Connect");

    public string ResultSummary => GlobalSearch || Selected?.ShowContext == true
        ? L.F($"{Rows.Count} result(s) in all spaces") : L.F($"{Rows.Count} profile(s)");

    // ───────────── folders and sidebar tree ─────────────

    /// <summary>Tree of the active space for the sidebar: folders and, inside them, their connections (one profile per line).
    /// Connections without a folder go at the root, after the folders.</summary>
    public ObservableCollection<FolderNodeViewModel> TreeNodes { get; } = [];
    private readonly HashSet<Guid> _expanded = [];
    private string? _selectedNodeKey;
    private Guid? _treeSpace;

    private FolderNodeViewModel? _selectedNode;
    /// <summary>Node selected in the tree. Choosing a folder filters the table by it.</summary>
    public FolderNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (!Set(ref _selectedNode, value)) return;
            _selectedNodeKey = value?.Key;
            if (value is { IsFolder: true }) FolderFilterId = value.Id;
            else if (value?.Row is { } r && Rows.FirstOrDefault(x => x.ProfileId == r.Profile.Id) is { } row) Selected = row;
            Raise(nameof(CanEditFolder));
        }
    }

    private Guid? _folderFilterId;
    /// <summary>Folder that filters the Connections table; null = all connections in the space.</summary>
    public Guid? FolderFilterId
    {
        get => _folderFilterId;
        set
        {
            if (!Set(ref _folderFilterId, value)) return;
            Raise(nameof(CurrentFolderId)); Raise(nameof(IsAllSelected));
            ApplyFilter();
        }
    }

    /// <summary>Shows all connections in the space (“Connections” header of the tree).</summary>
    public void ShowAll()
    {
        if (_selectedNode is { } n) n.IsSelected = false;
        _selectedNode = null; _selectedNodeKey = null;
        Raise(nameof(SelectedNode)); Raise(nameof(CanEditFolder));
        FolderFilterId = null;
    }

    public bool IsAllSelected => FolderFilterId is null;
    /// <summary>Folder proposed for creating a new connection.</summary>
    public Guid? CurrentFolderId => GlobalSearch ? null : SelectedNode?.IsFolder == true ? SelectedNode.Id : FolderFilterId;
    public bool CanEditFolder => SelectedNode?.IsFolder == true;
    public bool HasSpace => _main.SelectedSpace != null;
    public bool FoldersActive => HasSpace && !GlobalSearch;

    private bool _includeSubfolders = true;
    public bool IncludeSubfolders { get => _includeSubfolders; set { if (Set(ref _includeSubfolders, value)) ApplyFilter(); } }

    private string _treeFilter = "";
    /// <summary>Tree filter (sidebar field): shows only what matches and expands its folders.</summary>
    public string TreeFilter { get => _treeFilter; set { if (Set(ref _treeFilter, value)) { Raise(nameof(HasTreeFilter)); RebuildTree(); } } }
    public bool HasTreeFilter => !string.IsNullOrWhiteSpace(TreeFilter);
    public bool TreeEmpty => HasSpace && TreeNodes.Count == 0;
    public string TreeEmptyText => HasTreeFilter ? L.T("Nothing matches the filter.") : L.T("This space has no connections yet.");

    /// <summary>“Customer / Head office / Firewalls · 3 connections”.</summary>
    public string Breadcrumb
    {
        get
        {
            var space = _main.SelectedSpace;
            if (space is null || GlobalSearch) return ResultSummary;
            var path = FolderFilterId is { } fid ? _search?.TreeOf(space.Id).PathOf(fid) : null;
            return L.F($"{(path is null ? space.Name : $"{space.Name} / {path}")} · {Rows.Count} connection(s)");
        }
    }

    public string NoResultsText => IsEmptyFolder ? Loc.T("Conn.FolderEmpty") : Loc.T("Conn.NoResults");

    /// <summary>The folder in the filter has no connections (no search): offers to create one there.</summary>
    public bool IsEmptyFolder => NoResults && string.IsNullOrWhiteSpace(SearchText) && FoldersActive && FolderFilterId != null;

    /// <summary>Expands the folder (and its parents) the next time the tree is reloaded.</summary>
    public void RevealFolder(Guid folderId)
    {
        if (_main.SelectedSpace is { } s && _search != null)
            foreach (var f in _search.TreeOf(s.Id).Chain(folderId)) _expanded.Add(f.Id);
        else _expanded.Add(folderId);
    }

    private void RebuildTree()
    {
        var space = _main.SelectedSpace;
        if (space?.Id != _treeSpace)
        {
            _expanded.Clear(); _selectedNodeKey = null; _treeSpace = space?.Id;
            _folderFilterId = null; Raise(nameof(FolderFilterId)); Raise(nameof(CurrentFolderId)); Raise(nameof(IsAllSelected));
        }
        else if (!HasTreeFilter)
            foreach (var n in Flatten(TreeNodes).Where(n => n.IsFolder)) { if (n.IsExpanded) _expanded.Add(n.Id!.Value); else _expanded.Remove(n.Id!.Value); }
        TreeNodes.Clear();
        if (space is null || _search is null) { SetSelectedSilently(null); RaiseTree(); return; }

        var tree = _search.TreeOf(space.Id);
        var rows = _search.Query(new InventoryFilter(SpaceId: space.Id));
        var tokens = InventorySearch.Normalize(TreeFilter).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool Matches(params string?[] texts)
        {
            var t = InventorySearch.Normalize(string.Join(' ', texts.Where(x => x != null)));
            return tokens.All(k => t.Contains(k, StringComparison.Ordinal));
        }
        var byFolder = rows.ToLookup(r => r.FolderPath is null ? null : r.Asset.FolderId);
        var filtering = tokens.Length > 0;

        // Returns the number of connections added under the parent.
        int Add(ObservableCollection<FolderNodeViewModel> into, Guid? parent, bool parentMatched)
        {
            var total = 0;
            foreach (var f in tree.Children(parent))
            {
                var node = FolderNodeViewModel.ForFolder(f, tree.PathOf(f.Id)!);
                var selfMatch = parentMatched || (filtering && Matches(f.Name));
                var n = Add(node.Children, f.Id, selfMatch);
                if (filtering && n == 0 && !selfMatch) continue;
                node.Count = n;
                node.IsExpanded = filtering || _expanded.Contains(f.Id);
                into.Add(node);
                total += n;
            }
            foreach (var r in byFolder[parent])
            {
                if (filtering && !parentMatched && !Matches(r.Asset.Name, r.Asset.Alias, r.Asset.Host, r.Profile.Protocol.ToString() + " " + Core.Model.ProtocolText.Short(r.Profile) + " " + r.Profile.Path, r.Asset.Tags.Count > 0 ? string.Join(' ', r.Asset.Tags) : null)) continue;
                into.Add(FolderNodeViewModel.ForConnection(r));
                total++;
            }
            return total;
        }
        Add(TreeNodes, null, false);
        RefreshSessionDots();

        var sel = _selectedNodeKey is null ? null : Flatten(TreeNodes).FirstOrDefault(n => n.Key == _selectedNodeKey);
        if (sel is null && FolderFilterId is { } ff) sel = Flatten(TreeNodes).FirstOrDefault(n => n.Id == ff);
        if (sel != null)
        {
            // The selection must be visible: its folders are expanded.
            var folderId = sel.IsFolder ? sel.Folder!.ParentId : sel.Row!.Asset.FolderId;
            if (folderId is { } fid)
                foreach (var anc in tree.Chain(fid))
                    if (Flatten(TreeNodes).FirstOrDefault(n => n.Id == anc.Id) is { } an) an.IsExpanded = true;
            sel.IsSelected = true;
        }
        SetSelectedSilently(sel);
        // The folder that filtered the table no longer exists (deleted): back to all.
        if (FolderFilterId is { } cur && tree.Get(cur) is null) FolderFilterId = null;
        RaiseTree();
    }

    private void SetSelectedSilently(FolderNodeViewModel? n)
    {
        _selectedNode = n;
        _selectedNodeKey = n?.Key;
        Raise(nameof(SelectedNode)); Raise(nameof(CanEditFolder)); Raise(nameof(CurrentFolderId));
    }

    private void RaiseTree() { Raise(nameof(TreeEmpty)); Raise(nameof(TreeEmptyText)); Raise(nameof(HasSpace)); Raise(nameof(FoldersActive)); }

    /// <summary>Green dot on connections with an open session (equivalent ones by profile).</summary>
    private void RefreshSessionDots()
    {
        var open = AppServices.Current.Sessions.All.Where(s => s.State == SessionState.Connected)
            .Select(s => s.Target.ProfileId).Where(p => p != null).ToHashSet();
        foreach (var n in Flatten(TreeNodes).Where(n => n.IsConnection)) n.HasSession = open.Contains(n.Row!.Profile.Id);
    }

    /// <summary>Is <paramref name="candidate"/> the folder or one of its descendants? (in memory, for dragging)</summary>
    public bool IsInSubtree(Guid folderId, Guid candidate) =>
        _main.SelectedSpace is { } s && _search != null && _search.TreeOf(s.Id).Get(folderId) != null && _search.TreeOf(s.Id).Subtree(folderId).Contains(candidate);

    private static IEnumerable<FolderNodeViewModel> Flatten(IEnumerable<FolderNodeViewModel> nodes) =>
        nodes.SelectMany(n => new[] { n }.Concat(Flatten(n.Children)));

    private static bool Try(Action a)
    {
        try { a(); return true; }
        catch (ArgumentException ex) { SetplecsDialog.Info(Loc.T("Folders.Error"), ex.Message); return false; }
    }

    /// <summary>New folder inside <paramref name="parentId"/> (null = root of the space).</summary>
    public void NewFolder(Guid? parentId)
    {
        if (_main.SelectedSpace is not { } space) return;
        var hint = parentId is { } p && _search?.TreeOf(space.Id).PathOf(p) is { } path ? L.F($"Inside “{path}”.") : L.F($"At the root of “{space.Name}”.");
        if (SetplecsDialog.Prompt(Loc.T("Folders.New"), Loc.T("Folders.Name"), "", hint) is not { } name) return;
        Folder? created = null;
        if (!Try(() => created = AppServices.Current.Inventory.CreateFolder(space.Id, parentId, name))) return;
        if (parentId is { } pid) _expanded.Add(pid);
        _selectedNodeKey = "f:" + created!.Id;
        Reload();
    }

    public void RenameFolder(FolderNodeViewModel node)
    {
        if (!node.IsFolder) return;
        if (SetplecsDialog.Prompt(Loc.T("Folders.Rename").TrimEnd('…'), Loc.T("Folders.Name"), node.Name) is not { } name || name == node.Name) return;
        if (Try(() => AppServices.Current.Inventory.RenameFolder(node.Id!.Value, name))) Reload();
    }

    public void SetFolderColor(FolderNodeViewModel node, string? color)
    {
        if (!node.IsFolder) return;
        if (Try(() => AppServices.Current.Inventory.SetFolderColor(node.Id!.Value, color))) Reload();
    }

    public void DeleteFolder(FolderNodeViewModel node)
    {
        if (!node.IsFolder || _main.SelectedSpace is not { } space) return;
        var inv = AppServices.Current.Inventory;
        var tree = inv.GetFolderTree(space.Id);
        var f = tree.Get(node.Id!.Value);
        if (f is null) { Reload(); return; }
        var assets = inv.GetAssets(space.Id, includeArchived: true).Count(a => a.FolderId == f.Id);
        var subfolders = tree.Children(f.Id).Count;
        var target = f.ParentId is { } pid ? $"«{tree.PathOf(pid)}»" : L.T("the space root");
        var content = assets + subfolders == 0 ? L.T("The folder is empty.")
            : L.F($"It contains {assets} device(s) and {subfolders} subfolder(s). No connection is deleted: everything moves to {target}.");
        var msg = L.F($"{content} Open sessions, trusted fingerprints and credentials do not change.");
        if (SetplecsDialog.Ask(L.F($"Delete folder “{f.Name}”"), msg, L.T("Delete folder")) != 0) return;
        Core.Persistence.FolderDeletion? result = null;
        if (!Try(() => result = inv.DeleteFolder(f.Id))) return;
        _selectedNodeKey = f.ParentId is { } parent ? "f:" + parent : null;
        if (FolderFilterId == f.Id) _folderFilterId = f.ParentId;
        Reload();
        if (result!.RenamedFolders.Count > 0)
            SetplecsDialog.Info(L.T("Renamed subfolders"), L.T("To avoid duplicate names at the destination: ") + string.Join(", ", result.RenamedFolders) + ".");
    }

    /// <summary>“Move to folder…” for a connection (moves the device with all its profiles).</summary>
    public void MoveToFolder(InventoryRow? r)
    {
        if (r is null) return;
        var a = r.Asset;
        var profiles = AppServices.Current.Inventory.GetProfiles(a.Id).Count;
        var what = $"«{a.Name}» ({a.Host})" + (profiles > 1 ? L.F($": the device is moved with its {profiles} profiles.") : ".");
        if (!Dialogs.FolderPicker.Pick(a.SpaceId, what, a.FolderId, out var folderId) || folderId == a.FolderId) return;
        if (Try(() => AppServices.Current.Inventory.MoveAssets([a.Id], folderId))) Reload();
    }

    public void MoveSelectedToFolder() => MoveToFolder(Selected?.Row);

    /// <summary>Dropping devices on a folder (null = root of the space).</summary>
    public void MoveAssetsTo(IReadOnlyCollection<Guid> assetIds, Guid? folderId)
    {
        if (assetIds.Count == 0) return;
        if (folderId is { } f) _expanded.Add(f);
        if (Try(() => AppServices.Current.Inventory.MoveAssets(assetIds, folderId))) Reload();
    }

    /// <summary>Dropping a folder on another (null = to the root).</summary>
    public void MoveFolderTo(Guid folderId, Guid? newParent)
    {
        if (newParent == folderId) return;
        if (newParent is { } p) _expanded.Add(p);
        if (Try(() => AppServices.Current.Inventory.MoveFolder(folderId, newParent))) Reload();
    }

    // ───────────── actions on a specific connection (table or tree) ─────────────

    /// <summary>Connect, or go to the session if an equivalent one is already open.</summary>
    public void Open(InventoryRow r)
    {
        if (r.Profile.Protocol == Protocol.Https) { OpenInBrowser(r); return; }
        var open = AppServices.Current.Sessions.FindEquivalent(AppServices.Current.BuildTarget(r.Asset, r.Profile));
        if (open.Count > 0) { _main.FocusSession(open[0].SessionId); return; }
        _main.OpenSession(r.Asset, r.Profile, forceNew: false);
    }

    /// <summary>Only one session at a time can open a serial port: “Open another” is not offered.</summary>
    public static bool AllowsAnother(Protocol p) => p is not (Protocol.Https or Protocol.Serial);
    /// <summary>Network diagnostics (DNS, ping, TCP): does not apply to a serial console.</summary>
    public static bool AllowsDiagnosis(Protocol p) => p != Protocol.Serial;

    public void OpenAnother(InventoryRow r) { if (AllowsAnother(r.Profile.Protocol)) _main.OpenSession(r.Asset, r.Profile, forceNew: true); }
    public void OpenSftp(InventoryRow r) => _main.OpenSession(r.Asset, r.Profile, forceNew: true, filesOnly: true);
    public void Edit(InventoryRow r) => _main.EditProfile(r.Asset, r.Profile);
    public void CopyAddress(InventoryRow r) { try { Clipboard.SetText(r.Profile.Protocol == Protocol.Serial && string.IsNullOrEmpty(r.Asset.Host) ? r.Profile.Path ?? "" : r.Asset.Host); } catch { } }
    public void Diagnose(InventoryRow r) => _main.OpenDiagnosis(r.Asset, r.Profile);

    public void ToggleFavorite(InventoryRow r)
    {
        r.Asset.Favorite = !r.Asset.Favorite;
        AppServices.Current.Inventory.SaveAsset(r.Asset);
        Reload();
    }

    public void OpenInBrowser(InventoryRow r)
    {
        if (!OpenHttps(r.Asset.Host, r.Profile.Port, r.Profile.Path)) return;
        AppServices.Current.Record(AppServices.Current.BuildTarget(r.Asset, r.Profile), "Https", L.T("Opened in browser"));
    }

    public void Delete(InventoryRow r)
    {
        var open = AppServices.Current.Sessions.FindByAsset(r.Asset.Id).Count;
        var others = AppServices.Current.Inventory.GetProfiles(r.Asset.Id).Count - 1;
        var where = r.Profile.Protocol == Protocol.Serial ? r.Profile.Path : $"{r.Asset.Host}:{r.Profile.Port}";
        var msg = L.F($"Profile {Core.Model.ProtocolText.Short(r.Profile)} of “{r.Asset.Name}” ({where}) in “{r.Space.Name}” will be deleted.")
                  + (others == 0 ? L.T(" It is the device's only profile: the device will be deleted too.") : "")
                  + (open > 0 ? L.F($" There are {open} open session(s), which stay open until you close them.") : "")
                  + L.T(" Shared credentials are not deleted.");
        if (SetplecsDialog.Ask(L.T("Delete profile"), msg, L.T("Delete")) != 0) return;
        AppServices.Current.Inventory.DeleteProfile(r.Profile.Id);
        if (others == 0) AppServices.Current.Inventory.DeleteAsset(r.Asset.Id);
        AppServices.Current.Record(AppServices.Current.BuildTarget(r.Asset, r.Profile), L.T("Inventory"), L.T("Profile deleted"));
        Reload();
    }

    private void Restart() { _debounce.Stop(); _debounce.Start(); }

    public void Reload()
    {
        var inv = AppServices.Current.Inventory;
        var spaces = inv.GetSpaces();
        _search = new InventorySearch(spaces, inv.GetAllSites(), inv.GetAssets(), inv.GetProfiles(), inv.GetAllFolders());
        var space = _main.SelectedSpace;
        RebuildTree();
        Raise(nameof(HasSpace)); Raise(nameof(FoldersActive));
        var sites = space is null ? [] : inv.GetSites(space.Id).Select(s => s.Name).ToList();
        Replace(SiteOptions, [L.T("All"), .. sites]);
        var envs = inv.GetAssets(space?.Id).Select(a => a.Environment).Where(e => !string.IsNullOrWhiteSpace(e))
            .Concat(Environments.Presets).Distinct(StringComparer.CurrentCultureIgnoreCase).Order().ToList();
        Replace(EnvironmentOptions, [L.T("All"), .. envs]);
        var oses = inv.GetAssets(space?.Id).Select(a => a.OsName).Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o!)
            .Distinct(StringComparer.CurrentCultureIgnoreCase).Order().ToList();
        Replace(OsOptions, [L.T("All"), .. oses]);
        if (!OsOptions.Contains(OsFilter)) _osFilter = L.T("All");
        Raise(nameof(OsFilter));
        if (!SiteOptions.Contains(SiteFilter)) _siteFilter = L.T("All");
        if (!EnvironmentOptions.Contains(EnvironmentFilter)) _envFilter = L.T("All");
        Raise(nameof(SiteFilter)); Raise(nameof(EnvironmentFilter));
        ApplyFilter();
    }

    private static void Replace<T>(ObservableCollection<T> c, IEnumerable<T> items) { c.Clear(); foreach (var i in items) c.Add(i); }

    public void ApplyFilter()
    {
        if (_search is null) return;
        var space = _main.SelectedSpace;
        Guid? siteId = null;
        if (space != null && SiteFilter != L.T("All"))
            siteId = AppServices.Current.Inventory.GetSites(space.Id).FirstOrDefault(s => s.Name == SiteFilter)?.Id;
        Protocol? proto = ProtocolFilter switch { "SSH" => Protocol.Ssh, "SFTP" => Protocol.Sftp, "RDP" => Protocol.Rdp, "HTTPS" => Protocol.Https, "COM" => Protocol.Serial, var f when f == L.T("Database") => Protocol.Database, _ => null };
        var global = GlobalSearch || space is null;
        var folder = global ? null : FolderFilterId;
        var scope = folder is null ? FolderScope.All : FolderScope.Folder;
        var rows = _search.Query(new InventoryFilter(SearchText, global ? null : space!.Id, global ? null : siteId,
            EnvironmentFilter == L.T("All") ? null : EnvironmentFilter, proto,
            FolderScope: scope, FolderId: folder, IncludeSubfolders: IncludeSubfolders,
            OperatingSystem: OsFilter == L.T("All") ? null : OsFilter));
        Rows.Clear();
        foreach (var r in rows)
            // Path under the name when the row is in a folder other than the one in the filter (subfolders or all).
            Rows.Add(new RowViewModel(r, global, showFolder: r.Asset.FolderId != folder));
        // The selection is kept by ID, not by position.
        _selected = Rows.FirstOrDefault(r => r.ProfileId == _selectedId) ?? Rows.FirstOrDefault();
        _selectedId = _selected?.ProfileId;
        Raise(nameof(Selected));
        Raise(nameof(InventoryEmpty)); Raise(nameof(NoResults)); Raise(nameof(HasRows)); Raise(nameof(ResultSummary)); Raise(nameof(HasActiveFilters));
        Raise(nameof(Breadcrumb)); Raise(nameof(NoResultsText)); Raise(nameof(IsEmptyFolder));
        RefreshInspector();
    }

    private void RefreshInspector()
    {
        SelectedSessions.Clear();
        if (Selected != null)
        {
            var target = AppServices.Current.BuildTarget(Selected.Row.Asset, Selected.Row.Profile);
            foreach (var s in AppServices.Current.Sessions.FindEquivalent(target)) SelectedSessions.Add(s);
        }
        SelectedSession = SelectedSessions.FirstOrDefault();
        Raise(nameof(HasSelection)); Raise(nameof(HasOpenSession)); Raise(nameof(HasSeveralSessions)); Raise(nameof(PrimaryActionText));
    }

    // ───────────── actions ─────────────

    public void Primary()
    {
        if (Selected is null) return;
        // With several sessions, “Go to session” respects the one chosen in the inspector's selector.
        if (Selected.Row.Profile.Protocol != Protocol.Https && SelectedSession != null) { _main.FocusSession(SelectedSession.SessionId); return; }
        Open(Selected.Row);
    }

    public void OpenAnother() { if (Selected != null) OpenAnother(Selected.Row); }
    public void OpenSftp() { if (Selected != null) OpenSftp(Selected.Row); }
    public void OpenInBrowser() { if (Selected != null) OpenInBrowser(Selected.Row); }

    /// <summary>Opens https://host:port/path in the default browser. Only the https scheme is accepted.</summary>
    public static bool OpenHttps(string hostName, int port, string? rawPath)
    {
        var path = string.IsNullOrWhiteSpace(rawPath) ? "/" : rawPath.StartsWith('/') ? rawPath : "/" + rawPath;
        var host = hostName.Contains(':') ? $"[{hostName}]" : hostName;
        if (!Uri.TryCreate($"https://{host}:{port}{path}", UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return true;
    }

    public void CopyAddress() { if (Selected != null) CopyAddress(Selected.Row); }
    public void Edit() { if (Selected != null) Edit(Selected.Row); }
    public void ToggleFavorite() { if (Selected != null) ToggleFavorite(Selected.Row); }
    public void Delete() { if (Selected != null) Delete(Selected.Row); }

    public void LoadDemo()
    {
        var existing = AppServices.Current.Inventory.GetSpaces().FirstOrDefault(s => s.IsDemo);
        var demo = existing ?? DemoData.Create(AppServices.Current.Inventory);
        _main.ReloadSpaces(demo.Id);
    }
}
