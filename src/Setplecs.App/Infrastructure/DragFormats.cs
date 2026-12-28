using System.Windows;
using System.Windows.Media;

namespace Setplecs.App.Infrastructure;

/// <summary>Internal drag and drop formats (Connections table and sidebar tree).</summary>
public static class DragFormats
{
    /// <summary>Id of a device (text).</summary>
    public const string Asset = "Setplecs.Asset";
    /// <summary>Id of a folder (text).</summary>
    public const string Folder = "Setplecs.Folder";

    public static bool FarEnough(Point a, Point b) =>
        Math.Abs(a.X - b.X) >= SystemParameters.MinimumHorizontalDragDistance || Math.Abs(a.Y - b.Y) >= SystemParameters.MinimumVerticalDragDistance;

    public static T? Ancestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d != null && d is not T) d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        return d as T;
    }
}
