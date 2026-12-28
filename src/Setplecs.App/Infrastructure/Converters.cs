using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using Setplecs.Core.Sessions;

namespace Setplecs.App.Infrastructure;

public sealed class BoolToVisibility : IValueConverter
{
    public bool Invert { get; set; }
    public bool Hide { get; set; }
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var b = value is bool v && v;
        if (Invert) b = !b;
        return b ? Visibility.Visible : Hide ? Visibility.Hidden : Visibility.Collapsed;
    }
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => value is Visibility.Visible ^ Invert;
}

public sealed class NullToVisibility : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var has = value is not null && !(value is string s && s.Length == 0);
        if (Invert) has = !has;
        return has ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Icon resource key → geometry.</summary>
public sealed class IconKeyToGeometry : IValueConverter
{
    public object? Convert(object? value, Type t, object? p, CultureInfo c) =>
        value is string key ? Application.Current.TryFindResource(key) as Geometry : null;
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Color of the status indicator. Green is reserved for a confirmed “Connected” and always comes with text.</summary>
public sealed class StateToBrush : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var key = value switch
        {
            SessionState.Connected => "B.Success",
            SessionState.Failed => "B.Error",
            SessionState.Disconnected => "B.TextMuted",
            SessionState.Connecting or SessionState.Negotiating or SessionState.Authenticating or SessionState.Reconnecting => "B.Warning",
            _ => "B.TextMuted",
        };
        return Application.Current.FindResource(key);
    }
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Localized text of a session state (State.* keys in the Strings files).</summary>
public sealed class SessionStateToText : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => value is SessionState s ? Loc.T("State." + s) : "";
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class StateIs : IValueConverter
{
    public SessionState State { get; set; }
    public bool Not { get; set; }
    public object Convert(object? value, Type t, object? p, CultureInfo c)
    {
        var match = value is SessionState s && s == State;
        if (Not) match = !match;
        return t == typeof(Visibility) ? (match ? Visibility.Visible : Visibility.Collapsed) : match;
    }
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

public sealed class BytesToText : IValueConverter
{
    public object Convert(object? value, Type t, object? p, CultureInfo c) => Format(value as long?);
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();

    public static string Format(long? bytes)
    {
        if (bytes is null) return "";
        double b = bytes.Value;
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return i == 0 ? $"{b:0} {u[i]}" : $"{b:0.#} {u[i]}";
    }
}

/// <summary>
/// Operating system logo (“Ubuntu 26.04 LTS” → Ubuntu). Resources in Themes/OsIcons.xaml.
/// Returns the logo key, or null if there is none for that system.
/// </summary>
public static class OsIcons
{
    // Order: from most specific to most general (Raspberry Pi OS before Debian; any Linux at the end).
    private static readonly (string Match, string Slug)[] Map =
    [
        ("windows", "windows"), ("raspberry", "raspberrypi"), ("raspbian", "raspberrypi"), ("ubuntu", "ubuntu"),
        ("linux mint", "linuxmint"), ("kali", "kalilinux"), ("debian", "debian"), ("red hat", "redhat"), ("rhel", "redhat"),
        ("rocky", "rockylinux"), ("alma", "almalinux"), ("centos", "centos"), ("opensuse", "opensuse"), ("suse", "suse"),
        ("alpine", "alpinelinux"), ("arch", "archlinux"), ("proxmox", "proxmox"), ("freebsd", "freebsd"), ("macos", "apple"),
        ("mac os", "apple"), ("os x", "apple"), ("forti", "fortinet"), ("cisco", "cisco"), ("mikrotik", "mikrotik"),
        ("routeros", "mikrotik"), ("huawei", "huawei"), ("linux", "linux"),
    ];

    public static string? SlugFor(string? osName)
    {
        if (string.IsNullOrWhiteSpace(osName)) return null;
        var n = osName.ToLowerInvariant();
        foreach (var (m, slug) in Map) if (n.Contains(m, StringComparison.Ordinal)) return slug;
        return null;
    }
}

/// <summary>System name → logo geometry (null if there is no logo).</summary>
public sealed class OsToGeometry : IValueConverter
{
    public object? Convert(object? value, Type t, object? p, CultureInfo c) =>
        OsIcons.SlugFor(value as string) is { } s ? Application.Current.TryFindResource("Os." + s) as Geometry : null;
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>
/// Color of the system logo: white for all. Brand colors (OsColor.*) are not legible on the colored
/// backgrounds of the interface (D37).
/// </summary>
public sealed class OsToBrush : IValueConverter
{
    public object? Convert(object? value, Type t, object? p, CultureInfo c) =>
        OsIcons.SlugFor(value as string) is null ? Brushes.Transparent : Application.Current.TryFindResource("B.Text");
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}

/// <summary>Usage level (normal, &gt;80 %, &gt;90 %) → color. Always goes with a written percentage, never color alone.</summary>
public sealed class MetricLevelToBrush : IValueConverter
{
    public object? Convert(object? value, Type t, object? p, CultureInfo c) => value switch
    {
        ViewModels.MetricLevel.Bad => Application.Current.TryFindResource("B.Error"),
        ViewModels.MetricLevel.Warn => Application.Current.TryFindResource("B.Warning"),
        _ => Application.Current.TryFindResource("B.Success"),
    };
    public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
}
