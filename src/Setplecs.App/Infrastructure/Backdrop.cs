using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Setplecs.App.Infrastructure;

/// <summary>
/// Background of the main window: a gradient with two lights that changes color with the tab (SSH green,
/// database violet…), with a short transition. Same drawing as B.Window, but with colors that can be animated.
/// </summary>
public sealed class Backdrop
{
    private sealed record Palette(string A, string B, string C, string GlowLow, string GlowTop, string Popup);

    // Coral: connections, settings. The rest, the color of the session type or tool.
    private static readonly Palette Coral = new("#6E1530", "#84203A", "#3A0B1C", "#8C961A60", "#80F0583F", "#5A1229");
    private static readonly Palette Teal = new("#0A4A4A", "#0D5A55", "#062F33", "#990C5C80", "#6626B096", "#0B4346");
    private static readonly Palette Indigo = new("#29247C", "#332D96", "#141149", "#8C1456B4", "#807078FF", "#252070");
    private static readonly Palette Violet = new("#2A1168", "#3A1480", "#1C0B45", "#8C342CD6", "#8CB23AE2", "#341370");
    private static readonly Palette Blue = new("#132A78", "#17389A", "#0B1A4D", "#8C4C2CBE", "#8C2E80F6", "#16307F");
    private static readonly Palette Amber = new("#5A3209", "#6A3D0C", "#2B1706", "#80963414", "#6BE29622", "#51300C");

    private static Palette For(string? iconKey) => iconKey switch
    {
        "I.Terminal" or "I.Prompt" or "I.Folder" => Teal,
        "I.Monitor" or "I.Serial" => Indigo,
        "I.Database" => Violet,
        "I.Target" or "I.Globe" or "I.Pulse" => Blue,
        "I.Shield" => Amber,
        _ => Coral,
    };

    private readonly GradientStop[] _stops;
    private Palette _current = Coral;

    public Brush Brush { get; }

    public Backdrop()
    {
        (Brush, _stops) = Build(Coral);
        Publish();
    }

    private static (DrawingBrush Brush, GradientStop[] Stops) Build(Palette p)
    {
        GradientStop S(string c, double o) => new(Parse(c), o);
        GradientStop[] linear = [S(p.A, 0), S(p.B, 0.45), S(p.C, 1)];
        GradientStop[] low = [S(p.GlowLow, 0), S(Clear(p.GlowLow), 1)];
        GradientStop[] top = [S(p.GlowTop, 0), S(Clear(p.GlowTop), 1)];
        var area = new RectangleGeometry(new Rect(0, 0, 144, 96));
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(new LinearGradientBrush(new GradientStopCollection(linear), new Point(0.15, 0), new Point(0.85, 1)), null, area));
        g.Children.Add(new GeometryDrawing(Glow(low, new Point(0.08, 1), 0.44, 0.58), null, area));
        g.Children.Add(new GeometryDrawing(Glow(top, new Point(0.76, 0), 0.47, 0.54), null, area));
        return (new DrawingBrush(g) { Stretch = Stretch.Fill }, [.. linear, .. low, .. top]);
    }

    public void Show(string? iconKey)
    {
        var p = For(iconKey);
        if (p == _current) return;
        _current = p;
        string[] to = [p.A, p.B, p.C, p.GlowLow, Clear(p.GlowLow), p.GlowTop, Clear(p.GlowTop)];
        var ms = SystemParameters.ClientAreaAnimation ? 350 : 0;
        for (var i = 0; i < to.Length; i++)
            _stops[i].BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(Parse(to[i]), TimeSpan.FromMilliseconds(ms)));
        Publish();
    }

    /// <summary>Menus, drop-downs and dialogs opened from now on use the active color.</summary>
    /// <remarks>Application resources get frozen: a copy goes here, not the brush that is animated.</remarks>
    private void Publish()
    {
        if (Application.Current is not { } app) return;
        var popup = new SolidColorBrush(Parse(_current.Popup));
        popup.Freeze();
        app.Resources["B.Popup"] = popup;
        app.Resources["B.Window"] = Build(_current).Brush;
    }

    private static RadialGradientBrush Glow(GradientStop[] stops, Point center, double rx, double ry) =>
        new(new GradientStopCollection(stops)) { Center = center, GradientOrigin = center, RadiusX = rx, RadiusY = ry };

    private static string Clear(string argb) => "#00" + argb[3..];
    private static Color Parse(string c) => (Color)ColorConverter.ConvertFromString(c);
}
