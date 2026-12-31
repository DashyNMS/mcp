using System.Net;
using System.Text.Json;
using DashyNMS.Agent.Tools;

namespace DashyNMS.Agent.Tests;

/// <summary>routing_overview (#43), over responses shaped like LibreNMS 26.12's.</summary>
public sealed class RoutingToolsTests
{
    private readonly FakeLibreNms _nms = new();

    public RoutingToolsTests() => _nms.Transport
        .On("devices", """
            {"status":"ok","devices":[
              {"device_id":1,"hostname":"core-sw1.example.net","ip":"192.0.2.1","status":1,"disabled":0},
              {"device_id":2,"hostname":"branch-rtr1.example.net","ip":"192.0.2.2","status":0,"disabled":0},
              {"device_id":3,"hostname":"old-rtr1.example.net","ip":"192.0.2.3","status":0,"disabled":1},
              {"device_id":4,"hostname":"edge-rtr1.example.net","ip":"192.0.2.4","status":1,"disabled":0}
            ]}
            """)
        .On("bgp", """
            {"status":"ok","bgp_sessions":[
              {"bgpPeer_id":1,"device_id":1,"bgpPeerIdentifier":"198.51.100.1","bgpPeerRemoteAs":64500,"astext":"EXAMPLE","bgpPeerDescr":"Transit","bgpLocalAddr":"198.51.100.2","bgpPeerState":"established","bgpPeerAdminStatus":"start","bgpPeerFsmEstablishedTime":864000,"vrf_id":7},
              {"bgpPeer_id":2,"device_id":1,"bgpPeerIdentifier":"198.51.100.5","bgpPeerRemoteAs":64501,"bgpPeerState":"idle","bgpPeerAdminStatus":"stop","bgpPeerFsmEstablishedTime":0},
              {"bgpPeer_id":3,"device_id":2,"bgpPeerIdentifier":"198.51.100.9","bgpPeerRemoteAs":64502,"bgpPeerState":"established","bgpPeerAdminStatus":"start","bgpPeerFsmEstablishedTime":864000},
              {"bgpPeer_id":4,"device_id":4,"bgpPeerIdentifier":"2001:0db8:0000:0000:0000:0000:0000:0001","bgpPeerRemoteAs":64503,"bgpPeerState":"established","bgpPeerAdminStatus":"start","bgpPeerFsmEstablishedTime":600},
              {"bgpPeer_id":5,"device_id":4,"bgpPeerIdentifier":"198.51.100.17","bgpPeerRemoteAs":64504,"bgpPeerState":"active","bgpPeerAdminStatus":"start","bgpPeerFsmEstablishedTime":0,"bgpPeerLastErrorText":"Hold Timer Expired"},
              {"bgpPeer_id":6,"device_id":3,"bgpPeerIdentifier":"198.51.100.21","bgpPeerRemoteAs":64505,"bgpPeerState":"idle","bgpPeerAdminStatus":"start"}
            ]}
            """)
        .On("ospf", """
            {"status":"ok","ospf_neighbours":[
              {"id":1,"device_id":1,"port_id":101,"ospfNbrIpAddr":"192.0.2.4","ospfNbrRtrId":"192.0.2.4","ospfNbrState":"full"},
              {"id":2,"device_id":4,"port_id":107,"ospfNbrIpAddr":"192.0.2.1","ospfNbrRtrId":"192.0.2.1","ospfNbrState":"exchangeStart"},
              {"id":3,"device_id":1,"port_id":101,"ospfNbrIpAddr":"192.0.2.9","ospfNbrRtrId":"192.0.2.9","ospfNbrState":"twoWay"},
              {"id":4,"device_id":2,"port_id":null,"ospfNbrIpAddr":"192.0.2.1","ospfNbrRtrId":"192.0.2.1","ospfNbrState":"init"}
            ]}
            """)
        .On("ospfv3", """
            {"status":"ok","ospfv3_neighbours":[
              {"id":1,"device_id":4,"port_id":107,"router_id":"192.0.2.1","ospfv3NbrAddress":"fe80:0000:0000:0000:0000:0000:0000:0001","ospfv3NbrState":"down"}
            ]}
            """)
        .On("routing/vrf", """
            {"status":"ok","vrfs":[
              {"vrf_id":7,"vrf_name":"GUEST","bgpLocalAs":65001,"mplsVpnVrfRouteDistinguisher":"65001:20","mplsVpnVrfDescription":"Guest","device_id":1}
            ]}
            """)
        .On("ports", """{"status":"ok","ports":[{"port_id":107,"device_id":4,"ifName":"xe-0/0/1"}]}""");

