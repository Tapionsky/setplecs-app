using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json;
using Setplecs.App.Infrastructure;

namespace Setplecs.App.ViewModels;

/// <summary>
/// Split view: up to 4 panes with different tabs. The views do not change container (the RDP control would be destroyed
/// and the session cut off): they all stay in the same panel and only the pane where each one is drawn changes.
/// </summary>
public sealed partial class MainViewModel
{
    public static readonly string[] Layouts = ["1", "2v", "2h", "3", "4"];
    private const string SplitSetting = "ui.split";

    /// <summary>What the session area draws: the tabs and the 4 empty-pane placeholders.</summary>
    public ObservableCollection<object> Panes { get; } = [];
    public EmptyCellViewModel[] EmptyCells { get; } = [new(0), new(1), new(2), new(3)];

    private readonly TabViewModel?[] _cells = new TabViewModel?[4];
    // Nothing is saved until the saved layout has been read (creating “Connections” used to overwrite it with the empty one).
    private bool _restoringSplit = true;

    private string _layout = "1";
    /// <summary>“1”, “2v” (side by side), “2h” (one above the other), “3” (one large and two) or “4”.</summary>
    public string Layout
    {
        get => _layout;
        set
        {
            if (!Layouts.Contains(value) || value == _layout) return;
            var wasSplit = IsSplit;
            _layout = value;
            Raise(); Raise(nameof(IsSplit)); Raise(nameof(CellCount));
            ZoomedCell = null;
            if (!wasSplit && IsSplit) FillCellsFromTabs();
            for (var i = CellCount; i < 4; i++) _cells[i] = null; // the extra ones are left without a pane (they are not closed)
            if (_activeCell >= CellCount) _activeCell = 0;
            if (IsSplit) SyncSelectionToActiveCell();
            UpdatePanes();
        }
    }

    public bool IsSplit => _layout != "1";
    public int CellCount => _layout switch { "2v" or "2h" => 2, "3" => 3, "4" => 4, _ => 1 };

    private int _activeCell;
    public int ActiveCell => _activeCell;

    private int? _zoomedCell;
    /// <summary>Temporarily maximized pane (the others keep their session).</summary>
    public int? ZoomedCell
    {
        get => _zoomedCell;
        private set { if (Set(ref _zoomedCell, value)) Raise(nameof(PanelZoom)); }
    }
    /// <summary>For the panel: -1 with no maximized pane.</summary>
    public int PanelZoom => _zoomedCell ?? -1;

    private double _splitX = 0.5, _splitY = 0.5;
    /// <summary>Proportion of the vertical splitter (0.2-0.8).</summary>
    public double SplitX { get => _splitX; set { if (Set(ref _splitX, Math.Clamp(value, 0.2, 0.8))) SaveSplit(); } }
    /// <summary>Proportion of the horizontal splitter (0.2-0.8).</summary>
    public double SplitY { get => _splitY; set { if (Set(ref _splitY, Math.Clamp(value, 0.2, 0.8))) SaveSplit(); } }

