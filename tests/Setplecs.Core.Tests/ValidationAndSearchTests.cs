using System.Diagnostics;
using Setplecs.Core.Inventory;
using Setplecs.Core.Model;

namespace Setplecs.Core.Tests;

public sealed class ValidationAndSearchTests
{
    [Theory]
    [InlineData("10.20.1.12", true, HostKind.IPv4)]
    [InlineData("srv-linux-01.lab.local", true, HostKind.DnsName)]
    [InlineData("fe80::1", true, HostKind.IPv6)]
    [InlineData("[2001:db8::10]", true, HostKind.IPv6)]
    [InlineData("10.20.1.300", false, null)]
    [InlineData("10.20.1", false, null)]
    [InlineData("srv:22", false, null)]
    [InlineData("admin@srv", false, null)]
    [InlineData("srv; rm -rf /", false, null)]
    [InlineData("$(reboot)", false, null)]
    [InlineData("ssh://srv", false, null)]
    [InlineData("", false, null)]
    public void Host(string input, bool ok, HostKind? kind)
    {
        var r = EndpointValidator.ValidateHost(input);
        Assert.Equal(ok, r.Ok);
        if (ok) Assert.Equal(kind, r.Kind); else Assert.NotNull(r.Error);
    }

    [Fact]
    public void HostWithPort_SuggestsPortField()
        => Assert.Contains("Port", EndpointValidator.ValidateHost("srv.lab:2222").Error);

    [Theory]
    [InlineData("22", null)] [InlineData("0", "between")] [InlineData("70000", "between")] [InlineData("abc", "number")]
    public void Port(string input, string? errorPart)
    {
        var e = EndpointValidator.ValidatePort(input, out _);
        if (errorPart is null) Assert.Null(e); else Assert.Contains(errorPart, e);
    }

    [Fact]
    public void GlobalSearch_SharedIp_ReturnsBothWithContext_AndAccentInsensitive()
    {
        var a = new Space { Name = "Customer A" }; var b = new Space { Name = "Customer B" };
        var sa = new Site { SpaceId = a.Id, Name = "North Site" };
        var ra = new Asset { SpaceId = a.Id, SiteId = sa.Id, Name = "router", Host = "192.168.1.1", Environment = Environments.Production, Tags = ["edge"] };
        var rb = new Asset { SpaceId = b.Id, Name = "router", Host = "192.168.1.1", Environment = Environments.Lab };
        var pa = new ConnectionProfile { AssetId = ra.Id, Protocol = Protocol.Ssh, Port = 22 };
        var pb = new ConnectionProfile { AssetId = rb.Id, Protocol = Protocol.Ssh, Port = 22 };
        var s = new InventorySearch([a, b], [sa], [ra, rb], [pa, pb]);

        var global = s.Query(new InventoryFilter("192.168.1.1"));
        Assert.Equal(2, global.Count);
        Assert.Equal(["Customer A", "Customer B"], global.Select(r => r.Space.Name).Order());
        Assert.Single(s.Query(new InventoryFilter("192.168.1.1", SpaceId: a.Id)));
        Assert.Single(s.Query(new InventoryFilter("PRODÚCTION")));
        Assert.Single(s.Query(new InventoryFilter("north edge")));
        Assert.Equal("Customer B", Assert.Single(s.Query(new InventoryFilter("customer lab"))).Space.Name);
    }

    [Fact]
    public void Search_5000Profiles_P95Under250ms()
    {
        var spaces = Enumerable.Range(0, 20).Select(i => new Space { Name = $"Customer {i}" }).ToList();
        var assets = new List<Asset>(); var profiles = new List<ConnectionProfile>();
        for (var i = 0; i < 5000; i++)
        {
            var a = new Asset { SpaceId = spaces[i % 20].Id, Name = $"srv-{i:D5}", Host = $"10.{i / 65536 % 256}.{i / 256 % 256}.{i % 256}", Tags = [i % 3 == 0 ? "linux" : "windows"] };
            assets.Add(a);
            profiles.Add(new ConnectionProfile { AssetId = a.Id, Protocol = i % 2 == 0 ? Protocol.Ssh : Protocol.Rdp, Port = 22 });
        }
        var s = new InventorySearch(spaces, [], assets, profiles);
        string[] queries = ["srv-04", "10.0.19", "linux", "customer 7 srv", "zzz", "", "windows 10.0.1"];
        var times = new List<double>();
        for (var k = 0; k < 140; k++)
        {
            var sw = Stopwatch.StartNew();
            s.Query(new InventoryFilter(queries[k % queries.Length]));
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        var p95 = times[(int)(times.Count * 0.95)];
        var line = $"Search over 5000 profiles: median {times[times.Count / 2]:F2} ms, p95 {p95:F2} ms";
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("SETPLECS_MEASURE_OUT") is { Length: > 0 } outFile) File.AppendAllText(outFile, line + Environment.NewLine);
        Assert.True(p95 < 250, $"p95 {p95} ms");
    }
}
