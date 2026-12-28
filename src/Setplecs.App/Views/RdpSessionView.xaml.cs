using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using Setplecs.App.Infrastructure;
using Setplecs.App.ViewModels;
using Setplecs.Core.Model;
using Setplecs.Core.Rdp;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;
using Setplecs.Windows.Rdp;

namespace Setplecs.App.Views;

/// <summary>
/// Embedded RDP session (mstscax.dll). The control lives as long as the tab: switching tabs hides it without disconnecting.
/// </summary>
public partial class RdpSessionView : UserControl
{
    private RdpTabViewModel? _vm;
    private RdpSessionController? _ctl;
    private WindowsFormsHost? _host;
    private RdpCertificateInfo? _pendingCertificate;
    private bool _checking;
    /// <summary>Attempt in progress before handing control to mstscax (verification and password); “Disconnect” invalidates it.</summary>
    private int _attempt;
    private bool _preConnect;
    /// <summary>Cancels the probe and the identity confirmation of the current attempt (on disconnecting or closing the tab).</summary>
    private CancellationTokenSource? _attemptCts;

    /// <summary>Invalidates the attempt before connecting: whatever returns after an await no longer reads or asks for secrets, or connects.</summary>
    private void InvalidateAttempt()
    {
        _attempt++;
        _preConnect = false;
        _checking = false;
        _attemptCts?.Cancel();
        _attemptCts = null;
    }

