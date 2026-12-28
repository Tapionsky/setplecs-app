using System.Drawing;
using System.Windows.Forms;
using Setplecs.Core.Model;
using Setplecs.Core.Sessions;
using Setplecs.Windows.Rdp;

namespace Setplecs.RdpProbe;

/// <summary>
/// H0 · RDP probe. Checks on Windows: control registration, events, NLA, certificate, focus between tabs,
/// sending Ctrl+Alt+Del, recoverable full screen, resizing and classification of disconnections.
/// Writes a trace without secrets to %LOCALAPPDATA%\Setplecs\probe\rdp-*.log.
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new ProbeForm());
    }
}

internal sealed class ProbeForm : Form
{
    private readonly TextBox _host = new() { Width = 180, PlaceholderText = "host o IP" };
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535, Value = 3389, Width = 70 };
    private readonly TextBox _domain = new() { Width = 100, PlaceholderText = "dominio" };
    private readonly TextBox _user = new() { Width = 120, PlaceholderText = "user" };
    private readonly TextBox _password = new() { Width = 120, UseSystemPasswordChar = true, PlaceholderText = "password" };
    private readonly CheckBox _nla = new() { Text = "NLA", Checked = true, AutoSize = true };
    private readonly CheckBox _clip = new() { Text = "Clipboard", Checked = true, AutoSize = true };
    private readonly CheckBox _drives = new() { Text = "Unidades", AutoSize = true };
    private readonly Button _connect = new() { Text = "Conectar", AutoSize = true };
    private readonly Button _disconnect = new() { Text = "Disconnect", AutoSize = true };
    private readonly Button _full = new() { Text = "Pantalla completa", AutoSize = true };
    private readonly Button _cad = new() { Text = "Ctrl+Alt+Supr", AutoSize = true };
    private readonly Label _status = new() { AutoSize = true, Text = "Estado: inactivo", Padding = new Padding(8, 6, 0, 0) };
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private readonly TabPage _rdpTab = new("Escritorio remoto");
    private readonly TabPage _localTab = new("Controles locales");
    private readonly TextBox _localText = new() { Multiline = true, Dock = DockStyle.Fill, Text = "Type here to check that the focus returns to the local client." };
    private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Bottom, Height = 170, Font = new Font("Consolas", 9) };
    private readonly string _logFile;
    private RdpSessionController? _rdp;

    public ProbeForm()
    {
        Text = "Setplecs · Sonda RDP (H0, desarrollo)";
        Width = 1280; Height = 900;
        StartPosition = FormStartPosition.CenterScreen;
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Setplecs", "probe");
        Directory.CreateDirectory(dir);
        _logFile = Path.Combine(dir, $"rdp-{DateTime.Now:yyyyMMdd-HHmmss}.log");

        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(6), WrapContents = false, AutoScroll = true };
        bar.Controls.AddRange([_host, _port, _domain, _user, _password, _nla, _clip, _drives, _connect, _disconnect, _full, _cad, _status]);
        _tabs.TabPages.Add(_rdpTab);
        _tabs.TabPages.Add(_localTab);
        _localTab.Controls.Add(_localText);
        Controls.Add(_tabs);
        Controls.Add(_log);
        Controls.Add(bar);

        _connect.Click += (_, _) => Connect();
        _disconnect.Click += (_, _) => _rdp?.Disconnect();
        _full.Click += (_, _) => _rdp?.SetFullScreen(true);
        _cad.Click += (_, _) => Log(_rdp?.SendCtrlAltDel() == true ? "Ctrl+Alt+Supr enviado" : "Ctrl+Alt+Supr no enviado");
        _tabs.SelectedIndexChanged += (_, _) =>
        {
            Log($"Active tab: {_tabs.SelectedTab?.Text}");
            if (_tabs.SelectedTab == _rdpTab) _rdp?.FocusRemote(); else _localText.Focus();
        };

        Log($"Sonda RDP · .NET {Environment.Version} · {Environment.OSVersion} · {(Environment.Is64BitProcess ? "x64" : "x86")} · DPI {DeviceDpi}");
        var resolved = RdpClsidResolver.Resolve(Log);
        Log(resolved is null ? "RESULTADO: control RDP NO disponible" : $"RESULTADO: control RDP disponible ({resolved.Value.Name})");
    }

    private void Connect()
    {
        if (string.IsNullOrWhiteSpace(_host.Text)) { MessageBox.Show(this, "Enter the host.", Text); return; }
        if (_rdp != null)
        {
            _rdpTab.Controls.Clear();
            _rdp.Dispose();
        }
        var target = new ConnectTarget
        {
            SpaceId = Guid.Empty, DisplayName = _host.Text.Trim(), Protocol = Protocol.Rdp, Host = _host.Text.Trim(), Port = (int)_port.Value,
            UserName = string.IsNullOrWhiteSpace(_user.Text) ? null : _user.Text.Trim(),
            Domain = string.IsNullOrWhiteSpace(_domain.Text) ? null : _domain.Text.Trim(),
            Rdp = new RdpSettings { UseNla = _nla.Checked, RedirectClipboard = _clip.Checked, RedirectDrives = _drives.Checked },
        };
        _rdp = new RdpSessionController(target);
        _rdp.Log += Log;
        _rdp.StateChanged += (_, s, e, m) =>
        {
            _status.Text = $"Estado: {s}{(e == SessionError.None ? "" : " · " + e)}";
            Log($"ESTADO {s} error={e} {m}");
        };
        _rdp.FocusReleased += dir => { Log($"Foco liberado ({dir})"); _connect.Focus(); };
        _rdp.FullScreenChanged += fs => Log($"Pantalla completa: {fs}");
        _rdp.VerifyServerKey = fp =>
        {
            Log($"Server key fingerprint: {fp}");
            return true; // the probe only logs it; the app applies the trust policy
        };
        var ctl = _rdp.CreateControl();
        if (ctl is null) return;
        _rdpTab.Controls.Add(ctl);
        _tabs.SelectedTab = _rdpTab;
        var pwd = _password.Text;
        _password.Clear();
        _rdp.Connect(string.IsNullOrEmpty(pwd) ? null : pwd);
    }

    private void Log(string line)
    {
        if (InvokeRequired) { BeginInvoke(() => Log(line)); return; }
        _log.AppendText(line + Environment.NewLine);
        try { File.AppendAllText(_logFile, line + Environment.NewLine); } catch { }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _rdp?.Dispose();
        base.OnFormClosed(e);
    }
}
