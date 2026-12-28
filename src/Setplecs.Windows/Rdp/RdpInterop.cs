using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace Setplecs.Windows.Rdp;

/// <summary>
/// Minimal COM declarations for the Microsoft RDP control (mstscax.dll), written by hand so as not to depend on
/// aximp.exe or third-party interop assemblies. Properties are used through IDispatch
/// (late binding); only the non-scriptable interfaces are declared by vtable.
/// Reference: https://learn.microsoft.com/windows/win32/termserv/imstscaxevents
/// </summary>
internal static class RdpClsids
{
    // In order of preference (most recent version first). The first one registered on the PC is chosen.
    // If none is registered, RdpClsidResolver searches the registry for the classes served by mstscax.dll.
    public static readonly (string Name, Guid Clsid)[] Candidates =
    [
        ("MsRdpClient10NotSafeForScripting", new Guid("A0C63C30-F08D-4AB4-907C-34905D770C7D")),
        ("MsRdpClient9NotSafeForScripting", new Guid("8B918B82-7985-4C24-89DF-C33AD2BBFBCD")),
        ("MsRdpClient8NotSafeForScripting", new Guid("A3BC03A0-041D-42E3-AD22-882B7865C9C5")),
        ("MsRdpClient7NotSafeForScripting", new Guid("54D38BF7-B1EF-4479-9674-1BD6EA465258")),
    ];
}

