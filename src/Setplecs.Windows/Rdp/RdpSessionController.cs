using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Setplecs.Core.Sessions;

namespace Setplecs.Windows.Rdp;

/// <summary>ActiveX host of the Windows RDP control.</summary>
[SupportedOSPlatform("windows")]
public sealed class RdpAxControl : System.Windows.Forms.AxHost
{
    public RdpAxControl(Guid clsid) : base(clsid.ToString("B")) { }
    public object? Ocx => GetOcx();
}

/// <summary>Resolves which version of the control is registered on this PC.</summary>
[SupportedOSPlatform("windows")]
public static class RdpClsidResolver
{
    public static (string Name, Guid Clsid)? Resolve(Action<string>? log = null)
    {
        foreach (var c in RdpClsids.Candidates)
        {
            using var k = Registry.ClassesRoot.OpenSubKey($@"CLSID\{c.Clsid:B}\InprocServer32");
            if (k?.GetValue(null) is string path)
            {
                log?.Invoke($"RDP control: {c.Name} {c.Clsid:B} → {path}");
                return c;
            }
            log?.Invoke($"Not registered: {c.Name} {c.Clsid:B}");
        }
        // Alternative: enumerate classes served by mstscax.dll.
        using var root = Registry.ClassesRoot.OpenSubKey("CLSID");
        if (root is null) return null;
        (string, Guid)? best = null;
        foreach (var name in root.GetSubKeyNames())
        {
            using var inproc = root.OpenSubKey($@"{name}\InprocServer32");
            if (inproc?.GetValue(null) is not string p || !p.EndsWith("mstscax.dll", StringComparison.OrdinalIgnoreCase)) continue;
            using var cls = root.OpenSubKey(name);
            var display = cls?.GetValue(null) as string ?? "";
            log?.Invoke($"mstscax.dll serves {name} “{display}”");
            if (display.Contains("NotSafeForScripting", StringComparison.OrdinalIgnoreCase) && Guid.TryParse(name, out var g))
                if (best is null || string.CompareOrdinal(display, best.Value.Item1) > 0) best = (display, g);
        }
        return best;
    }
}

