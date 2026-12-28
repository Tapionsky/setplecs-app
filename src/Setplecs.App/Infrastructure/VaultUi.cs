using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QRCoder;
using Setplecs.Core.Security;
using static Setplecs.App.Infrastructure.SetplecsDialog;

namespace Setplecs.App.Infrastructure;

/// <summary>Dialogs and settings of the Setplecs vault (master password + TOTP code).</summary>
public static class VaultUi
{
    public const string IdleSetting = "vault.idleMinutes";
    public const string FailuresSetting = "vault.failures";
    public const string LockUntilSetting = "vault.lockUntil";
    public static readonly int[] IdleChoices = [5, 10, 15, 30, 60, 0];

    private static Vault Vault => AppServices.Current.Vault;

    /// <summary>Minutes without activity in Windows before locking (0 = never). 15 by default.</summary>
    public static int IdleMinutes =>
        int.TryParse(AppServices.Current.Inventory.GetSetting(IdleSetting), out var m) && m >= 0 ? m : 15;

    public static string Account => $"{Environment.UserName}@{Environment.MachineName}";

    // ───────────── setup ─────────────

    /// <summary>
    /// Wizard: master password → authenticator app (QR) → recovery key. Nothing is stored until the end.
    /// With <paramref name="reEnroll"/> (after using the recovery key) the data key and its secrets are kept.
    /// </summary>
    public static bool Setup(bool reEnroll)
    {
        var e = AskNewPassword(reEnroll);
        if (e is null || !AskFirstCode(e) || !ShowRecoveryKey(e)) return false;
        var ok = Busy(() => Vault.CompleteEnrollment(e));
        if (!ok) { Info(L.T("Vault"), L.T("The vault could not be saved. Try again.")); return false; }
        AppServices.Current.Log.Write(reEnroll ? "Vault: access restored with the recovery key (new password, TOTP and recovery key)." : "Vault turned on.");
        if (!reEnroll)
        {
            var n = Busy(() => AppServices.Current.VaultStore.SealAll(AppServices.Current.CredentialRefs()));
            AppServices.Current.Log.Write($"Vault: {n} credential(s) encrypted.");
            Info(L.T("Vault turned on"), L.F($"Setplecs will ask for the master password and the code from your authenticator app when it opens and after {IdleText(IdleMinutes)}.") +
                 L.F($"\n\n{n} saved credential(s) have been encrypted with the vault."));
        }
        return true;
    }

    private static Vault.Enrollment? AskNewPassword(bool reEnroll)
    {
        var panel = new StackPanel();
        panel.Children.Add(Text(reEnroll
            ? L.T("You opened Setplecs with the recovery key. Set a new master password; then you will link your authenticator app again and receive a new recovery key.")
            : L.T("The vault encrypts saved passwords with a key that only opens with your master password and a code from your authenticator app (Microsoft Authenticator, Google Authenticator, 1Password…). ") +
              L.T("Setplecs will ask for both when it opens and after a period of inactivity.")));
        var p1 = new PasswordBox(); var p2 = new PasswordBox();
        var err = Text("", "T.FieldError", 0);
        panel.Children.Add(Field(L.F($"Master password (at least {Vault.MinPasswordLength} characters)"), p1));
        panel.Children.Add(Field(L.T("Repeat the password"), p2, err));
        panel.Children.Add(Text(L.T("If you forget it, you can only get in with the recovery key. Setplecs cannot recover it for you."), "T.Small", 0));
        Vault.Enrollment? result = null;
        var d = new SetplecsDialog(reEnroll ? L.T("New master password (1 of 3)") : L.T("Turn on the vault (1 of 3)"), 560) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        d.AddButton(Loc.T("Dlg.Continue"), true, dd =>
        {
            if (p1.Password != p2.Password) { err.Text = L.T("The passwords do not match."); return; }
            try { Vault.ValidatePassword(p1.Password); }
            catch (ArgumentException ex) { err.Text = ex.Message; return; }
            result = reEnroll ? Vault.BeginReEnrollment(p1.Password) : Vault.BeginEnrollment(p1.Password);
            dd.DialogResult = true;
        }, isDefault: true);
        d.Loaded += (_, _) => p1.Focus();
        return d.ShowDialog() == true ? result : null;
    }

