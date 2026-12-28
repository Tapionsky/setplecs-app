using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Setplecs.App.Infrastructure;

namespace Setplecs.App.Views;

/// <summary>Shared pieces of the tool views (built in code with the theme styles).</summary>
internal static class ToolKit
{
    public static T Res<T>(string key) where T : class => SetplecsDialog.Res<T>(key);

    public static TextBlock Title(string text) => new() { Text = text, Style = Res<Style>("T.View"), Margin = new Thickness(0, 0, 0, 6) };
    public static TextBlock Subtitle(string text) => new() { Text = text, Style = Res<Style>("T.Secondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) };
    public static TextBlock Panel(string text, double top = 0) => new() { Text = text, Style = Res<Style>("T.Panel"), FontSize = 17, Margin = new Thickness(0, top, 0, 10) };
    public static TextBlock Small(string text) => new() { Text = text, Style = Res<Style>("T.Small"), TextWrapping = TextWrapping.Wrap };

    public static Border Card(UIElement child, double bottom = 16) => new()
    {
        Style = Res<Style>("Card"), Padding = new Thickness(20, 16, 20, 16), Margin = new Thickness(0, 0, 0, bottom), Child = child,
    };

    public static Button Primary(string text, RoutedEventHandler click) { var b = new Button { Content = text, Style = Res<Style>("Btn.Primary"), MinWidth = 120 }; b.Click += click; return b; }
    public static Button Secondary(string text, RoutedEventHandler click) { var b = new Button { Content = text, Style = Res<Style>("Btn.Secondary") }; b.Click += click; return b; }
    public static Button Ghost(string text, RoutedEventHandler click) { var b = new Button { Content = text, Style = Res<Style>("Btn.Ghost") }; b.Click += click; return b; }

    public static StackPanel Row(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var i in items)
        {
            if (i is FrameworkElement fe && fe.Margin == default) fe.Margin = new Thickness(0, 0, 10, 0);
            p.Children.Add(i);
        }
        return p;
    }

    public static StackPanel Labeled(string label, FrameworkElement input, double width = double.NaN)
    {
        if (!double.IsNaN(width)) input.Width = width;
        System.Windows.Automation.AutomationProperties.SetName(input, label);
        var p = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };
        p.Children.Add(new TextBlock { Text = label, Style = Res<Style>("T.Label") });
        p.Children.Add(input);
        return p;
    }

    public static ListView Table(params (string Header, string Path, double Width)[] cols)
    {
        var gv = new GridView();
        foreach (var (h, path, w) in cols)
        {
            var cell = new FrameworkElementFactory(typeof(TextBlock));
            cell.SetBinding(TextBlock.TextProperty, new Binding(path));
            cell.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            cell.SetBinding(FrameworkElement.ToolTipProperty, new Binding(path));
            gv.Columns.Add(new GridViewColumn { Header = h, Width = w, CellTemplate = new DataTemplate { VisualTree = cell } });
        }
        var lv = new ListView
        {
            View = gv, Style = Res<Style>("Table"), ItemContainerStyle = Res<Style>("TableRow"),
        };
        lv.Resources.Add(typeof(GridViewColumnHeader), new Style(typeof(GridViewColumnHeader), Res<Style>("GridHeader")));
        VirtualizingPanel.SetIsVirtualizing(lv, true);
        return lv;
    }

