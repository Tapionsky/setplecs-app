using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Setplecs.Core.Ssh;
using static Setplecs.App.Infrastructure.SetplecsDialog;

namespace Setplecs.App.Infrastructure;

/// <summary>
/// Connection decisions asked of the user in real time. The answers are neither logged nor stored.
/// </summary>
public sealed class WpfConnectInteraction : IConnectInteraction
{
    public Task<HostKeyDecision> ConfirmNewHostKeyAsync(HostKeyPrompt p, CancellationToken ct) => Ui.Invoke(() =>
    {
        var panel = new StackPanel();
        panel.Children.Add(Text(L.T("This is the first time this space connects to this destination. Compare the fingerprint with the one given by the server administrator before trusting it.")));
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        void Row(string k, string v, bool mono = false)
        {
            var r = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var kt = new TextBlock { Text = k, Style = Res<Style>("T.Secondary"), Margin = new Thickness(0, 3, 16, 3) };
            var vt = new TextBlock { Text = v, Margin = new Thickness(0, 3, 0, 3), TextWrapping = TextWrapping.Wrap };
            if (mono) vt.FontFamily = Res<FontFamily>("F.Mono");
            Grid.SetRow(kt, r); Grid.SetRow(vt, r); Grid.SetColumn(vt, 1);
            grid.Children.Add(kt); grid.Children.Add(vt);
        }
        Row(L.T("Space"), p.SpaceName);
        Row(L.T("Destination"), $"{p.Host}:{p.Port}" + (p.Protocol == Setplecs.Core.Model.Protocol.Database ? L.T(" (database)") : ""), true);
        Row(L.T("Path"), p.Route);
        var rdp = p.Protocol is Setplecs.Core.Model.Protocol.Rdp or Setplecs.Core.Model.Protocol.Database; // TLS certificate
        Row(L.T("Algorithm"), rdp ? L.F($"Public key of the TLS certificate ({p.KeyLength} bits)") : $"{p.Algorithm} ({p.KeyLength} bits)", !rdp);
        panel.Children.Add(grid);
        panel.Children.Add(Field(rdp ? L.T("SHA-256 fingerprint of the server's public key") : L.T("SHA-256 fingerprint presented by the server"), ReadOnlyMono(p.Fingerprint)));
        if (!string.IsNullOrWhiteSpace(p.Details))
            panel.Children.Add(Field(L.T("Certificate"), ReadOnlyMono(p.Details)));
        if (p.OtherAlgorithms.Count > 0)
            panel.Children.Add(Text(L.T("This destination already has a trusted key of another algorithm: ") +
                string.Join(", ", p.OtherAlgorithms.Select(o => $"{o.Algorithm} {o.Fingerprint}")), "T.Small"));

        var compare = new TextBox { Style = Res<Style>("TextBox.Mono"), Tag = L.T("Paste the expected fingerprint here (optional)") };
        var result = new TextBlock { Margin = new Thickness(0, 6, 0, 0) };
        compare.TextChanged += (_, _) =>
        {
            var expected = compare.Text.Trim();
            if (expected.Length == 0) { result.Text = ""; return; }
            var norm = expected.StartsWith("SHA256:", StringComparison.Ordinal) ? expected : "SHA256:" + expected;
            var ok = string.Equals(norm.TrimEnd('='), p.Fingerprint, StringComparison.Ordinal);
            result.Text = ok ? L.T("✓ Matches the presented fingerprint.") : L.T("✗ Does not match. Do not trust this server.");
            result.Foreground = ok ? Res<Brush>("B.Success") : Res<Brush>("B.Error");
        };
        var cmp = Field(L.T("Compare"), compare);
        cmp.Children.Add(result);
        panel.Children.Add(cmp);

        var d = new SetplecsDialog(L.T("Verify the server's identity"), 620) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        d.AddButton(Loc.T("Trust.Accept"), true);
        return d.ShowDialog() == true ? HostKeyDecision.TrustAndSave : HostKeyDecision.Reject;
    });

    public Task<IReadOnlyList<string>?> AnswerChallengeAsync(ChallengePrompt p, CancellationToken ct) => Ui.Invoke<IReadOnlyList<string>?>(() =>
    {
        var panel = new StackPanel();
        panel.Children.Add(Text(L.F($"{p.UserName}@{p.Host}:{p.Port} requests the following information.{(string.IsNullOrWhiteSpace(p.Instruction) ? "" : "\n" + p.Instruction)}")));
        var inputs = new List<Func<string>>();
        Control? first = null;
        foreach (var q in p.Questions)
        {
            Control input;
            if (q.Echo) { var tb = new TextBox(); inputs.Add(() => tb.Text); input = tb; }
            else { var pb = new PasswordBox(); inputs.Add(() => pb.Password); input = pb; }
            first ??= input;
            panel.Children.Add(Field(q.Text.Trim(), input));
        }
        var d = new SetplecsDialog(L.T("Interactive authentication"), 520) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        d.AddButton(Loc.T("Dlg.Continue"), true, isDefault: true);
        d.Loaded += (_, _) => first?.Focus();
        return d.ShowDialog() == true ? inputs.Select(f => f()).ToList() : null;
    });

    public Task<string?> AskSecretAsync(SecretRequest r, CancellationToken ct) => Ui.Invoke(() =>
    {
        var panel = new StackPanel();
        var what = r.Kind == SecretKind.Password
            ? L.F($"Password for {r.UserName}@{r.Host}:{r.Port}")
            : L.F($"Passphrase for key {Path.GetFileName(r.KeyPath)}");
        if (r.PreviousAttemptFailed) panel.Children.Add(Text(L.T("The previous passphrase is not correct. Try again."), "T.FieldError"));
        var pb = new PasswordBox();
        panel.Children.Add(Field(what, pb));
        panel.Children.Add(Text(L.T("It is kept only in memory while the tab is open (for the SFTP browser and reconnecting) and erased when you close it; it is not saved to disk."), "T.Small", 0));
        // The password is asked for with the connection already started: the server waits up to 30 s (SshConnector.PromptTimeout).
        if (r.Kind == SecretKind.Password)
            panel.Children.Add(Text(L.F($"You have {(int)SshConnector.PromptTimeout.TotalSeconds} seconds to type it."), "T.Small", 0));
        var d = new SetplecsDialog(r.Kind == SecretKind.Password ? L.T("Password") : L.T("Protected private key"), 480) { Body = panel };
        d.AddButton(Loc.T("Dlg.Cancel"), false, dd => dd.DialogResult = false, isCancel: true);
        d.AddButton(Loc.T("Dlg.Continue"), true, isDefault: true);
        d.Loaded += (_, _) => pb.Focus();
        return d.ShowDialog() == true ? pb.Password : null;
    });
}
