using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Model;
using Setplecs.Core.Portability;

namespace Setplecs.App.Dialogs;

/// <summary>Import with preview: valid, skipped, duplicates and reason. Nothing is written until confirmed.</summary>
public static class ImportFlow
{
    private sealed record Row(ImportCandidate C)
    {
        public string Status => C.Status switch { ImportStatus.Valid => C.CreatesSpace ? L.T("New (creates space)") : C.ExistingAssetId != null ? L.T("New profile on an existing device") : L.T("New profile"), ImportStatus.Duplicate => L.T("Already exists"), _ => L.T("Skipped") };
        public string Name => C.Name;
        public string Host => C.Host;
        public string Proto => $"{C.Protocol.ToString().ToUpperInvariant()} {C.Port}";
        public string User => string.IsNullOrEmpty(C.Domain) ? C.UserName ?? "" : $"{C.Domain}\\{C.UserName}";
        public string Space => C.SpaceName ?? L.T("(chosen space)");
        public string Site => C.SiteName ?? "";
        public string Reason => C.Reason ?? "";
        public string Origin => $"{C.Source}:{C.Line}";
        /// <summary>Private key path that will be assigned to the profile (visible before importing).</summary>
        public string KeyPath => C.KeyPath ?? "";
    }

    public static void Run(MainViewModel main)
    {
        var ofd = new OpenFileDialog
        {
            Title = L.T("Import inventory"), Multiselect = true,
            Filter = L.T("Supported inventories (*.csv;*.rdp;config)|*.csv;*.tsv;*.txt;*.rdp;config;*.conf|CSV (*.csv)|*.csv|Remote Desktop (*.rdp)|*.rdp|OpenSSH configuration|config;*.conf|All files|*.*"),
        };
        if (ofd.ShowDialog() != true) return;

        var parsed = new List<ImportParseResult>();
        foreach (var f in ofd.FileNames)
        {
            try
            {
                if (new FileInfo(f).Length > 20 * 1024 * 1024) { SetplecsDialog.Info(L.T("File too large"), L.F($"{Path.GetFileName(f)} is larger than 20 MB.")); continue; }
                parsed.Add(Importers.ParseFile(f));
            }
            catch (Exception ex) { SetplecsDialog.Info(L.T("Could not read the file"), $"{Path.GetFileName(f)}: {ex.Message}"); }
        }
        var candidates = parsed.SelectMany(p => p.Candidates).ToList();
        if (candidates.Count == 0)
        {
            SetplecsDialog.Info(L.T("Import"), L.T("No connections were found in the files.\n\n") + string.Join("\n", parsed.SelectMany(p => p.Warnings)));
            return;
        }

        var withoutSpace = candidates.Where(c => c.SpaceName is null).ToList();
        var spaces = AppServices.Current.Inventory.GetSpaces();
        var spaceCombo = new ComboBox { ItemsSource = spaces, ItemTemplate = SetplecsDialog.NameTemplate(), SelectedItem = spaces.FirstOrDefault(s => s.Id == main.SelectedSpace?.Id) ?? spaces.FirstOrDefault(), MinWidth = 260 };
        var newSpace = new TextBox { Width = 260, Tag = L.T("or type a new space") };
        var dupSkip = new RadioButton { Content = L.T("Skip existing ones"), IsChecked = true, GroupName = "dup", Margin = new Thickness(0, 0, 18, 0) };
        var dupUpdate = new RadioButton { Content = L.T("Update existing ones"), GroupName = "dup" };
        var table = Views.ToolKit.Table((L.T("Status"), "Status", 170), (L.T("Name"), "Name", 160), ("Host", "Host", 150), (L.T("Protocol"), "Proto", 90), (L.T("User"), "User", 120),
            (L.T("Private key"), "KeyPath", 180), (L.T("Customer"), "Space", 140), (L.T("Site"), "Site", 100), (L.T("Reason"), "Reason", 260), (L.T("Source"), "Origin", 110));
        table.Height = 320;
        var summary = new TextBlock { Style = SetplecsDialog.Res<Style>("T.Secondary"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };

        Guid? TargetSpaceId()
        {
            if (!string.IsNullOrWhiteSpace(newSpace.Text)) return null;
            return (spaceCombo.SelectedItem as Space)?.Id;
        }
        void Replan()
        {
            var typed = string.IsNullOrWhiteSpace(newSpace.Text) ? null : newSpace.Text.Trim();
            foreach (var c in withoutSpace) c.SpaceName = typed;
            Importers.Plan(candidates, AppServices.Current.Inventory, TargetSpaceId());
            table.ItemsSource = candidates.Select(c => new Row(c)).ToList();
            var v = candidates.Count(c => c.Status == ImportStatus.Valid);
            var d = candidates.Count(c => c.Status == ImportStatus.Duplicate);
            var s = candidates.Count(c => c.Status == ImportStatus.Skipped);
            summary.Text = L.F($"{v} new · {d} existing · {s} skipped with a reason. ") +
                           string.Join(" ", parsed.Select(p => $"[{p.Format}{(p.EncodingName is { } e ? ", " + e : "")}{(p.Delimiter is { } dl ? L.F($", separator “{(dl == '\t' ? "tab" : dl.ToString())}”") : "")}]"));
        }
        spaceCombo.SelectionChanged += (_, _) => Replan();
        newSpace.LostFocus += (_, _) => Replan();

        var body = new StackPanel();
        body.Children.Add(SetplecsDialog.Text(L.T("Check the preview. Passwords in the files are ignored and no imported directive is run. Nothing is saved until you press “Import”.")));
        var row = new WrapPanel();
        row.Children.Add(SetplecsDialog.Field(L.T("Space for rows without a customer"), spaceCombo));
        var nsField = SetplecsDialog.Field(" ", newSpace); nsField.Margin = new Thickness(12, 0, 0, 14);
        row.Children.Add(nsField);
        body.Children.Add(row);
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { dupSkip, dupUpdate } });
        body.Children.Add(summary);
        body.Children.Add(table);
        var warnings = parsed.SelectMany(p => p.Warnings).Distinct().ToList();
        if (warnings.Count > 0)
        {
            var w = SetplecsDialog.ReadOnlyMono(string.Join("\n", warnings));
            w.MaxHeight = 110; w.Margin = new Thickness(0, 8, 0, 0); w.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            body.Children.Add(w);
        }