    public static ScrollViewer Page(UIElement content) => new()
    {
        Content = new Border { Padding = new Thickness(30, 22, 30, 24), Child = content },
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    // ───────────── Settings: groups of rows (D33) ─────────────

    public static Button Danger(string text, RoutedEventHandler click) { var b = new Button { Content = text, Style = Res<Style>("Btn.Danger") }; b.Click += click; return b; }

    /// <summary>Header of a Settings section: title and one sentence.</summary>
    public static StackPanel SectionHeader(string title, string desc)
    {
        var p = new StackPanel { Margin = new Thickness(0, 0, 0, 18) };
        p.Children.Add(new TextBlock { Text = title, Style = Res<Style>("T.View"), FontSize = 24 });
        p.Children.Add(new TextBlock { Text = desc, Style = Res<Style>("T.Secondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        return p;
    }

    /// <summary>Card with rows separated by a line and, optionally, a label in small caps.</summary>
    public static Border Group(string? header, params UIElement[] rows)
    {
        var p = new StackPanel();
        if (header != null)
            p.Children.Add(new TextBlock { Text = header.ToUpperInvariant(), Style = Res<Style>("T.Small"), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(18, 14, 18, 0) });
        for (var i = 0; i < rows.Length; i++)
        {
            if (i > 0) p.Children.Add(new Border { Height = 1, Background = Res<Brush>("B.Border") });
            p.Children.Add(rows[i]);
        }
        return new Border { Style = Res<Style>("Card"), Margin = new Thickness(0, 0, 0, 14), Child = p };
    }

    /// <summary>Setting row: icon, name and a sentence on the left; the control on the right.</summary>
    public static Grid SettingRow(string? icon, string title, string? desc, FrameworkElement? control, bool accent = false)
    {
        var g = new Grid { Margin = new Thickness(18, 12, 18, 12) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (icon != null)
        {
            g.Children.Add(new Controls.GlossTile(icon, accent ? 46 : 34) { Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center });
        }
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = accent ? 15.5 : 14, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(desc))
            text.Children.Add(new TextBlock { Text = desc, Style = Res<Style>("T.Small"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        Grid.SetColumn(text, 1);
        g.Children.Add(text);
        if (control != null)
        {
            control.Margin = new Thickness(18, 0, 0, 0);
            control.VerticalAlignment = VerticalAlignment.Center;
            if (string.IsNullOrEmpty(System.Windows.Automation.AutomationProperties.GetName(control)) && control is not Button)
                System.Windows.Automation.AutomationProperties.SetName(control, title);
            if (!string.IsNullOrEmpty(desc)) System.Windows.Automation.AutomationProperties.SetHelpText(control, desc);
            Grid.SetColumn(control, 2);
            g.Children.Add(control);
        }
        return g;
    }

    /// <summary>Switch (CheckBox with the “Switch” style).</summary>
    public static CheckBox Switch(bool on, Action<bool> changed)
    {
        var c = new CheckBox { Style = Res<Style>("Switch"), IsChecked = on };
        c.Checked += (_, _) => changed(true);
        c.Unchecked += (_, _) => changed(false);
        return c;
    }

    /// <summary>Long explanation folded under “More details”.</summary>
    public static StackPanel Details(string text)
    {
        var body = new TextBlock { Text = text, Style = Res<Style>("T.Small"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 0, 0, 6), Visibility = Visibility.Collapsed };
        var label = new TextBlock { Text = L.T("More details"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new System.Windows.Shapes.Path { Data = Res<Geometry>("I.Info"), Style = Res<Style>("Icon"), Width = 15, Height = 15, Stroke = Res<Brush>("B.TextSecondary") });
        head.Children.Add(label);
        var toggle = new Button { Style = Res<Style>("Btn.Ghost"), Content = head, HorizontalAlignment = HorizontalAlignment.Left, Foreground = Res<Brush>("B.TextSecondary"), FontSize = 12.5, MinHeight = 30 };
        System.Windows.Automation.AutomationProperties.SetName(toggle, L.T("More details"));
        toggle.Click += (_, _) =>
        {
            var show = body.Visibility != Visibility.Visible;
            body.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            label.Text = show ? L.T("Hide details") : L.T("More details");
            System.Windows.Automation.AutomationProperties.SetName(toggle, label.Text);
        };
        var p = new StackPanel { Margin = new Thickness(10, 4, 18, 6) };
        p.Children.Add(toggle);
        p.Children.Add(body);
        return p;
    }

    /// <summary>Search box with a magnifying glass and hint text.</summary>
    public static Grid SearchBox(string placeholder, out TextBox box)
    {
        box = new TextBox { Tag = placeholder, Padding = new Thickness(32, 7, 10, 7), FontSize = 13.5 };
        System.Windows.Automation.AutomationProperties.SetName(box, placeholder);
        var g = new Grid();
        g.Children.Add(box);
        g.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Res<Geometry>("I.Search"), Style = Res<Style>("Icon"), Width = 15, Height = 15, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(10, 0, 0, 0),
        });
        return g;
    }

    /// <summary>Bar above a table: search box that takes the free space and buttons on the right.</summary>
    public static DockPanel TableBar(UIElement search, params Button[] buttons)
    {
        var d = new DockPanel { Margin = new Thickness(18, 14, 18, 12), LastChildFill = true };
        for (var i = buttons.Length - 1; i >= 0; i--)
        {
            buttons[i].Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(buttons[i], Dock.Right);
            d.Children.Add(buttons[i]);
        }
        if (search is FrameworkElement fe) fe.MinWidth = 160;
        d.Children.Add(search);
        return d;
    }

    public static Brush OutcomeBrush(Setplecs.Core.Diagnostics.StepOutcome o) => o switch
    {
        Setplecs.Core.Diagnostics.StepOutcome.Ok => Res<Brush>("B.Success"),
        Setplecs.Core.Diagnostics.StepOutcome.Failed or Setplecs.Core.Diagnostics.StepOutcome.Refused or Setplecs.Core.Diagnostics.StepOutcome.Timeout => Res<Brush>("B.Error"),
        Setplecs.Core.Diagnostics.StepOutcome.NoResponse => Res<Brush>("B.Warning"),
        _ => Res<Brush>("B.TextMuted"),
    };
}
