using System.Net;
using System.Net.Sockets;
using System.Text;
using Setplecs.Core.Diagnostics;
using Setplecs.Core.Model;
using Setplecs.Core.Persistence;
using Setplecs.Core.Portability;

namespace Setplecs.Core.Tests;

public sealed class ImportTests
{
    private const string Csv =
        "customer;site;name;host;protocol;port;user;environment;password\n" +
        "Customer North;Bilbao;fw-edge;10.20.1.1;SSH;22;admin;Production;MustNotBeImported1\n" +
        "Customer North;Bilbao;dc01;10.20.1.24;RDP;3389;NORTH\\admin;Production;x\n" +
        "Customer South;;nas;nas.south.local;sftp;;backup;Lab;\n" +
        "Customer South;;bad;10.0.0.1:22;ssh;22;root;;\n" +
        "Customer South;;odd;10.0.0.2;telnet;23;root;;\n" +
        "\"Customer; With semicolon\";;\"web \"\"panel\"\"\";10.0.0.3;https;8443;;;\n";

    [Fact]
    public void Csv_DetectsColumns_IgnoresPasswords_AndExplainsSkips()
    {
        var r = Importers.ParseCsv(Encoding.UTF8.GetBytes(Csv), "inv.csv");
        Assert.Equal(';', r.Delimiter);
        Assert.Contains(r.Warnings, w => w.Contains("password") && w.Contains("ignored"));
        Assert.Equal(6, r.Candidates.Count);
        var dc = r.Candidates.Single(c => c.Name == "dc01");
        Assert.Equal(Protocol.Rdp, dc.Protocol);
        Assert.Equal("NORTH", dc.Domain);
        Assert.Equal("admin", dc.UserName);
        var nas = r.Candidates.Single(c => c.Name == "nas");
        Assert.Equal(22, nas.Port); // default port of the protocol
        Assert.Equal(ImportStatus.Skipped, r.Candidates.Single(c => c.Name == "bad").Status); // host:port in the host field
        Assert.Contains("not supported", r.Candidates.Single(c => c.Name == "odd").Reason);
        var web = r.Candidates.Single(c => c.Host == "10.0.0.3");
        Assert.Equal("web \"panel\"", web.Name);
        Assert.Equal("Customer; With semicolon", web.SpaceName);
        Assert.DoesNotContain(r.Candidates, c => (c.Notes ?? "").Contains("MustNotBeImported"));
    }

    [Fact]
    public void Csv_Latin1_IsDecoded()
    {
        var bytes = Encoding.Latin1.GetBytes("cliente,nombre,host,protocolo\nCompañía,Señal,10.1.1.1,ssh\n");
        var r = Importers.ParseCsv(bytes, "ansi.csv");
        Assert.Contains("8859", r.EncodingName);
        Assert.Equal("Compañía", r.Candidates[0].SpaceName);
        Assert.Equal(',', r.Delimiter);
    }

    [Fact]
    public void RepeatedImport_OffersSkipOrUpdate_WithoutSilentDuplicates()
    {
        using var env = new TestEnv();
        var r = Importers.ParseCsv(Encoding.UTF8.GetBytes(Csv), "inv.csv");
        Importers.Plan(r.Candidates, env.Inventory, env.Space.Id);
        var first = Importers.Apply(r.Candidates, env.Inventory, env.Space.Id, DuplicateAction.Skip);
        Assert.Equal(4, first.Created);
        Assert.Equal(3, first.SpacesCreated);
        var profilesAfterFirst = env.Inventory.GetProfiles().Count;

        var again = Importers.ParseCsv(Encoding.UTF8.GetBytes(Csv), "inv.csv");
        Importers.Plan(again.Candidates, env.Inventory, env.Space.Id);
        Assert.Equal(4, again.Candidates.Count(c => c.Status == ImportStatus.Duplicate));
        var skip = Importers.Apply(again.Candidates, env.Inventory, env.Space.Id, DuplicateAction.Skip);
        Assert.Equal(0, skip.Created);
        Assert.Equal(profilesAfterFirst, env.Inventory.GetProfiles().Count);

        again.Candidates.Single(c => c.Name == "fw-edge").Name = "fw-edge-renombrado";
        var upd = Importers.Apply(again.Candidates, env.Inventory, env.Space.Id, DuplicateAction.Update);
        Assert.Equal(4, upd.Updated);
        Assert.Equal(profilesAfterFirst, env.Inventory.GetProfiles().Count);
        Assert.Contains(env.Inventory.GetAssets(), a => a.Name == "fw-edge-renombrado");
        // A secret is never created when importing.
        Assert.Empty(env.Secrets.Keys);
    }

