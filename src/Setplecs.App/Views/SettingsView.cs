using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Model;
using Setplecs.Core.Portability;
using static Setplecs.App.Views.ToolKit;

namespace Setplecs.App.Views;

/// <summary>
/// Settings (D33): section menu on the left and one page per section. Each setting is a row
/// (name and sentence on the left, control on the right); long explanations go under “More details”.
/// </summary>
public sealed class SettingsView : UserControl
{
    private readonly MainViewModel _main;
    private readonly ListView _creds, _trust, _history, _archived;
    private readonly TextBox _displayName = new() { MinHeight = 38, Width = 260 };
    private readonly TextBox _retention = new() { MinHeight = 38, Width = 90 };
    private readonly TextBox _credSearch, _trustSearch, _histSearch;
    private readonly Button _credChange, _credUses, _credDelete, _trustCopy, _trustForget, _unarchive;
    private readonly TextBlock _credBadge = Badge(), _trustBadge = Badge(), _archBadge = Badge();
    private readonly TextBlock[] _kpi = new TextBlock[5];
    private readonly Border _archivedEmpty;
    private readonly ScrollViewer _pageHost;
    private readonly TextBox _navSearch;
    private readonly List<Section> _sections = [];
    private readonly List<(TextBlock Header, Section[] Items)> _navGroups = [];

    /// <summary>Last section opened, to return to it when Settings is reopened in this session.</summary>
    private static string _lastSection = "general";

    private sealed record Section(string Key, string Title, string Keywords, RadioButton Nav, UIElement Page);

    private sealed record CredRow(Credential C, int Uses, bool HasSecret)
    {
        public string Alias => C.Alias;
        public string Kind => C.Kind == CredentialKind.Password ? L.T("Password") : L.T("Private key");
        public string User => string.IsNullOrEmpty(C.Domain) ? C.UserName ?? "—" : $"{C.Domain}\\{C.UserName}";
        public string Detail => C.Kind == CredentialKind.PrivateKey ? (C.KeyPath ?? "—") : HasSecret ? L.T("Saved in Credential Manager") : L.T("No secret on this PC: link again");
        public string UsesText => L.F($"{Uses} profile(s)");
        public string Text => $"{Alias} {Kind} {User} {Detail}";
    }
    private sealed record TrustRow(TrustEntry T, string Space)
    {
        public string SpaceName => Space;
        public string Target => $"{(T.Protocol == Setplecs.Core.Model.Protocol.Database ? L.T("DATABASE") : T.Protocol.ToString().ToUpperInvariant())} {T.Host}:{T.Port}";
        public string Algorithm => T.Algorithm;
        public string Fingerprint => T.Fingerprint;
        public string Status => T.Status == TrustStatus.Trusted ? L.T("Trusted") : L.F($"Replaced {T.ReplacedUtc?.ToLocalTime():yyyy-MM-dd}");
        public string Seen => L.F($"{T.FirstSeenUtc.ToLocalTime():yyyy-MM-dd} → {T.LastSeenUtc.ToLocalTime():yyyy-MM-dd}");
        public string Text => $"{SpaceName} {Target} {Status} {Algorithm} {Fingerprint}";
    }
    private sealed record HistRow(HistoryEntry H, string Space, string Asset)
    {
        public string At => H.AtUtc.ToLocalTime().ToString(L.T("yyyy-MM-dd HH:mm:ss"));
        public string SpaceName => Space;
        public string AssetName => Asset;
        public string Kind => H.Kind;
        public string Result => H.Result ?? "";
        public string Detail => H.Detail ?? "";
        public string Text => $"{At} {SpaceName} {AssetName} {Kind} {Result} {Detail}";
    }
    private sealed record SpaceRow(Space S) { public string Name => S.Name; public string Created => S.CreatedUtc.ToLocalTime().ToString(L.T("yyyy-MM-dd")); }

