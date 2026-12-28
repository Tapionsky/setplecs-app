using System.Windows;
using System.Windows.Controls;
using Setplecs.App.ViewModels;

namespace Setplecs.App.Infrastructure;

/// <summary>
/// Session area. Exposes the content of all visible panes to accessibility (screen readers, automation):
/// the default ItemsControl peer only showed the first one.
/// </summary>
public sealed class PaneItemsControl : ItemsControl
{
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() =>
        new System.Windows.Automation.Peers.FrameworkElementAutomationPeer(this);
}

/// <summary>Template for each item in the session area: pane with a tab, or empty pane.</summary>
public sealed class PaneTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Tab { get; set; }
    public DataTemplate? Empty { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item switch
    {
        EmptyCellViewModel => Empty,
        TabViewModel => Tab,
        _ => base.SelectTemplate(item, container),
    };
}