/// <summary>Event interface (dispinterface). The sink is registered through a connection point.</summary>
[ComVisible(true)]
[Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IMsTscAxEvents
{
    [DispId(1)] void OnConnecting();
    [DispId(2)] void OnConnected();
    [DispId(3)] void OnLoginComplete();
    [DispId(4)] void OnDisconnected(int discReason);
    [DispId(5)] void OnEnterFullScreenMode();
    [DispId(6)] void OnLeaveFullScreenMode();
    [DispId(7)] void OnChannelReceivedData([MarshalAs(UnmanagedType.BStr)] string chanName, [MarshalAs(UnmanagedType.BStr)] string data);
    [DispId(8)] void OnRequestGoFullScreen();
    [DispId(9)] void OnRequestLeaveFullScreen();
    [DispId(10)] void OnFatalError(int errorCode);
    [DispId(11)] void OnWarning(int warningCode);
    [DispId(12)] void OnRemoteDesktopSizeChange(int width, int height);
    [DispId(13)] void OnIdleTimeoutNotification();
    [DispId(14)] void OnRequestContainerMinimize();
    // Although the type library marks them [out, retval], the control sends them as an argument by reference
    // (VT_BYREF|VT_BOOL), with no return value: checked with DispatchSpy on mstscax.dll 10.0.26100 (DISPID 15).
    // That is why they are declared as “out” parameters.
    [DispId(15)] void OnConfirmClose(out bool pfAllowClose);
    [DispId(16)] void OnReceivedTSPublicKey([MarshalAs(UnmanagedType.BStr)] string publicKey, out bool pfContinueLogon);
    [DispId(17)] void OnAutoReconnecting(int disconnectReason, int attemptCount, out int pArcContinueStatus);
    [DispId(18)] void OnAuthenticationWarningDisplayed();
    [DispId(19)] void OnAuthenticationWarningDismissed();
    [DispId(22)] void OnLogonError(int lError);
    [DispId(23)] void OnFocusReleased(int iDirection);
    [DispId(24)] void OnUserNameAcquired([MarshalAs(UnmanagedType.BStr)] string bstrUserName);
    [DispId(33)] void OnAutoReconnected();
}

/// <summary>
/// IMsRdpClientNonScriptable (vtable). Only SendKeys is used, for the remote attention sequence.
/// The method order reproduces the IDL (IMsTscNonScriptable + IMsRdpClientNonScriptable).
/// </summary>
[ComImport]
[Guid("2F079C4C-87B2-4AFD-97AB-20CDB43038AE")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal unsafe interface IMsRdpClientNonScriptable
{
    void put_ClearTextPassword([MarshalAs(UnmanagedType.BStr)] string value);
    void put_PortablePassword([MarshalAs(UnmanagedType.BStr)] string value);
    [return: MarshalAs(UnmanagedType.BStr)] string get_PortablePassword();
    void put_PortableSalt([MarshalAs(UnmanagedType.BStr)] string value);
    [return: MarshalAs(UnmanagedType.BStr)] string get_PortableSalt();
    void put_BinaryPassword([MarshalAs(UnmanagedType.BStr)] string value);
    [return: MarshalAs(UnmanagedType.BStr)] string get_BinaryPassword();
    void put_BinarySalt([MarshalAs(UnmanagedType.BStr)] string value);
    [return: MarshalAs(UnmanagedType.BStr)] string get_BinarySalt();
    void ResetPassword();
    void NotifyRedirectDeviceChange(nuint wParam, nint lParam);
    void SendKeys(int numKeys, short* pbArrayKeyUp, int* plKeyData);
}

/// <summary>IMsTscNonScriptable (vtable): alternative to set the password if AdvancedSettings does not expose it.</summary>
[ComImport]
[Guid("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsTscNonScriptable
{
    void put_ClearTextPassword([MarshalAs(UnmanagedType.BStr)] string value);
}

/// <summary>
/// Event sink. Implements ICustomQueryInterface to answer the IID announced by the connection point
/// even if it differs from the declared one (robustness across control versions).
/// </summary>
[SupportedOSPlatform("windows")]
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class RdpEventSink : IMsTscAxEvents, ICustomQueryInterface
{
    private readonly IRdpEventTarget _t;
    internal Guid AdvertisedIid { get; set; } = typeof(IMsTscAxEvents).GUID;

    private readonly Action<string> _log;
    private static readonly Guid IidDispatch = new("00020400-0000-0000-C000-000000000046");

    internal RdpEventSink(IRdpEventTarget target, Action<string> log) { _t = target; _log = log; }

    public CustomQueryInterfaceResult GetInterface(ref Guid iid, out IntPtr ppv)
    {
        ppv = IntPtr.Zero;
        // The control asks for the event interface (or IDispatch) and calls Invoke: it is given the CLR's IDispatch
        // wrapped in DispatchSpy so that a COM rejection is logged instead of lost.
        if (iid == AdvertisedIid || iid == typeof(IMsTscAxEvents).GUID || iid == IidDispatch)
        {
            var inner = Marshal.GetComInterfaceForObject(this, typeof(IMsTscAxEvents), CustomQueryInterfaceMode.Ignore);
            ppv = DispatchSpy.Wrap(inner, AdvertisedIid, _log);
            return CustomQueryInterfaceResult.Handled;
        }
        return CustomQueryInterfaceResult.NotHandled;
    }

    public void OnConnecting() => _t.Event("OnConnecting", () => _t.OnConnecting());
    public void OnConnected() => _t.Event("OnConnected", () => _t.OnConnected());
    public void OnLoginComplete() => _t.Event("OnLoginComplete", () => _t.OnLoginComplete());
    public void OnDisconnected(int discReason) => _t.Event($"OnDisconnected({discReason})", () => _t.OnDisconnected(discReason));
    public void OnEnterFullScreenMode() => _t.Event("OnEnterFullScreenMode", () => _t.OnFullScreenChanged(true));
    public void OnLeaveFullScreenMode() => _t.Event("OnLeaveFullScreenMode", () => _t.OnFullScreenChanged(false));
    public void OnChannelReceivedData(string chanName, string data) { }
    public void OnRequestGoFullScreen() => _t.Event("OnRequestGoFullScreen", () => { });
    public void OnRequestLeaveFullScreen() => _t.Event("OnRequestLeaveFullScreen", () => _t.OnFullScreenChanged(false));
    public void OnFatalError(int errorCode) => _t.Event($"OnFatalError({errorCode})", () => _t.OnFatalError(errorCode));
    public void OnWarning(int warningCode) => _t.Event($"OnWarning({warningCode})", () => { });
    public void OnRemoteDesktopSizeChange(int width, int height) => _t.Event($"OnRemoteDesktopSizeChange({width}x{height})", () => { });
    public void OnIdleTimeoutNotification() => _t.Event("OnIdleTimeoutNotification", () => { });
    public void OnRequestContainerMinimize() => _t.Event("OnRequestContainerMinimize", () => { });
    public void OnConfirmClose(out bool pfAllowClose) { pfAllowClose = true; _t.Event("OnConfirmClose", () => { }); }
    public void OnReceivedTSPublicKey(string publicKey, out bool pfContinueLogon)
    {
        // If the check fails because of an unexpected error, it does not continue: when in doubt, do not trust.
        var cont = false;
        _t.Event("OnReceivedTSPublicKey", () => cont = _t.OnReceivedPublicKey(publicKey));
        pfContinueLogon = cont;
    }
    public void OnAutoReconnecting(int disconnectReason, int attemptCount, out int pArcContinueStatus)
    {
        pArcContinueStatus = 0; // autoReconnectContinueAutomatic
        _t.Event($"OnAutoReconnecting({disconnectReason},{attemptCount})", () => _t.OnAutoReconnecting(disconnectReason, attemptCount));
    }
    public void OnAuthenticationWarningDisplayed() => _t.Event("OnAuthenticationWarningDisplayed", () => _t.OnAuthWarning(true));
    public void OnAuthenticationWarningDismissed() => _t.Event("OnAuthenticationWarningDismissed", () => _t.OnAuthWarning(false));
    public void OnLogonError(int lError) => _t.Event($"OnLogonError({lError})", () => _t.OnLogonError(lError));
    public void OnFocusReleased(int iDirection) => _t.Event($"OnFocusReleased({iDirection})", () => _t.OnFocusReleased(iDirection));
    public void OnUserNameAcquired(string bstrUserName) => _t.Event("OnUserNameAcquired", () => { });
    public void OnAutoReconnected() => _t.Event("OnAutoReconnected", () => _t.OnAutoReconnected());
}

internal interface IRdpEventTarget
{
    void Event(string name, Action handler);
    void OnConnecting();
    void OnConnected();
    void OnLoginComplete();
    void OnDisconnected(int reason);
    void OnFullScreenChanged(bool fullScreen);
    void OnFatalError(int code);
    bool OnReceivedPublicKey(string publicKey);
    void OnAutoReconnecting(int reason, int attempt);
    void OnAutoReconnected();
    void OnAuthWarning(bool displayed);
    void OnLogonError(int code);
    void OnFocusReleased(int direction);
}

/// <summary>Manual registration of the sink in the control's connection point.</summary>
[SupportedOSPlatform("windows")]
internal sealed class ConnectionPointAdvise : IDisposable
{
    private IConnectionPoint? _cp;
    private int _cookie;

    public Guid Iid { get; }

    public ConnectionPointAdvise(object source, RdpEventSink sink, Action<string> log)
    {
        var container = (IConnectionPointContainer)source;
        var wanted = typeof(IMsTscAxEvents).GUID;
        try
        {
            container.FindConnectionPoint(ref wanted, out _cp);
            Iid = wanted;
        }
        catch (Exception ex)
        {
            log($"FindConnectionPoint({wanted}) failed: {ex.Message}. Listing the connection points.");
            container.EnumConnectionPoints(out var en);
            var arr = new IConnectionPoint[1];
            while (en.Next(1, arr, IntPtr.Zero) == 0)
            {
                arr[0].GetConnectionInterface(out var iid);
                log($"Advertised connection point: {iid}");
                _cp ??= arr[0];
                if (_cp == arr[0]) Iid = iid;
            }
            if (_cp is null) throw;
            sink.AdvertisedIid = Iid;
        }
        _cp!.Advise(sink, out _cookie);
        log($"RDP events registered on {Iid}.");
    }

    public void Dispose()
    {
        try { if (_cp != null && _cookie != 0) _cp.Unadvise(_cookie); } catch { }
        _cp = null; _cookie = 0;
    }
}