    [Fact]
    public async Task Problem_sessions_come_first_and_deliberate_ones_last()
    {
        var root = await Read();

        var data = root.GetProperty("data");
        var sessions = data.GetProperty("bgp_sessions").EnumerateArray().ToList();
        Assert.Equal(
            new[] { ("198.51.100.17", "down"), ("2001:db8::1", "recently_reset"), ("198.51.100.9", "device_down"), ("198.51.100.1", "ok"), ("198.51.100.5", "shut_down") },
            sessions.Select(s => (Text(s, "peer")!, Text(s, "condition")!)));
        Assert.Equal((64504, "active", "Hold Timer Expired"), (sessions[0].GetProperty("remote_as").GetInt32(), Text(sessions[0], "state"), Text(sessions[0], "last_error")));
        Assert.Equal(600, sessions[1].GetProperty("established_seconds").GetInt32());
        Assert.Equal(("GUEST", "Transit", "EXAMPLE"), (Text(sessions[3], "vrf"), Text(sessions[3], "description"), Text(sessions[3], "remote_as_name")));
        Assert.Equal("edge-rtr1.example.net", Text(sessions[0].GetProperty("device"), "hostname"));

        // The disabled device's session is neither listed nor counted.
        Assert.Equal("{\"total\":5,\"down\":1,\"recently_reset\":1,\"device_down\":1,\"ok\":1,\"shut_down\":1}", data.GetProperty("totals").GetProperty("bgp").GetRawText().Replace(" ", "", StringComparison.Ordinal).ReplaceLineEndings(""));
        Assert.StartsWith("5 BGP sessions: 1 down, 1 up for less than an hour, 1 on devices that are down, 1 ok, 1 shut down on purpose. 5 OSPF neighbours: 1 down, 1 not full, 1 on devices that are down, 2 ok. 1 VRF.", Text(root, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_neighbours_that_arent_full_are_listed_with_their_port()
    {
        var data = (await Read()).GetProperty("data");

        Assert.Equal(
            new (int, string, string, string?)[] { (3, "fe80::1", "down", "xe-0/0/1"), (2, "192.0.2.1", "not_full", "xe-0/0/1"), (2, "192.0.2.1", "device_down", null) },
            data.GetProperty("ospf_neighbours").EnumerateArray().Select(n => (n.GetProperty("version").GetInt32(), Text(n, "address")!, Text(n, "condition")!, Text(n, "port"))));
        var vrf = Assert.Single(data.GetProperty("vrfs").EnumerateArray());
        Assert.Equal(("GUEST", "65001:20", 65001), (Text(vrf, "name"), Text(vrf, "route_distinguisher"), vrf.GetProperty("local_as").GetInt32()));
        Assert.False(data.TryGetProperty("pages", out _));
        Assert.False(data.TryGetProperty("unavailable", out _));
    }

    [Fact]
    public async Task Only_problems_leaves_out_the_rest_but_still_counts_it()
    {
        var data = (await Read(onlyProblems: true)).GetProperty("data");

        Assert.Equal(new[] { "down", "recently_reset" }, data.GetProperty("bgp_sessions").EnumerateArray().Select(s => Text(s, "condition")!));
        Assert.Equal(new[] { "down", "not_full" }, data.GetProperty("ospf_neighbours").EnumerateArray().Select(n => Text(n, "condition")!));
        Assert.False(data.TryGetProperty("vrfs", out _));
        Assert.Equal(5, data.GetProperty("totals").GetProperty("bgp").GetProperty("total").GetInt32());
        Assert.Equal(1, data.GetProperty("totals").GetProperty("vrfs").GetInt32());
    }

    [Fact]
    public async Task Each_list_pages_with_the_same_offset()
    {
        var first = await Read(limit: 2);
        var page = first.GetProperty("data").GetProperty("pages").GetProperty("bgp_sessions");
        Assert.Equal((5, 2), (page.GetProperty("total").GetInt32(), page.GetProperty("next_offset").GetInt32()));
        Assert.Contains("pass offset 2", Text(first, "summary"), StringComparison.Ordinal);

        var last = (await Read(offset: 4, limit: 2)).GetProperty("data");
        Assert.Equal("shut_down", Text(Assert.Single(last.GetProperty("bgp_sessions").EnumerateArray()), "condition"));
        Assert.Empty(last.GetProperty("vrfs").EnumerateArray());
    }

    [Fact]
    public async Task Too_long_an_answer_is_a_shorter_page_not_a_cut_one()
    {
        var rows = string.Join(',', Enumerable.Range(1, 100).Select(i =>
            $$"""{"bgpPeer_id":{{i}},"device_id":1,"bgpPeerIdentifier":"198.51.100.{{i}}","bgpPeerRemoteAs":{{64000 + i}},"bgpPeerDescr":"{{new string('x', 200)}}","bgpPeerState":"established","bgpPeerAdminStatus":"start","bgpPeerFsmEstablishedTime":864000}"""));
        _nms.Transport.On("bgp", $$"""{"status":"ok","bgp_sessions":[{{rows}}]}""");

        var root = await Read(limit: 100);

        Assert.False(root.TryGetProperty("truncated", out _));
        var shown = root.GetProperty("data").GetProperty("bgp_sessions").GetArrayLength();
        Assert.InRange(shown, 1, 99);
        Assert.Equal(shown, root.GetProperty("data").GetProperty("pages").GetProperty("bgp_sessions").GetProperty("next_offset").GetInt32());

        // Read once, however many times it was shortened.
        Assert.Single(_nms.Transport.Requests, r => r.StartsWith("bgp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_row_too_long_for_any_page_is_an_error_not_a_page_without_it()
    {
        _nms.Transport.On("bgp", $$"""
            {"status":"ok","bgp_sessions":[{"bgpPeer_id":1,"device_id":1,"bgpPeerIdentifier":"198.51.100.1","bgpPeerRemoteAs":64500,"bgpPeerDescr":"{{new string('x', 200_000)}}","bgpPeerState":"idle","bgpPeerAdminStatus":"start"}]}
            """);

        var root = await Read(limit: 1);

        Assert.False(root.TryGetProperty("data", out _));
        Assert.Contains("MCP_MAX_RESULT_BYTES", root.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_part_that_cant_be_read_isnt_none()
    {
        _nms.Transport.Fails("bgp", HttpStatusCode.Forbidden).Fails("ospfv3", HttpStatusCode.NotFound);

        var root = await Read();

        var data = root.GetProperty("data");
        Assert.False(data.TryGetProperty("bgp_sessions", out _));
        Assert.False(data.GetProperty("totals").TryGetProperty("bgp", out _));
        Assert.Equal(4, data.GetProperty("totals").GetProperty("ospf").GetProperty("total").GetInt32());
        Assert.Equal(new[] { ("bgp", "denied"), ("ospfv3", "failed") }, data.GetProperty("unavailable").EnumerateArray().Select(u => (Text(u, "source")!, Text(u, "reason")!)));
        Assert.Contains("Couldn't read: bgp, ospfv3, so the OSPF counts are incomplete.", Text(root, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_kind_of_OSPF_failing_and_the_other_empty_isnt_none()
    {
        _nms.Transport.Fails("ospf", HttpStatusCode.InternalServerError).On("ospfv3", """{"status":"ok","ospfv3_neighbours":[]}""");

        var root = await Read();

        Assert.False(root.GetProperty("data").TryGetProperty("ospf_neighbours", out _));
        Assert.False(root.GetProperty("data").GetProperty("totals").TryGetProperty("ospf", out _));
        Assert.DoesNotContain("OSPF neighbour", Text(root, "summary"), StringComparison.Ordinal);
        Assert.EndsWith("Couldn't read: ospf.", Text(root, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_routing_at_all_is_none_and_reads_no_ports()
    {
        _nms.Transport.On("bgp", """{"status":"ok","bgp_sessions":[]}""").On("ospf", """{"status":"ok","ospf_neighbours":[]}""")
            .On("ospfv3", """{"status":"ok","ospfv3_neighbours":[]}""").On("routing/vrf", """{"status":"ok","vrfs":[]}""");

        var root = await Read();

        Assert.Equal("0 BGP sessions. 0 OSPF neighbours. 0 VRFs.", Text(root, "summary"));
        Assert.Empty(root.GetProperty("data").GetProperty("bgp_sessions").EnumerateArray());
        Assert.DoesNotContain(_nms.Transport.Requests, r => r.StartsWith("ports", StringComparison.Ordinal));
    }

    [Fact]
    public async Task What_the_network_says_goes_through_the_redactor()
    {
        _nms.Transport.On("bgp", """
            {"status":"ok","bgp_sessions":[{"bgpPeer_id":1,"device_id":1,"bgpPeerIdentifier":"198.51.100.1","bgpPeerRemoteAs":64500,"bgpPeerDescr":"password hunter2secret","bgpPeerState":"idle","bgpPeerAdminStatus":"start"}]}
            """);

        Assert.DoesNotContain("hunter2secret", (await Read()).GetRawText(), StringComparison.Ordinal);
    }

    private async Task<JsonElement> Read(bool onlyProblems = false, int offset = 0, int limit = 25)
        => FakeLibreNms.Parse(await new RoutingTools(_nms.Client, _nms.Fleet, _nms.Directory, _nms.Runner)
            .RoutingOverview(onlyProblems, offset, limit, CancellationToken.None));

    private static string? Text(JsonElement element, string property) => element.TryGetProperty(property, out var value) ? value.GetString() : null;
}