    public RdpSessionView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => Attach(DataContext as RdpTabViewModel);
        Loaded += (_, _) =>
        {
            if (_vm is { AutoConnect: true }) { _vm.AutoConnect = false; _ = Connect(); }
        };
    }

    private MainViewModel? Main => (Window.GetWindow(this) as MainWindow)?.ViewModel;

    private void Attach(RdpTabViewModel? vm)
    {
        _vm = vm;
        if (vm is null) return;
        vm.DisposeView = DisposeAsync;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SessionTabViewModel.State)) UpdateView(); };
        UpdateView();
    }

    private void EnsureControl()
    {
        if (_ctl != null || _vm is null) return;
        _ctl = new RdpSessionController(_vm.Target);
        _ctl.Log += line => AppServices.Current.Log.Write($"[RDP {_vm.Target.Endpoint}] {line}");
        _ctl.StateChanged += (_, s, e, m) => Ui.Post(() => OnControllerState(s, e, m));
        _ctl.FullScreenChanged += on => Ui.Post(() => { if (_vm != null) _vm.IsFullScreen = on; });
        _ctl.FocusReleased += _ => Ui.Post(() => Window.GetWindow(this)?.Activate());
        var control = _ctl.CreateControl();
        if (control is null) return; // the controller already set Failed/ComponentMissing
        _host = new WindowsFormsHost { Child = control, Focusable = true };
        HostSlot.Children.Add(_host);
        ComponentText.Text = "";
    }

    /// <summary>
    /// Server identity before asking for the password (revised D14): Setplecs reads the TLS certificate on its own,
    /// because with NLA the control does not hand over the key. If Windows trusts the certificate (corporate PKI) it continues;
    /// if not, pinning per space and destination as in SSH. Windows then validates the certificate again when connecting.
    /// </summary>
    private async Task<RdpIdentityResult?> VerifyServerIdentity(ConnectTarget t, int attempt, CancellationToken ct)
    {
        _vm!.Apply(SessionState.Negotiating, SessionError.None, L.T("Verifying the server's identity…"));
        RdpIdentityResult r;
        try { r = await Task.Run(() => AppServices.Current.RdpIdentity.CheckAsync(t, ct), CancellationToken.None); }
        catch (OperationCanceledException) { return null; } // the token is only canceled when the attempt is invalidated (Disconnect or closing)
        var c = r.Certificate;
        var log = AppServices.Current.Log;
        log.Write($"[RDP {t.Endpoint}] Identity: {(r.Accept ? "accepted" : "not accepted")} · {r.Error} · {r.Message}" +
                  (c is null ? "" : $" · key {c.KeyAlgorithm} {c.KeyFingerprint} · certificate SHA-1 {c.ThumbprintSha1} · trusted by Windows: {c.TrustedByWindows}"));
        if (attempt != _attempt || _ctl is null) return null; // the user canceled or closed the tab during verification
        if (r.Accept) return r;
        if (r.Error == SessionError.HostKeyChanged && c != null)
        {
            _pendingCertificate = c;
            OldKey.Text = string.Join("  ", (r.Registered ?? []).Select(e => e.Fingerprint));
            NewKey.Text = $"{c.KeyFingerprint}\n{c.Describe()}";
        }
        _vm.Apply(SessionState.Failed, r.Error, r.Message);
        return null;
    }

    private void OnControllerState(SessionState s, SessionError e, string? m)
    {
        if (_vm is null || _ctl is null) return;
        // An RDP desktop that has started indicates Windows (without version: it cannot be known without entering the device).
        if (s == SessionState.Connected && _vm.State != SessionState.Connected)
            AppServices.Current.RecordOs(_vm.Target, Setplecs.Core.Inventory.OsDetection.Windows, precise: false, "RDP");
        _vm.Apply(s, e, m);
    }

    private void UpdateView()
    {
        if (_vm is null) return;
        var s = _vm.State;
        // The control is shown while connecting (it paints its own progress and the system dialogs) and while connected.
        var showDesktop = _host != null && s is SessionState.Connecting or SessionState.Negotiating or SessionState.Authenticating
                                                or SessionState.Connected or SessionState.Reconnecting;
        if (_host != null) _host.Visibility = showDesktop ? Visibility.Visible : Visibility.Collapsed;
        StatusPanel.Visibility = showDesktop ? Visibility.Collapsed : Visibility.Visible;
        if (showDesktop) return;

        KeyPanel.Visibility = _vm.HostKeyChanged ? Visibility.Visible : Visibility.Collapsed;
        ReplaceKeyButton.Visibility = _vm.HostKeyChanged ? Visibility.Visible : Visibility.Collapsed;
        ConnectButton.Visibility = _vm.HostKeyChanged ? Visibility.Collapsed : Visibility.Visible;
        EditButton.Visibility = _vm.IsUnsaved || s == SessionState.Idle ? Visibility.Collapsed : Visibility.Visible;
        DiagButton.Visibility = s == SessionState.Idle ? Visibility.Collapsed : Visibility.Visible;
        (StatusTitle.Text, StatusBody.Text) = s switch
        {
            SessionState.Idle when _vm.Remembered => (L.T("Remembered tab"), L.T("It was not reconnected automatically. Press “Connect” to start the session.")),
            SessionState.Idle => (L.T("Not connected"), L.F($"Remote desktop of {_vm.Target.Endpoint}.")),
            SessionState.Disconnected => (L.T("Disconnected"), (_vm.HasFailure ? _vm.FailureText + " " : "") + L.T("The user's Windows session may still be open on the server.")),
            _ => (L.T("Could not connect"), _vm.FailureText),
        };
        if (_ctl?.ControlName is { } n) ComponentText.Text = L.F($"Component: {n}{(_ctl.ControlVersion is { } v ? L.T(" · version ") + v : "")}");
    }

    private async Task Connect()
    {
        if (_vm is null || _checking) return;
        EnsureControl();
        if (_ctl?.Control is null) { UpdateView(); return; }
        _ctl.UpdateTarget(_vm.Target);
        var t = _vm.Target;

        // First the server identity; the password is read or asked for only afterwards.
        var attempt = ++_attempt;
        _checking = true;
        _preConnect = true;
        _attemptCts?.Cancel();
        var cts = _attemptCts = new CancellationTokenSource();
        RdpIdentityResult? identity;
        // The flags belong to the attempt: if “Disconnect” or closing the tab invalidated it, this one does not touch them.
        try { identity = await VerifyServerIdentity(t, attempt, cts.Token); }
        finally { if (attempt == _attempt) _checking = false; }
        if (identity is null) { if (attempt == _attempt) _preConnect = false; if (_ctl != null) UpdateView(); return; }

        // Without NLA the password travels inside TLS to whichever server answers the control's connection, which the Setplecs
        // pinning does not cover. If Windows does not trust the certificate, the saved password is not handed over: Windows
        // shows its own certificate warning and asks for the credentials.
        var withoutNla = !t.Rdp.UseNla && identity.Certificate?.TrustedByWindows != true;
        string? password = null;
        if (withoutNla)
        {
            AppServices.Current.Log.Write($"[RDP {t.Endpoint}] No NLA and certificate not recognized by Windows: the saved password is not handed over.");
            var go = SetplecsDialog.Ask(L.T("Connection without NLA"),
                L.T("This connection has Network Level Authentication (NLA) turned off and Windows does not recognise the server certificate. ") +
                L.T("Without NLA, Setplecs cannot guarantee that the session goes to the verified server, so it will not hand over the saved password: ") +
                L.T("Windows will show its own certificate warning and ask for the credentials."),
                L.T("Continue without the saved password"));
            if (go != 0 || attempt != _attempt || _ctl is null)
            {
                if (attempt == _attempt) _preConnect = false;
                if (attempt == _attempt) _vm.Apply(SessionState.Failed, SessionError.AuthCancelled, L.T("Connection canceled. No credentials were sent."));
                UpdateView();
                return;
            }
        }
        else
        {
            if (t.AuthMode == AuthMode.Password && t.CredentialId is { } cid && AppServices.Current.Inventory.GetCredential(cid) is { } cred)
            {
                password = AppServices.Current.Secrets.Read(cred.SecretRef);
                if (password is null)
                {
                    AppServices.Current.Log.Write($"Secret not found in {AppServices.Current.Secrets.ProviderName} for credential {cid}; it will be requested.");
                }
            }
            if (password is null)
            {
                password = await AppServices.Current.Interaction.AskSecretAsync(
                    new SecretRequest(SecretKind.Password, t.Host, t.Port, string.IsNullOrEmpty(t.Domain) ? t.UserName : $"{t.Domain}\\{t.UserName}", null, false), CancellationToken.None);
                if (attempt != _attempt || _ctl is null) { password = null; UpdateView(); return; } // canceled from the header or tab closed
                if (password is null)
                {
                    // Canceled: it does not connect and the tab offers “Connect” again.
                    _preConnect = false;
                    _vm.Apply(SessionState.Failed, SessionError.AuthCancelled, L.T("Authentication canceled. No credentials were sent."));
                    UpdateView();
                    return;
                }
                if (password.Length == 0) password = null; // empty: Windows will ask for credentials with its own dialog
            }
        }
        if (attempt != _attempt || _ctl is null) { password = null; UpdateView(); return; }
        _preConnect = false;
        _ctl.Connect(password);
        password = null;
        UpdateView();
        _ = Dispatcher.BeginInvoke(() => _ctl?.FocusRemote(), System.Windows.Threading.DispatcherPriority.Background);
    }

    private async void OnConnect(object sender, RoutedEventArgs e) => await Connect();
    private void OnDisconnect(object sender, RoutedEventArgs e)
    {
        if (_preConnect && _vm != null)
        {
            // Nothing has been handed to the control yet: the attempt is invalidated (verification or password request in progress).
            InvalidateAttempt(); // allows a new “Connect” right away; the previous probe is canceled, or discarded when it returns
            _vm.Apply(SessionState.Failed, SessionError.ClosedByUser, L.T("Attempt canceled by the user."));
            UpdateView();
            return;
        }
        _ctl?.Disconnect();
    }
    private void OnFullScreen(object sender, RoutedEventArgs e) => _ctl?.SetFullScreen(true);

    private void OnCad(object sender, RoutedEventArgs e)
    {
        if (_ctl is null) return;
        if (!_ctl.SendCtrlAltDel())
            SetplecsDialog.Info("Ctrl+Alt+Supr", L.T("This RDP control did not accept sending the keys directly. With the focus on the remote desktop, press Ctrl+Alt+End: Windows translates it to Ctrl+Alt+Del on the remote device."));
    }

    private void OnSaveConnection(object sender, RoutedEventArgs e) { if (_vm != null) Main?.SaveQuickSession(_vm); }
    private void OnDiagnose(object sender, RoutedEventArgs e) { if (_vm != null) Main?.OpenDiagnosis(_vm.Target, _vm.Error, _vm.Message); }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (_vm?.Target is not { AssetId: { } aid, ProfileId: { } pid }) return;
        var inv = AppServices.Current.Inventory;
        if (inv.GetAsset(aid) is { } a && inv.GetProfile(pid) is { } p) Main?.EditProfile(a, p);
    }

    private async void OnReplaceKey(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _pendingCertificate is not { } c) return;
        var t = _vm.Target;
        // Verified replacement, as in SSH: only if the fingerprint obtained through another channel matches the one presented.
        var pasted = SetplecsDialog.Prompt(L.T("Replace RDP server key"),
            L.T("Fingerprint verified through an independent channel"),
            "",
            L.F($"Destination {t.Endpoint} in space “{AppServices.Current.SpaceName(t.SpaceId)}”.\n") +
            L.F($"Presented key: {c.KeyFingerprint}\nCertificate (SHA-1): {c.ThumbprintSha1}\n\n") +
            L.T("Replace the key only if you know why it changed (reinstallation, certificate renewal, server change). ") +
            L.T("Paste the certificate's SHA-1 fingerprint given by the administrator or the server console (certlm.msc › Remote Desktop), ") +
            L.T("or the SHA-256 key fingerprint. The previous key is kept in the trust history."));
        if (pasted is null) return;
        if (!RdpFingerprintMatches(pasted, c))
        {
            SetplecsDialog.Info(L.T("The fingerprint does not match"), L.T("The fingerprint you entered does not match the one presented by the server. Nothing was changed and the connection is still blocked."));
            return;
        }
        AppServices.Current.Trust.Replace(t.SpaceId, Protocol.Rdp, t.Host, t.Port, Setplecs.Core.Rdp.RdpCertificateProbe.TrustAlgorithm, c.KeyFingerprint);
        AppServices.Current.Record(t, L.T("Trust"), L.T("RDP key replaced"));
        await Connect();
    }

    /// <summary>Accepts the SHA-256 fingerprint of the key (SPKI) or the SHA-1 fingerprint of the certificate that Windows shows.</summary>
    internal static bool RdpFingerprintMatches(string pasted, RdpCertificateInfo c)
    {
        if (SshSessionView.FingerprintMatches(pasted, c.KeyFingerprint)) return true;
        static string Hex(string s) => new string(s.Where(ch => !char.IsWhiteSpace(ch) && ch != ':' && ch != '‎' && ch != '‏').ToArray()).ToUpperInvariant();
        var p = Hex(pasted);
        return p.Length == 40 && p == Hex(c.ThumbprintSha1);
    }

    private async Task DisposeAsync()
    {
        // First of all: the attempt in progress (probe, confirmation or password request) is no longer valid and will not connect.
        InvalidateAttempt();
        if (_ctl is null) return;
        try
        {
            if (_ctl.State is SessionState.Connected or SessionState.Connecting or SessionState.Negotiating or SessionState.Authenticating or SessionState.Reconnecting)
            {
                _ctl.Disconnect();
                for (var i = 0; i < 30 && _ctl.State is not (SessionState.Disconnected or SessionState.Failed); i++) await Task.Delay(100);
            }
        }
        catch (Exception ex) { AppServices.Current.Log.Write($"RDP close: {ex.Message}"); }
        _ctl.Dispose();
        if (_host != null) { HostSlot.Children.Remove(_host); _host.Dispose(); }
        _ctl = null; _host = null;
    }
}
