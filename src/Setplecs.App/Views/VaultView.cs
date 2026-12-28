using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Model;
using Setplecs.Core.Security;
using static Setplecs.App.Views.ToolKit;

namespace Setplecs.App.Views;

/// <summary>
/// Password vault: saved credentials, with view (30 s), copy (clipboard that is cleared after 30 s),
/// change with a generator, and creation of new credentials. Viewing and copying require the vault to be on.
/// </summary>
public sealed class VaultView : UserControl
{
    private readonly ListView _list;
    private readonly TextBox _filter = new() { MinHeight = 40, Tag = L.T("Find by alias or user") };
    private readonly TextBlock _status;
    private readonly TextBox _revealed = new() { IsReadOnly = true, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(30) };

    private sealed record Row(Credential C, int Uses, string State)
    {
        public string Alias => C.Alias;
        public string Kind => C.Kind == CredentialKind.Password ? L.T("Password") : L.T("Private key");
        public string User => string.IsNullOrEmpty(C.Domain) ? C.UserName ?? "—" : $"{C.Domain}\\{C.UserName}";
        public string UsesText => L.F($"{Uses} profile(s)");
        public string StateText => State;
        public string Updated => C.UpdatedUtc.ToLocalTime().ToString(L.T("yyyy-MM-dd"));
    }

    public VaultView(MainViewModel main)
    {
        var page = new StackPanel();
        page.Children.Add(Title(L.T("Password vault")));
        page.Children.Add(Subtitle(L.T("Passwords of the credentials shared by the connection profiles. They are stored in Windows Credential Manager ") +
                                   L.T("and, when the vault is on, also encrypted with your master password.")));
        _status = Small("");
        _status.Margin = new Thickness(0, 0, 0, 12);
        page.Children.Add(_status);

        _list = Table(("Alias", "Alias", 200), (L.T("Type"), "Kind", 110), (L.T("User"), "User", 200), (L.T("Used in"), "UsesText", 100), (L.T("Status"), "StateText", 230), (L.T("Changed"), "Updated", 100));
        _list.MaxHeight = 420; _list.Margin = new Thickness(0, 10, 0, 10);
        _list.MouseDoubleClick += (_, _) => Reveal();
        _filter.TextChanged += (_, _) => Reload();
        var card = new StackPanel();
        card.Children.Add(Row(Labeled(L.T("Search"), _filter, 320)));
        card.Children.Add(_list);
        card.Children.Add(Row(
            Primary(L.T("Copy password"), (_, _) => CopySecret()),
            Secondary(L.T("Show for 30 s"), (_, _) => Reveal()),
            Secondary(L.T("Change…"), (_, _) => Change()),
            Secondary(L.T("New credential…"), (_, _) => New())));
        _revealed.Style = Res<Style>("TextBox.Mono");
        card.Children.Add(_revealed);
        card.Children.Add(new TextBlock { Text = L.T("To delete credentials or see which profiles use them, go to Settings."), Style = Res<Style>("T.Small"), Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap });
        page.Children.Add(Card(card));
        Content = Page(page);

        _hide.Tick += (_, _) => HideRevealed();
        Loaded += (_, _) => Reload();
        Unloaded += (_, _) => HideRevealed();
        IsVisibleChanged += (_, _) => { if (!IsVisible) HideRevealed(); };
        AppServices.Current.InventoryChanged += () => { if (IsLoaded) Reload(); };
        AppServices.Current.Vault.LockStateChanged += () => Dispatcher.BeginInvoke(() => { HideRevealed(); if (IsLoaded) Reload(); });
    }

    private static bool VaultOn => AppServices.Current.Vault.IsConfigured;

