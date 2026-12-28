using System.Collections.ObjectModel;
using System.Text.Json;
using Setplecs.App.Dialogs;
using Setplecs.App.Infrastructure;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;

namespace Setplecs.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    public ObservableCollection<Space> Spaces { get; } = [];
    public ObservableCollection<TabViewModel> Tabs { get; } = [];
    public ConnectionsViewModel Connections { get; }
    public ConnectionsTabViewModel ConnectionsTab { get; }

    public string UserDisplayName { get; }
    public string UserInitials { get; }

    public MainViewModel()
    {
        InitPanes();
        Connections = new ConnectionsViewModel(this);
        ConnectionsTab = new ConnectionsTabViewModel(Connections) { Title = Loc.T("Nav.Connections") };
        Tabs.Add(ConnectionsTab);
        SelectedTab = ConnectionsTab;

        var inv = AppServices.Current.Inventory;
        UserDisplayName = inv.GetSetting("profile.displayName") is { Length: > 0 } n ? n : Environment.UserName;
        UserInitials = new string(UserDisplayName.Split([' ', '.', '_', '-'], StringSplitOptions.RemoveEmptyEntries)
            .Take(2).Select(w => char.ToUpperInvariant(w[0])).ToArray());
        if (UserInitials.Length == 0) UserInitials = "?";

        var lastSpace = Guid.TryParse(inv.GetSetting("ui.lastSpace"), out var g) ? g : (Guid?)null;
        ReloadSpaces(lastSpace);
        RestoreRememberedTabs();
        RestoreSplit();
    }

    private Space? _selectedSpace;
    public Space? SelectedSpace
    {
        get => _selectedSpace;
        set
        {
            if (!Set(ref _selectedSpace, value)) return;
            if (value != null) AppServices.Current.Inventory.SetSetting("ui.lastSpace", value.Id.ToString());
            Connections.Reload();
        }
    }

    private TabViewModel? _selectedTab;
    public TabViewModel? SelectedTab
    {
        get => _selectedTab;
        set
        {
            // Choosing the active tab again must not hide it (it used to be unchecked and never checked again).
            PlaceSelected(value); // split view: the chosen tab takes the active pane
            if (ReferenceEquals(value, _selectedTab)) { if (value != null) value.IsSelected = true; UpdatePanes(); return; }
            if (_selectedTab != null) _selectedTab.IsSelected = false;
            if (Set(ref _selectedTab, value) && value != null) value.IsSelected = true;
            Raise(nameof(ActiveNav));
            UpdatePanes();
        }
    }

    /// <summary>Highlighted sidebar item. In sessions the sidebar stays neutral.</summary>
    public string? ActiveNav => SelectedTab switch
    {
        ConnectionsTabViewModel => "connections",
        ToolTabViewModel t => t.ToolKey,
        _ => null,
    };

    public void ReloadSpaces(Guid? select = null)
    {
        var spaces = AppServices.Current.Inventory.GetSpaces();
        Spaces.Clear();
        foreach (var s in spaces) Spaces.Add(s);
        var target = spaces.FirstOrDefault(s => s.Id == select) ?? spaces.FirstOrDefault(s => s.Id == _selectedSpace?.Id) ?? spaces.FirstOrDefault();
        _selectedSpace = null;
        SelectedSpace = target;
        if (target is null) Connections.Reload();
        Raise(nameof(SelectedSpace));
    }

    public Space CreateSpace(string name)
    {
        var s = new Space { Name = name };
        AppServices.Current.Inventory.SaveSpace(s);
        ReloadSpaces(s.Id);
        return s;
    }

    public void RenameSpace(Space s, string name)
    {
        s.Name = name;
        AppServices.Current.Inventory.SaveSpace(s);
        ReloadSpaces(s.Id);
    }

    public void ArchiveSpace(Space s)
    {
        var open = AppServices.Current.Sessions.All.Count(x => x.Target.SpaceId == s.Id);
        var msg = L.F($"“{s.Name}” will no longer appear in the list of spaces. Its devices, profiles and history are kept and it can be restored from Settings.")
                  + (open > 0 ? L.F($" There are {open} open session(s) in this space: they will stay open.") : "");
        if (SetplecsDialog.Ask(L.T("Archive space"), msg, L.T("Archive")) != 0) return;
        s.Archived = true;
        AppServices.Current.Inventory.SaveSpace(s);
        ReloadSpaces();
    }

    // ───────────── sessions ─────────────

    public void OpenSession(Asset asset, ConnectionProfile profile, bool forceNew, bool filesOnly = false)
    {
        var target = AppServices.Current.BuildTarget(asset, profile);
        AppServices.Current.Inventory.TouchProfile(profile.Id);
        OpenTarget(target, forceNew, filesOnly);
    }

    public void OpenTarget(ConnectTarget target, bool forceNew, bool filesOnly = false)
    {
        if (!forceNew)
        {
            var existing = AppServices.Current.Sessions.FindEquivalent(target).FirstOrDefault();
            if (existing != null) { FocusSession(existing.SessionId); return; }
        }
        var tab = CreateSessionTab(target, remembered: false, filesOnly);
        if (tab is null) return;
        // The view connects when it loads: it needs the real size of the terminal or desktop.
        tab.AutoConnect = true;
        AddTab(tab);
    }

    private static SessionTabViewModel? CreateSessionTab(ConnectTarget target, bool remembered, bool filesOnly = false)
    {
        SessionTabViewModel? tab = target.Protocol switch
        {
            Protocol.Ssh => new SshTabViewModel(target, remembered, filesOnly),
            Protocol.Sftp => new SshTabViewModel(target, remembered, filesOnly: true),
            Protocol.Rdp => new RdpTabViewModel(target, remembered),
            Protocol.Serial => new SerialTabViewModel(target, remembered),
            Protocol.Database => new DatabaseTabViewModel(target, remembered),
            _ => null,
        };
        if (tab is SshTabViewModel { FilesOnly: true } f) f.Title = target.DisplayName + " · SFTP";
        tab?.Register();
        return tab;
    }

    private void AddTab(TabViewModel tab)
    {
        Tabs.Add(tab);
        SelectedTab = tab;
        SaveRememberedTabs();
    }

    public void FocusSession(Guid sessionId)
    {
        var tab = Tabs.OfType<SessionTabViewModel>().FirstOrDefault(t => t.SessionId == sessionId);
        if (tab != null) SelectedTab = tab;
    }

    public async Task CloseTab(TabViewModel tab)
    {
        if (!tab.CanClose) return;
        if (!await tab.CloseAsync()) return;
        var idx = Tabs.IndexOf(tab);
        Tabs.Remove(tab);
        // In split view the pane is left empty (it is not filled with another tab).
        if (IsSplit) { if (SelectedTab == tab) SyncSelectionToActiveCell(); UpdatePanes(); }
        else if (SelectedTab == tab || SelectedTab is null) SelectedTab = Tabs[Math.Clamp(idx - 1, 0, Tabs.Count - 1)];
        SaveRememberedTabs();
    }

    public void OpenTool(string key, string title, string icon, Func<object> factory) => OpenToolTab(key, title, icon, factory);

    public ToolTabViewModel OpenToolTab(string key, string title, string icon, Func<object> factory)
    {
        var existing = Tabs.OfType<ToolTabViewModel>().FirstOrDefault(t => t.ToolKey == key);
        if (existing != null) { SelectedTab = existing; return existing; }
        var tab = new ToolTabViewModel(key, title, icon, factory());
        AddTab(tab);
        return tab;
    }

    // ───────────── inventory ─────────────

    public void Import() => ImportFlow.Run(this);

    /// <summary>Opens Diagnostics with the profile's destination already filled in.</summary>
    public void OpenDiagnosis(Asset asset, ConnectionProfile profile)
    {
        var tool = OpenToolTab("ping", Loc.T("Nav.Ping"), "I.Pulse", () => new Views.DiagnosticsView(this, Views.DiagnosticsMode.Ping));
        if (tool.Content is Views.DiagnosticsView d) d.Prefill(asset.Host, profile.Port, AppServices.Current.SpaceName(asset.SpaceId), asset.Name, ProtocolText.Short(profile));
    }

    /// <summary>“Diagnose” from a session error: inherits space, destination and the authentication result observed.</summary>
    public void OpenDiagnosis(ConnectTarget t, SessionError observed, string? observedMessage = null)
    {
        var tool = OpenToolTab("ping", Loc.T("Nav.Ping"), "I.Pulse", () => new Views.DiagnosticsView(this, Views.DiagnosticsMode.Ping));
        // The session's specific reason is kept (e.g. “no remote desktop permission”) instead of a generic text.
        var auth = observed != SessionError.AuthRejected ? null
            : !string.IsNullOrWhiteSpace(observedMessage) ? observedMessage
            : L.F($"Authentication rejected by the server ({t.UserName ?? L.T("no user")}).");
        if (tool.Content is Views.DiagnosticsView d)
            d.Prefill(t.Host, t.Port, AppServices.Current.SpaceName(t.SpaceId), t.DisplayName, ProtocolText.Short(t.Protocol, t.Db.Engine), auth);
    }

    /// <summary>The new connection is proposed in the folder selected in the tree.</summary>
    public void NewConnection() => NewConnection(Connections.CurrentFolderId);

    /// <summary>New connection inside a specific folder (null = root of the space).</summary>
    public void NewConnection(Guid? folderId)
    {
        var dlg = new ConnectionEditorDialog(SelectedSpace?.Id, null, null, folderId: folderId);
        if (folderId is { } f) Connections.RevealFolder(f); // on saving, the folder is left expanded
        HandleEditorResult(dlg);
    }

    public void EditProfile(Asset asset, ConnectionProfile profile)
    {
        var dlg = new ConnectionEditorDialog(asset.SpaceId, asset, profile);
        HandleEditorResult(dlg);
    }

    /// <summary>Saving an open one-time connection: opens the editor with its values.</summary>
    public void SaveQuickSession(SessionTabViewModel tab)
    {
        var dlg = new ConnectionEditorDialog(tab.Target.SpaceId, null, null, tab.Target);
        if (dlg.ShowDialog() != true || dlg.SavedAsset is null || dlg.SavedProfile is null) return;
        tab.AttachProfile(AppServices.Current.BuildTarget(dlg.SavedAsset, dlg.SavedProfile));
        AppServices.Current.NotifyInventoryChanged();
        SaveRememberedTabs();
    }

    /// <summary>Shows the editor and applies its result (save, connect once, or save and connect). Returns whether it was accepted.</summary>
    public bool HandleEditorResult(ConnectionEditorDialog dlg)
    {
        if (dlg.ShowDialog() != true) return false;
        if (dlg.SavedAsset != null)
        {
            if (dlg.SavedAsset.SpaceId != SelectedSpace?.Id) ReloadSpaces(dlg.SavedAsset.SpaceId);
            else Connections.Reload();
        }
        switch (dlg.Outcome)
        {
            case EditorOutcome.SaveAndConnect when dlg.SavedAsset != null && dlg.SavedProfile != null:
                if (dlg.SavedProfile.Protocol == Protocol.Https) { Connections.Selected = Connections.Rows.FirstOrDefault(r => r.ProfileId == dlg.SavedProfile.Id); Connections.OpenInBrowser(); }
                else OpenSession(dlg.SavedAsset, dlg.SavedProfile, forceNew: false);
                break;
            case EditorOutcome.ConnectOnce when dlg.OneOffTarget is { Protocol: Protocol.Https } web:
                if (ConnectionsViewModel.OpenHttps(web.Host, web.Port, web.Path)) AppServices.Current.Record(web, "Https", L.T("Opened in browser"));
                else SetplecsDialog.Info(L.T("Could not open"), L.F($"The address https://{web.Host}:{web.Port} is not valid."));
                break;
            case EditorOutcome.ConnectOnce when dlg.OneOffTarget != null:
                OpenTarget(dlg.OneOffTarget, forceNew: true);
                break;
        }
        return true;
    }

    // ───────────── restore ─────────────

    private record RememberedTab(Guid ProfileId, bool FilesOnly);

    public void SaveRememberedTabs()
    {
        var list = Tabs.OfType<SessionTabViewModel>().Where(t => t.Target.ProfileId != null)
            .Select(t => new RememberedTab(t.Target.ProfileId!.Value, t is SshTabViewModel { FilesOnly: true })).ToList();
        try { AppServices.Current.Inventory.SetSetting("ui.rememberedTabs", JsonSerializer.Serialize(list)); } catch { }
    }

    /// <summary>Restores the organization of tabs without reconnecting or repeating authentication.</summary>
    private void RestoreRememberedTabs()
    {
        List<RememberedTab>? list = null;
        try { list = JsonSerializer.Deserialize<List<RememberedTab>>(AppServices.Current.Inventory.GetSetting("ui.rememberedTabs") ?? "[]"); } catch { }
        if (list is null) return;
        var inv = AppServices.Current.Inventory;
        foreach (var r in list)
        {
            var p = inv.GetProfile(r.ProfileId);
            var a = p is null ? null : inv.GetAsset(p.AssetId);
            if (p is null || a is null || a.Archived) continue;
            var tab = CreateSessionTab(AppServices.Current.BuildTarget(a, p), remembered: true, r.FilesOnly);
            if (tab != null) Tabs.Add(tab);
        }
    }
}
