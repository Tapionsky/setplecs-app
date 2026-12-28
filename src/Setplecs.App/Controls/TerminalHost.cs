using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Setplecs.App.Infrastructure;

namespace Setplecs.App.Controls;

/// <summary>
/// xterm.js terminal hosted in WebView2. All content is local (virtual host), with no host objects
/// exposed to the page and with restricted navigation. Only JSON messages of a known shape that come
/// from our own origin are accepted.
/// </summary>
public sealed class TerminalHost : Border
{
    public const string VirtualHost = "terminal.setplecs.local";
    private static readonly string Origin = $"https://{VirtualHost}";
    private static Task<CoreWebView2Environment>? _env;

    private readonly WebView2 _web;
    private bool _ready;
    private readonly List<string> _pending = [];

    public event Action<uint, uint>? Ready;
    public event Action<byte[]>? Input;
    public event Action<uint, uint>? Resized;
    public event Action? PasteRequested;
    public event Action<string>? FocusOut;
    /// <summary>WebView2 Runtime not available, or initialization failed.</summary>
    public event Action<string>? Failed;

    public uint Cols { get; private set; }
    public uint Rows { get; private set; }
    public bool IsReady => _ready;

    public TerminalHost()
    {
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("B.Terminal");
        _web = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x0A, 0x11, 0x12) };
        Child = _web;
        Loaded += async (_, _) => await InitAsync();
    }

    private static Task<CoreWebView2Environment> SharedEnvironment()
    {
        // A single environment (and browser process) for all terminals. Data folder owned by the user.
        return _env ??= CoreWebView2Environment.CreateAsync(null, AppPaths.WebView2,
            new CoreWebView2EnvironmentOptions("--disable-features=msSmartScreenProtection --disable-background-networking"));
    }

    private bool _initStarted;
    private async Task InitAsync()
    {
        if (_initStarted) return;
        _initStarted = true;
        try
        {
            var env = await SharedEnvironment();
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            AppServices.Current.Log.Write($"WebView2 not available: {ex.GetType().Name}: {ex.Message}");
            Failed?.Invoke(L.T("The Microsoft Edge WebView2 Runtime was not found. Install it (it comes with Windows 11) and open the tab again."));
            return;
        }
        var core = _web.CoreWebView2;
        var s = core.Settings;
        s.AreHostObjectsAllowed = false;
        s.IsWebMessageEnabled = true;
        s.AreDefaultContextMenusEnabled = false;
        s.AreDefaultScriptDialogsEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        s.IsPinchZoomEnabled = false;
        s.IsSwipeNavigationEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
#if DEBUG
        s.AreDevToolsEnabled = true;
#else
        s.AreDevToolsEnabled = false;
#endif
        core.SetVirtualHostNameToFolderMapping(VirtualHost, AppPaths.TerminalAssets, CoreWebView2HostResourceAccessKind.Deny);
        core.NavigationStarting += (_, e) =>
        {
            if (!e.Uri.StartsWith(Origin + "/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true;
        };
        core.NewWindowRequested += (_, e) => e.Handled = true;
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.WebMessageReceived += OnMessage;
        core.ProcessFailed += (_, e) =>
        {
            AppServices.Current.Log.Write($"WebView2 ProcessFailed: {e.ProcessFailedKind}");
            _ready = false;
            Failed?.Invoke(L.T("The terminal component stopped. The SSH session is still open; close the tab and open it again if it does not recover."));
        };
        core.Navigate(Origin + "/index.html?lang=" + L.Language);
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!string.Equals(new Uri(e.Source).GetLeftPart(UriPartial.Authority), Origin, StringComparison.OrdinalIgnoreCase)) return;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(e.WebMessageAsJson); } catch { return; }
        using (doc)
        {
            var m = doc.RootElement;
            if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("t", out var tp) || tp.ValueKind != JsonValueKind.String) return;
            switch (tp.GetString())
            {
                case "ready":
                    if (TryDims(m, out var c0, out var r0)) { Cols = c0; Rows = r0; }
                    _ready = true;
                    foreach (var p in _pending) _web.CoreWebView2.PostWebMessageAsJson(p);
                    _pending.Clear();
                    Ready?.Invoke(Cols, Rows);
                    break;
                case "in":
                    if (m.TryGetProperty("d", out var d) && d.ValueKind == JsonValueKind.String) Input?.Invoke(Encoding.UTF8.GetBytes(d.GetString()!));
                    break;
                case "bin":
                    if (m.TryGetProperty("d", out var b) && b.ValueKind == JsonValueKind.String)
                    {
                        try { Input?.Invoke(Convert.FromBase64String(b.GetString()!)); } catch (FormatException) { }
                    }
                    break;
                case "resize":
                    if (TryDims(m, out var c, out var r)) { Cols = c; Rows = r; Resized?.Invoke(c, r); }
                    break;
                case "copy":
                    if (m.TryGetProperty("d", out var t) && t.ValueKind == JsonValueKind.String)
                    {
                        try { Clipboard.SetText(t.GetString()!); } catch { /* clipboard busy */ }
                    }
                    break;
                case "paste":
                    PasteRequested?.Invoke();
                    break;
                case "focus-out":
                    if (m.TryGetProperty("k", out var k) && k.ValueKind == JsonValueKind.String) FocusOut?.Invoke(k.GetString()!);
                    break;
            }
        }
    }

    private static bool TryDims(JsonElement m, out uint cols, out uint rows)
    {
        cols = rows = 0;
        if (!m.TryGetProperty("cols", out var c) || !m.TryGetProperty("rows", out var r)) return false;
        if (!c.TryGetUInt32(out cols) || !r.TryGetUInt32(out rows)) return false;
        return cols is > 0 and < 2000 && rows is > 0 and < 1000;
    }

    private void Post(object message)
    {
        var json = JsonSerializer.Serialize(message);
        if (!_ready || _web.CoreWebView2 is null) { if (_pending.Count < 4096) _pending.Add(json); return; }
        _web.CoreWebView2.PostWebMessageAsJson(json);
    }

    public void Write(byte[] data) => Post(new { t = "out", d = Convert.ToBase64String(data) });
    public void SetState(bool connected, string? text) => Post(new { t = "state", connected, text = text ?? "" });
    public void Paste(string text) => Post(new { t = "paste", d = text });
    public void Reset() => Post(new { t = "reset" });
    public void OpenFind() { Post(new { t = "find" }); FocusTerminal(); }

    public void FocusTerminal()
    {
        _web.Focus();
        Post(new { t = "focus" });
    }

    public void DisposeView()
    {
        try { _web.Dispose(); } catch { }
    }
}