    private void Reload()
    {
        var s = AppServices.Current;
        var q = _filter.Text.Trim();
        _list.ItemsSource = s.Inventory.GetCredentials()
            .Where(c => q.Length == 0 || c.Alias.Contains(q, StringComparison.OrdinalIgnoreCase) || (c.UserName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderBy(c => c.Alias, StringComparer.CurrentCultureIgnoreCase)
            .Select(c => new Row(c, s.Inventory.GetProfilesUsingCredential(c.Id).Count, State(c))).ToList();
        _status.Text = VaultOn
            ? L.T("Vault on: passwords are encrypted with AES-256 and your master password.")
            : L.T("Vault off: to view and copy passwords here, turn it on in Settings → Vault and access.");

        static string State(Credential c)
        {
            if (c.Kind == CredentialKind.PrivateKey) return L.T("Key file (not stored)");
            try
            {
                var st = AppServices.Current.VaultStore;
                if (!st.Exists(c.SecretRef)) return L.T("No password on this PC");
                return st.IsEncrypted(c.SecretRef) ? L.T("Encrypted with the vault") : L.T("Credential Manager only");
            }
            catch { return L.T("Not available"); }
        }
    }

    private Credential? Selected(bool needSecret)
    {
        if (_list.SelectedItem is not Row r) { SetplecsDialog.Info(L.T("Vault"), L.T("Select a credential.")); return null; }
        if (needSecret && r.C.Kind != CredentialKind.Password) { SetplecsDialog.Info(L.T("Vault"), L.T("This credential uses a private key file; there is no saved password.")); return null; }
        return r.C;
    }

    private string? ReadSecret(Credential c)
    {
        if (!VaultOn)
        {
            SetplecsDialog.Info(L.T("Vault"), L.T("To view or copy saved passwords, first turn on the vault (master password and TOTP code) in Settings."));
            return null;
        }
        var v = AppServices.Current.Secrets.Read(c.SecretRef);
        if (v is null) SetplecsDialog.Info(L.T("Vault"), L.T("There is no saved password for this credential on this PC."));
        else AppServices.Current.Log.Write($"Vault: password of credential {c.Id:N} viewed."); // without alias or value
        return v;
    }

    private void CopySecret()
    {
        if (Selected(true) is not { } c || ReadSecret(c) is not { } v) return;
        SecureClipboard.Copy(v);
        _status.Text = L.F($"Password for “{c.Alias}” copied. The clipboard will be cleared in 30 s.");
    }

    private void Reveal()
    {
        if (Selected(true) is not { } c || ReadSecret(c) is not { } v) return;
        _revealed.Text = v;
        _revealed.Visibility = Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(_revealed, L.F($"Password for {c.Alias}"));
        _hide.Stop(); _hide.Start();
    }

    private void HideRevealed()
    {
        _hide.Stop();
        _revealed.Clear();
        _revealed.Visibility = Visibility.Collapsed;
    }

    /// <summary>Password with generator. Returns null if canceled.</summary>
    private static string? AskPassword(string title, string intro)
    {
        var pb = new PasswordBox();
        var shown = new TextBox { Style = Res<Style>("TextBox.Mono"), Visibility = Visibility.Collapsed };
        var err = SetplecsDialog.Text("", "T.FieldError", 0);
        var body = new StackPanel();
        body.Children.Add(SetplecsDialog.Text(intro));
        body.Children.Add(SetplecsDialog.Field(L.T("Password"), pb));
        body.Children.Add(shown);
        var gen = Secondary(L.T("Generate a strong password"), (_, _) =>
        {
            var p = PasswordGenerator.Generate(20);
            pb.Password = p; shown.Text = p; shown.Visibility = Visibility.Visible;
        });
        gen.HorizontalAlignment = HorizontalAlignment.Left; gen.Margin = new Thickness(0, 8, 0, 4);
        body.Children.Add(gen);
        body.Children.Add(err);
        string? result = null;
        var d = new SetplecsDialog(title, 540) { Body = body };
        d.AddButton(Loc.T("Dlg.Cancel"), false, x => x.DialogResult = false, isCancel: true);
        d.AddButton(L.T("Save"), true, x =>
        {
            if (pb.Password.Length == 0) { err.Text = L.T("Type or generate a password."); return; }
            result = pb.Password; x.DialogResult = true;
        }, isDefault: true);
        d.Loaded += (_, _) => pb.Focus();
        var ok = d.ShowDialog() == true;
        pb.Clear(); shown.Clear();
        return ok ? result : null;
    }

    private void Change()
    {
        if (Selected(true) is not { } c) return;
        var uses = AppServices.Current.Inventory.GetProfilesUsingCredential(c.Id).Count;
        if (AskPassword(L.T("Change password"), L.F($"The password for “{c.Alias}” is used in {uses} profile(s). Change it on the server too if needed.")) is not { } p) return;
        if (!Save(c, p)) return;
        c.UpdatedUtc = DateTime.UtcNow;
        AppServices.Current.Inventory.SaveCredential(c);
        AppServices.Current.NotifyInventoryChanged();
        Reload();
    }

    private void New()
    {
        var alias = new TextBox(); var user = new TextBox(); var domain = new TextBox();
        var err = SetplecsDialog.Text("", "T.FieldError", 0);
        var body = new StackPanel();
        body.Children.Add(SetplecsDialog.Text(L.T("A credential can be used in several connection profiles; changing its password updates it in all of them.")));
        body.Children.Add(SetplecsDialog.Field(L.T("Alias (for example, “Domain administrator”)"), alias));
        body.Children.Add(SetplecsDialog.Field(L.T("User"), user));
        body.Children.Add(SetplecsDialog.Field(L.T("Domain (optional, for RDP)"), domain, err));
        var d = new SetplecsDialog(L.T("New credential"), 520) { Body = body };
        d.AddButton(Loc.T("Dlg.Cancel"), false, x => x.DialogResult = false, isCancel: true);
        d.AddButton(Loc.T("Dlg.Continue"), true, x =>
        {
            if (alias.Text.Trim().Length == 0) { err.Text = L.T("Type an alias."); return; }
            x.DialogResult = true;
        }, isDefault: true);
        d.Loaded += (_, _) => alias.Focus();
        if (d.ShowDialog() != true) return;
        if (AskPassword(L.T("Credential password"), L.F($"Password for “{alias.Text.Trim()}”.")) is not { } p) return;
        var c = new Credential
        {
            Alias = alias.Text.Trim(), Kind = CredentialKind.Password,
            UserName = user.Text.Trim() is { Length: > 0 } u ? u : null,
            Domain = domain.Text.Trim() is { Length: > 0 } dm ? dm : null,
        };
        if (!Save(c, p)) return;
        AppServices.Current.Inventory.SaveCredential(c);
        AppServices.Current.NotifyInventoryChanged();
        Reload();
    }

    private static bool Save(Credential c, string secret)
    {
        try { AppServices.Current.Secrets.Write(c.SecretRef, c.UserName ?? "", secret); return true; }
        catch (Exception ex)
        {
            AppServices.Current.Log.Write($"Vault: the secret could not be saved: {ex.GetType().Name}");
            SetplecsDialog.Info(L.T("Vault"), L.T("The password could not be saved: ") + ex.Message);
            return false;
        }
    }
}
