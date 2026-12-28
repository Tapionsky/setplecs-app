using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Path = System.Windows.Shapes.Path;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;

namespace Setplecs.App.Views;

/// <summary>
/// Session header built in code (serial console and database), with the same look as the SSH one:
/// icon, name, environment, destination, state and buttons. The buttons wrap into several rows in a narrow pane.
/// </summary>
internal static class SessionChrome
{
    private static T Res<T>(string key) where T : class => SetplecsDialog.Res<T>(key);

    public static Border Header(string endpointPath, out WrapPanel actions)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 160 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new Controls.GlossTile { Width = 44, Height = 44, Corner = new CornerRadius(14), GlyphSize = 23, VerticalAlignment = VerticalAlignment.Center };
        icon.SetBinding(Controls.GlossTile.IconKeyProperty, new Binding(nameof(TabViewModel.IconKey)));
        grid.Children.Add(icon);

        var identity = new StackPanel { Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var nameRow = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left, LastChildFill = true };
        var unsaved = new Border { Style = Res<Style>("Chip"), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Background = Res<Brush>("B.SelectionWarm"),
            Child = new TextBlock { Text = Loc.T("Session.Unsaved"), FontSize = 13 } };
        unsaved.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(SessionTabViewModel.IsUnsaved)) { Converter = (IValueConverter)Application.Current.FindResource("BoolVis") });
        DockPanel.SetDock(unsaved, Dock.Right);
        var env = new Border { Style = Res<Style>("Chip"), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var envText = new TextBlock { FontSize = 13 };
        envText.SetBinding(TextBlock.TextProperty, nameof(SessionTabViewModel.EnvironmentText));
        env.Child = envText;
        env.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(SessionTabViewModel.EnvironmentText)) { Converter = (IValueConverter)Application.Current.FindResource("NullVis") });
        DockPanel.SetDock(env, Dock.Right);
        var name = new TextBlock { FontSize = 20, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        name.SetBinding(TextBlock.TextProperty, "Target.DisplayName");
        nameRow.Children.Add(unsaved); nameRow.Children.Add(env); nameRow.Children.Add(name);
        identity.Children.Add(nameRow);
        var endpoint = new TextBlock { Style = Res<Style>("T.Mono"), Foreground = Res<Brush>("B.TextSecondary"), Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        endpoint.SetBinding(TextBlock.TextProperty, endpointPath);
        endpoint.SetBinding(FrameworkElement.ToolTipProperty, endpointPath);
        identity.Children.Add(endpoint);
        Grid.SetColumn(identity, 1);
        grid.Children.Add(identity);

        actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12, 0, 0, 0) };
        var state = new ContentPresenter { ContentTemplate = (DataTemplate)Application.Current.FindResource("StateBadge"), Margin = new Thickness(0, 0, 18, 0), VerticalAlignment = VerticalAlignment.Center };
        state.SetBinding(ContentPresenter.ContentProperty, new Binding());
        actions.Children.Add(state);
        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        return new Border { Style = Res<Style>("Card"), Padding = new Thickness(20, 14, 20, 14), Child = grid };
    }

    /// <summary>Secondary button visible only when the given property is true.</summary>
    public static Button Action(string text, RoutedEventHandler click, string? visibleWhen = null, bool primary = false, string? tooltip = null)
    {
        var b = new Button { Content = text, Style = Res<Style>(primary ? "Btn.Primary" : "Btn.Secondary"), Margin = new Thickness(0, 4, 8, 4), ToolTip = tooltip };
        b.Click += click;
        if (visibleWhen != null)
            b.SetBinding(UIElement.VisibilityProperty, new Binding(visibleWhen) { Converter = (IValueConverter)Application.Current.FindResource("BoolVis") });
        return b;
    }

    /// <summary>Error notice below the header, with the specific text of the failure.</summary>
    public static Border FailureBanner(out WrapPanel buttons)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 16, 0) };
        text.SetBinding(TextBlock.TextProperty, nameof(SessionTabViewModel.FailureText));
        System.Windows.Automation.AutomationProperties.SetLiveSetting(text, System.Windows.Automation.AutomationLiveSetting.Assertive);
        var warn = new Path { Data = Res<Geometry>("I.Warning"), Style = Res<Style>("Icon"), Stroke = Res<Brush>("B.Error"), Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center };
        buttons = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var dock = new DockPanel();
        DockPanel.SetDock(warn, Dock.Left);
        DockPanel.SetDock(buttons, Dock.Right);
        dock.Children.Add(warn); dock.Children.Add(buttons); dock.Children.Add(text);
        var border = new Border
        {
            Style = Res<Style>("Card"), Padding = new Thickness(16, 10, 16, 10), Margin = new Thickness(0, 12, 0, 0),
            BorderBrush = Res<Brush>("B.Error"), Child = dock,
        };
        border.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(SessionTabViewModel.HasFailure)) { Converter = (IValueConverter)Application.Current.FindResource("BoolVis") });
        return border;
    }
}
