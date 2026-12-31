using System.Globalization;
using System.Net;
using System.Text.Json;
using DashyNMS.Agent.Tools;

namespace DashyNMS.Agent.Tests;

/// <summary>
/// poller_status (#44), over responses shaped like LibreNMS 26.12's. Core judges silence against the
/// real clock, so the pollers' times here are relative to it.
/// </summary>
public sealed class PollerToolsTests
{
    private readonly FakeLibreNms _nms = new();

    public PollerToolsTests() => _nms.Transport
        .On("devices", """
            {"status":"ok","devices":[
              {"device_id":1,"hostname":"core-sw1.example.net","ip":"192.0.2.1","status":1,"disabled":0},
              {"device_id":2,"hostname":"branch-rtr1.example.net","ip":"192.0.2.2","status":0,"disabled":0},
              {"device_id":3,"hostname":"dc-sw1.example.net","ip":"192.0.2.3","status":1,"disabled":0},
              {"device_id":4,"hostname":"new-sw1.example.net","ip":"192.0.2.4","status":1,"disabled":0}
            ]}
            """)
        .On("pollers", Cluster(
            Node(1, "poller-a", "0", minutesAgo: 1, workerSeconds: 1200),
            Node(2, "poller-b", "2", minutesAgo: 1, workerSeconds: 5000),
            Node(3, "poller-c", "3", minutesAgo: 40, workerSeconds: 10)))
        .On("poller_group", """{"status":"ok","get_poller_group":[{"id":2,"group_name":"Data centre","descr":""},{"id":3,"group_name":"Branches","descr":""}]}""")
        .On("pollers/log", Log(
            ("core-sw1.example.net", "2026-10-17 09:58:00", 2.5, 0, "General"), ("DC-SW1.example.net", "2026-10-17 09:30:00", 48.2, 2, "Data centre"),
            ("branch-rtr1.example.net", "2026-10-16 09:00:00", 3, 3, "Branches"), ("new-sw1.example.net", null, 0, 0, "General")))
        .On("pollers/log?unpolled=1", Log(
            ("DC-SW1.example.net", "2026-10-17 09:30:00", 48.2, 2, "Data centre"), ("branch-rtr1.example.net", "2026-10-16 09:00:00", 3, 3, "Branches")));

    [Fact]
    public async Task Pollers_that_have_gone_silent_come_first_then_overloaded_ones()
    {
        var root = await Read();

        var data = root.GetProperty("data");
        var pollers = List(data, "pollers");
        Assert.Equal(new[] { ("poller-c", "not_reporting"), ("poller-b", "overloaded"), ("poller-a", "ok") }, pollers.Select(p => (Text(p, "name")!, Text(p, "condition")!)));
        Assert.Equal("Data centre", Assert.Single(pollers[1].GetProperty("groups").EnumerateArray()).GetString());
        Assert.Equal((104.2, 50, 3, 300), (pollers[1].GetProperty("load_percent").GetDouble(), pollers[1].GetProperty("devices").GetInt32(),
            pollers[1].GetProperty("pending").GetInt32(), pollers[1].GetProperty("interval_seconds").GetInt32()));
        Assert.False(data.GetProperty("keeping_up").GetBoolean());
        Assert.Equal(
            "Polling isn't keeping up. 3 pollers: 1 not reporting, 1 overloaded, 1 ok. No reporting poller serves 1 poller group. " +
            "4 devices: 1 overdue a poll, 1 never polled, 1 not polled because they're down, 1 polled on time.", Text(root, "summary"));
    }

    [Fact]
    public async Task Each_group_says_who_serves_it_and_whether_its_devices_are_late()
    {
        var groups = List((await Read()).GetProperty("data"), "poller_groups");

        Assert.Equal(
            new[] { ("Branches", "not_served", "poller-c", 0), ("Data centre", "behind", "poller-b", 1), ("General", "ok", "poller-a", 0) },
            groups.Select(g => (Text(g, "name")!, Text(g, "condition")!, g.GetProperty("pollers")[0].GetString()!, g.GetProperty("overdue").GetInt32())));
        Assert.Equal(1, groups[2].GetProperty("never_polled").GetInt32());
    }