/// <summary>
/// Embedded RDP session. Separates transport, negotiation, authentication and active desktop:
/// “Connected” is raised only with OnLoginComplete. Disconnecting the client does not close the Windows session.
/// All calls must be made on the UI's STA thread.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RdpSessionController : IRdpEventTarget, IDisposable
{
    public Guid SessionId { get; } = Guid.NewGuid();
    public ConnectTarget Target { get; private set; }
    public RdpAxControl? Control { get; private set; }
    public SessionState State { get; private set; } = SessionState.Idle;
    public SessionError LastError { get; private set; }
    public string? LastMessage { get; private set; }
    public int LastDisconnectReason { get; private set; }
    public int LastExtendedReason { get; private set; }
    public string? ControlName { get; private set; }
    public string? ControlVersion { get; private set; }
    public string? PresentedKeyFingerprint { get; private set; }
    public bool KeyMismatch { get; private set; }
    public bool IsFullScreen { get; private set; }

    /// <summary>State, error and message.</summary>
    public event Action<RdpSessionController, SessionState, SessionError, string?>? StateChanged;
    /// <summary>Technical trace (no secrets) for the integration notes.</summary>
    public event Action<string>? Log;
    /// <summary>Asks for the focus to be returned to the local controls (Ctrl+Alt+← / →).</summary>
    public event Action<int>? FocusReleased;
    public event Action<bool>? FullScreenChanged;

    /// <summary>Checks the fingerprint of the server's public key. Returns false to stop the sign-in.</summary>
    public Func<string, bool>? VerifyServerKey { get; set; }

    private RdpEventSink? _sink;
    private ConnectionPointAdvise? _advise;
    private bool _authWarningShown;
    private bool _loginCompleted;
    private bool _userRequestedDisconnect;
    private string? _pendingPassword;
    private System.Windows.Forms.Timer? _resizeTimer;

    public RdpSessionController(ConnectTarget target) => Target = target;

    /// <summary>Updates the target for the next attempt (e.g. after saving a one-time connection). Does not affect an attempt in progress.</summary>
    public void UpdateTarget(ConnectTarget target)
    {
        if (State is SessionState.Idle or SessionState.Disconnected or SessionState.Failed) Target = target;
    }

    /// <summary>Creates the control. Returns null and leaves Failed if the component is not available.</summary>
    public RdpAxControl? CreateControl()
    {
        var resolved = RdpClsidResolver.Resolve(Trace);
        if (resolved is null)
        {
            Set(SessionState.Failed, SessionError.ComponentMissing, L.T("The Remote Desktop control (mstscax.dll) is not registered on this PC."));
            return null;
        }
        ControlName = resolved.Value.Name;
        try
        {
            Control = new RdpAxControl(resolved.Value.Clsid) { Dock = System.Windows.Forms.DockStyle.Fill, TabStop = true };
            Control.HandleCreated += (_, _) => AttachEvents();
            Control.Resize += (_, _) => ScheduleResize();
            return Control;
        }
        catch (Exception ex)
        {
            Set(SessionState.Failed, SessionError.ComponentMissing, L.F($"The RDP control could not be created: {ex.Message}"));
            return null;
        }
    }

    private void AttachEvents()
    {
        if (_advise != null || Control?.Ocx is not { } ocx) return;
        try
        {
            _sink = new RdpEventSink(this, Trace);
            _advise = new ConnectionPointAdvise(ocx, _sink, Trace);
            ControlVersion = TryGet(() => (string)((dynamic)ocx).Version);
            Trace($"Control version: {ControlVersion}");
        }
        catch (Exception ex)
        {
            Trace($"The events could not be registered: {ex}");
            Set(SessionState.Failed, SessionError.ComponentMissing, L.T("The RDP control does not support the required events."));
        }
    }

    /// <summary>
    /// Starts an attempt. The password only lives in memory until it is handed to the control.
    /// If it is null, the control will ask for credentials with the system dialog (CredSSP).
    /// </summary>
    public void Connect(string? password)
    {
        if (Control is null || !Control.IsHandleCreated || Control.Ocx is null)
        {
            _pendingPassword = password;
            if (Control != null) Control.HandleCreated += ConnectWhenReady;
            return;
        }
        _authWarningShown = false; _loginCompleted = false; _userRequestedDisconnect = false; KeyMismatch = false;
        LastDisconnectReason = 0; LastExtendedReason = 0;
        dynamic ocx = Control.Ocx;
        var t = Target;
        var r = t.Rdp;
        Set(SessionState.Connecting, SessionError.None, null);
        try
        {
            ocx.Server = t.Host;
            if (!string.IsNullOrEmpty(t.UserName)) ocx.UserName = t.UserName;
            if (!string.IsNullOrEmpty(t.Domain)) ocx.Domain = t.Domain;

            var (w, h) = DesiredSize();
            ocx.DesktopWidth = w;
            ocx.DesktopHeight = h;
            TrySet("ColorDepth", () => ocx.ColorDepth = r.ColorDepth);
            TrySet("ConnectingText", () => ocx.ConnectingText = L.F($"Connecting to {t.DisplayName}…"));
            TrySet("DisconnectedText", () => ocx.DisconnectedText = L.T("Disconnected"));

            dynamic adv = AdvancedSettings(ocx);
            adv.RDPPort = t.Port;
            TrySet("EnableCredSspSupport", () => adv.EnableCredSspSupport = r.UseNla);
            // 2 = warn if the server's identity cannot be verified (system dialog; respects corporate PKI).
            TrySet("AuthenticationLevel", () => adv.AuthenticationLevel = 2);
            TrySet("NotifyTSPublicKey", () => adv.NotifyTSPublicKey = true);
            Trace($"NotifyTSPublicKey={TryGet(() => (bool)adv.NotifyTSPublicKey)} AuthenticationLevel={TryGet(() => (int)adv.AuthenticationLevel)}");
            TrySet("RedirectClipboard", () => adv.RedirectClipboard = r.RedirectClipboard);
            TrySet("RedirectDrives", () => adv.RedirectDrives = r.RedirectDrives);
            TrySet("RedirectPrinters", () => adv.RedirectPrinters = r.RedirectPrinters);
            TrySet("RedirectSmartCards", () => adv.RedirectSmartCards = false);
            TrySet("RedirectPorts", () => adv.RedirectPorts = false);
            TrySet("SmartSizing", () => adv.SmartSizing = r.SmartSizing);
            TrySet("EnableAutoReconnect", () => adv.EnableAutoReconnect = true);
            TrySet("MaxReconnectAttempts", () => adv.MaxReconnectAttempts = 5);
            TrySet("ContainerHandledFullScreen", () => adv.ContainerHandledFullScreen = 0);
            TrySet("DisplayConnectionBar", () => adv.DisplayConnectionBar = true);
            TrySet("ConnectionBarShowRestoreButton", () => adv.ConnectionBarShowRestoreButton = true);
            TrySet("ConnectionBarText", () => ocx.ConnectionBarText = $"{t.DisplayName} · {t.Endpoint} · {t.Domain}{(string.IsNullOrEmpty(t.Domain) ? "" : "\\")}{t.UserName}");
            TrySet("GrabFocusOnConnect", () => adv.GrabFocusOnConnect = true);
            TrySet("KeyboardHookMode", () => ocx.SecuredSettings3.KeyboardHookMode = 2); // Windows shortcuts go to the remote only in full screen

            if (!string.IsNullOrEmpty(password))
            {
                try { adv.ClearTextPassword = password; }
                catch
                {
                    Trace("AdvancedSettings.ClearTextPassword not available; using IMsTscNonScriptable.");
                    ((IMsTscNonScriptable)Control.Ocx).put_ClearTextPassword(password);
                }
            }
            password = null;
            ocx.Connect();
            Trace($"Connect() → {t.Endpoint} user {t.Domain}\\{t.UserName} NLA={r.UseNla} clipboard={r.RedirectClipboard} drives={r.RedirectDrives}");
        }
        catch (Exception ex)
        {
            Trace($"Error starting the connection: {ex}");
            Set(SessionState.Failed, SessionError.Other, L.F($"The connection could not be started: {ex.Message}"));
        }
    }

    private void ConnectWhenReady(object? sender, EventArgs e)
    {
        if (Control != null) Control.HandleCreated -= ConnectWhenReady;
        var p = _pendingPassword; _pendingPassword = null;
        Control?.BeginInvoke(() => Connect(p));
    }

    /// <summary>Disconnects the client. The user's Windows session stays open on the server.</summary>
    public void Disconnect()
    {
        _userRequestedDisconnect = true;
        if (Control?.Ocx is not { } ocx) return;
        try
        {
            dynamic d = ocx;
            if ((int)d.Connected != 0) d.Disconnect();
            else Set(State == SessionState.Connected ? SessionState.Disconnected : SessionState.Failed, SessionError.ClosedByUser, L.T("Attempt canceled by the user."));
        }
        catch (Exception ex) { Trace($"Disconnect: {ex.Message}"); }
    }

    public void SetFullScreen(bool on)
    {
        if (Control?.Ocx is not { } ocx || State != SessionState.Connected) return;
        TrySet("FullScreen", () => ((dynamic)ocx).FullScreen = on);
    }

    /// <summary>Sends Ctrl+Alt+Del to the remote through IMsRdpClientNonScriptable::SendKeys.</summary>
    public unsafe bool SendCtrlAltDel()
    {
        if (Control?.Ocx is not { } ocx || State != SessionState.Connected) return false;
        try
        {
            Control.Focus(); // SendKeys only acts with the control focused
            var ns = (IMsRdpClientNonScriptable)ocx;
            int* keys = stackalloc int[] { 0x1D, 0x38, 0x53, 0x53, 0x38, 0x1D };
            short* up = stackalloc short[] { 0, 0, 0, -1, -1, -1 }; // VARIANT_BOOL: -1 = TRUE
            ns.SendKeys(6, up, keys);
            Trace("SendKeys Ctrl+Alt+Del sent.");
            return true;
        }
        catch (Exception ex)
        {
            Trace($"SendKeys not available: {ex.Message}");
            return false;
        }
    }

    public void FocusRemote() => Control?.Focus();

    // ───────────── control events ─────────────

    void IRdpEventTarget.Event(string name, Action handler)
    {
        Trace($"event {name}");
        try { handler(); } catch (Exception ex) { Trace($"Error in {name}: {ex.Message}"); }
    }

    void IRdpEventTarget.OnConnecting() => Set(SessionState.Connecting, SessionError.None, L.T("Connecting transport…"));
    // OnConnected: transport and negotiation complete; there is no user desktop yet.
    void IRdpEventTarget.OnConnected() => Set(SessionState.Authenticating, SessionError.None, L.T("Negotiated. Signing in…"));
    void IRdpEventTarget.OnLoginComplete()
    {
        _loginCompleted = true;
        Set(SessionState.Connected, SessionError.None, null);
        ScheduleResize();
    }

    void IRdpEventTarget.OnAuthWarning(bool displayed)
    {
        if (displayed) _authWarningShown = true;
        Set(SessionState.Negotiating, SessionError.None, displayed ? "Windows asks to confirm the server certificate." : "Certificate reviewed.");
    }

    bool IRdpEventTarget.OnReceivedPublicKey(string publicKey)
    {
        var bytes = Encoding.Unicode.GetBytes(publicKey);
        PresentedKeyFingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(bytes)).TrimEnd('=');
        Trace($"Server public key {PresentedKeyFingerprint}");
        var ok = VerifyServerKey?.Invoke(PresentedKeyFingerprint) ?? true;
        if (!ok) KeyMismatch = true;
        return ok;
    }

    void IRdpEventTarget.OnLogonError(int code) => Trace($"OnLogonError {code}");
    void IRdpEventTarget.OnFatalError(int code) =>
        Set(SessionState.Failed, SessionError.Other, L.F($"Internal RDP control error (code {code})."));

    void IRdpEventTarget.OnAutoReconnecting(int reason, int attempt) =>
        Set(SessionState.Reconnecting, SessionError.ConnectionLost, L.F($"Connection lost. Reconnecting automatically, attempt {attempt}…"));

    void IRdpEventTarget.OnAutoReconnected() => Set(SessionState.Connected, SessionError.None, null);

    void IRdpEventTarget.OnFullScreenChanged(bool fullScreen)
    {
        IsFullScreen = fullScreen;
        FullScreenChanged?.Invoke(fullScreen);
        // On entering, the server is asked for the monitor's resolution (otherwise the tab size remains, with black bars);
        // on leaving, the tab size again.
        ScheduleResize(fullScreenChange: true);
    }

    void IRdpEventTarget.OnFocusReleased(int direction) => FocusReleased?.Invoke(direction);

    void IRdpEventTarget.OnDisconnected(int reason)
    {
        LastDisconnectReason = reason;
        string? description = null;
        if (Control?.Ocx is { } ocx)
        {
            LastExtendedReason = TryGet(() => (int)((dynamic)ocx).ExtendedDisconnectReason);
            description = TryGet(() => (string)((dynamic)ocx).GetErrorDescription((uint)reason, (uint)LastExtendedReason));
        }
        var (state, error, message) = Classify(reason, LastExtendedReason, description);
        Trace($"Disconnection: reason {reason}, extended {LastExtendedReason} → {state}/{error}: {message}");
        Set(state, error, message);
    }

    internal (SessionState, SessionError, string) Classify(int reason, int extended, string? description)
    {
        var suffix = string.IsNullOrWhiteSpace(description) ? L.F($" (code {reason})") : L.F($" — {description.Trim()} (code {reason})");
        if (KeyMismatch)
            return (SessionState.Failed, SessionError.HostKeyChanged, L.T("The server key does not match the registered one. Connection stopped."));
        if (_loginCompleted)
        {
            if (_userRequestedDisconnect || reason == 1)
                return (SessionState.Disconnected, SessionError.ClosedByUser, L.T("Disconnected by the user. The Windows session is still open on the server."));
            return reason switch
            {
                2 => (SessionState.Disconnected, SessionError.ClosedByServer, L.T("The session was closed on the remote device (sign-out or remote disconnection).")),
                3 => (SessionState.Disconnected, SessionError.ClosedByServer, L.T("The server closed the connection") + suffix),
                2308 or 264 => (SessionState.Disconnected, SessionError.ConnectionLost, L.T("The network connection to the server was lost") + suffix),
                _ => (SessionState.Disconnected, SessionError.ConnectionLost, L.T("Connection interrupted") + suffix),
            };
        }
        if (_userRequestedDisconnect)
            return (SessionState.Failed, SessionError.Cancelled, L.T("Attempt canceled by the user."));
        // The extended reason from the server prevails over what is deduced from the certificate warning:
        // a rejection due to permissions also arrives after accepting the certificate.
        var ext = extended switch
        {
            5 => L.T("The session was replaced by another connection from the same user."),
            7 => L.T("The server refused the connection. Check that remote desktop is enabled on the device."),
            8 => L.T("The server rejected the connection because of the FIPS policy."),
            9 => L.F($"User {Target.Domain}{(string.IsNullOrEmpty(Target.Domain) ? "" : "\\")}{Target.UserName} does not have permission to connect to this device through remote desktop ") +
                 L.T("(“Remote Desktop Users” group or “Allow log on through Remote Desktop Services” policy)."),
            10 => L.T("The server requires new credentials: type the password again."),
            _ => null,
        };
        if (ext != null)
            return (SessionState.Failed, extended is 9 or 10 ? SessionError.AuthRejected : SessionError.ClosedByServer, ext + suffix);
        if (_authWarningShown && extended == 0 && reason is 1 or 2 or 3)
            return (SessionState.Failed, SessionError.CertificateRejected, L.T("The server certificate was not accepted."));
        return reason switch
        {
            260 or 520 or 1540 => (SessionState.Failed, SessionError.DnsFailed, L.F($"“{Target.Host}” could not be resolved") + suffix),
            264 => (SessionState.Failed, SessionError.Timeout, L.F($"Timed out connecting to {Target.Endpoint}") + suffix),
            516 => (SessionState.Failed, SessionError.Refused, L.F($"Could not open TCP to {Target.Endpoint} (refused or no reply)") + suffix),
            2055 => (SessionState.Failed, SessionError.AuthRejected, L.T("Authentication rejected: wrong user or password") + suffix),
            2308 => (SessionState.Failed, SessionError.ConnectionLost, L.T("The connection was closed during the negotiation") + suffix),
            _ => (SessionState.Failed, SessionError.Other, L.T("The session could not be started") + suffix),
        };
    }

    // ───────────── size ─────────────

    private (int W, int H) DesiredSize()
    {
        var res = Target.Rdp.Resolution;
        if (res != "fit" && res.Split('x') is [var ws, var hs] && int.TryParse(ws, out var fw) && int.TryParse(hs, out var fh))
            return (fw, fh);
        var w = Math.Clamp(Control?.Width ?? 1280, 640, 8192) & ~3;
        var h = Math.Clamp(Control?.Height ?? 800, 480, 8192) & ~1;
        return (w, h);
    }

    /// <summary>Physical resolution of the monitor where the session is (the app declares PerMonitorV2: real pixels).</summary>
    private (int W, int H) FullScreenSize()
    {
        var b = Control is { } c ? System.Windows.Forms.Screen.FromControl(c).Bounds : System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        return (Math.Clamp(b.Width, 640, 8192) & ~1, Math.Clamp(b.Height, 480, 8192) & ~1);
    }

    private void ScheduleResize(bool fullScreenChange = false)
    {
        if (State != SessionState.Connected || Control is null) return;
        // With a fixed resolution it only changes on entering or leaving full screen.
        if (Target.Rdp.Resolution != "fit" && !fullScreenChange) return;
        _resizeTimer ??= new System.Windows.Forms.Timer();
        _resizeTimer.Interval = fullScreenChange ? 150 : 500;
        _resizeTimer.Stop();
        _resizeTimer.Tick -= OnResizeTick;
        _resizeTimer.Tick += OnResizeTick;
        _resizeTimer.Start();
    }

    private void OnResizeTick(object? s, EventArgs e)
    {
        _resizeTimer?.Stop();
        if (Control?.Ocx is not { } ocx || State != SessionState.Connected) return;
        var (w, h) = IsFullScreen ? FullScreenSize() : DesiredSize();
        Trace($"Remote resolution {w}×{h}{(IsFullScreen ? " (full screen)" : "")}");
        // Dynamic resizing (RDP 8.1+). If the server does not support it, smart sizing is kept.
        TrySet("UpdateSessionDisplaySettings", () => ((dynamic)ocx).UpdateSessionDisplaySettings((uint)w, (uint)h, (uint)w, (uint)h, 0u, 100u, 100u));
    }

    // ───────────── utilities ─────────────

    private static dynamic AdvancedSettings(dynamic ocx)
    {
        foreach (var name in new[] { "AdvancedSettings9", "AdvancedSettings8", "AdvancedSettings7", "AdvancedSettings6", "AdvancedSettings5", "AdvancedSettings2" })
        {
            try
            {
                var v = name switch
                {
                    "AdvancedSettings9" => ocx.AdvancedSettings9,
                    "AdvancedSettings8" => ocx.AdvancedSettings8,
                    "AdvancedSettings7" => ocx.AdvancedSettings7,
                    "AdvancedSettings6" => ocx.AdvancedSettings6,
                    "AdvancedSettings5" => ocx.AdvancedSettings5,
                    _ => ocx.AdvancedSettings2,
                };
                if (v != null) return v;
            }
            catch { }
        }
        throw new InvalidOperationException(L.T("The RDP control does not expose AdvancedSettings."));
    }

    private void TrySet(string name, Action a)
    {
        try { a(); }
        catch (Exception ex) { Trace($"Not applied {name}: {ex.GetType().Name} {ex.Message}"); }
    }

    private static T? TryGet<T>(Func<T> f) { try { return f(); } catch { return default; } }

    private void Set(SessionState s, SessionError e, string? m)
    {
        State = s; LastError = e; LastMessage = m;
        StateChanged?.Invoke(this, s, e, m);
    }

    private void Trace(string msg) => Log?.Invoke($"{DateTime.Now:HH:mm:ss.fff} {msg}");

    public void Dispose()
    {
        _resizeTimer?.Dispose();
        try { if (Control?.Ocx is { } ocx && (int)((dynamic)ocx).Connected != 0) ((dynamic)ocx).Disconnect(); } catch { }
        _advise?.Dispose();
        _advise = null;
        Control?.Dispose();
        Control = null;
        _sink = null;
    }
}
