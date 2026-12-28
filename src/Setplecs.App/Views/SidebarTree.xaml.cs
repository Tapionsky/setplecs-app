using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Inventory;
using Setplecs.Core.Model;
using static Setplecs.App.Infrastructure.DragFormats;

namespace Setplecs.App.Views;

/// <summary>
/// Tree of folders and connections of the active space in the sidebar. Visible from any tab:
/// double-click or Enter connects (or goes to the open session); a click on a folder shows its contents in Connections.
/// </summary>
public partial class SidebarTree : UserControl
{
    public SidebarTree() => InitializeComponent();

    private ConnectionsViewModel? Vm => DataContext as ConnectionsViewModel;
    private MainViewModel? Main => (Window.GetWindow(this) as MainWindow)?.ViewModel;

    public void FocusFilter() { Filter.Focus(); Filter.SelectAll(); }

    private void ShowConnectionsTab() { if (Main is { } m) m.SelectedTab = m.ConnectionsTab; }

    private void OnShowAll(object sender, RoutedEventArgs e) { Vm?.ShowAll(); ShowConnectionsTab(); }

    private void OnNewFolder(object sender, RoutedEventArgs e) =>
        Vm?.NewFolder(Vm.SelectedNode switch { { IsFolder: true } f => f.Id, { Row: { } r } => r.Asset.FolderId, _ => null });

    private void OnClearFilter(object sender, RoutedEventArgs e) { if (Vm != null) Vm.TreeFilter = ""; Filter.Focus(); }