    private static bool AskFirstCode(Vault.Enrollment e)
    {
        var panel = new StackPanel();
        panel.Children.Add(Text(L.T("Scan this code with your authenticator app. If you cannot scan it, add the account manually with the setup key (“time-based” type).")));
        var img = new Image { Source = QrImage(e.OtpAuthUri(Account)), Width = 220, Height = 220, Margin = new Thickness(0, 4, 0, 12), HorizontalAlignment = HorizontalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
        System.Windows.Automation.AutomationProperties.SetName(img, L.T("QR code for the authenticator app"));
        panel.Children.Add(new Border { Background = Brushes.White, CornerRadius = new CornerRadius(8), Padding = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Center, Child = img, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(Field(L.F($"Setup key · account Setplecs:{Account}"), ReadOnlyMono(e.TotpSecretText)));
        var code = new TextBox { MaxLength = 7, Style = Res<Style>("TextBox.Mono") };
        var err = Text("", "T.FieldError", 0);
        panel.Children.Add(Field(L.T("6-digit code shown by the app"), code, err));
        var d = new SetplecsDialog(L.T("Authenticator app (2 of 3)"), 560) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        d.AddButton(L.T("Check"), true, dd =>
        {
            if (Vault.ConfirmCode(e, code.Text)) dd.DialogResult = true;
            else { err.Text = L.T("The code is not correct. Check that the clocks on this PC and your phone are right."); code.SelectAll(); code.Focus(); }
        }, isDefault: true);
        d.Loaded += (_, _) => code.Focus();
        return d.ShowDialog() == true;
    }

    private static bool ShowRecoveryKey(Vault.Enrollment e)
    {
        var panel = new StackPanel();
        panel.Children.Add(Text(L.T("Keep this recovery key outside this PC (printed or in another password manager). ") +
                                L.T("It is the only way in if you lose the master password or your phone. It is shown only now.")));
        var key = ReadOnlyMono(e.RecoveryKey);
        key.FontSize = 18; key.TextAlignment = TextAlignment.Center; key.Padding = new Thickness(8, 10, 8, 10);
        panel.Children.Add(Field(L.T("Recovery key"), key));
        var copy = new Button { Content = L.T("Copy (cleared from the clipboard in 30 s)"), Style = Res<Style>("Btn.Secondary"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) };
        copy.Click += (_, _) => SecureClipboard.Copy(e.RecoveryKey);
        panel.Children.Add(copy);
        var saved = new CheckBox { Content = L.T("I have stored the recovery key in a safe place") };
        panel.Children.Add(saved);
        var d = new SetplecsDialog(L.T("Recovery key (3 of 3)"), 560) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        var finish = d.AddButton(L.T("Finish"), true, dd => dd.DialogResult = true);
        finish.IsEnabled = false;
        saved.Checked += (_, _) => finish.IsEnabled = true;
        saved.Unchecked += (_, _) => finish.IsEnabled = false;
        return d.ShowDialog() == true;
    }

    private static BitmapImage QrImage(string text)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(8);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = new MemoryStream(png);
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    // ───────────── management ─────────────

    public static void ChangePassword()
    {
        var panel = new StackPanel();
        var cur = new PasswordBox(); var p1 = new PasswordBox(); var p2 = new PasswordBox();
        var err = Text("", "T.FieldError", 0);
        panel.Children.Add(Field(L.T("Current master password"), cur));
        panel.Children.Add(Field(L.F($"New password (at least {Vault.MinPasswordLength} characters)"), p1));
        panel.Children.Add(Field(L.T("Repeat the new password"), p2, err));
        panel.Children.Add(Text(L.T("The authenticator app and the recovery key do not change."), "T.Small", 0));
        var d = new SetplecsDialog(L.T("Change the master password"), 520) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        d.AddButton(L.T("Change"), true, dd =>
        {
            if (p1.Password != p2.Password) { err.Text = L.T("The new passwords do not match."); return; }
            try
            {
                if (!Busy(() => Vault.ChangePassword(cur.Password, p1.Password))) { err.Text = L.T("The current password is not correct."); return; }
            }
            catch (ArgumentException ex) { err.Text = ex.Message; return; }
            AppServices.Current.Log.Write("Vault: master password changed.");
            dd.DialogResult = true;
        }, isDefault: true);
        d.Loaded += (_, _) => cur.Focus();
        if (d.ShowDialog() == true) Info(L.T("Master password"), L.T("The master password has been changed."));
    }

    public static bool Disable()
    {
        var panel = new StackPanel();
        panel.Children.Add(Text(L.T("Saved passwords will be decrypted and protected only by your Windows session (Credential Manager). ") +
                                L.T("Setplecs will stop asking for the master password and code when it opens.")));
        var cur = new PasswordBox();
        var err = Text("", "T.FieldError", 0);
        panel.Children.Add(Field(L.T("Master password"), cur, err));
        var d = new SetplecsDialog(L.T("Turn off the vault"), 520) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        d.AddButton(L.T("Turn off"), true, dd =>
        {
            if (!Busy(() => Vault.CheckPassword(cur.Password))) { err.Text = L.T("The password is not correct."); return; }
            dd.DialogResult = true;
        });
        d.Loaded += (_, _) => cur.Focus();
        if (d.ShowDialog() != true) return false;
        var n = Busy(() => AppServices.Current.VaultStore.UnsealAllAndRemove(AppServices.Current.CredentialRefs()));
        AppServices.Current.Log.Write($"Vault turned off: {n} credential(s) decrypted.");
        Info(L.T("Vault turned off"), L.F($"{n} credential(s) are back in Credential Manager without additional encryption."));
        return true;
    }

    /// <summary>“Vault and access” card in Settings; rebuilt when the state changes.</summary>
    /// <summary>“Vault and access” section in Settings (D33): status at the top and one row per option.</summary>
    public static UIElement SettingsSection()
    {
        var host = new ContentControl { Focusable = false };
        void Build()
        {
            var inv = AppServices.Current.Inventory;
            var p = new StackPanel();
            if (!Vault.IsConfigured)
            {
                p.Children.Add(Views.ToolKit.Group(null,
                    Views.ToolKit.SettingRow("I.Shield", L.T("Vault turned off"),
                        L.T("Saved passwords are in Windows Credential Manager, protected by your user session."),
                        Views.ToolKit.Primary(L.T("Turn on the vault…"), (_, _) => { if (Setup(false)) Build(); }), accent: true),
                    Views.ToolKit.Details(L.T("When the vault is on, saved passwords are also encrypted with a master password, ") +
                        L.T("and Setplecs asks for that password and a code from your authenticator app (TOTP) when it opens and after a period of inactivity."))));
            }
            else
            {
                p.Children.Add(Views.ToolKit.Group(null,
                    Views.ToolKit.SettingRow("I.Shield", L.T("Vault turned on"),
                        L.T("Passwords are encrypted with AES-256 and a key that only opens with the master password and the TOTP code."),
                        Views.ToolKit.Primary(L.T("Lock now"), (_, _) => Vault.Lock()), accent: true),
                    Views.ToolKit.Details(L.T("The inventory (devices, users, folders) is not encrypted: only the secrets are."))));
                var idle = new ComboBox { ItemsSource = IdleChoices.Select(IdleChoiceText).ToList(), SelectedIndex = Math.Max(0, Array.IndexOf(IdleChoices, IdleMinutes)), MinWidth = 220 };
                idle.SelectionChanged += (_, _) => { if (idle.SelectedIndex >= 0) inv.SetSetting(IdleSetting, IdleChoices[idle.SelectedIndex].ToString()); };
                p.Children.Add(Views.ToolKit.Group(L.T("Locking"),
                    Views.ToolKit.SettingRow("I.Clock", L.T("Lock after inactivity"),
                        L.T("It also locks when Windows locks. Open sessions continue, hidden, until you unlock."), idle)));
                p.Children.Add(Views.ToolKit.Group(L.T("Master password"),
                    Views.ToolKit.SettingRow("I.Key", L.T("Change the master password"), L.T("The current password is required."),
                        Views.ToolKit.Secondary(L.T("Change…"), (_, _) => ChangePassword())),
                    Views.ToolKit.SettingRow("I.Lock", L.T("Turn off the vault"),
                        L.T("Passwords go back to being stored only in Windows Credential Manager."),
                        Views.ToolKit.Danger(L.T("Turn off…"), (_, _) => { if (Disable()) Build(); }))));
            }
            host.Content = p;
        }
        Build();
        return host;
    }

    private static string IdleChoiceText(int m) => m == 0 ? L.T("Never (only when Windows locks)") : L.F($"{m} minutes");
    private static string IdleText(int m) => m == 0 ? L.T("Windows locks") : L.F($"{m} minutes of inactivity");

    /// <summary>Operations with PBKDF2 (≈0.5 s): wait cursor.</summary>
    internal static T Busy<T>(Func<T> f)
    {
        var old = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try { return f(); } finally { Mouse.OverrideCursor = old; }
    }

    // ───────────── inactivity ─────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    /// <summary>Time since the last keyboard or mouse input in the Windows session (includes terminal and remote desktop).</summary>
    public static TimeSpan SystemIdle()
    {
        var i = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        return GetLastInputInfo(ref i) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - i.dwTime)) : TimeSpan.Zero;
    }
}

/// <summary>Panel that covers the window while the vault is locked.</summary>
public sealed class VaultLockView : UserControl
{
    private readonly PasswordBox _password = new();
    private readonly TextBox _code;
    private readonly TextBlock _error;
    private readonly Button _unlock;