    [Fact]
    public async Task A_device_thats_down_isnt_the_pollers_fault()
    {
        var devices = List((await Read()).GetProperty("data"), "overdue_devices");

        Assert.Equal(
            new[] { ("dc-sw1.example.net", "overdue"), ("new-sw1.example.net", "never_polled"), ("branch-rtr1.example.net", "device_down") },
            devices.Select(d => (Text(d.GetProperty("device"), "hostname")!, Text(d, "condition")!)));
        Assert.Equal(new DateTime(2026, 10, 17, 9, 30, 0, DateTimeKind.Utc), devices[0].GetProperty("last_polled").GetDateTime().ToUniversalTime());
        Assert.Equal(48.2, devices[0].GetProperty("poll_seconds").GetDouble());

        // LibreNMS sends nought seconds for one it has never polled, which isn't a time taken.
        Assert.False(devices[1].TryGetProperty("poll_seconds", out _));
    }

    [Fact]
    public async Task Down_devices_alone_dont_stop_polling_keeping_up()
    {
        _nms.Transport.On("pollers", Cluster(Node(1, "poller-a", "0,2,3", 1, 100)))
            .On("pollers/log?unpolled=1", Log(("branch-rtr1.example.net", "2026-10-16 09:00:00", 3, 3, "Branches")));

        var root = await Read();

        Assert.True(root.GetProperty("data").GetProperty("keeping_up").GetBoolean());
        Assert.StartsWith("Polling is keeping up. 1 poller: 1 ok. 4 devices:", Text(root, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_silent_poller_whose_group_another_serves_is_shown_without_failing_the_lot()
    {
        _nms.Transport.On("pollers", Cluster(Node(1, "poller-a", "0,2,3", 1, 100), Node(2, "poller-old", "0", 9000, 100))).On("pollers/log?unpolled=1", Log());

        var data = (await Read()).GetProperty("data");

        Assert.True(data.GetProperty("keeping_up").GetBoolean());
        Assert.Equal("not_reporting", Text(List(data, "pollers")[0], "condition"));
        Assert.All(List(data, "poller_groups"), g => Assert.Equal("ok", Text(g, "condition")));
    }

    [Theory]
    [InlineData(120.5, "ok", true)]
    [InlineData(310, "overloaded", false)]
    public async Task A_plain_poller_is_judged_on_its_last_run_and_never_given_groups(double seconds, string condition, bool keepingUp)
    {
        var last = DateTime.UtcNow.AddMinutes(-2).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        _nms.Transport.On("pollers", $$"""
            {"status":"ok","pollers":[{"id":1,"poller_name":"nms.example.net","last_polled":"{{last}}","devices":50,"time_taken":{{seconds.ToString(CultureInfo.InvariantCulture)}},"poller_details":null}],"count":1}
            """).On("pollers/log?unpolled=1", Log());

        var data = (await Read()).GetProperty("data");

        var poller = Assert.Single(List(data, "pollers"));
        Assert.Equal(new[] { "name", "condition", "last_contact", "devices", "run_seconds" }, poller.EnumerateObject().Select(p => p.Name));
        Assert.Equal((condition, 50, seconds), (Text(poller, "condition"), poller.GetProperty("devices").GetInt32(), poller.GetProperty("run_seconds").GetDouble()));
        Assert.Equal(keepingUp, data.GetProperty("keeping_up").GetBoolean());
        Assert.All(List(data, "poller_groups"), g =>
        {
            Assert.Equal("ok", Text(g, "condition"));
            Assert.False(g.TryGetProperty("pollers", out _));
        });
    }

    [Fact]
    public async Task Every_poller_silent_isnt_keeping_up_even_before_devices_are_overdue()
    {
        _nms.Transport.On("pollers", """{"status":"ok","pollers":[{"id":1,"poller_name":"nms.example.net","last_polled":"2026-10-17 09:00:00","devices":50,"time_taken":12}]}""")
            .On("pollers/log?unpolled=1", Log());

        Assert.False((await Read()).GetProperty("data").GetProperty("keeping_up").GetBoolean());
    }

    [Fact]
    public async Task A_refused_poller_list_leaves_the_rest_and_no_verdict()
    {
        _nms.Transport.Fails("pollers", HttpStatusCode.Forbidden).Fails("poller_group", HttpStatusCode.Forbidden).On("pollers/log?unpolled=1", Log());

        var root = await Read();

        var data = root.GetProperty("data");
        Assert.False(data.TryGetProperty("pollers", out _));
        Assert.False(data.TryGetProperty("keeping_up", out _));
        Assert.False(data.GetProperty("totals").TryGetProperty("pollers", out _));
        Assert.Equal(new[] { ("pollers", "denied"), ("poller group names", "denied") }, List(data, "unavailable").Select(u => (Text(u, "source")!, Text(u, "reason")!)));

        // The log names the groups its devices are in.
        Assert.Equal(new[] { "Branches", "Data centre", "General" }, List(data, "poller_groups").Select(g => Text(g, "name")));
        Assert.StartsWith("Whether polling is keeping up isn't certain", Text(root, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_the_overdue_list_nothing_is_passed_off_as_on_time()
    {
        _nms.Transport.On("pollers", Cluster(Node(1, "poller-a", "0,2,3", 1, 100))).Fails("pollers/log?unpolled=1", HttpStatusCode.Forbidden);

        var data = (await Read()).GetProperty("data");

        Assert.False(data.TryGetProperty("overdue_devices", out _));
        Assert.False(data.GetProperty("totals").TryGetProperty("devices", out _));
        Assert.False(data.TryGetProperty("keeping_up", out _));
        Assert.Single(List(data, "pollers"));
    }

    [Fact]
    public async Task Without_the_full_log_the_known_overdue_devices_still_count()
    {
        _nms.Transport.On("pollers", Cluster(Node(1, "poller-a", "0,2,3", 1, 100))).Fails("pollers/log", HttpStatusCode.Forbidden);

        var root = await Read();

        var data = root.GetProperty("data");
        Assert.False(data.GetProperty("keeping_up").GetBoolean());
        Assert.Equal(new[] { "overdue", "device_down" }, List(data, "overdue_devices").Select(d => Text(d, "condition")));
        Assert.False(data.GetProperty("totals").TryGetProperty("devices", out _));
        Assert.Contains("1 device overdue a poll.", Text(root, "summary"), StringComparison.Ordinal);
        Assert.All(List(data, "poller_groups"), g => Assert.False(g.TryGetProperty("never_polled", out _)));
    }

    [Fact]
    public async Task A_refused_device_list_leaves_the_pollers_and_assumes_no_device_is_up()
    {
        _nms.Transport.On("pollers", Cluster(Node(1, "poller-a", "0,2,3", 1, 100))).Fails("devices", HttpStatusCode.Forbidden);

        var root = await Read();

        var data = root.GetProperty("data");
        Assert.Single(List(data, "pollers"));
        Assert.Equal(("device list", "denied"), (Text(Assert.Single(List(data, "unavailable")), "source"), Text(List(data, "unavailable")[0], "reason")));
        Assert.Equal(new[] { "status_unknown", "status_unknown", "never_polled" }, List(data, "overdue_devices").Select(d => Text(d, "condition")));
        Assert.False(data.TryGetProperty("keeping_up", out _));
        Assert.Contains("2 overdue that may be down", Text(root, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Nothing_readable_is_an_error()
    {
        foreach (var path in new[] { "devices", "pollers", "poller_group", "pollers/log", "pollers/log?unpolled=1" })
        {
            _nms.Transport.Fails(path, HttpStatusCode.Forbidden);
        }

        Assert.False((await Read()).TryGetProperty("data", out _));
    }

    [Fact]
    public async Task A_group_whose_devices_cant_be_counted_isnt_said_to_be_unserved()
    {
        _nms.Transport.On("pollers", Cluster(Node(1, "poller-a", "2", 1, 100))).Fails("pollers/log", HttpStatusCode.Forbidden).Fails("pollers/log?unpolled=1", HttpStatusCode.Forbidden);

        var root = await Read();

        Assert.All(List(root.GetProperty("data"), "poller_groups"), g => Assert.False(g.TryGetProperty("condition", out _)));
        Assert.False(root.GetProperty("data").TryGetProperty("keeping_up", out _));
        Assert.DoesNotContain("No reporting poller", Text(root, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_older_LibreNMS_says_what_it_needs()
    {
        _nms.Transport.Fails("pollers", HttpStatusCode.NotFound).Fails("pollers/log", HttpStatusCode.NotFound).Fails("pollers/log?unpolled=1", HttpStatusCode.NotFound);

        var unavailable = List((await Read()).GetProperty("data"), "unavailable");

        Assert.Equal(3, unavailable.Count);
        Assert.All(unavailable, u => Assert.Contains("26.4 or later", Text(u, "message"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Too_long_an_answer_is_a_shorter_page_not_a_cut_one()
    {
        var late = Enumerable.Range(1, 200).Select(i => ($"sw{i:000}.{new string('x', 60)}.example.net", (string?)"2026-10-17 09:30:00", 1d, 0, "General")).ToArray();
        _nms.Transport.On("pollers/log", Log(late)).On("pollers/log?unpolled=1", Log(late));

        var root = await Read(limit: 100);

        Assert.False(root.TryGetProperty("truncated", out _));
        var devices = List(root.GetProperty("data"), "overdue_devices");
        Assert.Equal(devices.Count, root.GetProperty("data").GetProperty("pages").GetProperty("overdue_devices").GetProperty("next_offset").GetInt32());

        // Not in the device list, so its name is all there is.
        Assert.False(devices[0].TryGetProperty("device", out _));
        Assert.StartsWith("sw001.", Text(devices[0], "hostname"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_LibreNMS_says_goes_through_the_redactor()
    {
        _nms.Transport.On("pollers", Cluster(Node(1, "password hunter2secret", "0", 1, 100)));

        Assert.DoesNotContain("hunter2secret", (await Read()).GetRawText(), StringComparison.Ordinal);
    }

    private static string Cluster(params string[] nodes) => $$"""{"status":"ok","pollers":[{{string.Join(',', nodes)}}],"count":{{nodes.Length}}}""";

    private static string Node(int id, string name, string groups, int minutesAgo, int workerSeconds) => $$"""
        {"id":{{id}},"node_id":"node-{{id}}.example.net","poller_name":"{{name}}","poller_version":"librenms-service","poller_groups":"{{groups}}",
         "last_report":"{{DateTime.UtcNow.AddMinutes(-minutesAgo).ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture)}}","master":{{(id == 1 ? 1 : 0)}},"poller_frequency":null,
         "stats":[{"id":{{id}},"parent_poller":{{id}},"poller_type":"poller","depth":3,"devices":50,"worker_seconds":{{workerSeconds}},"workers":16,"frequency":300}]}
        """;

    private static string Log(params (string Host, string? Last, double Taken, int Group, string GroupName)[] rows)
        => JsonSerializer.Serialize(new
        {
            status = "ok",
            log = rows.Select(r => new { hostname = r.Host, display_name = (string?)null, last_polled = r.Last, last_polled_timetaken = r.Taken, poller_group = r.GroupName, poller_group_id = r.Group }),
        });

    private async Task<JsonElement> Read(int offset = 0, int limit = 25)
        => FakeLibreNms.Parse(await new PollerTools(_nms.Client, _nms.Directory, _nms.Runner).PollerStatus(offset, limit, CancellationToken.None));

    private static List<JsonElement> List(JsonElement data, string name) => data.GetProperty(name).EnumerateArray().ToList();

    private static string? Text(JsonElement element, string property) => element.TryGetProperty(property, out var value) ? value.GetString() : null;
}
