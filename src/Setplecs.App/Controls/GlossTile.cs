using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Setplecs.App.Infrastructure;

namespace Setplecs.App.Controls;

/// <summary>
/// Icon with volume: a tile whose color indicates the type (SSH green, RDP blue, SFTP orange, COM gray, database
/// violet). Color is never alone: the drawing and the name of the type always go with it.
/// </summary>
public class GlossTile : Control
{
    public static readonly DependencyProperty IconKeyProperty = Register<string?>(nameof(IconKey), null, Refresh);
    /// <summary>Operating system of the device: if it has a logo, it replaces the protocol drawing (the color is still that of the type).</summary>
    public static readonly DependencyProperty OsNameProperty = Register<string?>(nameof(OsName), null, Refresh);
    public static readonly DependencyProperty GlyphProperty = Register<Geometry?>(nameof(Glyph), null);
    public static readonly DependencyProperty GlyphStrokeProperty = Register<Brush?>(nameof(GlyphStroke), null);
    public static readonly DependencyProperty GlyphFillProperty = Register<Brush?>(nameof(GlyphFill), null);
    public static readonly DependencyProperty GlyphSizeProperty = Register(nameof(GlyphSize), 18d);
    public static readonly DependencyProperty GlyphThicknessProperty = Register(nameof(GlyphThickness), 1.8d);
    public static readonly DependencyProperty CornerProperty = Register(nameof(Corner), new CornerRadius(12));

    private static DependencyProperty Register<T>(string name, T value, PropertyChangedCallback? changed = null) =>
        DependencyProperty.Register(name, typeof(T), typeof(GlossTile), new PropertyMetadata(value, changed));

    public string? IconKey { get => (string?)GetValue(IconKeyProperty); set => SetValue(IconKeyProperty, value); }
    public string? OsName { get => (string?)GetValue(OsNameProperty); set => SetValue(OsNameProperty, value); }
    public Geometry? Glyph { get => (Geometry?)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public Brush? GlyphStroke { get => (Brush?)GetValue(GlyphStrokeProperty); set => SetValue(GlyphStrokeProperty, value); }
    public Brush? GlyphFill { get => (Brush?)GetValue(GlyphFillProperty); set => SetValue(GlyphFillProperty, value); }
    public double GlyphSize { get => (double)GetValue(GlyphSizeProperty); set => SetValue(GlyphSizeProperty, value); }
    public double GlyphThickness { get => (double)GetValue(GlyphThicknessProperty); set => SetValue(GlyphThicknessProperty, value); }
    public CornerRadius Corner { get => (CornerRadius)GetValue(CornerProperty); set => SetValue(CornerProperty, value); }

    public GlossTile() { }

    /// <summary>Square tile with the drawing and the radius in proportion to its size.</summary>
    public GlossTile(string iconKey, double size)
    {
        Width = Height = size;
        GlyphSize = Math.Round(size * 0.52);
        Corner = new CornerRadius(Math.Round(size * 0.32));
        IconKey = iconKey;
    }

    private static void Refresh(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var t = (GlossTile)d;
        var os = OsIcons.SlugFor(t.OsName) is { } slug ? Application.Current?.TryFindResource("Os." + slug) as Geometry : null;
        t.Glyph = os ?? (t.IconKey is { } k ? Application.Current?.TryFindResource(k) as Geometry : null);
        var solid = os != null || t.IconKey == "I.Brand";
        t.GlyphFill = solid ? Brushes.White : null;
        t.GlyphStroke = solid ? null : Brushes.White;
        t.Background = BrushFor(t.IconKey);
    }

    private static readonly Dictionary<string, Brush> Cache = [];

    private static Brush BrushFor(string? iconKey)
    {
        var (from, to) = iconKey switch
        {
            "I.Prompt" or "I.Terminal" => ("#6FF0CF", "#118A80"),
            "I.Monitor" or "I.Target" => ("#8ACCFF", "#2F5FE6"),
            "I.Folder" or "I.Archive" => ("#FFCB70", "#D0661C"),
            "I.Serial" or "I.Settings" or "I.Info" => ("#D5D2E6", "#6D6890"),
            "I.Database" => ("#E58BFF", "#7A2BE0"),
            "I.Globe" => ("#B9EC8F", "#3F8F3A"),
            "I.Pulse" => ("#FF9CCB", "#C23A8A"),
            "I.Shield" or "I.Key" or "I.Lock" => ("#FFDC7A", "#B8740C"),
            _ => ("#FF9D84", "#D8362F"),
        };
        if (Cache.TryGetValue(from, out var b)) return b;
        b = new LinearGradientBrush((Color)ColorConverter.ConvertFromString(from), (Color)ColorConverter.ConvertFromString(to), new Point(0.3, 0), new Point(0.7, 1));
        b.Freeze();
        return Cache[from] = b;
    }
}