    public VaultLockView()
    {
        var card = new StackPanel { Width = 400 };
        var icon = new Controls.GlossTile("I.Shield", 72) { HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 16) };
        card.Children.Add(icon);
        card.Children.Add(new TextBlock { Text = Loc.T("Vault.LockedTitle"), Style = Res<Style>("T.Panel"), HorizontalAlignment = HorizontalAlignment.Center });
        card.Children.Add(new TextBlock { Text = Loc.T("Vault.LockedBody"), Style = Res<Style>("T.Secondary"), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 8, 0, 20) });
        card.Children.Add(Field(L.T("Master password"), _password));
        _code = new TextBox { MaxLength = 7, Style = Res<Style>("TextBox.Mono") };
        _error = Text("", "T.FieldError", 0);
        card.Children.Add(Field(L.T("Authenticator app code"), _code, _error));
        _unlock = new Button { Content = L.T("Unlock"), Style = Res<Style>("Btn.Primary"), IsDefault = true, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 40, Margin = new Thickness(0, 4, 0, 10) };
        _unlock.Click += async (_, _) => await TryUnlock();
        card.Children.Add(_unlock);
        var recover = new Button { Content = new TextBlock { Text = L.T("Lost your password or phone?") + Environment.NewLine + L.T("Use the recovery key"), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap }, Style = Res<Style>("Btn.Ghost"), HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(12, 6, 12, 6) };
        System.Windows.Automation.AutomationProperties.SetName(recover, L.T("Use the recovery key"));
        recover.Click += (_, _) => Recover();
        card.Children.Add(recover);
        _password.KeyDown += (_, e) => { if (e.Key == Key.Enter) { _code.Focus(); e.Handled = true; } };
        _code.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await TryUnlock(); } };

        Content = new Border
        {
            Background = Res<Brush>("B.Window"),
            Child = new Border
            {
                Background = Res<Brush>("B.Panel"), BorderBrush = Res<Brush>("B.Border"), BorderThickness = new Thickness(1),
                CornerRadius = (CornerRadius)Application.Current.FindResource("R.Panel"), Padding = new Thickness(32, 28, 32, 24),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = card,
            },
        };
        Loaded += (_, _) => _password.Focus();
    }

    private static Setplecs.Core.Persistence.InventoryStore Inv => AppServices.Current.Inventory;

    private static int Failures => int.TryParse(Inv.GetSetting(VaultUi.FailuresSetting), out var n) ? n : 0;

    /// <summary>Pending wait from earlier failures (persisted: closing and reopening Setplecs does not skip it).</summary>
    private static TimeSpan Wait() =>
        DateTime.TryParse(Inv.GetSetting(VaultUi.LockUntilSetting), null, System.Globalization.DateTimeStyles.RoundtripKind, out var until) && until > DateTime.UtcNow
            ? until - DateTime.UtcNow : TimeSpan.Zero;

    private static void RecordFailure()
    {
        var n = Failures + 1;
        Inv.SetSetting(VaultUi.FailuresSetting, n.ToString());
        Inv.SetSetting(VaultUi.LockUntilSetting, DateTime.UtcNow.Add(Vault.BackoffAfter(n)).ToString("O"));
        AppServices.Current.Log.Write($"Vault: failed unlock attempt ({n} in a row).");
    }

    private static void ResetFailures()
    {
        Inv.SetSetting(VaultUi.FailuresSetting, "0");
        Inv.SetSetting(VaultUi.LockUntilSetting, "");
    }

    private bool CheckWait()
    {
        var w = Wait();
        if (w <= TimeSpan.Zero) return true;
        _error.Text = L.F($"Too many failed attempts. Wait {Math.Ceiling(w.TotalSeconds)} s before trying again.");
        return false;
    }

    private async Task TryUnlock()
    {
        if (!_unlock.IsEnabled || !CheckWait()) return;
        var password = _password.Password;
        var code = _code.Text;
        _unlock.IsEnabled = false;
        _error.Text = "";
        try
        {
            var vault = AppServices.Current.Vault;
            var r = await Task.Run(() => vault.Unlock(password, code));
            if (r == UnlockResult.Ok)
            {
                ResetFailures();
                AppServices.Current.Log.Write("Vault unlocked.");
                return;
            }
            RecordFailure();
            // We do not say which of the two failed.
            _error.Text = Failures >= 5 ? L.F($"Wrong password or code. Wait {Math.Ceiling(Wait().TotalSeconds)} s.") : L.T("Wrong password or code.");
            _code.Clear();
            _password.Focus(); _password.SelectAll();
        }
        catch (Exception ex)
        {
            AppServices.Current.Log.Write($"Vault: unlock error: {ex.GetType().Name}");
            _error.Text = L.T("The vault could not be read: ") + ex.Message;
        }
        finally { _unlock.IsEnabled = true; }
    }

    private void Recover()
    {
        if (!CheckWait()) return;
        var key = Prompt(L.T("Recovery key"), L.T("Recovery key (8 groups of 4 characters)"), "",
            L.T("With the recovery key you will set a new master password and link your authenticator app again. Saved passwords are kept."));
        if (key is null) return;
        var vault = AppServices.Current.Vault;
        if (!VaultUi.Busy(() => vault.UnlockWithRecovery(key)))
        {
            RecordFailure();
            _error.Text = L.T("The recovery key is not correct.");
            return;
        }
        ResetFailures();
        AppServices.Current.Log.Write("Vault opened with the recovery key.");
        if (!VaultUi.Setup(reEnroll: true))
        {
            vault.Lock(); // it does not continue without a new password and code
            Info(L.T("Vault"), L.T("To continue you must set a master password and link the authenticator app. Use the recovery key again whenever you like."));
        }
    }
}

/// <summary>Copies to the clipboard and clears it after 30 s if it still contains what was copied.</summary>
public static class SecureClipboard
{
    public static void Copy(string text, int seconds = 30)
    {
        try
        {
            // Kept out of the Windows clipboard history (Win+V) and of cloud sync.
            var data = new DataObject();
            data.SetText(text);
            data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(new byte[4]));
            data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
            data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
            Clipboard.SetDataObject(data, true);
        }
        catch { return; }
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try { if (Clipboard.ContainsText() && Clipboard.GetText() == text) Clipboard.Clear(); } catch { }
        };
        t.Start();
    }
}
