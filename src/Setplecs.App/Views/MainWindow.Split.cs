using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;

namespace Setplecs.App.Views;

/// <summary>Split view: layout, active pane, dragging tabs to panes and tab menu.</summary>
public partial class MainWindow
{
    private const string TabDragFormat = "Setplecs.Tab";

    private void InitSplit()
    {
        _vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.Layout)) UpdateLayoutButtons(); };
        UpdateLayoutButtons();
    }

    private void UpdateLayoutButtons()
    {
        foreach (var b in LayoutButtons.Children.OfType<Button>())
        {
            var on = (string)b.Tag == _vm.Layout;
            b.Background = on ? (Brush)FindResource("B.SelectionWarm") : Brushes.Transparent;
            b.Foreground = (Brush)FindResource(on ? "B.Text" : "B.TextSecondary");
            System.Windows.Automation.AutomationProperties.SetItemStatus(b, on ? L.T("Selected") : "");
        }
    }

    /// <summary>Moves the keyboard to the view in the active pane (terminal or remote desktop).</summary>
    private void FocusActiveCell()
    {
        if (_vm.SelectedTab is not { } t) return;
        var container = TabContent.ItemContainerGenerator.ContainerFromItem(t) as UIElement;
        Dispatcher.BeginInvoke(() =>
        {
            if (FindChild<SshSessionView>(container) is { } ssh) ssh.FocusTerminal();
            else if (FindChild<SerialSessionView>(container) is { } serial) serial.FocusTerminal();
            else container?.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private static T? FindChild<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is { } r) return r;
        }
        return null;
    }

    private void OnLayout(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string l) _vm.Layout = l;
    }

    /// <summary>Index of the pane that an element of the area belongs to (tab or empty pane).</summary>
    private int CellIndexOf(object? item) => item switch
    {
        EmptyCellViewModel e => e.Index,
        TabViewModel t => _vm.CellOf(t),
        _ => -1,
    };

    // Click or focus inside a pane: it becomes the active one. With the focus in the terminal or the remote desktop
    // (native windows), WPF reports it as focus within the pane.
    private void OnCellPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm.IsSplit && (sender as FrameworkElement)?.Tag is { } item) _vm.ActivateCell(CellIndexOf(item));
    }

    private void OnCellFocusWithin(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && _vm.IsSplit && (sender as FrameworkElement)?.Tag is { } item)
            Dispatcher.BeginInvoke(() => _vm.ActivateCell(CellIndexOf(item)));
    }

    private void OnCellZoom(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TabViewModel t) _vm.ToggleZoom(t);
    }

    private void OnCellRemove(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is TabViewModel t) _vm.RemoveFromCell(t);
    }

    private void OnEmptyCellChoose(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not TabViewModel t) return;
        // The empty pane is the ancestor whose DataContext is EmptyCellViewModel.
        DependencyObject? d = (DependencyObject)sender;
        while (d != null && (d as FrameworkElement)?.DataContext is not EmptyCellViewModel) d = VisualTreeHelper.GetParent(d);
        if ((d as FrameworkElement)?.DataContext is EmptyCellViewModel cell) _vm.AssignToCell(t, cell.Index);
    }

    // ───────────── dragging tabs to a pane ─────────────

    private Point _dragStart;
    private TabViewModel? _dragTab;

    private static T? Ancestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }

    private void OnTabStripMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _dragTab = Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext as TabViewModel;
    }

    private void OnTabStripMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragTab is null || e.LeftButton != MouseButtonState.Pressed || !_vm.IsSplit) return;
        var p = e.GetPosition(this);
        if (Math.Abs(p.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance * 2 &&
            Math.Abs(p.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance * 2) return;
        var tab = _dragTab;
        _dragTab = null;
        DragDrop.DoDragDrop(TabStrip, new DataObject(TabDragFormat, tab), DragDropEffects.Move);
    }

    private void OnCellDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(TabDragFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnCellDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(TabDragFormat) is not TabViewModel tab) return;
        var cell = CellIndexOf((sender as FrameworkElement)?.Tag);
        if (cell >= 0) _vm.AssignToCell(tab, cell);
        e.Handled = true;
    }

    // ───────────── tab menu ─────────────

    private void OnTabStripRightClick(object sender, MouseButtonEventArgs e)
    {
        if (Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is not TabViewModel tab) return;
        var menu = new ContextMenu { PlacementTarget = TabStrip };
        void Add(string text, Action a, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        if (!_vm.IsSplit)
        {
            Add(L.T("Split into 2 panes, side by side"), () => { _vm.SelectedTab = tab; _vm.Layout = "2v"; });
            Add(L.T("Split into 4 panes"), () => { _vm.SelectedTab = tab; _vm.Layout = "4"; });
        }
        else
        {
            var current = _vm.CellOf(tab);
            for (var i = 0; i < _vm.CellCount; i++)
            {
                var idx = i;
                Add(current == i ? L.F($"In pane {i + 1}") : L.F($"Show in pane {i + 1}"), () => _vm.AssignToCell(tab, idx), current != i);
            }
            menu.Items.Add(new Separator());
            Add(L.T("Remove from pane"), () => _vm.RemoveFromCell(tab), current >= 0);
            Add(tab.IsZoomed ? L.T("Restore the pane") : L.T("Maximize the pane"), () => _vm.ToggleZoom(tab), current >= 0);
            Add(L.T("Back to a single pane"), () => { _vm.SelectedTab = tab; _vm.Layout = "1"; });
        }
        if (tab.CanClose)
        {
            menu.Items.Add(new Separator());
            Add(Loc.T("Session.Close"), () => _ = _vm.CloseTab(tab));
        }
        menu.IsOpen = true;
        e.Handled = true;
    }
}
