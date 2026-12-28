using System.Text;
using Setplecs.Core.Inventory;
using Setplecs.Core.Model;
using Setplecs.Core.Portability;
using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

public sealed class OsDetectionTests
{
    [Theory]
    [InlineData("SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13.5", "Ubuntu")]
    [InlineData("SSH-2.0-OpenSSH_9.2p1 Debian-2+deb12u3", "Debian")]
    [InlineData("SSH-2.0-OpenSSH_9.2p1 Raspbian-2+deb12u2", "Raspberry Pi OS")]
    [InlineData("SSH-2.0-OpenSSH_for_Windows_9.5", "Windows")]
    [InlineData("SSH-2.0-OpenSSH_9.6 FreeBSD-20240104", "FreeBSD")]
    [InlineData("SSH-2.0-Cisco-1.25", "Cisco IOS")]
    [InlineData("SSH-2.0-ROSSSH", "MikroTik RouterOS")]
    [InlineData("SSH-2.0-HUAWEI-1.5", "Huawei VRP")]
    [InlineData("SSH-2.0-OpenSSH_8.7", null)]          // Red Hat adds no suffix: unknown, nothing is made up
    [InlineData("SSH-2.0-dropbear_2022.83", null)]
    [InlineData("", null)]
    public void Banner_GivesFamilyOnlyWhenItSaysSo(string banner, string? expected) =>
        Assert.Equal(expected, OsDetection.FromSshBanner(banner));

    [Theory]
    [InlineData("SSH-2.0-OpenSSH_9.6p1 Ubuntu-3ubuntu13.5", true)]
    [InlineData("SSH-2.0-OpenSSH_8.7", true)]
    [InlineData("SSH-2.0-dropbear_2022.83", true)]
    [InlineData("SSH-2.0-OpenSSH_for_Windows_9.5", false)]  // cat is not run on Windows
    [InlineData("SSH-2.0-Cisco-1.25", false)]               // network devices: nothing
    [InlineData("SSH-2.0-FortiSSH_2.0", false)]
    public void OsRelease_IsOnlyReadOnUnixLikeServers(string banner, bool expected) =>
        Assert.Equal(expected, OsDetection.AllowsOsRelease(banner));

    [Fact]
    public void OsRelease_PrettyName_OrNameAndVersion()
    {
        Assert.Equal("Ubuntu 24.04.1 LTS", OsDetection.FromOsRelease("NAME=\"Ubuntu\"\nVERSION_ID=\"24.04\"\nPRETTY_NAME=\"Ubuntu 24.04.1 LTS\"\nID=ubuntu\n"));
        Assert.Equal("Rocky Linux 9.4", OsDetection.FromOsRelease("# comentario\nNAME='Rocky Linux'\nVERSION_ID=9.4\n"));
        Assert.Null(OsDetection.FromOsRelease("cat: /etc/os-release: No such file or directory"));
        // Control characters out and limited length.
        var noisy = OsDetection.FromOsRelease("PRETTY_NAME=\"Distro\u001b[31m " + new string('x', 200) + "\"");
        Assert.NotNull(noisy);
        Assert.DoesNotContain('\u001b', noisy);
        Assert.Equal(OsDetection.MaxLength, noisy.Length);
    }

    [Theory]
    [InlineData(null, "Ubuntu", false, true)]
    [InlineData("Ubuntu 24.04 LTS", "Ubuntu", false, false)]     // the banner does not downgrade a precise detection
    [InlineData("Ubuntu", "Ubuntu 24.04 LTS", true, true)]
    [InlineData("Debian GNU/Linux 12", "Debian GNU/Linux 13", true, true)]
    [InlineData("Windows", "Windows", false, false)]
    [InlineData("Debian", "Ubuntu", false, true)]                // another family: it is updated
    public void Replace_Rules(string? current, string candidate, bool precise, bool expected) =>
        Assert.Equal(expected, OsDetection.ShouldReplace(current, candidate, precise));