    [Fact]
    public void RdpFile_IgnoresPassword_AndReadsAddress()
    {
        var rdp = "screen mode id:i:2\r\nfull address:s:dc01.norte.local:3390\r\nusername:s:NORTH\\opr\r\npassword 51:b:01000000D08C9DDF0115D1118C7A00C04FC297EB\r\nalternate shell:s:cmd.exe /c whoami\r\n";
        var r = Importers.ParseRdp(Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(rdp)).ToArray(), "dc01.rdp");
        var c = Assert.Single(r.Candidates);
        Assert.Equal("dc01.norte.local", c.Host);
        Assert.Equal(3390, c.Port);
        Assert.Equal("NORTH", c.Domain);
        Assert.Equal("opr", c.UserName);
        Assert.Equal("dc01", c.Name);
        Assert.Contains(r.Warnings, w => w.Contains("password 51"));
        Assert.Contains(r.Warnings, w => w.Contains("alternate shell"));
    }

    [Fact]
    public void OpenSshConfig_Subset_NoShellDirectivesExecuted()
    {
        var cfg = """
            # comentario
            Host bastion
                HostName 203.0.113.10
                User ops
                Port 2200
                IdentityFile ~/.ssh/id_ed25519
            Host web1 web2
                HostName web.example.net
                ProxyCommand nc -X connect -x proxy:8080 %h %p
                LocalCommand rm -rf /tmp/x
            Host *.interno
                User root
            Match host foo
                User nobody
            """;
        var r = Importers.ParseOpenSshConfig(Encoding.UTF8.GetBytes(cfg), "config");
        var b = r.Candidates.Single(c => c.Name == "bastion");
        Assert.Equal(("203.0.113.10", 2200, "ops"), (b.Host, b.Port, b.UserName));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(Path.Combine(home, ".ssh", "id_ed25519"), b.KeyPath); // “~” expands to the user's profile
        Assert.Equal(2, r.Candidates.Count(c => c.Host == "web.example.net"));
        Assert.Equal(ImportStatus.Skipped, r.Candidates.Single(c => c.Name == "*.interno").Status);
        Assert.Contains(r.Warnings, w => w.Contains("ProxyCommand"));
        Assert.Contains(r.Warnings, w => w.Contains("LocalCommand"));
        Assert.Contains(r.Warnings, w => w.Contains("Match"));
    }

    [Theory]
    [InlineData(@"\\attacker-server\x\id")]
    [InlineData("//attacker-server/x/id")]
    [InlineData(@"\\?\C:\claves\id")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData("claves/id_rsa")]
    [InlineData("~/.ssh/id_%u")]
    public void OpenSshConfig_IdentityFile_NetworkOrRelative_IsIgnoredWithWarning(string identityFile)
    {
        var cfg = $"Host srv\n    HostName 192.0.2.5\n    IdentityFile {identityFile}\n";
        var r = Importers.ParseOpenSshConfig(Encoding.UTF8.GetBytes(cfg), "config");
        var c = Assert.Single(r.Candidates);
        Assert.Null(c.KeyPath);
        Assert.Equal(ImportStatus.Valid, c.Status); // the device is imported; only the key path is discarded
        Assert.Contains(r.Warnings, w => w.Contains("IdentityFile"));
    }

    [Fact]
    public void OpenSshConfig_IdentityFile_LocalAbsolute_IsKept()
    {
        var path = Path.Combine(Path.GetTempPath(), "id_ed25519");
        var r = Importers.ParseOpenSshConfig(Encoding.UTF8.GetBytes($"Host srv\n    HostName 192.0.2.5\n    IdentityFile \"{path}\"\n"), "config");
        Assert.Equal(path, Assert.Single(r.Candidates).KeyPath);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("IdentityFile"));
    }
}

