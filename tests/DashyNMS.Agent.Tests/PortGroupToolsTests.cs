using System.Net;
using System.Text.Json;
using DashyNMS.Agent.Tools;

namespace DashyNMS.Agent.Tests;

/// <summary>port_groups (#238), over responses shaped like LibreNMS 26.12's.</summary>
public sealed class PortGroupToolsTests
{
    private readonly FakeLibreNms _nms = new();

    public PortGroupToolsTests() => _nms.Transport
        .On("port_groups", """
            {"status":"ok","groups":[
              {"id":3,"name":"Uplinks","desc":"Every way out"},
              {"id":4,"name":"Cameras","desc":""},
              {"id":5,"name":"Spare","desc":null},
              {"id":6,"name":"3","desc":null}
            ]}
            """)
        .On("port_groups/3", Ids(101, 107, 249))
        .On("port_groups/3?full=1", """
            {"status":"ok","ports":[
              {"port_id":101,"device_id":1,"ifName":"1/1/1","ifAlias":"Uplink to edge-sw3","ifAdminStatus":"up","ifOperStatus":"up","ifSpeed":10000000000,"ifInOctets_rate":125000000,"ifOutOctets_rate":25000000,"ifInErrors_rate":0,"ifOutErrors_rate":0},
              {"port_id":102,"device_id":1,"ifName":"1/1/2","ifAlias":"1/1/2","ifAdminStatus":"up","ifOperStatus":"up","ifSpeed":1000000000,"ifInOctets_rate":1250000,"ifOutOctets_rate":250000,"ifInErrors_rate":2.5,"ifOutErrors_rate":0},
              {"port_id":103,"device_id":1,"ifName":"1/1/3","ifAdminStatus":"up","ifOperStatus":"up","ifSpeed":1000000000},
              {"port_id":104,"device_id":1,"ifName":"1/1/4","ifAdminStatus":"down","ifOperStatus":"down"},
              {"port_id":105,"device_id":1,"ifName":"1/1/5","ifAdminStatus":"up","ifOperStatus":"up","ignore":1,"ifInOctets_rate":99000000},
              {"port_id":107,"device_id":1,"ifName":"1/1/7","ifAlias":"Camera 7","ifAdminStatus":"up","ifOperStatus":"down","ifInOctets_rate":99000000},
              {"port_id":249,"device_id":2,"ifName":"49","ifAdminStatus":"up","ifOperStatus":"up","ifInOctets_rate":25000000,"ifOutOctets_rate":100000000,"ifInErrors_rate":0.5},
              {"port_id":250,"device_id":2,"ifName":"50","ifAdminStatus":"up","ifOperStatus":"up","deleted":1}
            ]}
            """)
        .On("port_groups/4", Ids(107, 108))
        .Fails("port_groups/5", HttpStatusCode.NotFound, "No ports found in group 5")
        .Fails("port_groups/5?full=1", HttpStatusCode.NotFound, "No ports found in group 5")
        .On("port_groups/6", Ids(101, 999));

    [Fact]
    public async Task Every_group_is_listed_with_its_ports_added_up()
    {
        var root = await Read();

        var groups = List(root.GetProperty("data"), "groups");
        Assert.Equal(new[] { "3", "Cameras", "Spare", "Uplinks" }, groups.Select(g => Text(g, "name")));
        var cameras = groups[1];
        Assert.Equal((2, 1, 1, 1, 10d, 2d, 2.5), (Int(cameras, "ports"), Int(cameras, "devices"), Int(cameras, "ports_down"), Int(cameras, "ports_with_errors"),
            Number(cameras, "in_mbps"), Number(cameras, "out_mbps"), Number(cameras, "in_errors_per_sec")));
        Assert.Equal((0, 0, 0d), (Int(groups[2], "ports"), Int(groups[2], "ports_down"), Number(groups[2], "in_mbps")));

        // Device 2 is down, so its port is too and its old rates don't count.
        Assert.Equal((3, 2, 2, 0, 1000d), (Int(groups[3], "ports"), Int(groups[3], "devices"), Int(groups[3], "ports_down"), Int(groups[3], "ports_with_errors"), Number(groups[3], "in_mbps")));

        Assert.Equal((0, 0, 0), (Int(cameras, "not_monitored"), Int(cameras, "state_unknown"), Int(cameras, "no_traffic_reading")));

        // Port 999 isn't in the list of ports, so its state isn't known.
        Assert.Equal((2, 1), (Int(groups[0], "ports"), Int(groups[0], "state_unknown")));
        Assert.Equal("All 4 port groups. 2 have ports down. 1 has ports counting errors.", Text(root, "summary"));
    }

