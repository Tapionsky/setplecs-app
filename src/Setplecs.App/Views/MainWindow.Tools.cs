using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Setplecs.App.Infrastructure;

namespace Setplecs.App.Views;

/// <summary>
/// “Tools” button in the sidebar footer and its tray (D33). The tray rises from the footer
/// inside the sidebar itself, which is pure WPF: it is never left under a terminal (WebView2)
/// or a remote desktop, which are drawn above any WPF layer.
/// </summary>
public partial class MainWindow
{
    private bool _toolsOpen;
    private readonly List<Button> _toolItems = [];
    private Border? _vaultBadge;
    private TextBlock? _vaultBadgeText;

    private static bool Motion => SystemParameters.ClientAreaAnimation;

    private void InitTools()
    {
        var head = new DockPanel { Margin = new Thickness(8, 2, 8, 6) };
        var hint = new TextBlock { Text = Loc.T("Tools.Hint"), FontSize = 11.5, Foreground = (Brush)FindResource("B.TextMuted") };
        DockPanel.SetDock(hint, Dock.Right);
        head.Children.Add(hint);
        head.Children.Add(new TextBlock { Text = Loc.T("Nav.Tools").ToUpperInvariant(), FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("B.TextMuted") });
        ToolsList.Children.Add(head);

        AddTool("I.Target", "Nav.Scanner", "Tools.Scanner.Desc", () => OnNavScanner(this, new RoutedEventArgs()));
        AddTool("I.Pulse", "Nav.Ping", "Tools.Ping.Desc", () => OnNavPing(this, new RoutedEventArgs()));
        AddTool("I.Globe", "Nav.Dns", "Tools.Dns.Desc", () => OnNavDns(this, new RoutedEventArgs()));
        var vault = AddTool("I.Shield", "Tools.Vault", "Tools.Vault.Desc", () => OnNavVault(this, new RoutedEventArgs()));
        _vaultBadgeText = new TextBlock { FontSize = 11, FontWeight = FontWeights.SemiBold };
        _vaultBadge = new Border { CornerRadius = new CornerRadius(9), Padding = new Thickness(8, 1, 8, 2), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Child = _vaultBadgeText };
        var grid = (Grid)vault.Content;
        Grid.SetColumn(_vaultBadge, 2);
        grid.Children.Add(_vaultBadge);

        // A click outside the tray (also in the content) closes it.
        PreviewMouseDown += (_, e) =>
        {
            if (_toolsOpen && !IsInside(e.OriginalSource as DependencyObject, ToolsTray) && !IsInside(e.OriginalSource as DependencyObject, ToolsButton))
                CloseTools(false);
        };
        Deactivated += (_, _) => CloseTools(false);

        // The gear turns a quarter turn on mouse over.
        SettingsButton.MouseEnter += (_, _) => Animate(GearRotate, RotateTransform.AngleProperty, 90, 450, new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 });
        SettingsButton.MouseLeave += (_, _) => Animate(GearRotate, RotateTransform.AngleProperty, 0, 350, new CubicEase { EasingMode = EasingMode.EaseOut });
    }

    private Button AddTool(string icon, string nameKey, string descKey, Action open)
    {
        var name = Loc.T(nameKey);
        var desc = Loc.T(descKey);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new Controls.GlossTile(icon, 36));
        var text = new StackPanel { Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = desc, FontSize = 12, Foreground = (Brush)FindResource("B.TextMuted"), TextWrapping = TextWrapping.Wrap });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var b = new Button { Style = (Style)FindResource("Btn.ToolItem"), Content = grid, RenderTransform = new TranslateTransform() };
        System.Windows.Automation.AutomationProperties.SetName(b, name);
        System.Windows.Automation.AutomationProperties.SetHelpText(b, desc);
        b.Click += (_, _) => { CloseTools(false); open(); };
        _toolItems.Add(b);
        ToolsList.Children.Add(b);
        return b;
    }

    // It follows the button's state (not its click) so that it also works from a screen reader (UIA Toggle pattern).
    private void OnToolsChecked(object sender, RoutedEventArgs e) => OpenTools(InputManager.Current.MostRecentInputDevice is KeyboardDevice);
    private void OnToolsUnchecked(object sender, RoutedEventArgs e) => CloseTools(false);

    private void OnToolsVeil(object sender, MouseButtonEventArgs e) => CloseTools(false);

    private void RefreshVaultBadge()
    {
        if (_vaultBadge is null || _vaultBadgeText is null) return;
        var on = AppServices.Current.Vault.IsConfigured;
        _vaultBadgeText.Text = Loc.T(on ? "Tools.Vault.Open" : "Tools.Vault.Off");
        _vaultBadgeText.Foreground = (Brush)FindResource(on ? "B.Success" : "B.TextMuted");
        _vaultBadge.Background = (Brush)FindResource(on ? "B.SuccessBg" : "B.Chip");
    }

    private void OpenTools(bool fromKeyboard)
    {
        if (_toolsOpen || IsVaultLocked) return;
        _toolsOpen = true;
        ToolsButton.IsChecked = true;
        RefreshVaultBadge();
        ToolsVeil.Visibility = Visibility.Visible;
        ToolsTray.Visibility = Visibility.Visible;
        ToolsTray.UpdateLayout();

        // Rises from behind the footer with a small bounce; the tools appear one after another.
        Animate(ToolsTray, OpacityProperty, 1, 160, from: 0);
        Animate(ToolsTrayShift, TranslateTransform.YProperty, 0, 420, new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.25 }, from: ToolsTray.ActualHeight * 0.6 + 30);
        Animate(ToolsVeil, OpacityProperty, 1, 220, from: 0);
        Animate(ToolsChevron, RotateTransform.AngleProperty, 180, 320, new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 });
        for (var i = 0; i < _toolItems.Count; i++)
        {
            var delay = 70 + 45 * i;
            Animate(_toolItems[i], OpacityProperty, 1, 220, from: 0, delayMs: delay);
            Animate(_toolItems[i].RenderTransform, TranslateTransform.YProperty, 0, 340, new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.4 }, from: 12, delayMs: delay);
        }
        if (fromKeyboard)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => _toolItems[0].Focus());
    }

    private void CloseTools(bool restoreFocus)
    {
        if (!_toolsOpen) return;
        _toolsOpen = false;
        ToolsButton.IsChecked = false;
        Animate(ToolsChevron, RotateTransform.AngleProperty, 0, 220, new CubicEase { EasingMode = EasingMode.EaseOut });
        Animate(ToolsVeil, OpacityProperty, 0, 160);
        Animate(ToolsTrayShift, TranslateTransform.YProperty, 24, 160, new CubicEase { EasingMode = EasingMode.EaseIn });
        Animate(ToolsTray, OpacityProperty, 0, 160, completed: () =>
        {
            if (_toolsOpen) return;
            ToolsTray.Visibility = Visibility.Collapsed;
            ToolsVeil.Visibility = Visibility.Collapsed;
        });
        if (restoreFocus) ToolsButton.Focus();
    }

    /// <summary>Animation of a property; without Windows animations (“Animation effects” off) it jumps to the final value.</summary>
    private static void Animate(IAnimatable target, DependencyProperty prop, double to, int ms, IEasingFunction? ease = null,
                                double? from = null, int delayMs = 0, Action? completed = null)
    {
        var a = new DoubleAnimation
        {
            To = to, From = from, EasingFunction = ease,
            Duration = TimeSpan.FromMilliseconds(Motion ? ms : 0),
            BeginTime = TimeSpan.FromMilliseconds(Motion ? delayMs : 0),
        };
        if (completed != null) a.Completed += (_, _) => completed();
        target.BeginAnimation(prop, a);
    }

    private static bool IsInside(DependencyObject? d, DependencyObject container)
    {
        while (d != null)
        {
            if (d == container) return true;
            d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
        }
        return false;
    }
}