    private void InitPanes()
    {
        foreach (var e in EmptyCells) Panes.Add(e);
        Tabs.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) { foreach (var p in Panes.OfType<TabViewModel>().ToList()) Panes.Remove(p); foreach (var t in Tabs) Panes.Add(t); }
            if (e.OldItems != null) foreach (TabViewModel t in e.OldItems) { Panes.Remove(t); ForgetCell(t); }
            if (e.NewItems != null) foreach (TabViewModel t in e.NewItems) Panes.Add(t);
            UpdatePanes();
        };
    }

    /// <summary>When going from 1 to several panes: the active one in the first and the other session tabs, in order, in the rest.</summary>
    private void FillCellsFromTabs()
    {
        Array.Clear(_cells);
        _activeCell = 0;
        // First the active tab if it is a session; then the other sessions. “Connections” only if there are no sessions.
        var order = Tabs.OfType<SessionTabViewModel>().Cast<TabViewModel>().OrderBy(t => t == SelectedTab ? 0 : 1).ToList();
        if (order.Count == 0 && SelectedTab != null) order.Add(SelectedTab);
        for (var i = 0; i < CellCount && i < order.Count; i++) _cells[i] = order[i];
    }

    /// <summary>Pane (0-3) of a tab in the current layout, or -1.</summary>
    public int CellOf(TabViewModel t) => Array.IndexOf(_cells, t) is var i && i < CellCount ? i : -1;

    private void ForgetCell(TabViewModel t)
    {
        for (var i = 0; i < 4; i++) if (_cells[i] == t) _cells[i] = null;
    }

    /// <summary>Selection in split view: if the tab is already in a pane, that one becomes active; if not, it takes the active pane.</summary>
    private void PlaceSelected(TabViewModel? value)
    {
        if (!IsSplit || value is null || _restoringSplit) return;
        var idx = Array.IndexOf(_cells, value);
        if (idx >= 0 && idx < CellCount) { _activeCell = idx; return; }
        ForgetCell(value);
        _cells[_activeCell] = value;
    }

    private void SyncSelectionToActiveCell()
    {
        var t = _cells[_activeCell];
        if (!ReferenceEquals(t, _selectedTab)) SetSelectedWithoutPlacing(t);
    }

    private void SetSelectedWithoutPlacing(TabViewModel? t)
    {
        if (_selectedTab != null) _selectedTab.IsSelected = false;
        _selectedTab = t;
        if (t != null) t.IsSelected = true;
        Raise(nameof(SelectedTab)); Raise(nameof(ActiveNav));
    }

    /// <summary>Click or focus in a pane: it becomes the active one (it receives the connections that are opened).</summary>
    public void ActivateCell(int index)
    {
        if (!IsSplit || index < 0 || index >= CellCount) return;
        if (_activeCell == index && ReferenceEquals(_cells[index], _selectedTab)) return;
        _activeCell = index;
        SyncSelectionToActiveCell();
        UpdatePanes();
    }

    /// <summary>Puts a tab in a pane. If it was in another one, they are swapped.</summary>
    public void AssignToCell(TabViewModel tab, int index)
    {
        if (!IsSplit || index < 0 || index >= CellCount) return;
        var from = Array.IndexOf(_cells, tab);
        var previous = _cells[index];
        if (from >= 0) _cells[from] = from < CellCount ? previous : null;
        _cells[index] = tab;
        _activeCell = index;
        ZoomedCell = null;
        SyncSelectionToActiveCell();
        UpdatePanes();
    }

    /// <summary>Removes the tab from its pane (the session stays open in its tab).</summary>
    public void RemoveFromCell(TabViewModel tab)
    {
        var i = Array.IndexOf(_cells, tab);
        if (i < 0) return;
        _cells[i] = null;
        if (ZoomedCell == i) ZoomedCell = null;
        _activeCell = i;
        SyncSelectionToActiveCell();
        UpdatePanes();
    }

    public void ToggleZoom(TabViewModel tab)
    {
        var i = Array.IndexOf(_cells, tab);
        if (i < 0) return;
        ZoomedCell = ZoomedCell == i ? null : i;
        _activeCell = i;
        SyncSelectionToActiveCell();
        UpdatePanes();
    }

    /// <summary>Recalculates what is shown and where. The only things that change in the views are their pane and visibility.</summary>
    public void UpdatePanes()
    {
        var split = IsSplit;
        foreach (var t in Tabs)
        {
            var idx = Array.IndexOf(_cells, t);
            if (idx >= CellCount) idx = -1;
            t.IsSplit = split;
            if (!split) { t.CellIndex = -1; t.IsShown = t.IsSelected; t.IsActiveCell = false; t.CellBadge = ""; t.IsZoomed = false; continue; }
            t.CellBadge = idx >= 0 ? (idx + 1).ToString() : "";
            t.IsActiveCell = idx >= 0 && idx == _activeCell;
            t.IsZoomed = ZoomedCell is { } z && z == idx;
            if (ZoomedCell is { } zc) { t.IsShown = idx == zc; t.CellIndex = -1; }
            else { t.IsShown = idx >= 0; t.CellIndex = idx; }
        }
        var free = Tabs.Where(t => Array.IndexOf(_cells, t) is var i && (i < 0 || i >= CellCount)).ToList();
        foreach (var e in EmptyCells)
        {
            e.IsShown = split && ZoomedCell is null && e.Index < CellCount && _cells[e.Index] is null;
            e.IsActiveCell = e.Index == _activeCell;
            e.Choices = free;
        }
        SaveSplit();
    }

    // ───────────── remembering the layout ─────────────

    private sealed record SplitState(string Layout, double X, double Y, int Active, List<string?> Cells);
    private string? _lastSplitJson;

    private static string? CellKey(TabViewModel? t) => t switch
    {
        ConnectionsTabViewModel => "connections",
        SessionTabViewModel { Target.ProfileId: { } p } s => $"{p}:{(s is SshTabViewModel { FilesOnly: true } ? 1 : 0)}",
        _ => null,
    };

    private void SaveSplit()
    {
        if (_restoringSplit) return;
        var json = JsonSerializer.Serialize(new SplitState(_layout, _splitX, _splitY, _activeCell, _cells.Select(CellKey).ToList()));
        if (json == _lastSplitJson) return;
        _lastSplitJson = json;
        try { AppServices.Current.Inventory.SetSetting(SplitSetting, json); } catch { }
    }

    private void RestoreSplit()
    {
        SplitState? s = null;
        try { s = JsonSerializer.Deserialize<SplitState>(AppServices.Current.Inventory.GetSetting(SplitSetting) ?? ""); } catch { }
        if (s is null || !Layouts.Contains(s.Layout)) { _restoringSplit = false; UpdatePanes(); return; }
        try
        {
            _layout = s.Layout;
            _splitX = Math.Clamp(s.X, 0.2, 0.8); _splitY = Math.Clamp(s.Y, 0.2, 0.8);
            var used = new HashSet<TabViewModel>();
            for (var i = 0; i < CellCount && i < s.Cells.Count; i++)
            {
                if (s.Cells[i] is not { } key) continue;
                var t = Tabs.FirstOrDefault(x => !used.Contains(x) && CellKey(x) == key);
                if (t != null) { _cells[i] = t; used.Add(t); }
            }
            _activeCell = Math.Clamp(s.Active, 0, CellCount - 1);
        }
        finally { _restoringSplit = false; }
        Raise(nameof(Layout)); Raise(nameof(IsSplit)); Raise(nameof(CellCount)); Raise(nameof(SplitX)); Raise(nameof(SplitY));
        if (IsSplit) SyncSelectionToActiveCell();
        UpdatePanes();
    }
}