    [Fact]
    public async Task Only_the_page_asked_for_is_read()
    {
        var root = await Read(offset: 1, limit: 1);

        Assert.Equal("Cameras", Text(Assert.Single(List(root.GetProperty("data"), "groups")), "name"));
        Assert.Equal(2, Int(root.GetProperty("data").GetProperty("page"), "next_offset"));
        Assert.Equal(new[] { "port_groups/4" }, _nms.Transport.Requests.Where(r => r.StartsWith("port_groups/", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("uplinks")]
    [InlineData("link")]
    public async Task One_group_gives_its_ports_with_problems_first(string name)
    {
        var root = await Read(name);

        var data = root.GetProperty("data");
        Assert.Equal(
            new[] { (107, "down"), (249, "device_down"), (102, "errors"), (101, "up"), (103, "up"), (104, "shut_down"), (105, "not_monitored") },
            List(data, "ports").Select(p => (Int(p, "port_id"), Text(p, "condition")!)));
        var group = data.GetProperty("group");
        Assert.Equal((7, 2, 2, 1, 1, 1010d, 202d, 2.5, 1), (Int(group, "ports"), Int(group, "devices"), Int(group, "ports_down"), Int(group, "ports_with_errors"), Int(group, "not_monitored"),
            Number(group, "in_mbps"), Number(group, "out_mbps"), Number(group, "in_errors_per_sec"), Int(group, "no_traffic_reading")));
        Assert.Equal(
            "The group has 7 ports on 2 devices. 2 down. 1 counting errors. 1 not monitored. 1 up without a traffic reading. All 7 ports.", Text(root, "summary"));

        var ports = List(data, "ports");
        Assert.Equal("core-sw1.example.com", Text(ports[0].GetProperty("device"), "hostname"));
        Assert.False(ports[0].TryGetProperty("in_mbps", out _));
        Assert.False(ports[2].TryGetProperty("alias", out _));
    }

    /// <summary>A group named "3" is asked for by that name, and "4" is only an id.</summary>
    [Fact]
    public async Task A_name_of_digits_comes_before_an_id()
    {
        _nms.Transport.On("port_groups/6?full=1", Ids(101)).On("port_groups/4?full=1", Ids(107));

        Assert.Equal(6, Int((await Read("3")).GetProperty("data").GetProperty("group"), "group_id"));
        Assert.Equal(4, Int((await Read("4")).GetProperty("data").GetProperty("group"), "group_id"));
    }

    [Fact]
    public async Task A_name_that_isnt_one_group_is_an_error_with_the_names()
    {
        var several = await Read("s");
        Assert.Equal("error", Text(several, "status"));
        Assert.Contains("3 port groups match", several.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("Cameras", several.GetRawText(), StringComparison.Ordinal);

        Assert.Contains("No port group matches", (await Read("transit")).GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_groups_and_no_ports_are_none()
    {
        Assert.Equal("The group has no ports this account can see.", Text(await Read("Spare"), "summary"));

        _nms.Transport.Fails("port_groups", HttpStatusCode.NotFound, "No port groups found");
        var root = await Read();
        Assert.Equal("No port groups.", Text(root, "summary"));
        Assert.Empty(List(root.GetProperty("data"), "groups"));
        Assert.Contains("has no port groups", (await Read("Uplinks")).GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refused_list_or_group_is_an_error()
    {
        _nms.Transport.Fails("port_groups/3?full=1", HttpStatusCode.Forbidden);
        Assert.Equal("error", Text(await Read("Uplinks"), "status"));

        _nms.Transport.Fails("port_groups", HttpStatusCode.Forbidden);
        var refused = await Read();
        Assert.Equal("error", Text(refused, "status"));
        Assert.False(refused.TryGetProperty("data", out _));
    }

    [Fact]
    public async Task A_group_whose_ports_are_refused_isnt_shown_as_empty()
    {
        _nms.Transport.Fails("port_groups/3", HttpStatusCode.Forbidden);

        var data = (await Read()).GetProperty("data");

        Assert.False(List(data, "groups")[3].TryGetProperty("ports", out _));
        Assert.Equal(("ports in 1 group", "denied"), (Text(Assert.Single(List(data, "unavailable")), "source"), Text(List(data, "unavailable")[0], "reason")));
    }

    [Fact]
    public async Task Ports_that_cant_be_read_leave_the_counts_and_no_traffic()
    {
        _nms.Transport.Fails("ports", HttpStatusCode.Forbidden);

        var root = await Read();

        var cameras = List(root.GetProperty("data"), "groups")[1];
        Assert.Equal(2, Int(cameras, "ports"));
        Assert.False(cameras.TryGetProperty("ports_down", out _));
        Assert.False(cameras.TryGetProperty("in_mbps", out _));
        Assert.EndsWith("Couldn't read: port traffic and state.", Text(root, "summary"), StringComparison.Ordinal);
    }

    /// <summary>A port goes on saying it's up once its device has stopped answering, so without the devices "none down" isn't known.</summary>
    [Fact]
    public async Task Ports_on_a_down_device_arent_called_fine_when_the_devices_cant_be_read()
    {
        const string Caveat = "Couldn't read: device list. Devices that are down or disabled couldn't be checked, so more ports may be down and the traffic may include old readings.";
        _nms.Transport.Fails("devices", HttpStatusCode.Forbidden)
            .On("port_groups/3?full=1", """{"status":"ok","ports":[{"port_id":249,"device_id":2,"ifName":"49","ifAdminStatus":"up","ifOperStatus":"up","ifInOctets_rate":25000000,"ifOutOctets_rate":0}]}""");

        var one = Text(await Read("Uplinks"), "summary")!;
        Assert.Contains("None report being down.", one, StringComparison.Ordinal);
        Assert.DoesNotContain("None are down", one, StringComparison.Ordinal);
        Assert.EndsWith(Caveat, one, StringComparison.Ordinal);
        Assert.EndsWith(Caveat, Text(await Read(), "summary"), StringComparison.Ordinal);
    }

    /// <summary>A port added in the last minute isn't in the shared list yet, which isn't the same as one carrying nothing.</summary>
    [Fact]
    public async Task A_group_of_ports_that_arent_in_the_list_has_no_totals()
    {
        _nms.Transport.On("port_groups/4", Ids(998, 999));

        var cameras = List((await Read()).GetProperty("data"), "groups")[1];

        Assert.Equal((2, 2), (Int(cameras, "ports"), Int(cameras, "state_unknown")));
        Assert.All(new[] { "ports_down", "in_mbps", "devices" }, p => Assert.False(cameras.TryGetProperty(p, out _)));
    }

    [Fact]
    public async Task Too_long_an_answer_is_a_shorter_page_not_a_cut_one()
    {
        var ports = Enumerable.Range(1, 200).Select(i => new { port_id = i, device_id = 1, ifName = $"1/1/{i}", ifAlias = new string('x', 200), ifAdminStatus = "up", ifOperStatus = "up" });
        _nms.Transport.On("port_groups/3?full=1", JsonSerializer.Serialize(new { status = "ok", ports }));

        var root = await Read("Uplinks", limit: 100);

        Assert.False(root.TryGetProperty("truncated", out _));
        var data = root.GetProperty("data");
        Assert.InRange(List(data, "ports").Count, 1, 99);
        Assert.Equal(List(data, "ports").Count, Int(data.GetProperty("page"), "next_offset"));
        Assert.Equal(200, Int(data.GetProperty("group"), "ports"));
    }

    [Fact]
    public async Task What_LibreNMS_says_goes_through_the_redactor()
    {
        _nms.Transport.On("port_groups", """{"status":"ok","groups":[{"id":3,"name":"password hunter2secret","desc":"password hunter2secret"},{"id":4,"name":"password hunter3secret","desc":""}]}""")
            .On("port_groups/3?full=1", """{"status":"ok","ports":[{"port_id":1,"device_id":1,"ifName":"password hunter2secret","ifAlias":"x password hunter2secret","ifAdminStatus":"up","ifOperStatus":"up"}]}""");

        foreach (var root in new[] { await Read(), await Read("hunter2"), await Read("password") })
        {
            Assert.DoesNotContain("hunter2secret", root.GetRawText(), StringComparison.Ordinal);
        }
    }

    private static string Ids(params int[] ids) => JsonSerializer.Serialize(new { status = "ok", ports = ids.Select(id => new { port_id = id }) });

    private async Task<JsonElement> Read(string? group = null, int offset = 0, int limit = 25)
        => FakeLibreNms.Parse(await new PortGroupTools(_nms.Client, _nms.Fleet, _nms.Directory, _nms.Runner).PortGroups(group, offset, limit, CancellationToken.None));

    private static List<JsonElement> List(JsonElement data, string name) => data.GetProperty(name).EnumerateArray().ToList();

    private static int Int(JsonElement element, string property) => element.GetProperty(property).GetInt32();

    private static double Number(JsonElement element, string property) => element.GetProperty(property).GetDouble();

    private static string? Text(JsonElement element, string property) => element.TryGetProperty(property, out var value) ? value.GetString() : null;
}