    private void OnFilterKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Vm is { HasTreeFilter: true }) { Vm.TreeFilter = ""; e.Handled = true; }
        else if (e.Key == Key.Down && Vm?.TreeNodes.Count > 0)
        {
            Tree.Focus();
            if (Tree.ItemContainerGenerator.ContainerFromIndex(0) is TreeViewItem first) { first.IsSelected = true; first.Focus(); }
            e.Handled = true;
        }
    }

    private void OnSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (Vm != null) Vm.SelectedNode = e.NewValue as FolderNodeViewModel;
    }

    /// <summary>Click on a folder: its contents are shown in the Connections tab (the keyboard does not switch tabs).</summary>
    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (NodeAt(e.OriginalSource) is { IsFolder: true } && Ancestor<System.Windows.Controls.Primitives.ToggleButton>(e.OriginalSource as DependencyObject) is null)
            ShowConnectionsTab();
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (NodeAt(e.OriginalSource) is { Row: { } r }) { Vm?.Open(r); e.Handled = true; }
    }

    private void OnTreeKeys(object sender, KeyEventArgs e)
    {
        if (Vm?.SelectedNode is not { } n) return;
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (e.Key == Key.Enter && n.Row is { } r) { if (shift) Vm.OpenAnother(r); else Vm.Open(r); e.Handled = true; }
        else if (e.Key == Key.Enter && n.IsFolder) { ShowConnectionsTab(); e.Handled = true; }
        else if (e.Key == Key.F2) { if (n.IsFolder) Vm.RenameFolder(n); else if (n.Row is { } r2) Vm.Edit(r2); e.Handled = true; }
        else if (e.Key == Key.Delete) { if (n.IsFolder) Vm.DeleteFolder(n); else if (n.Row is { } r3) Vm.Delete(r3); e.Handled = true; }
        else if (e.Key == Key.Insert) { OnNewFolder(sender, e); e.Handled = true; }
        else if (ctrl && e.Key == Key.M && n.Row is { } r4) { Vm.MoveToFolder(r4); e.Handled = true; }
        else if (ctrl && e.Key == Key.C && n.Row is { } r5) { Vm.CopyAddress(r5); e.Handled = true; }
    }

    private static FolderNodeViewModel? NodeAt(object? source) =>
        Ancestor<TreeViewItem>(source as DependencyObject)?.DataContext as FolderNodeViewModel;

    /// <summary>Right-click selects the node so that the menu acts on it.</summary>
    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        if (Ancestor<TreeViewItem>(e.OriginalSource as DependencyObject) is { } item) { item.IsSelected = true; item.Focus(); }
    }

    private void OnContextMenu(object sender, ContextMenuEventArgs e)
    {
        if (Vm is not { HasSpace: true } vm || Tree.ContextMenu is not { } menu) { e.Handled = true; return; }
        menu.Items.Clear();
        void Add(string text, Action a, string gesture = "")
        {
            var mi = new MenuItem { Header = text, InputGestureText = gesture };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        switch (vm.SelectedNode)
        {
            case { Row: { } r }:
                var p = r.Profile.Protocol;
                Add(p == Protocol.Https ? Loc.T("Conn.Open") : L.T("Connect or go to the session"), () => vm.Open(r), L.T("Enter"));
                if (ConnectionsViewModel.AllowsAnother(p)) Add(Loc.T("Conn.OpenAnother"), () => vm.OpenAnother(r), L.T("Shift+Enter"));
                if (p == Protocol.Ssh) Add(Loc.T("Conn.OpenSftp"), () => vm.OpenSftp(r));
                menu.Items.Add(new Separator());
                Add(Loc.T("Conn.Edit"), () => vm.Edit(r), "F2");
                Add(Loc.T("Conn.MoveToFolder"), () => vm.MoveToFolder(r), "Ctrl+M");
                Add(Loc.T("Conn.CopyAddress"), () => vm.CopyAddress(r), "Ctrl+C");
                Add(r.Asset.Favorite ? L.T("Remove from favorites") : L.T("Add to favorites"), () => vm.ToggleFavorite(r));
                if (ConnectionsViewModel.AllowsDiagnosis(p)) Add(L.T("Diagnose…"), () => vm.Diagnose(r));
                menu.Items.Add(new Separator());
                Add(Loc.T("Conn.Delete"), () => vm.Delete(r), L.T("Del"));
                break;
            case { IsFolder: true } n:
                Add(Loc.T("Folders.NewConnectionHere"), () => Main?.NewConnection(n.Id));
                Add(Loc.T("Folders.NewSub"), () => vm.NewFolder(n.Id), "Insert");
                Add(Loc.T("Folders.Rename"), () => vm.RenameFolder(n), "F2");
                menu.Items.Add(ColorMenu(n, vm));
                if (n.Folder!.ParentId != null) Add(Loc.T("Folders.MoveToRoot"), () => vm.MoveFolderTo(n.Id!.Value, null));
                menu.Items.Add(new Separator());
                Add(Loc.T("Folders.Delete"), () => vm.DeleteFolder(n), L.T("Del"));
                break;
            default:
                Add(Loc.T("Folders.NewConnection"), () => Main?.NewConnection(null), "Ctrl+N");
                Add(Loc.T("Folders.NewEllipsis"), () => vm.NewFolder(null), "Insert");
                break;
        }
    }

    /// <summary>“Color” submenu: swatch of each color in the palette, with a mark on the current one.</summary>
    private static MenuItem ColorMenu(FolderNodeViewModel n, ConnectionsViewModel vm)
    {
        var root = new MenuItem { Header = "Color" };
        void AddColor(string name, string? hex)
        {
            var swatch = new System.Windows.Shapes.Ellipse
            {
                Width = 12, Height = 12, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center,
                Fill = hex is null ? (System.Windows.Media.Brush)Application.Current.FindResource("B.Warning")
                                   : new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)),
            };
            var current = n.Color == hex;
            var header = new StackPanel { Orientation = Orientation.Horizontal };
            header.Children.Add(swatch);
            header.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal });
            // Mark for the current color (the menu style draws no check boxes).
            var mi = new MenuItem { Header = header, InputGestureText = current ? "✓" : "" };
            System.Windows.Automation.AutomationProperties.SetName(mi, $"Color {name}" + (current ? L.T(" (current)") : ""));
            mi.Click += (_, _) => vm.SetFolderColor(n, hex);
            root.Items.Add(mi);
        }
        AddColor(L.T("Default"), null);
        root.Items.Add(new Separator());
        foreach (var (name, hex) in FolderColors.Palette) AddColor(name, hex);
        return root;
    }

    // ───────────── drag and drop ─────────────

    private Point? _dragStart;
    private FolderNodeViewModel? _dropHighlight;

    private void OnMouseDown(object sender, MouseButtonEventArgs e) =>
        _dragStart = NodeAt(e.OriginalSource) != null ? e.GetPosition(Tree) : null;

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed || Vm?.SelectedNode is not { } n) return;
        if (!FarEnough(start, e.GetPosition(Tree))) return;
        _dragStart = null;
        var data = n.IsFolder ? new DataObject(DragFormats.Folder, n.Id!.Value.ToString()) : new DataObject(DragFormats.Asset, n.Row!.Asset.Id.ToString());
        DragDrop.DoDragDrop(Tree, data, DragDropEffects.Move);
        ClearDropHighlight();
    }

    /// <summary>Destination folder of a node: the folder itself, or the folder the connection is in.</summary>
    private static Guid? TargetFolder(FolderNodeViewModel node) => node.IsFolder ? node.Id : node.Row!.Asset.FolderId;

    private bool CanDrop(IDataObject data, Guid? targetFolder)
    {
        if (Vm is not { HasSpace: true } vm) return false;
        if (data.GetDataPresent(DragFormats.Asset)) return true;
        if (data.GetData(DragFormats.Folder) is string s && Guid.TryParse(s, out var fid))
            return targetFolder is not { } t || !vm.IsInSubtree(fid, t); // neither inside itself nor inside its subfolders
        return false;
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var node = NodeAt(e.OriginalSource);
        // Over the empty space of the tree = root of the space.
        var ok = CanDrop(e.Data, node is null ? null : TargetFolder(node));
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        var highlight = node is null ? null : node.IsFolder ? node : null;
        if (!ReferenceEquals(_dropHighlight, highlight)) ClearDropHighlight();
        if (ok && highlight != null) { highlight.IsDropTarget = true; _dropHighlight = highlight; }
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e) => ClearDropHighlight();

    private void ClearDropHighlight()
    {
        if (_dropHighlight != null) _dropHighlight.IsDropTarget = false;
        _dropHighlight = null;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var node = NodeAt(e.OriginalSource);
        ClearDropHighlight();
        MoveDropped(e.Data, node is null ? null : TargetFolder(node));
        e.Handled = true;
    }

    private void MoveDropped(IDataObject data, Guid? target)
    {
        if (Vm is null || !CanDrop(data, target)) return;
        if (data.GetData(DragFormats.Asset) is string a && Guid.TryParse(a, out var aid)) Vm.MoveAssetsTo([aid], target);
        else if (data.GetData(DragFormats.Folder) is string f && Guid.TryParse(f, out var fid)) Vm.MoveFolderTo(fid, target);
    }

    // The “Connections” header accepts drops = move to the root of the space.
    private void OnRootDragOver(object sender, DragEventArgs e)
    {
        var ok = CanDrop(e.Data, null);
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        AllButton.Tag = ok ? "drop" : null;
        e.Handled = true;
    }

    private void OnRootDragLeave(object sender, DragEventArgs e) => AllButton.Tag = null;

    private void OnRootDrop(object sender, DragEventArgs e)
    {
        AllButton.Tag = null;
        MoveDropped(e.Data, null);
        e.Handled = true;
    }
}
