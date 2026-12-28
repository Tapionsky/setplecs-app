using Setplecs.Core.Sessions;
using Setplecs.Core.Ssh;

namespace Setplecs.Core.Tests;

public sealed class HostMetricsTests
{
    private static string Sample(long user, long idle, string df) =>
        "@@cpu\n" + $"cpu  {user} 0 1000 {idle} 200 0 50 0 0 0\n" +
        "@@cores\n4\n" +
        "@@mem\nMemTotal:        8000000 kB\nMemAvailable:    2000000 kB\nSwapTotal:       1000000 kB\nSwapFree:         750000 kB\n" +
        "@@load\n0.50 0.25 0.10 2/300 4242\n" +
        "@@up\n93784.12 300000.00\n" +
        "@@df\nFilesystem     Type 1024-blocks     Used Available Capacity Mounted on\n" + df;

    private const string HostDf =
        "/dev/sda2      ext4    102400000 92160000  10240000      90% /\n" +
        "/dev/sda1      vfat       524288     6000    518288       2% /boot/efi\n" +
        "/dev/sdb1      xfs     500000000 100000000 400000000     20% /srv/data\n" +
        "tmpfs          tmpfs     1600000     2000   1598000       1% /run\n" +
        "/dev/loop3     squashfs   65536    65536         0     100% /snap/core22/1380\n" +
        "overlay        overlay 102400000 92160000  10240000      90% /var/lib/docker/overlay2/abc/merged\n" +
        "//nas/backup   cifs    2000000000 500000000 1500000000  25% /mnt/backup copies\n";

    [Fact]
    public void Snapshot_ParsesMemoryLoadUptimeAndDisks_CpuNeedsTwoReads()
    {
        var m = new HostMetrics();
        var first = m.Parse(Sample(10000, 50000, HostDf))!;
        Assert.Null(first.CpuPercent); // with a single reading there is no percentage
        Assert.Equal(4, first.Cores);
        Assert.Equal(0.50, first.Load1);
        Assert.Equal(0.10, first.Load15);
        Assert.Equal(6000000, first.MemUsedKiB);
        Assert.Equal(0.75, first.MemFraction, 3);
        Assert.Equal(250000, first.SwapUsedKiB);
        Assert.Equal(new TimeSpan(1, 2, 3, 4), TimeSpan.FromSeconds(Math.Floor(first.Uptime.TotalSeconds)));

        // Second reading: +300 user and +700 idle → 30 % busy.
        var second = m.Parse(Sample(10300, 50700, HostDf))!;
        Assert.Equal(30.0, second.CpuPercent!.Value, 1);
    }

    [Fact]
    public void Disks_SkipPseudoContainerAndBindMounts_KeepRealOnes()
    {
        var s = new HostMetrics().Parse(Sample(1, 1, HostDf))!;
        Assert.Equal(["/", "/mnt/backup copies", "/srv/data"], s.Disks.Select(d => d.Mount));
        Assert.Equal("/", s.MainDisk!.Mount);
        Assert.Equal(0.90, s.MainDisk.UsedFraction, 2);

        // Container: “/” on overlay and files mounted from the host (/etc/hosts…).
        const string containerDf =
            "overlay        overlay 1055762868 27251616 974807780       3% /\n" +
            "/dev/sdd       ext4    1055762868 27251616 974807780       3% /etc/hosts\n" +
            "shm            tmpfs        65536        0     65536       0% /dev/shm\n";
        var c = new HostMetrics().Parse(Sample(1, 1, containerDf))!;
        Assert.Equal("/", Assert.Single(c.Disks).Mount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bash: head: command not found")]
    [InlineData("@@cpu\nUnknown action 0\n")] // network device
    public void NonLinuxOutput_GivesNoSnapshot(string output) => Assert.Null(new HostMetrics().Parse(output));

    [Fact]
    public void CounterGoingBackwards_IsNotNegative()
    {
        var m = new HostMetrics();
        m.Parse(Sample(10000, 50000, HostDf));
        var after = m.Parse(Sample(9000, 40000, HostDf))!; // device restarted between readings
        Assert.Null(after.CpuPercent);
    }

    [Fact]
    [Trait("Category", "Lab")]
    public async Task Lab_TwoReads_GiveRealSnapshot_WithoutTouchingTheTerminal()
    {
        Lab.RequireLab();
        using var env = new TestEnv();
        env.Ui.Secrets.Enqueue(Lab.Password);
        await using var s = new SshTerminalSession(env.Connector, env.Target());
        Assert.True(await s.ConnectAsync(100, 30, TestContext.Current.CancellationToken), $"{s.LastError}: {s.LastMessage}");
        Assert.Equal(SessionState.Connected, s.State);

        var m = new HostMetrics();
        var a = m.Parse(await s.ReadMetricsAsync());
        await Task.Delay(1200, TestContext.Current.CancellationToken);
        var b = m.Parse(await s.ReadMetricsAsync());
        Assert.NotNull(a); Assert.NotNull(b);
        Assert.True(b.Cores > 0);
        Assert.True(b.MemTotalKiB > 0 && b.MemAvailableKiB > 0);
        Assert.NotNull(b.CpuPercent);
        Assert.InRange(b.CpuPercent.Value, 0, 100);
        Assert.Equal("/", b.MainDisk?.Mount);
        Assert.True(b.Uptime > TimeSpan.Zero);

        var o = new OutputCollector(s);
        s.Send("echo FIN\n"u8);
        Assert.DoesNotContain("@@cpu", await o.WaitFor("FIN"));
    }
}