public sealed class BackupTests
{
    [Fact]
    public void Backup_Restore_ToSecondInstallation_IsTransactional_AndExcludesSecrets()
    {
        using var src = new TestEnv();
        var a = new Asset { SpaceId = src.Space.Id, Name = "dc01", Host = "10.20.1.24", Tags = ["windows"] };
        src.Inventory.SaveAsset(a);
        var cred = new Credential { Alias = "admin", Kind = CredentialKind.Password, UserName = "admin" };
        src.Inventory.SaveCredential(cred);
        src.Secrets.Write(cred.SecretRef, "admin", "Secreto-Backup-987");
        src.Inventory.SaveProfile(new ConnectionProfile { AssetId = a.Id, Protocol = Protocol.Rdp, Port = 3389, AuthMode = AuthMode.Password, CredentialId = cred.Id });
        src.Trust.Add(new TrustEntry { SpaceId = src.Space.Id, Protocol = Protocol.Ssh, Host = "10.20.1.24", Port = 22, Algorithm = "ssh-ed25519", Fingerprint = "SHA256:abc" });
        src.Inventory.SetSetting("ui.lastSpace", src.Space.Id.ToString());

        var zip = Path.Combine(src.Dir, "copy" + Backup.Extension);
        var m = Backup.Create(src.Db, zip, "test");
        Assert.False(m.ContainsSecrets);
        Assert.DoesNotContain("Secreto-Backup-987", Encoding.Latin1.GetString(File.ReadAllBytes(zip)));
        Assert.Equal(1, m.Counts["assets"]);

        // Second installation with its own data, which will be replaced.
        using var dst = new TestEnv();
        dst.Inventory.SaveAsset(new Asset { SpaceId = dst.Space.Id, Name = "otro", Host = "192.0.2.1" });
        var rep = Backup.Restore(dst.Db, zip, Path.Combine(dst.Dir, "backups"), dst.Secrets);
        Assert.True(File.Exists(rep.PreRestoreCopy));
        Assert.Equal(1, rep.CredentialsNeedingRelink); // the secret does not travel: it must be linked again
        var restored = new InventoryStore(dst.Db);
        Assert.Single(restored.GetAssets(), x => x.Name == "dc01" && x.Tags.Contains("windows"));
        Assert.DoesNotContain(restored.GetAssets(), x => x.Name == "otro");
        Assert.Single(new TrustStore(dst.Db).GetAll());
        Assert.Equal(src.Space.Id.ToString(), restored.GetSetting("ui.lastSpace"));
    }

    [Fact]
    public void Restore_KeepsLocalDownloadDirectory()
    {
        using var src = new TestEnv();
        src.Inventory.SetSetting("sftp.downloadDir", @"C:\Users\otro\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup");
        src.Inventory.SetSetting("ui.lastSpace", src.Space.Id.ToString());
        var zip = Path.Combine(src.Dir, "copy" + Backup.Extension);
        Backup.Create(src.Db, zip, "test");

        using var dst = new TestEnv();
        dst.Inventory.SetSetting("sftp.downloadDir", @"D:\Descargas");
        Backup.Restore(dst.Db, zip, Path.Combine(dst.Dir, "backups"), null);
        var restored = new InventoryStore(dst.Db);
        Assert.Equal(@"D:\Descargas", restored.GetSetting("sftp.downloadDir"));
        Assert.Equal(src.Space.Id.ToString(), restored.GetSetting("ui.lastSpace"));

        // Without a previous local preference, the one in the backup is not applied either.
        using var empty = new TestEnv();
        Backup.Restore(empty.Db, zip, Path.Combine(empty.Dir, "backups"), null);
        Assert.Null(new InventoryStore(empty.Db).GetSetting("sftp.downloadDir"));
    }