        Replan();
        var dlg = new SetplecsDialog(L.T("Import inventory"), 1180) { Body = body };
        dlg.AddButton(Loc.T("Dlg.Cancel"), false, d => d.DialogResult = false, isCancel: true);
        dlg.AddButton(L.T("Import"), true, d =>
        {
            Replan();
            if (!candidates.Any(c => c.Status == ImportStatus.Valid || (c.Status == ImportStatus.Duplicate && dupUpdate.IsChecked == true)))
            { SetplecsDialog.Info(L.T("Import"), L.T("There are no rows to import with the chosen options.")); return; }
            d.DialogResult = true;
        }, isDefault: true);
        if (dlg.ShowDialog() != true) return;

        try
        {
            Directory.CreateDirectory(AppPaths.Backups);
            AppServices.Current.Db.SnapshotTo(Path.Combine(AppPaths.Backups, $"before-import-{DateTime.Now:yyyyMMdd-HHmmss}.db"));
            var result = Importers.Apply(candidates, AppServices.Current.Inventory, TargetSpaceId(), dupUpdate.IsChecked == true ? DuplicateAction.Update : DuplicateAction.Skip);
            var first = candidates.FirstOrDefault(c => c.Status != ImportStatus.Skipped);
            var spaceId = AppServices.Current.Inventory.GetSpaces().FirstOrDefault(s => s.Name == first?.SpaceName)?.Id ?? TargetSpaceId();
            main.ReloadSpaces(spaceId);
            SetplecsDialog.Info(L.T("Import finished"),
                L.F($"{result.Created} profiles created, {result.Updated} updated, {result.Skipped} skipped, {result.SpacesCreated} new spaces.\n") +
                L.T("Imported connections use “Always ask” unless they specify a key file. A backup made beforehand was saved in the backups folder."));
        }
        catch (Exception ex) { SetplecsDialog.Info(L.T("Import error"), ex.Message); }
    }
}
