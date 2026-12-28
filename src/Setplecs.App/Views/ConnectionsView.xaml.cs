using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Model;

namespace Setplecs.App.Views;

public partial class ConnectionsView : UserControl
{
    public static ConnectionsView? Current { get; private set; }

    public ConnectionsView()
    {
        InitializeComponent();
        Current = this;
        Loaded += (_, _) => { if (Vm?.HasRows == true) Table.Focus(); };
        SizeChanged += (_, _) => ApplyLayout();
        // The details (in a column or below, depending on the width) are only shown with a connection selected.
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is ConnectionsViewModel old) old.PropertyChanged -= OnVmChanged;
            if (e.NewValue is ConnectionsViewModel vm) vm.PropertyChanged += OnVmChanged;
            ShowDetail();
        };
    }

    private bool _sideDetail;

    private void OnVmChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionsViewModel.HasSelection)) ShowDetail();
    }

    private void ShowDetail()
    {
        var on = Vm?.HasSelection == true;
        Side.Visibility = on && _sideDetail ? Visibility.Visible : Visibility.Collapsed;
        Inspector.Visibility = on && !_sideDetail ? Visibility.Visible : Visibility.Collapsed;
        ApplyColumns();
    }

    /// <summary>Columns: when narrow, Environment is hidden and, narrower still, System (both remain in the details).</summary>
    private void ApplyColumns()
    {
        var w = ActualWidth - (Side.Visibility == Visibility.Visible ? 318 : 0);
        bool narrow = w < 980, slim = w < 760;
        ColAsset.Width = narrow ? 230 : 300;
        ColAddress.Width = narrow ? 160 : 200;
        ColOs.Width = slim ? 0 : 190;
        ColEnv.Width = narrow ? 0 : 140;
    }

    private int _layoutMode = -1;

    /// <summary>
    /// Compact design for small panes in the split view (or narrow windows): smaller margins,
    /// secondary columns hidden and one-line details, so that the table always has room.
    /// </summary>
    private void ApplyLayout()
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        bool narrow = w < 980, tight = h < 620, tiny = w < 640, slim = w < 760;
        _sideDetail = w >= 1080 && h >= 600;
        ShowDetail();
        var mode = (narrow ? 1 : 0) | (tight ? 2 : 0) | (tiny ? 4 : 0) | (slim ? 8 : 0);
        if (mode == _layoutMode) return;
        _layoutMode = mode;
        var compact = narrow || tight;

        Root.Margin = compact ? new Thickness(16, 12, 16, 12) : new Thickness(30, 22, 30, 24);
        TitleRow.Margin = new Thickness(0, 0, 0, compact ? 10 : 18);
        if (compact) TitleText.FontSize = 20; else TitleText.ClearValue(TextBlock.FontSizeProperty);
        ImportButton.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        NewText.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        NewButton.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        NewRound.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        TypePills.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        NewButton.Padding = compact ? new Thickness(12, 7, 12, 7) : new Thickness(18, 10, 18, 10);
        SearchRow.Margin = new Thickness(0, 0, 0, compact ? 10 : 16);
        Search.MinHeight = compact ? 38 : 48;
        Search.Padding = compact ? new Thickness(40, 4, 10, 4) : new Thickness(46, 6, 14, 6);
        Search.FontSize = compact ? 14 : 15;
        FilterToggle.MinWidth = compact ? 120 : 190;

        Inspector.Margin = new Thickness(0, compact ? 10 : 20, 0, 0);
        Inspector.Padding = compact ? new Thickness(14, 10, 14, 10) : new Thickness(24, 18, 24, 18);
        InspectorIcon.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        InspectorName.FontSize = compact ? 17 : 24;
        InspectorSummary.FontSize = compact ? 13.5 : 15.5;
        InspectorDetail.Visibility = tight ? Visibility.Collapsed : Visibility.Visible;
        InspectorEnv.MaxWidth = narrow ? 0 : double.PositiveInfinity;
        InspectorEnv.Margin = narrow ? new Thickness(0) : new Thickness(0, 0, 16, 0);
        PrimaryButton.Padding = compact ? new Thickness(16, 7, 16, 7) : new Thickness(28, 11, 28, 11);
        PrimaryButton.MinWidth = compact ? 0 : 170;
        PrimaryText.FontSize = compact ? 14 : 16;
        // Very narrow: the actions move below the name.
        Grid.SetRow(InspectorActions, slim ? 1 : 0);
        Grid.SetColumn(InspectorActions, slim ? 1 : 2);
        InspectorActions.HorizontalAlignment = slim ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        InspectorActions.Margin = new Thickness(0, slim ? 8 : 0, 0, 0);
    }

    private ConnectionsViewModel? Vm => DataContext as ConnectionsViewModel;
    private MainViewModel? Main => (Window.GetWindow(this) as MainWindow)?.ViewModel;

    public void FocusSearch() { Search.Focus(); Search.SelectAll(); }

    private void OnSearchKeys(object sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        if (e.Key == Key.Down && Vm.HasRows)
        {
            Table.Focus();
            if (Table.ItemContainerGenerator.ContainerFromItem(Vm.Selected) is ListViewItem li) li.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter) { Vm.Primary(); e.Handled = true; }
        else if (e.Key == Key.Escape && Search.Text.Length > 0) { Vm.SearchText = ""; e.Handled = true; }
    }

    private void OnTableKeys(object sender, KeyEventArgs e)
    {
        if (Vm is null) return;
        if (e.Key == Key.Enter)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) Vm.OpenAnother(); else Vm.Primary();
            e.Handled = true;
        }
        else if (e.Key == Key.F2) { Vm.Edit(); e.Handled = true; }
        else if (e.Key == Key.Delete) { Vm.Delete(); e.Handled = true; }
        else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { Vm.CopyAddress(); e.Handled = true; }
        else if (e.Key == Key.M && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && Vm.FoldersActive) { Vm.MoveSelectedToFolder(); e.Handled = true; }
        else if (e.Key == Key.Apps || e.Key == Key.F10 && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) { ShowMore(Table); e.Handled = true; }
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e) => Vm?.Primary();
    private void OnPrimary(object sender, RoutedEventArgs e) => Vm?.Primary();
    private void OnCopyAddress(object sender, RoutedEventArgs e) => Vm?.CopyAddress();
    private void OnNew(object sender, RoutedEventArgs e) => Main?.NewConnection();
    private void OnDemo(object sender, RoutedEventArgs e) => Vm?.LoadDemo();
    private void OnImport(object sender, RoutedEventArgs e) => Main?.Import();
    private void OnMore(object sender, RoutedEventArgs e) => ShowMore((UIElement)sender);

    private void ShowMore(UIElement anchor)
    {
        if (Vm?.Selected is not { } row) return;
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Add(string text, Action a, string? gesture = null)
        {
            var mi = new MenuItem { Header = text, InputGestureText = gesture ?? "" };
            mi.Click += (_, _) => a();
            menu.Items.Add(mi);
        }
        var p = row.Row.Profile.Protocol;
        if (ConnectionsViewModel.AllowsAnother(p)) Add(Loc.T("Conn.OpenAnother"), Vm.OpenAnother, L.T("Shift+Enter"));
        if (p == Protocol.Ssh) Add(Loc.T("Conn.OpenSftp"), Vm.OpenSftp);
        Add(Loc.T("Conn.Edit"), Vm.Edit, "F2");
        if (!row.ShowContext) Add(Loc.T("Conn.MoveToFolder"), Vm.MoveSelectedToFolder, "Ctrl+M");
        Add(Loc.T("Conn.CopyAddress"), Vm.CopyAddress, "Ctrl+C");
        Add((row.Favorite ? L.T("Remove from favorites") : L.T("Add to favorites")), Vm.ToggleFavorite);
        if (ConnectionsViewModel.AllowsDiagnosis(p)) Add(L.T("Diagnose…"), () => Main?.OpenDiagnosis(row.Row.Asset, row.Row.Profile));
        menu.Items.Add(new Separator());
        Add(Loc.T("Conn.Delete"), Vm.Delete, L.T("Del"));
        menu.IsOpen = true;
    }

    // ───────────── dragging a connection from the table to the sidebar tree ─────────────

    private Point? _dragStart;

    private void OnTableMouseDown(object sender, MouseButtonEventArgs e) =>
        _dragStart = DragFormats.Ancestor<ListViewItem>(e.OriginalSource as DependencyObject) != null ? e.GetPosition(Table) : null;

    private void OnTableMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed || Vm is not { FoldersActive: true, Selected: { } row }) return;
        if (!DragFormats.FarEnough(start, e.GetPosition(Table))) return;
        _dragStart = null;
        DragDrop.DoDragDrop(Table, new DataObject(DragFormats.Asset, row.Row.Asset.Id.ToString()), DragDropEffects.Move);
    }

    private void OnTableRightClick(object sender, MouseButtonEventArgs e)
    {
        if (DragFormats.Ancestor<ListViewItem>(e.OriginalSource as DependencyObject) is { } item)
        {
            item.IsSelected = true;
            ShowMore(item);
            e.Handled = true;
        }
    }
}