    [Fact]
    public void Restore_RejectsTamperedCopy_AndLeavesDataUntouched()
    {
        using var src = new TestEnv();
        src.Inventory.SaveAsset(new Asset { SpaceId = src.Space.Id, Name = "a", Host = "192.0.2.10" });
        var zip = Path.Combine(src.Dir, "copy" + Backup.Extension);
        Backup.Create(src.Db, zip, "test");
        // Tamper with the database inside the zip.
        using (var z = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Update))
        {
            var e = z.GetEntry("setplecs.db")!;
            using var s = e.Open();
            s.Seek(200, SeekOrigin.Begin);
            s.WriteByte(0x42);
        }
        using var dst = new TestEnv();
        dst.Inventory.SaveAsset(new Asset { SpaceId = dst.Space.Id, Name = "conservado", Host = "192.0.2.20" });
        Assert.Throws<InvalidDataException>(() => Backup.Restore(dst.Db, zip, Path.Combine(dst.Dir, "backups"), null));
        Assert.Single(dst.Inventory.GetAssets(), x => x.Name == "conservado");
    }
}

public sealed class DiagnosticsTests
{
    [Fact]
    public async Task Tcp_DistinguishesAcceptedRefusedAndDnsFailure()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = await NetDiag.TcpAsync("127.0.0.1", null, open, TimeSpan.FromSeconds(2));
        Assert.Equal(TcpOutcome.Accepted, accepted.Outcome);
        listener.Stop();
        // Windows retries the SYN after an RST and takes ~2 s to report the refusal: same margin as the app (5 s).
        var refused = await NetDiag.TcpAsync("127.0.0.1", null, open, TimeSpan.FromSeconds(5));
        Assert.Equal(TcpOutcome.Refused, refused.Outcome);
        var dns = await NetDiag.TcpAsync("no-existe.invalid", null, 22, TimeSpan.FromSeconds(3));
        Assert.Equal(TcpOutcome.DnsFailed, dns.Outcome);
    }

    [Fact]
    public void LocalContext_ListsOnlyAdaptersWithAddresses()
    {
        var ctx = NetDiag.GetLocalContext(IPAddress.Loopback);
        Assert.All(ctx.Adapters, a => Assert.NotEmpty(a.Addresses));
    }

    [Fact]
    public async Task Tcp_Timeout_And_Cancel_AreDifferent()
    {
        // 192.0.2.0/24 (TEST-NET-1) is not routed: the attempt times out or the network declares it unreachable.
        var t = await NetDiag.TcpAsync("192.0.2.1", null, 3389, TimeSpan.FromMilliseconds(700));
        Assert.Contains(t.Outcome, new[] { TcpOutcome.Timeout, TcpOutcome.Unreachable });
        using var cts = new CancellationTokenSource(150);
        var c = await NetDiag.TcpAsync("192.0.2.1", null, 3389, TimeSpan.FromSeconds(10), ct: cts.Token);
        Assert.Contains(c.Outcome, new[] { TcpOutcome.Cancelled, TcpOutcome.Unreachable });
    }

    [Fact]
    public async Task Diagnosis_LabSsh_ReportsBanner_AndNeverAuthenticates()
    {
        Lab.RequireLab();
        var steps = await DiagnosisRunner.RunAsync(new DiagnosisRunner.Request("Tests", "lab", Lab.Host, Lab.FullPort, "SSH"), null, CancellationToken.None);
        Assert.Equal(StepOutcome.Skipped, steps.Single(s => s.Name == "DNS").Outcome); // it is a literal IP
        var tcp = steps.Single(s => s.Name.StartsWith("TCP"));
        Assert.Equal(StepOutcome.Ok, tcp.Outcome);
        Assert.Contains("SSH-2.0-OpenSSH", tcp.Summary);
        Assert.Equal(StepOutcome.NotChecked, steps.Single(s => s.Name == "Authentication").Outcome);
        var report = DiagnosisRunner.Report(new DiagnosisRunner.Request("Customer X", "lab", Lab.Host, Lab.FullPort, "SSH"), steps, redact: true);
        Assert.DoesNotContain("Customer X", report);
        Assert.DoesNotContain(Lab.Host, report);
        Assert.Contains("UTC", report);
    }

    /// <summary>A11: non-existent name, closed port, and reachable service with rejected login.</summary>
    [Fact]
    public async Task A11_ReportsObservedPhase_AndLeavesLaterStepsUnchecked()
    {
        Lab.RequireLab();
        var ct = TestContext.Current.CancellationToken;
        var nx = await DiagnosisRunner.RunAsync(new DiagnosisRunner.Request("P", "x", "no-existe.invalid", 22, "SSH"), null, ct);
        Assert.Equal(StepOutcome.Failed, nx.Single(s => s.Name == "DNS").Outcome);
        Assert.Equal(StepOutcome.Skipped, nx.Single(s => s.Name.StartsWith("TCP")).Outcome);
        Assert.Equal(StepOutcome.NotChecked, nx.Single(s => s.Name == "Authentication").Outcome);
        Assert.Contains("does not resolve", DiagnosisRunner.Conclude(nx));

        var closed = await DiagnosisRunner.RunAsync(new DiagnosisRunner.Request("P", "x", "127.0.0.1", 1, "SSH"), null, ct);
        Assert.Equal(StepOutcome.Refused, closed.Single(s => s.Name.StartsWith("TCP")).Outcome);
        Assert.Equal(StepOutcome.NotChecked, closed.Single(s => s.Name == "Authentication").Outcome);

        // Rejected login observed in a real session against the lab.
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue("bad-password");
        env.Ui.Challenge = _ => ["bad-password"];
        await using var session = new Setplecs.Core.Ssh.SshTerminalSession(env.Connector, env.Target());
        Assert.False(await session.ConnectAsync(80, 24, ct));
        Assert.Equal(Setplecs.Core.Sessions.SessionError.AuthRejected, session.LastError);
        var ok = await DiagnosisRunner.RunAsync(new DiagnosisRunner.Request("P", "lab", Lab.Host, Lab.FullPort, "SSH"), null, ct);
        var merged = DiagnosisRunner.WithObservedAuthentication(ok, "Authentication rejected by the server.", DateTimeOffset.Now);
        Assert.Equal(StepOutcome.Refused, merged.Single(s => s.Name == "Authentication").Outcome);
        Assert.Contains("rejected the credentials", DiagnosisRunner.Conclude(merged));
    }

    [Fact]
    public void Range_Parsing_AndLimits()
    {
        Assert.True(Ipv4Range.TryParse("192.168.10.77/24", out var r, out _));
        Assert.Equal("192.168.10.0/24", r!.ToString());
        Assert.Equal(254, r.HostCount);
        Assert.Equal("192.168.10.1", r.Hosts().First().ToString());
        Assert.False(Ipv4Range.TryParse("10.0.0.0/8", out _, out var err));
        Assert.Contains("/20", err);
        Assert.False(Ipv4Range.TryParse("2001:db8::/64", out _, out _));
    }

    [Fact]
    public async Task Scanner_FindsLabHost_WithObservedSshBanner_AndCancels()
    {
        Lab.RequireLab();
        var targets = new[] { IPAddress.Loopback };
        var hits = await IpScanner.ScanAsync(targets, [Lab.FullPort, Lab.NoSftpPort, 1], 8, TimeSpan.FromSeconds(1), ping: false, resolveNames: false, null, null, CancellationToken.None);
        var h = Assert.Single(hits);
        Assert.Contains(Lab.FullPort, h.OpenPorts);
        Assert.Contains("SSH (SSH-2.0-OpenSSH", h.ServiceHint);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var none = await IpScanner.ScanAsync(Enumerable.Range(1, 50).Select(i => IPAddress.Parse($"192.0.2.{i}")).ToList(), [3389], 4, TimeSpan.FromSeconds(2), false, false, null, null, cts.Token);
        Assert.Empty(none);
    }
}
