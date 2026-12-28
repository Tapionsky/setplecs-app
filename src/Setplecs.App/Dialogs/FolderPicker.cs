using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Setplecs.App.Infrastructure;
using static Setplecs.App.Infrastructure.SetplecsDialog;

namespace Setplecs.App.Dialogs;

/// <summary>Folder picker for a space (for “Move to folder…”), usable from the keyboard.</summary>
public static class FolderPicker
{
    private sealed record Item(Guid? Id, string Text) { public override string ToString() => Text; }

    /// <summary>Returns true if the user chose one; <paramref name="folderId"/> null = root of the space.</summary>
    public static bool Pick(Guid spaceId, string what, Guid? current, out Guid? folderId)
    {
        folderId = null;
        var items = new List<Item> { new(null, Loc.T("Folders.Picker.Root")) };
        items.AddRange(AppServices.Current.Inventory.GetFolderTree(spaceId).Flatten()
            .Select(x => new Item(x.Folder.Id, new string(' ', x.Depth * 4) + x.Folder.Name)));
        var list = new ListBox { ItemsSource = items, MinHeight = 220, MaxHeight = 360, FontSize = 15 };
        AutomationProperties.SetName(list, L.T("Destination folder"));
        list.SelectedItem = items.FirstOrDefault(i => i.Id == current) ?? items[0];

        var panel = new StackPanel();
        panel.Children.Add(Text(what));
        panel.Children.Add(list);
        var d = new SetplecsDialog(Loc.T("Folders.Picker.Title"), 520) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        d.AddButton(Loc.T("Folders.Picker.Title"), true, isDefault: true);
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem != null) d.DialogResult = true; };
        d.Loaded += (_, _) =>
        {
            list.ScrollIntoView(list.SelectedItem);
            (list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem) as ListBoxItem)?.Focus();
        };
        if (d.ShowDialog() != true || list.SelectedItem is not Item chosen) return false;
        folderId = chosen.Id;
        return true;
    }
}