    [Fact]
    public void Store_NeverOverridesManualChoice()
    {
        using var env = new TestEnv();
        var inv = env.Inventory;
        var auto = new Asset { SpaceId = env.Space.Id, Name = "auto", Host = "10.0.0.1" };
        var manual = new Asset { SpaceId = env.Space.Id, Name = "manual", Host = "10.0.0.2", OsName = "Windows Server", OsManual = true };
        inv.SaveAsset(auto); inv.SaveAsset(manual);

        Assert.True(inv.RecordDetectedOs(auto.Id, "Ubuntu", precise: false));
        Assert.True(inv.RecordDetectedOs(auto.Id, "Ubuntu 24.04 LTS", precise: true));
        Assert.False(inv.RecordDetectedOs(auto.Id, "Ubuntu", precise: false));
        var a = inv.GetAsset(auto.Id)!;
        Assert.Equal("Ubuntu 24.04 LTS", a.OsName);
        Assert.False(a.OsManual);
        Assert.NotNull(a.OsDetectedUtc);

        Assert.False(inv.RecordDetectedOs(manual.Id, "Ubuntu 24.04 LTS", precise: true));
        var m = inv.GetAsset(manual.Id)!;
        Assert.Equal("Windows Server", m.OsName);
        Assert.True(m.OsManual);
        Assert.Null(m.OsDetectedUtc);
    }

    [Fact]
    public void Search_FindsAndFiltersByOs_AndCsvColumnIsManual()
    {
        using var env = new TestEnv();
        const string csv = "name;host;protocol;system\nweb;10.0.0.1;ssh;Debian 12\ndc;10.0.0.2;rdp;Windows Server\nsw;10.0.0.3;ssh;\n";
        var r = Importers.ParseCsv(Encoding.UTF8.GetBytes(csv), "inv.csv");
        Importers.Plan(r.Candidates, env.Inventory, env.Space.Id);
        Importers.Apply(r.Candidates, env.Inventory, env.Space.Id, DuplicateAction.Skip);
        var assets = env.Inventory.GetAssets(env.Space.Id).ToDictionary(a => a.Name);
        Assert.Equal("Debian 12", assets["web"].OsName);
        Assert.True(assets["web"].OsManual);
        Assert.Null(assets["sw"].OsName);

        var inv = env.Inventory;
        var s = new InventorySearch(inv.GetSpaces(), inv.GetAllSites(), inv.GetAssets(), inv.GetProfiles(), inv.GetAllFolders());
        Assert.Equal("dc", Assert.Single(s.Query(new InventoryFilter("windows", env.Space.Id))).Asset.Name);
        Assert.Equal("web", Assert.Single(s.Query(new InventoryFilter(SpaceId: env.Space.Id, OperatingSystem: "debian 12"))).Asset.Name);
    }

    [Fact]
    [Trait("Category", "Lab")]
    public async Task Lab_BannerAndOsRelease_AfterLogin()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(Lab.Password);
        await using var s = new SshTerminalSession(env.Connector, env.Target());
        Assert.True(await s.ConnectAsync(100, 30, TestContext.Current.CancellationToken), $"{s.LastError}: {s.LastMessage}");
        Assert.Equal(SessionState.Connected, s.State);

        Assert.Equal("Debian", OsDetection.FromSshBanner(s.ServerIdentification));
        Assert.True(OsDetection.AllowsOsRelease(s.ServerIdentification));
        var release = await s.ReadOsReleaseAsync();
        Assert.StartsWith("Debian GNU/Linux", OsDetection.FromOsRelease(release));

        // The user's terminal receives nothing from the reading (it goes through another channel).
        var o = new OutputCollector(s);
        s.Send("echo FIN\n"u8);
        var text = await o.WaitFor("FIN");
        Assert.DoesNotContain("PRETTY_NAME", text);
    }
}