    public SettingsView(MainViewModel main)
    {
        _main = main;
        var inv = AppServices.Current.Inventory;

        // ── General
        _displayName.Text = inv.GetSetting("profile.displayName") ?? Environment.UserName;
        System.Windows.Automation.AutomationProperties.SetName(_displayName, L.T("Display name"));
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
        nameRow.Children.Add(_displayName);
        var saveName = Secondary(L.T("Save"), (_, _) => { inv.SetSetting("profile.displayName", _displayName.Text.Trim()); SetplecsDialog.Info(L.T("Profile"), L.T("It will apply the next time you open Setplecs.")); });
        saveName.Margin = new Thickness(8, 0, 0, 0);
        nameRow.Children.Add(saveName);
        var general = Page(L.T("General"), L.T("Your name in Setplecs, the language and where secrets are stored."),
            Group(null, SettingRow("I.User", L.T("Display name"), L.T("Shown at the bottom of the sidebar. It applies the next time you open Setplecs."), nameRow)),
            Group(L.T("Language"),
                SettingRow("I.Globe", L.T("Application language"), L.T("Until you choose one, Setplecs follows the language of Windows."), LanguageBox(inv))),
            Group(L.T("Secrets"),
                SettingRow("I.Key", L.T("Where passwords are stored"),
                    L.T("In your user's Windows Credential Manager. The database only contains references."), null)));

        // ── Vault
        var vault = Page(L.T("Vault and access"), L.T("Additional protection for saved passwords."), VaultUi.SettingsSection());

        // ── Credentials
        _creds = Table(("Alias", "Alias", 180), (L.T("Type"), "Kind", 110), (L.T("User"), "User", 170), (L.T("Used in"), "UsesText", 100), (L.T("Status"), "Detail", 330));
        _creds.MaxHeight = 420; _creds.Margin = new Thickness(8, 0, 8, 4);
        _credChange = Secondary(L.T("Change secret…"), (_, _) => ChangeSecret());
        _credUses = Secondary(L.T("View profiles"), (_, _) => ShowUses());
        _credDelete = Danger(L.T("Delete…"), (_, _) => DeleteCredential());
        var credBar = TableBar(SearchBox(L.T("Find credential"), out _credSearch), _credChange, _credUses, _credDelete);
        _creds.SelectionChanged += (_, _) => UpdateButtons();
        _credSearch.TextChanged += (_, _) => Refilter(_creds, _credSearch);
        var creds = Page(L.T("Credentials"), L.T("Users and passwords shared between connections."),
            Group(null, credBar, _creds,
                Details(L.T("A shared credential is updated in one place. Deleting it switches its profiles to “Always ask”; ") +
                        L.T("deleting a profile never deletes the credential. “Change secret…” is also used to link a credential restored from another PC."))));

        // ── Trust
        // State and Seen go before the fingerprint (the widest column) so that the security information is in view.
        _trust = Table((L.T("Space"), "SpaceName", 150), (L.T("Destination"), "Target", 200), (L.T("Status"), "Status", 120), (L.T("Seen"), "Seen", 150), (L.T("Algorithm"), "Algorithm", 140), (L.T("Fingerprint"), "Fingerprint", 330));
        _trust.MaxHeight = 420; _trust.Margin = new Thickness(8, 0, 8, 4);
        _trustCopy = Secondary(L.T("Copy fingerprint"), (_, _) => { if (_trust.SelectedItem is TrustRow t) try { Clipboard.SetText(t.Fingerprint); } catch { } });
        _trustForget = Danger(L.T("Forget…"), (_, _) => ForgetTrust());
        _trust.SelectionChanged += (_, _) => UpdateButtons();
        var trustBar = TableBar(SearchBox(L.T("Find by destination or fingerprint"), out _trustSearch), _trustCopy, _trustForget);
        _trustSearch.TextChanged += (_, _) => Refilter(_trust, _trustSearch);
        var trust = Page(L.T("Trusted servers"), L.T("SSH fingerprints and RDP certificates you have accepted."),
            Group(null, trustBar, _trust,
                Details(L.T("Separate for each space and destination. If a server's fingerprint changes, Setplecs blocks the connection. ") +
                        L.T("A replaced fingerprint is kept as history. “Forget…” means you will be asked to verify it again on the next connection."))));

        // ── SSH sessions
        var ssh = Page(L.T("SSH sessions"), L.T("What Setplecs does when it connects to a server over SSH."),
            Group(L.T("On connect"),
                SettingRow("I.File", L.T("Open the SFTP browser"),
                    L.T("With the same password, without asking again. In split view it does not open by itself."),
                    Switch(SshTabViewModel.AutoOpenFiles, on => inv.SetSetting(SshTabViewModel.AutoSftpSetting, on ? "1" : "0"))),
                SettingRow("I.Info", L.T("Detect the operating system"),
                    L.T("Reads /etc/os-release after signing in to show the name and version."),
                    Switch(AppServices.Current.ReadOsReleaseEnabled, on => inv.SetSetting(AppServices.ReadOsReleaseSetting, on ? "1" : "0"))),
                Details(L.T("The system family is always detected from the SSH banner (before signing in), and “Windows” on RDP connections. ") +
                        L.T("/etc/os-release is read over a separate channel (a fixed read-only command that does not go through your terminal) and is recorded in the server's ") +
                        L.T("command log. It only runs on Unix-like servers, never on Windows or network devices. Values set manually on a connection are never changed.\n\n") +
                        L.T("The password or passphrase typed when connecting is kept only in memory while the tab is open and erased when you close it; ") +
                        L.T("it is never saved to disk. Two-factor codes are never reused."))),
            Group(L.T("Device performance"),
                SettingRow("I.Cpu", L.T("Show CPU, memory and disks"),
                    L.T("On Unix-like servers, while the session is connected. It applies to new sessions."),
                    Switch(HostMetricsViewModel.Enabled, on => inv.SetSetting(HostMetricsViewModel.EnabledSetting, on ? "1" : "0"))),
                SettingRow("I.Clock", L.T("Reading interval"), L.T("A longer interval leaves fewer entries in the server's log."), IntervalCombo()),
                Details(L.T("Setplecs reads /proc and df over a separate channel (a fixed read-only command that does not go through your terminal). Each reading is recorded in the server's command log."))));

        // ── Data and backups
        var kpis = new System.Windows.Controls.Primitives.UniformGrid { Columns = 5, Margin = new Thickness(18, 12, 18, 14) };
        string[] kpiNames = [L.T("spaces"), L.T("devices"), L.T("profiles"), L.T("credentials"), L.T("fingerprints")];
        for (var i = 0; i < _kpi.Length; i++)
        {
            var cell = new StackPanel();
            _kpi[i] = new TextBlock { FontSize = 22, FontWeight = FontWeights.SemiBold, Text = "—" };
            cell.Children.Add(_kpi[i]);
            cell.Children.Add(new TextBlock { Text = kpiNames[i], Style = Res<Style>("T.Small") });
            kpis.Children.Add(cell);
        }
        var data = Page(L.T("Data and backups"), L.T("Where the inventory is stored and how to take it to another PC."),
            Group(L.T("On this PC"), kpis),
            Group(L.T("Backups"),
                SettingRow("I.Archive", L.T("Create a backup"), L.T("Without passwords or passphrases."), Primary(L.T("Create backup…"), (_, _) => CreateBackup())),
                SettingRow("I.Refresh", L.T("Restore a backup"), L.T("The current state is backed up automatically first."), Secondary(L.T("Restore…"), (_, _) => RestoreBackup())),
                Details(L.T("On another PC or user, credentials must be linked again with “Change secret…” in Credentials; until then they are requested when connecting."))),
            Group(L.T("Files"),
                SettingRow("I.Folder", L.T("Data folder"), AppPaths.DataDir, Secondary(L.T("Open"), (_, _) => Open(AppPaths.DataDir))),
                Details(L.F($"Database: {AppPaths.Database}\nTechnical logs (no secrets or console content): {AppPaths.Logs}"))));

        // ── History
        _retention.Text = inv.GetSetting("history.retentionDays") ?? "90";
        System.Windows.Automation.AutomationProperties.SetName(_retention, L.T("Days the history is kept"));
        var retRow = new StackPanel { Orientation = Orientation.Horizontal };
        retRow.Children.Add(_retention);
        var applyRet = Secondary(L.T("Apply"), (_, _) => ApplyRetention());
        applyRet.Margin = new Thickness(8, 0, 0, 0);
        retRow.Children.Add(applyRet);
        _history = Table((L.T("Time"), "At", 150), (L.T("Space"), "SpaceName", 150), (L.T("Device"), "AssetName", 170), (L.T("Type"), "Kind", 110), (L.T("Result"), "Result", 130), (L.T("Detail"), "Detail", 260));
        _history.MaxHeight = 420; _history.Margin = new Thickness(8, 0, 8, 8);
        var histBar = TableBar(SearchBox(L.T("Search history"), out _histSearch),
            Secondary(L.T("Clear current space…"), (_, _) => PurgeSpace()), Danger(L.T("Clear all…"), (_, _) => PurgeAll()));
        _histSearch.TextChanged += (_, _) => Refilter(_history, _histSearch);
        var hist = Page(L.T("History"), L.T("Openings, closings and results. No console content, no recording and no telemetry."),
            Group(null, SettingRow("I.Clock", L.T("Days kept"), L.T("Between 1 and 3650. Applying it deletes the older entries."), retRow)),
            Group(null, histBar, _history));

        // ── Archived spaces
        _archived = Table((L.T("Space"), "Name", 260), (L.T("Created"), "Created", 120));
        _archived.MaxHeight = 320; _archived.Margin = new Thickness(8, 0, 8, 8);
        _archived.SelectionChanged += (_, _) => UpdateButtons();
        _unarchive = Secondary(L.T("Restore space"), (_, _) => Unarchive());
        var emptyText = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        emptyText.Children.Add(new System.Windows.Shapes.Path { Data = Res<Geometry>("I.Archive"), Style = Res<Style>("Icon"), Width = 26, Height = 26, Stroke = Res<Brush>("B.TextMuted") });
        emptyText.Children.Add(new TextBlock { Text = L.T("There are no archived spaces."), Style = Res<Style>("T.Secondary"), Margin = new Thickness(0, 8, 0, 0) });
        _archivedEmpty = new Border { Padding = new Thickness(20, 24, 20, 28), Child = emptyText };
        var archBar = TableBar(new TextBlock { Text = L.T("Select a space to return it to the sidebar."), Style = Res<Style>("T.Small"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap }, _unarchive);
        var arch = Page(L.T("Archived spaces"), L.T("Spaces hidden from the sidebar. Their connections and history are kept."),
            Group(null, archBar, _archived, _archivedEmpty));

        // ── About
        var ver = typeof(SettingsView).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "—";
        var licenses = Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
        var licBtn = Secondary(L.T("View licenses"), (_, _) => Open(licenses));
        licBtn.IsEnabled = File.Exists(licenses);
        var gpl = Path.Combine(AppContext.BaseDirectory, "LICENSE.txt");
        var gplBtn = Secondary(L.T("View license"), (_, _) => Open(gpl));
        gplBtn.IsEnabled = File.Exists(gpl);
        var about = Page(L.T("About"), L.T("Version and components."),
            Group(null,
                SettingRow("I.Info", $"Setplecs {ver.Split('+')[0]}", $".NET {Environment.Version} · {System.Runtime.InteropServices.RuntimeInformation.OSDescription}", null, accent: true),
                Details(L.F($"Build: {ver}"))),
            Group(L.T("License"),
                SettingRow(null, L.T("Free software under the GPLv3 license"),
                    L.T("No warranty. The source code is published on GitHub (Tapionsky) for anyone to review."), gplBtn)),
            Group(L.T("Third-party components"),
                SettingRow(null, L.T("SSH.NET, xterm.js, Microsoft.Data.Sqlite, WebView2, QRCoder and icons"),
                    L.T("All distributed locally, with no CDN. Details and licenses are in THIRD-PARTY-NOTICES.txt."), licBtn)));

        // ── Section menu
        var nav = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        var bottom = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        void Add(StackPanel target, string? group, params (string Key, string Title, string Icon, string Keywords, UIElement Page, TextBlock? Badge)[] items)
        {
            TextBlock? header = null;
            if (group != null)
            {
                header = new TextBlock { Text = group.ToUpperInvariant(), Style = Res<Style>("T.Small"), FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(12, 14, 0, 4) };
                target.Children.Add(header);
            }
            var list = new List<Section>();
            foreach (var (key, title, icon, kw, page, badge) in items)
            {
                var content = new DockPanel();
                if (badge != null) { DockPanel.SetDock(badge, Dock.Right); content.Children.Add(badge); }
                content.Children.Add(new System.Windows.Shapes.Path { Data = Res<Geometry>(icon), Style = Res<Style>("Icon"), Width = 17, Height = 17 });
                content.Children.Add(new TextBlock { Text = title, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                var rb = new RadioButton { Style = Res<Style>("SettingsNavItem"), GroupName = "settings-nav-" + GetHashCode(), Content = content };
                System.Windows.Automation.AutomationProperties.SetName(rb, title);
                var s = new Section(key, title, kw, rb, page);
                rb.Checked += (_, _) => Show(s);
                target.Children.Add(rb);
                _sections.Add(s);
                list.Add(s);
            }
            if (header != null) _navGroups.Add((header, list.ToArray()));
        }
        Add(nav, null, ("general", L.T("General"), "I.User", L.T("profile display name user language spanish english secrets credential manager"), general, null));
        Add(nav, L.T("Security"),
            ("vault", L.T("Vault and access"), "I.Shield", L.T("master password totp authentication lock inactivity recovery encryption"), vault, null),
            ("creds", L.T("Credentials"), "I.Key", L.T("password private key secret user link profiles"), creds, _credBadge),
            ("trust", L.T("Trusted servers"), "I.Fingerprint", L.T("fingerprint certificate rdp ssh forget server"), trust, _trustBadge));
        Add(nav, L.T("Connections"),
            ("ssh", L.T("SSH sessions"), "I.Terminal", L.T("sftp browser files operating system os-release performance cpu memory disks interval"), ssh, null));
        Add(nav, L.T("Data"),
            ("data", L.T("Data and backups"), "I.Database", L.T("backup restore folder database records logs"), data, null),
            ("hist", L.T("History"), "I.Clock", L.T("retention days delete record openings"), hist, null),
            ("arch", L.T("Archived spaces"), "I.Archive", L.T("space archived restore customer"), arch, _archBadge));
        Add(bottom, null, ("about", L.T("About"), "I.Info", L.T("version licenses components third-party"), about, null));

        var search = SearchBox(L.T("Search settings"), out _navSearch);
        _navSearch.TextChanged += (_, _) => FilterNav();
        _navSearch.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Enter && _sections.FirstOrDefault(s => s.Nav.Visibility == Visibility.Visible) is { } first)
            { first.Nav.IsChecked = true; first.Nav.Focus(); }
        };
        var side = new DockPanel { Margin = new Thickness(14, 22, 12, 16) };
        DockPanel.SetDock(search, Dock.Top);
        side.Children.Add(search);
        DockPanel.SetDock(bottom, Dock.Bottom);
        side.Children.Add(bottom);
        side.Children.Add(new ScrollViewer { Content = nav, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false });

        _pageHost = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false };
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(250) });
        root.ColumnDefinitions.Add(new ColumnDefinition());
        root.Children.Add(new Border { BorderBrush = Res<Brush>("B.Border"), BorderThickness = new Thickness(0, 0, 1, 0), Child = side });
        Grid.SetColumn(_pageHost, 1);
        root.Children.Add(_pageHost);
        Content = root;

        (_sections.FirstOrDefault(s => s.Key == _lastSection) ?? _sections[0]).Nav.IsChecked = true;
        Loaded += (_, _) => Reload();
        AppServices.Current.InventoryChanged += () => { if (IsLoaded) Reload(); };
    }

    private static TextBlock Badge() => new() { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Foreground = Res<Brush>("B.TextMuted") };

    /// <summary>Page of a section: header and groups, with a maximum width so that the rows do not stretch too much.</summary>
    private static UIElement Page(string title, string desc, params UIElement[] groups)
    {
        var p = new StackPanel();
        p.Children.Add(SectionHeader(title, desc));
        foreach (var g in groups) p.Children.Add(g);
        // Aligned to the left, next to the menu, and with a maximum width.
        var g2 = new Grid();
        g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 1100 });
        g2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g2.Children.Add(p);
        return new Border { Padding = new Thickness(32, 26, 32, 28), Child = g2 };
    }

    private static ComboBox IntervalCombo()
    {
        var interval = new ComboBox
        {
            ItemsSource = HostMetricsViewModel.Intervals.Select(s => L.F($"Every {s} s")).ToList(),
            SelectedIndex = Array.IndexOf(HostMetricsViewModel.Intervals, HostMetricsViewModel.IntervalSeconds),
            MinWidth = 140,
        };
        interval.SelectionChanged += (_, _) =>
        {
            if (interval.SelectedIndex >= 0)
                AppServices.Current.Inventory.SetSetting(HostMetricsViewModel.IntervalSetting, HostMetricsViewModel.Intervals[interval.SelectedIndex].ToString());
        };
        return interval;
    }

    private void Show(Section s)
    {
        _lastSection = s.Key;
        _pageHost.Content = s.Page;
        _pageHost.ScrollToTop();
        // Soft entrance of the page (without Windows animations, it appears directly).
        if (s.Page is FrameworkElement fe && SystemParameters.ClientAreaAnimation)
        {
            var shift = new TranslateTransform();
            fe.RenderTransform = shift;
            fe.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
    }

    private static bool Matches(string text, string query) =>
        CultureInfo.CurrentCulture.CompareInfo.IndexOf(text, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    private void FilterNav()
    {
        var q = _navSearch.Text.Trim();
        foreach (var s in _sections)
            s.Nav.Visibility = q.Length == 0 || Matches(s.Title + " " + s.Keywords, q) ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (header, items) in _navGroups)
            header.Visibility = items.Any(i => i.Nav.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void Refilter(ListView list, TextBox box)
    {
        if (list.ItemsSource == null) return;
        var q = box.Text.Trim();
        var view = CollectionViewSource.GetDefaultView(list.ItemsSource);
        view.Filter = q.Length == 0 ? null : o => Matches(o switch
        {
            CredRow c => c.Text,
            TrustRow t => t.Text,
            HistRow h => h.Text,
            _ => o.ToString() ?? "",
        }, q);
    }

    private void UpdateButtons()
    {
        _credChange.IsEnabled = _credUses.IsEnabled = _credDelete.IsEnabled = _creds.SelectedItem is CredRow;
        _trustCopy.IsEnabled = _trustForget.IsEnabled = _trust.SelectedItem is TrustRow;
        _unarchive.IsEnabled = _archived.SelectedItem is SpaceRow;
    }

    private void Reload()
    {
        var inv = AppServices.Current.Inventory;
        var secrets = AppServices.Current.Secrets;
        var credList = inv.GetCredentials().Select(c => new CredRow(c, inv.GetProfilesUsingCredential(c.Id).Count,
            c.Kind == CredentialKind.Password && SafeExists(c.SecretRef))).ToList();
        _creds.ItemsSource = credList;
        var allSpaces = inv.GetSpaces(true);
        var spaces = allSpaces.ToDictionary(s => s.Id, s => s.Name);
        var trustList = AppServices.Current.Trust.GetAll().Select(t => new TrustRow(t, spaces.GetValueOrDefault(t.SpaceId, "—"))).ToList();
        _trust.ItemsSource = trustList;
        var assets = inv.GetAssets(null, true);
        var assetNames = assets.ToDictionary(a => a.Id, a => a.Name);
        _history.ItemsSource = inv.GetHistory(null, 300).Select(h => new HistRow(h, h.SpaceId is { } s ? spaces.GetValueOrDefault(s, "—") : "—",
            h.AssetId is { } a ? assetNames.GetValueOrDefault(a, "—") : "—")).ToList();
        var archived = allSpaces.Where(s => s.Archived).Select(s => new SpaceRow(s)).ToList();
        _archived.ItemsSource = archived;
        _archived.Visibility = archived.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _archivedEmpty.Visibility = archived.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        Refilter(_creds, _credSearch);
        Refilter(_trust, _trustSearch);
        Refilter(_history, _histSearch);

        _credBadge.Text = credList.Count > 0 ? credList.Count.ToString() : "";
        _trustBadge.Text = trustList.Count > 0 ? trustList.Count.ToString() : "";
        _archBadge.Text = archived.Count > 0 ? archived.Count.ToString() : "";
        _kpi[0].Text = allSpaces.Count(s => !s.Archived).ToString();
        _kpi[1].Text = assets.Count(a => !a.Archived).ToString();
        _kpi[2].Text = inv.GetProfiles().Count.ToString();
        _kpi[3].Text = credList.Count.ToString();
        _kpi[4].Text = trustList.Count.ToString();
        UpdateButtons();

        bool SafeExists(string r) { try { return secrets.Exists(r); } catch { return false; } }
    }

    private void ChangeSecret()
    {
        if (_creds.SelectedItem is not CredRow r) { SetplecsDialog.Info(L.T("Credentials"), L.T("Select a credential.")); return; }
        if (r.C.Kind == CredentialKind.PrivateKey)
        {
            var dlg = new OpenFileDialog { Title = L.T("Private key file"), CheckFileExists = true };
            if (dlg.ShowDialog() != true) return;
            r.C.KeyPath = dlg.FileName; r.C.UpdatedUtc = DateTime.UtcNow;
            AppServices.Current.Inventory.SaveCredential(r.C);
            Reload();
            return;
        }
        var pb = new PasswordBox();
        var body = new StackPanel();
        body.Children.Add(SetplecsDialog.Text(L.F($"The password for “{r.Alias}” is used in {r.Uses} profile(s). It is stored in Windows Credential Manager, never in the database.")));
        body.Children.Add(SetplecsDialog.Field(L.T("New password"), pb));
        var d = new SetplecsDialog(L.T("Change secret"), 520) { Body = body };
        d.AddButton(Loc.T("Dlg.Cancel"), false, x => x.DialogResult = false, isCancel: true);
        d.AddButton(L.T("Save"), true, isDefault: true);
        d.Loaded += (_, _) => pb.Focus();
        if (d.ShowDialog() != true || pb.Password.Length == 0) return;
        AppServices.Current.Secrets.Write(r.C.SecretRef, r.C.UserName ?? "", pb.Password);
        pb.Clear();
        Reload();
    }

    private void ShowUses()
    {
        if (_creds.SelectedItem is not CredRow r) return;
        var inv = AppServices.Current.Inventory;
        var lines = inv.GetProfilesUsingCredential(r.C.Id).Select(p =>
        {
            var a = inv.GetAsset(p.AssetId);
            return $"• {a?.Name ?? "—"} ({a?.Host}:{p.Port}, {Setplecs.Core.Model.ProtocolText.Short(p)}) · {AppServices.Current.SpaceName(a?.SpaceId ?? Guid.Empty)}";
        }).ToList();
        SetplecsDialog.Info(L.F($"Profiles that use “{r.Alias}”"), lines.Count == 0 ? L.T("No profile uses this credential.") : string.Join("\n", lines));
    }

    private void DeleteCredential()
    {
        if (_creds.SelectedItem is not CredRow r) return;
        var inv = AppServices.Current.Inventory;
        var affected = inv.GetProfilesUsingCredential(r.C.Id).Select(p => inv.GetAsset(p.AssetId)?.Name ?? "—").ToList();
        var msg = L.F($"“{r.Alias}” and its secret will be deleted from Credential Manager.") +
                  (affected.Count > 0 ? L.F($"\n\nAffected profiles ({affected.Count}), which will switch to “Always ask”:\n• ") + string.Join("\n• ", affected) : L.T("\n\nNo profile uses it."));
        if (SetplecsDialog.Ask(L.T("Delete credential"), msg, L.T("Delete")) != 0) return;
        inv.DeleteCredential(r.C.Id);
        try { AppServices.Current.Secrets.Delete(r.C.SecretRef); } catch (Exception ex) { AppServices.Current.Log.Write($"The secret could not be deleted: {ex.Message}"); }
        AppServices.Current.NotifyInventoryChanged();
        Reload();
    }

    private void ForgetTrust()
    {
        if (_trust.SelectedItem is not TrustRow t) return;
        if (SetplecsDialog.Ask(L.T("Forget server"), L.F($"The fingerprint of {t.Target} in “{t.SpaceName}” will be deleted. You will be asked to verify it again on the next connection."), L.T("Forget")) != 0) return;
        AppServices.Current.Trust.Delete(t.T.Id);
        Reload();
    }

    private void CreateBackup()
    {
        var dlg = new SaveFileDialog
        {
            Title = L.T("Create a backup file"), FileName = $"setplecs-{DateTime.Now:yyyyMMdd-HHmm}{Backup.Extension}",
            Filter = L.F($"Setplecs backup (*{Backup.Extension})|*{Backup.Extension}"), DefaultExt = Backup.Extension,
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var ver = typeof(App).Assembly.GetName().Version?.ToString() ?? "0";
            var m = Backup.Create(AppServices.Current.Db, dlg.FileName, ver);
            SetplecsDialog.Info(L.T("Backup created"), L.F($"{dlg.FileName}\n\n{m.Counts["spaces"]} spaces, {m.Counts["assets"]} devices, {m.Counts["profiles"]} profiles, {m.Counts["credentials"]} credential references, {m.Counts["trust_entries"]} fingerprints.\nNo secrets. SHA-256 of the database: {m.DatabaseSha256[..16]}…"));
        }
        catch (Exception ex) { SetplecsDialog.Info(L.T("The backup could not be created"), ex.Message); }
    }

    private void RestoreBackup()
    {
        var dlg = new OpenFileDialog { Title = L.T("Restore backup"), Filter = L.F($"Setplecs backup (*{Backup.Extension})|*{Backup.Extension}|All files|*.*") };
        if (dlg.ShowDialog() != true) return;
        BackupManifest m;
        try { m = Backup.Inspect(dlg.FileName); }
        catch (Exception ex) { SetplecsDialog.Info(L.T("Invalid backup"), ex.Message); return; }
        var open = AppServices.Current.Sessions.All.Count;
        var msg = L.F($"Backup from {m.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} on “{m.Machine}” (schema {m.SchemaVersion}).\n") +
                  L.F($"{m.Counts["spaces"]} spaces, {m.Counts["assets"]} devices, {m.Counts["profiles"]} profiles.\n\n") +
                  L.T("The current inventory will be replaced by the backup in a single transaction. The current state is backed up automatically first.") +
                  (open > 0 ? L.F($"\n\nThere are {open} open session(s): they will stay open, but it is best to close them first.") : "");
        if (SetplecsDialog.Ask(L.T("Restore backup"), msg, L.T("Restore")) != 0) return;
        try
        {
            var r = Backup.Restore(AppServices.Current.Db, dlg.FileName, AppPaths.Backups, AppServices.Current.Secrets);
            AppServices.Current.Record(new Core.Sessions.ConnectTarget { SpaceId = Guid.Empty, DisplayName = "-", Protocol = Protocol.Ssh, Host = "-", Port = 0 }, L.T("Data"), L.T("Backup restored"));
            _main.ReloadSpaces();
            Reload();
            SetplecsDialog.Info(L.T("Backup restored"), L.F($"Backup of the previous state: {r.PreRestoreCopy}") +
                (r.CredentialsNeedingRelink > 0 ? L.F($"\n\n{r.CredentialsNeedingRelink} credential(s) have no secret on this PC: use “Change secret…” to link them again. Until then they will be requested when connecting.") : ""));
        }
        catch (Exception ex) { SetplecsDialog.Info(L.T("Could not restore"), ex.Message + L.T("\n\nThe current inventory was not modified.")); }
    }

    private void ApplyRetention()
    {
        if (!int.TryParse(_retention.Text, out var days) || days is < 1 or > 3650) { SetplecsDialog.Info(L.T("Retention"), L.T("Enter between 1 and 3650 days.")); return; }
        var inv = AppServices.Current.Inventory;
        inv.SetSetting("history.retentionDays", days.ToString());
        var n = inv.PurgeHistory(null, DateTime.UtcNow.AddDays(-days));
        Reload();
        SetplecsDialog.Info(L.T("Retention"), L.F($"{days}-day retention applied. Entries deleted: {n}."));
    }

    private void PurgeSpace()
    {
        if (_main.SelectedSpace is not { } s) return;
        if (SetplecsDialog.Ask(L.T("Clear history"), L.F($"All the history of “{s.Name}” will be deleted. This cannot be undone."), L.T("Clear")) != 0) return;
        AppServices.Current.Inventory.PurgeHistory(s.Id);
        Reload();
    }

    private void PurgeAll()
    {
        if (SetplecsDialog.Ask(L.T("Clear history"), L.T("The history of all spaces will be deleted. This cannot be undone."), L.T("Clear all")) != 0) return;
        AppServices.Current.Inventory.PurgeHistory();
        Reload();
    }

    private void Unarchive()
    {
        if (_archived.SelectedItem is not SpaceRow r) return;
        r.S.Archived = false;
        AppServices.Current.Inventory.SaveSpace(r.S);
        _main.ReloadSpaces(r.S.Id);
        Reload();
    }

    /// <summary>Language selector. The names are never translated, so anyone can find their own.</summary>
    private static ComboBox LanguageBox(Setplecs.Core.Persistence.InventoryStore inv)
    {
        var codes = new[] { L.English, L.Spanish };
        var box = new ComboBox { ItemsSource = new[] { "English", "Español" }, SelectedIndex = Array.IndexOf(codes, L.Language), MinWidth = 180 };
        System.Windows.Automation.AutomationProperties.SetName(box, L.T("Application language"));
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex < 0) return;
            inv.SetSetting(L.Setting, codes[box.SelectedIndex]);
            if (codes[box.SelectedIndex] != L.Language)
                SetplecsDialog.Info(L.T("Application language"), L.T("The language changes the next time you open Setplecs."));
        };
        return box;
    }

    private static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }
}
