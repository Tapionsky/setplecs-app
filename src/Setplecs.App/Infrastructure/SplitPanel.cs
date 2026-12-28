using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Setplecs.App.Infrastructure;

/// <summary>
/// Places each tab in its pane according to the layout, without changing container (an RDP control or WebView2 that leaves the
/// visual tree is destroyed). The gaps between panes are the splitters: they are dragged to change the proportions.
/// </summary>
public sealed class SplitPanel : Panel
{
    public const double Gap = 6;

    public static readonly DependencyProperty LayoutProperty = DependencyProperty.Register(nameof(Layout), typeof(string), typeof(SplitPanel),
        new FrameworkPropertyMetadata("1", FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty SplitXProperty = DependencyProperty.Register(nameof(SplitX), typeof(double), typeof(SplitPanel),
        new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty SplitYProperty = DependencyProperty.Register(nameof(SplitY), typeof(double), typeof(SplitPanel),
        new FrameworkPropertyMetadata(0.5, FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(nameof(Zoom), typeof(int), typeof(SplitPanel),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsArrange | FrameworkPropertyMetadataOptions.AffectsMeasure));

    public string Layout { get => (string)GetValue(LayoutProperty); set => SetValue(LayoutProperty, value); }
    public double SplitX { get => (double)GetValue(SplitXProperty); set => SetValue(SplitXProperty, value); }
    public double SplitY { get => (double)GetValue(SplitYProperty); set => SetValue(SplitYProperty, value); }
    public int Zoom { get => (int)GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }

    public SplitPanel()
    {
        // Background so that the gaps receive the mouse (splitters).
        Background = System.Windows.Media.Brushes.Transparent;
    }

    /// <summary>Pane of each child (set by the container style from CellIndex). When it changes, the panel is laid out again.</summary>
    public static readonly DependencyProperty CellProperty = DependencyProperty.RegisterAttached("Cell", typeof(int), typeof(SplitPanel),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsParentArrange | FrameworkPropertyMetadataOptions.AffectsParentMeasure));
    public static int GetCell(DependencyObject d) => (int)d.GetValue(CellProperty);
    public static void SetCell(DependencyObject d, int v) => d.SetValue(CellProperty, v);

    private static int CellOf(UIElement child) => GetCell(child);

    /// <summary>Rectangle of a pane (index 0-3) for the current layout; -1 = the whole area.</summary>
    public Rect CellRect(int cell, Size size)
    {
        var full = new Rect(size);
        if (cell < 0 || Layout == "1" || Zoom >= 0) return full;
        double w = size.Width, h = size.Height, g = Gap;
        var x = Math.Round((w - g) * SplitX);
        var y = Math.Round((h - g) * SplitY);
        Rect L = new(0, 0, x, h), R = new(x + g, 0, Math.Max(0, w - x - g), h);
        Rect T = new(0, 0, w, y), B = new(0, y + g, w, Math.Max(0, h - y - g));
        return (Layout, cell) switch
        {
            ("2v", 0) => L, ("2v", 1) => R,
            ("2h", 0) => T, ("2h", 1) => B,
            ("3", 0) => L,
            ("3", 1) => new Rect(x + g, 0, R.Width, y),
            ("3", 2) => new Rect(x + g, y + g, R.Width, B.Height),
            ("4", 0) => new Rect(0, 0, x, y),
            ("4", 1) => new Rect(x + g, 0, R.Width, y),
            ("4", 2) => new Rect(0, y + g, x, B.Height),
            ("4", 3) => new Rect(x + g, y + g, R.Width, B.Height),
            _ => Rect.Empty,
        };
    }

    protected override Size MeasureOverride(Size available)
    {
        var size = new Size(double.IsInfinity(available.Width) ? 800 : available.Width, double.IsInfinity(available.Height) ? 600 : available.Height);
        foreach (UIElement c in InternalChildren)
        {
            var r = CellRect(CellOf(c), size);
            c.Measure(r.IsEmpty ? new Size(0, 0) : r.Size);
        }
        return size;
    }

    protected override Size ArrangeOverride(Size final)
    {
        foreach (UIElement c in InternalChildren)
        {
            var r = CellRect(CellOf(c), final);
            c.Arrange(r.IsEmpty ? new Rect(0, 0, 0, 0) : r);
        }
        return final;
    }

    // ───────────── splitters ─────────────

    private enum Drag { None, X, Y }
    private Drag _drag;

    private bool HasX => Zoom < 0 && Layout is "2v" or "3" or "4";
    private bool HasY => Zoom < 0 && Layout is "2h" or "3" or "4";

    private Drag HitSplitter(Point p)
    {
        var size = RenderSize;
        var x = Math.Round((size.Width - Gap) * SplitX);
        var y = Math.Round((size.Height - Gap) * SplitY);
        if (HasX && p.X >= x - 1 && p.X <= x + Gap + 1) return Drag.X;
        // In “3” the horizontal splitter only exists in the right column.
        if (HasY && p.Y >= y - 1 && p.Y <= y + Gap + 1 && (Layout != "3" || p.X > x + Gap)) return Drag.Y;
        return Drag.None;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var p = e.GetPosition(this);
        if (_drag == Drag.X) { SetCurrentValue(SplitXProperty, Math.Clamp(p.X / Math.Max(1, RenderSize.Width - Gap), 0.2, 0.8)); return; }
        if (_drag == Drag.Y) { SetCurrentValue(SplitYProperty, Math.Clamp(p.Y / Math.Max(1, RenderSize.Height - Gap), 0.2, 0.8)); return; }
        Cursor = HitSplitter(p) switch { Drag.X => Cursors.SizeWE, Drag.Y => Cursors.SizeNS, _ => null };
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _drag = HitSplitter(e.GetPosition(this));
        if (e.ClickCount == 2 && _drag != Drag.None)
        {
            // Double-click on a splitter: back to equal halves.
            SetCurrentValue(_drag == Drag.X ? SplitXProperty : SplitYProperty, 0.5);
            _drag = Drag.None;
            e.Handled = true;
            return;
        }
        if (_drag != Drag.None) { CaptureMouse(); e.Handled = true; }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == Drag.None) return;
        _drag = Drag.None;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) { base.OnLostMouseCapture(e); _drag = Drag.None; }

}
