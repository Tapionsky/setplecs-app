using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace Setplecs.App.Infrastructure;

/// <summary>
/// Dialog window in the Setplecs style (own title bar, Esc cancels and returns focus to the previous window).
/// Dialogs are built in code to share components and hierarchy.
/// </summary>
public class SetplecsDialog : Window
{
    private readonly StackPanel _buttons;
    private readonly ContentControl _body;
    private readonly IInputElement? _previousFocus;

    public SetplecsDialog(string title, double width = 560)
    {
        _previousFocus = Keyboard.FocusedElement;
        Title = title;
        // No wider than the work area: the buttons docked on the right must stay on screen.
        Width = Math.Min(width, SystemParameters.WorkArea.Width - 40);
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Res<Brush>("B.Window");
        Foreground = Res<Brush>("B.Text");
        BorderBrush = Res<Brush>("B.BorderStrong");
        BorderThickness = new Thickness(1);
        FontFamily = Res<FontFamily>("F.Ui");
        UseLayoutRounding = true;
        WindowCorners.Round(this);
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 48, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(0) });
        var owner = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive) ?? Application.Current?.MainWindow;
        if (owner != null && owner != this && owner.IsLoaded) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var root = new DockPanel { LastChildFill = true };
        var header = new TextBlock { Text = title, Style = Res<Style>("T.Panel"), Margin = new Thickness(24, 18, 24, 6) };
        DockPanel.SetDock(header, Dock.Top);
        _buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 8, 24, 20) };
        DockPanel.SetDock(_buttons, Dock.Bottom);
        _body = new ContentControl { Margin = new Thickness(24, 8, 24, 8), Focusable = false };
        // The body scrolls if it does not fit in the work area; title bar and buttons are always visible.
        var bodyScroll = new ScrollViewer
        {
            Content = _body, Focusable = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Max(200, SystemParameters.WorkArea.Height - 160),
        };
        root.Children.Add(header);
        root.Children.Add(_buttons);
        root.Children.Add(bodyScroll);
        Content = root;

        // Esc closes the dialog unless a drop-down is open: then it only closes the drop-down.
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (HasOpenDropDown(this)) return;
            DialogResult = false;
            e.Handled = true;
        };
        Closed += (_, _) => { if (_previousFocus is UIElement u && u.IsVisible) u.Focus(); };
    }

    public object? Body { get => _body.Content; set => _body.Content = value; }

    private static bool HasOpenDropDown(DependencyObject node)
    {
        if (node is ComboBox { IsDropDownOpen: true }) return true;
        foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            if (HasOpenDropDown(child)) return true;
        return false;
    }

    public Button AddButton(string text, bool primary, Action<SetplecsDialog>? onClick = null, bool isDefault = false, bool isCancel = false)
    {
        var b = new Button
        {
            Content = text, Style = Res<Style>(primary ? "Btn.Primary" : "Btn.Secondary"), Margin = new Thickness(8, 0, 0, 0),
            IsDefault = isDefault, IsCancel = isCancel, MinWidth = 110,
        };
        b.Click += (_, _) =>
        {
            if (onClick != null) onClick(this);
            else DialogResult = primary;
        };
        _buttons.Children.Add(b);
        return b;
    }

    public static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);

    /// <summary>
    /// Template that shows a property (“Name” by default) in drop-downs. With our own theme, DisplayMemberPath
    /// does not reach the selection box and the type name was shown (“Setplecs.Core.Model.Space”).
    /// </summary>
    public static DataTemplate NameTemplate(string path = "Name")
    {
        var tb = new FrameworkElementFactory(typeof(TextBlock));
        tb.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(path));
        tb.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        return new DataTemplate { VisualTree = tb };
    }

    // ── Content builders ──
    public static TextBlock Text(string text, string style = "T.Secondary", double bottom = 12) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Style = Res<Style>(style), Margin = new Thickness(0, 0, 0, bottom) };

    public static StackPanel Field(string label, UIElement input, TextBlock? error = null)
    {
        var p = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        p.Children.Add(new TextBlock { Text = label, Style = Res<Style>("T.Label") });
        p.Children.Add(input);
        if (error != null) p.Children.Add(error);
        if (input is FrameworkElement fe) System.Windows.Automation.AutomationProperties.SetName(fe, label);
        return p;
    }

    public static TextBox ReadOnlyMono(string text) => new()
    {
        Text = text, IsReadOnly = true, Style = Res<Style>("TextBox.Mono"), TextWrapping = TextWrapping.Wrap,
    };

    /// <summary>Simple message with buttons. Returns the index pressed, or -1 if canceled.</summary>
    public static int Ask(string title, string message, params string[] buttons)
    {
        var d = new SetplecsDialog(title, 520) { Body = Text(message, "T.Secondary", 4) };
        var chosen = -1;
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        for (var i = buttons.Length - 1; i >= 0; i--)
        {
            var idx = i;
            d.AddButton(buttons[i], i == 0, dd => { chosen = idx; dd.DialogResult = true; }, isDefault: i == 0);
        }
        return d.ShowDialog() == true ? chosen : -1;
    }

    public static void Info(string title, string message)
    {
        var d = new SetplecsDialog(title, 520) { Body = Text(message, "T.Secondary", 4) };
        d.AddButton(Loc.T("Dlg.Ok"), true, isDefault: true);
        d.ShowDialog();
    }

    public static string? Prompt(string title, string label, string initial = "", string? hint = null)
    {
        var tb = new TextBox { Text = initial };
        var panel = new StackPanel();
        if (hint != null) panel.Children.Add(Text(hint));
        panel.Children.Add(Field(label, tb));
        var d = new SetplecsDialog(title, 480) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        d.AddButton(Loc.T("Dlg.Ok"), true, isDefault: true);
        d.Loaded += (_, _) => { tb.Focus(); tb.SelectAll(); };
        return d.ShowDialog() == true && !string.IsNullOrWhiteSpace(tb.Text) ? tb.Text.Trim() : null;
    }
}
