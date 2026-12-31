using System.Net;
using System.Text.Json;
using DashyNMS.Agent.Tools;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Tests;

/// <summary>wireless_overview (#44), over responses shaped like LibreNMS 26.12's.</summary>
public sealed class WirelessToolsTests
{
    private const string None = """{"status":"error","message":"No wireless sensors found"}""";

    private readonly FakeLibreNms _nms = new(new AgentOptions { SensorSweepBudget = TimeSpan.FromSeconds(20) });

    public WirelessToolsTests() => _nms.Transport
        .On("devices", """
            {"status":"ok","devices":[
              {"device_id":1,"hostname":"core-sw1.example.net","ip":"192.0.2.1","os":"ios","type":"network","status":1,"disabled":0},
              {"device_id":2,"hostname":"wlc1.example.net","ip":"192.0.2.2","os":"arubaos","type":"wireless","status":1,"disabled":0},
              {"device_id":3,"hostname":"link-a.example.net","ip":"192.0.2.3","os":"airos","type":"network","status":1,"disabled":0},
              {"device_id":4,"hostname":"link-b.example.net","ip":"192.0.2.4","os":"airos","type":"network","status":1,"disabled":0},
              {"device_id":5,"hostname":"link-c.example.net","ip":"192.0.2.5","os":"airos","type":"network","status":0,"disabled":0,"ignore":1},
              {"device_id":6,"hostname":"link-old.example.net","ip":"192.0.2.6","os":"airos","type":"network","status":0,"disabled":1},
              {"device_id":7,"hostname":"core-sw2.example.net","ip":"192.0.2.7","os":"ios","type":"network","status":1,"disabled":0},
              {"device_id":8,"hostname":"ap-lobby.example.net","ip":"192.0.2.8","os":"airos","type":"wireless","status":1,"disabled":0}
            ]}
            """)
        .FailsWith("devices/1/wireless-sensors", NoSensors())
        .On("devices/2/wireless-sensors", """
            {"status":"ok","wireless_sensors":[
              {"sensor_id":1,"sensor_deleted":0,"sensor_class":"ap-count","device_id":2,"sensor_index":"0","sensor_descr":"Connected APs","sensor_current":29,"sensor_limit":null,"sensor_limit_low":25},
              {"sensor_id":2,"sensor_deleted":0,"sensor_class":"clients","device_id":2,"sensor_index":"1","sensor_descr":"Clients: Staff","sensor_current":98},
              {"sensor_id":3,"sensor_deleted":0,"sensor_class":"clients","device_id":2,"sensor_index":"2","sensor_descr":"Clients: Guest","sensor_current":33},
              {"sensor_id":4,"sensor_deleted":1,"sensor_class":"clients","device_id":2,"sensor_index":"3","sensor_descr":"Clients: Gone","sensor_current":500}
            ]}
            """)
        .On("devices/3/wireless-sensors", Link(3, -61, errors: 40))
        .On("devices/4/wireless-sensors", Link(4, -74, errors: 2))
        .On("devices/5/wireless-sensors", Link(5, -50, errors: 0))
        .On("devices/8/wireless-sensors", """
            {"status":"ok","wireless_sensors":[
              {"sensor_id":80,"sensor_deleted":0,"sensor_class":"clients","device_id":8,"sensor_index":"0","sensor_descr":"5 GHz","sensor_current":11},
              {"sensor_id":81,"sensor_deleted":0,"sensor_class":"power","device_id":8,"sensor_index":"0","sensor_descr":"5 GHz","sensor_current":-59,"sensor_limit_low":-55},
              {"sensor_id":82,"sensor_deleted":0,"sensor_class":"power","device_id":8,"sensor_index":"1","sensor_descr":"Tx power","sensor_current":-99}
            ]}
            """);

    [Fact]
    public async Task Problems_come_first_then_the_weakest_signal()
    {
        var root = await Read();

        var data = root.GetProperty("data");
        Assert.Equal(
            new (string, string, double?)[]
            {
                ("link-c.example.net", "device_down", null), ("ap-lobby.example.net", "critical", -59), ("link-b.example.net", "ok", -74),
                ("link-a.example.net", "ok", -61), ("wlc1.example.net", "ok", null),
            },
            Rows(data).Select(d => (Host(d), Text(d, "condition")!, Number(d, "signal_dbm"))));
        var limit = Assert.Single(Rows(data)[1].GetProperty("outside_limits").EnumerateArray());
        Assert.Equal(("power", "5 GHz", -59, "dBm", "critical"), (Text(limit, "type"), Text(limit, "description"), Number(limit, "value"), Text(limit, "unit"), Text(limit, "state")));

        // The deleted reading isn't in the controller's sum, nor what the link that's down last said in the total.
        Assert.Equal((29, 131), (Number(Rows(data)[4], "access_points"), Number(Rows(data)[4], "clients")));
        Assert.Equal("5 wireless devices: 1 down, 1 critical, 3 ok. Those that are up report 29 access points and 150 clients.", Text(root, "summary"));
        Assert.False(data.TryGetProperty("missing", out _));
    }

    [Fact]
    public async Task Most_errors_first_when_asked()
    {
        var data = (await Read(by: "errors")).GetProperty("data");

        Assert.Equal(new[] { "link-c", "ap-lobby", "link-a", "link-b", "wlc1" }, Rows(data).Select(d => Host(d).Split('.')[0]));
        Assert.Equal((40, 1.5), (Number(Rows(data)[2], "errors"), Number(Rows(data)[2], "error_ratio_percent")));
    }

    [Fact]
    public async Task What_a_device_thats_down_last_said_isnt_given_as_current()
    {
        var down = Rows((await Read()).GetProperty("data"))[0];

        Assert.Equal(new[] { "device", "condition" }, down.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public async Task One_device_of_each_OS_is_asked_and_the_answer_is_kept()
    {
        await Read();
        await Read(offset: 2, limit: 2);

        // Neither the second switch, whose OS has no radios, nor the disabled link.
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 8 }, Asked().Order());

        _nms.Time.Advance(TimeSpan.FromMinutes(6));
        _nms.Transport.Requests.Clear();
        await Read();
        Assert.Equal(new[] { 2, 3, 4, 5, 8 }, Asked().Order());
    }

    [Fact]
    public async Task An_OS_whose_devices_have_all_gone_down_stays_in_the_answer()
    {
        await Read();
        _nms.Transport.On("devices", """
            {"status":"ok","devices":[{"device_id":3,"hostname":"link-a.example.net","os":"airos","type":"network","status":0,"disabled":0}]}
            """);
        _nms.Time.Advance(TimeSpan.FromHours(2));

        Assert.Equal("device_down", Text(Assert.Single(Rows((await Read()).GetProperty("data"))), "condition"));
    }

    [Fact]
    public async Task Devices_that_cant_be_read_are_counted_not_dropped()
    {
        _nms.Transport.Fails("devices/2/wireless-sensors", HttpStatusCode.Forbidden).Fails("devices/4/wireless-sensors", HttpStatusCode.InternalServerError);

        var root = await Read();

        Assert.Equal((1, 1, 0), Missing(root));
        Assert.Contains("Not everything was read (1 not allowed for this account, 1 LibreNMS couldn't answer for), so those and others like them may be missing.", Text(root, "summary"), StringComparison.Ordinal);

        // Only what failed is asked again, and it's there once it answers.
        _nms.Transport.Requests.Clear();
        _nms.Transport.On("devices/4/wireless-sensors", Link(4, -74, errors: 2));
        Assert.Contains("link-b.example.net", Rows((await Read()).GetProperty("data")).Select(Host));
        Assert.Equal(new[] { 2, 4 }, Asked().Order());
    }

    [Fact]
    public async Task A_probe_that_cant_be_read_doesnt_hide_the_rest_of_its_OS()
    {
        _nms.Transport.Fails("devices/3/wireless-sensors", HttpStatusCode.InternalServerError);

        var root = await Read();

        Assert.Equal((0, 1, 0), Missing(root));
        Assert.Contains("link-b.example.net", Rows(root.GetProperty("data")).Select(Host));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.Forbidden, true)]
    public async Task One_device_failing_beside_kept_readings_isnt_LibreNMS_being_unreachable(HttpStatusCode status, bool isComplete)
    {
        _nms.Transport.Fails("devices/4/wireless-sensors", status);
        await Read();

        // Only the one that failed is asked again, so nothing else answers in this read.
        var fleet = await _nms.Directory.GetAllAsync(CancellationToken.None);
        var outcomes = SourceOutcomes.Begin();
        var read = await _nms.Wireless.ReadAsync(fleet, CancellationToken.None);

        Assert.Equal(4, read.Devices.Count);
        Assert.False(outcomes.IsUnreachable);
        Assert.Equal(isComplete, outcomes.IsComplete);
        Assert.Equal(isComplete, outcomes.WasDenied);
    }

    [Fact]
    public async Task Nothing_readable_is_an_error_not_an_empty_network()
    {
        foreach (var id in new[] { 1, 2, 3, 4, 5, 8 })
        {
            _nms.Transport.Fails($"devices/{id}/wireless-sensors", HttpStatusCode.Forbidden);
        }

        var root = await Read();

        Assert.False(root.TryGetProperty("data", out _));
        Assert.DoesNotContain("No device reports", root.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Running_out_of_time_says_so_and_carries_on_next_time()
    {
        var devices = Substitute.For<DesktopNMS.Core.Api.IDevicesApi>();
        var slow = true;
        var real = _nms.Client.Devices;
        devices.ListAsync(Arg.Any<CancellationToken>()).Returns(c => real.ListAsync(c.Arg<CancellationToken>()));
        devices.GetWirelessSensorsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(async c =>
        {
            if (slow && c.Arg<int>() is 4 or 5)
            {
                // The clock runs past the budget while this one is being asked.
                _nms.Time.Advance(TimeSpan.FromSeconds(21));
                await Task.Delay(Timeout.Infinite, c.Arg<CancellationToken>());
            }

            return await real.GetWirelessSensorsAsync(c.Arg<int>(), c.Arg<CancellationToken>());
        });
        _nms.Client.Devices.Returns(devices);

        var first = await Read();
        Assert.True(Missing(first).NotReached >= 1);
        Assert.Contains("Ask again within a few minutes to carry on from here.", Text(first, "summary"), StringComparison.Ordinal);

        slow = false;
        var second = await Read();
        Assert.Equal(5, Rows(second.GetProperty("data")).Count);
        Assert.False(second.GetProperty("data").TryGetProperty("missing", out _));
    }

    [Fact]
    public async Task No_wireless_at_all_is_none()
    {
        _nms.Transport.On("devices", """{"status":"ok","devices":[{"device_id":1,"hostname":"core-sw1.example.net","os":"ios","status":1,"disabled":0}]}""");

        var root = await Read();

        Assert.Equal("No device reports wireless readings to LibreNMS.", Text(root, "summary"));
        Assert.Empty(Rows(root.GetProperty("data")));
        Assert.False(root.GetProperty("data").GetProperty("totals").TryGetProperty("clients", out _));
    }

    [Fact]
    public async Task Pages_carry_on_where_the_last_stopped()
    {
        var first = await Read(limit: 2);
        Assert.Equal(2, first.GetProperty("data").GetProperty("page").GetProperty("next_offset").GetInt32());
        Assert.Contains("pass offset 2 for the next page", Text(first, "summary"), StringComparison.Ordinal);

        Assert.Equal("wlc1.example.net", Host(Assert.Single(Rows((await Read(offset: 4, limit: 2)).GetProperty("data")))));
    }

    [Fact]
    public async Task Too_long_an_answer_is_a_shorter_page_not_a_cut_one()
    {
        var devices = string.Join(',', Enumerable.Range(100, 100).Select(i =>
            $$"""{"device_id":{{i}},"hostname":"ap{{i}}.{{new string('x', 60)}}.example.net","ip":"192.0.2.1","os":"airos","type":"wireless","status":1,"disabled":0}"""));
        _nms.Transport.On("devices", $$"""{"status":"ok","devices":[{{devices}}]}""");
        foreach (var id in Enumerable.Range(100, 100))
        {
            _nms.Transport.On($"devices/{id}/wireless-sensors", Link(id, -60, errors: 1));
        }

        var root = await Read(limit: 100);

        Assert.False(root.TryGetProperty("truncated", out _));
        Assert.InRange(Rows(root.GetProperty("data")).Count, 1, 99);
        Assert.Equal(Rows(root.GetProperty("data")).Count, root.GetProperty("data").GetProperty("page").GetProperty("next_offset").GetInt32());
    }

    [Fact]
    public async Task A_device_with_a_great_many_readings_outside_limits_still_fits()
    {
        var sensors = string.Join(',', Enumerable.Range(1, 120).Select(i =>
            $$"""{"sensor_id":{{i}},"sensor_deleted":0,"sensor_class":"power","sensor_descr":"{{new string('x', 80)}}","sensor_current":{{-80 - i}},"sensor_limit_low":-70}"""));
        _nms.Transport.On("devices/8/wireless-sensors", $$"""{"status":"ok","wireless_sensors":[{{sensors}}]}""");

        var row = Rows((await Read()).GetProperty("data"))[1];

        Assert.Equal((10, 110, -200), (row.GetProperty("outside_limits").GetArrayLength(), row.GetProperty("more_outside_limits").GetInt32(), Number(row, "signal_dbm")));
    }

    [Fact]
    public async Task A_device_that_never_answers_in_time_doesnt_hold_up_the_rest_for_ever()
    {
        await Read();
        _nms.Transport.On("devices", """
            {"status":"ok","devices":[
              {"device_id":1,"hostname":"new-os.example.net","os":"aaa","type":"network","status":1,"disabled":0},
              {"device_id":3,"hostname":"link-a.example.net","os":"airos","type":"network","status":1,"disabled":0},
              {"device_id":4,"hostname":"link-b.example.net","os":"airos","type":"network","status":1,"disabled":0},
              {"device_id":8,"hostname":"ap-lobby.example.net","os":"zzz","type":"network","status":1,"disabled":0}
            ]}
            """);
        _nms.Time.Advance(TimeSpan.FromMinutes(6));
        var real = _nms.Client.Devices;
        var devices = Substitute.For<DesktopNMS.Core.Api.IDevicesApi>();
        var inTurn = new SemaphoreSlim(0);
        devices.ListAsync(Arg.Any<CancellationToken>()).Returns(c => real.ListAsync(c.Arg<CancellationToken>()));
        devices.GetWirelessSensorsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(async c =>
        {
            if (c.Arg<int>() == 1)
            {
                await inTurn.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                _nms.Time.Advance(TimeSpan.FromSeconds(21));
                await Task.Delay(Timeout.Infinite, c.Arg<CancellationToken>());
            }

            var answer = await real.GetWirelessSensorsAsync(c.Arg<int>(), c.Arg<CancellationToken>());
            if (c.Arg<int>() == 8)
            {
                inTurn.Release();
            }

            return answer;
        });
        _nms.Client.Devices.Returns(devices);

        // The known links are read first, though the new OS's device uses up the time.
        var first = await Read();
        Assert.Equal(new[] { "ap-lobby", "link-a", "link-b" }, Rows(first.GetProperty("data")).Select(d => Host(d).Split('.')[0]).Order());
        Assert.Equal((0, 0, 1), Missing(first));

        // And again once those readings have expired.
        _nms.Time.Advance(TimeSpan.FromMinutes(6));
        inTurn.Release();
        Assert.Equal(3, Rows((await Read()).GetProperty("data")).Count);
    }

    [Fact]
    public async Task A_known_device_that_never_answers_doesnt_stop_others_being_found()
    {
        var real = _nms.Client.Devices;
        var devices = Substitute.For<DesktopNMS.Core.Api.IDevicesApi>();
        devices.ListAsync(Arg.Any<CancellationToken>()).Returns(c => real.ListAsync(c.Arg<CancellationToken>()));
        devices.GetWirelessSensorsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(async c =>
        {
            // The controller, which LibreNMS types as wireless, so it's read before anything is probed.
            if (c.Arg<int>() == 2)
            {
                _nms.Time.Advance(TimeSpan.FromSeconds(21));
                await Task.Delay(Timeout.Infinite, c.Arg<CancellationToken>());
            }

            return await real.GetWirelessSensorsAsync(c.Arg<int>(), c.Arg<CancellationToken>());
        });
        _nms.Client.Devices.Returns(devices);
        await Read();

        var second = await Read();

        Assert.Equal(new[] { "ap-lobby", "link-a", "link-b", "link-c" }, Rows(second.GetProperty("data")).Select(d => Host(d).Split('.')[0]).Order());
        Assert.Equal((0, 0, 1), Missing(second));
    }

    [Fact]
    public async Task One_device_that_hangs_leaves_time_for_the_rest_of_the_same_read()
    {
        var real = _nms.Client.Devices;
        var devices = Substitute.For<DesktopNMS.Core.Api.IDevicesApi>();
        devices.ListAsync(Arg.Any<CancellationToken>()).Returns(c => real.ListAsync(c.Arg<CancellationToken>()));
        devices.GetWirelessSensorsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(async c =>
        {
            if (c.Arg<int>() == 2)
            {
                // Past one device's share of the time, and well short of all of it.
                _nms.Time.Advance(TimeSpan.FromSeconds(6));
                await Task.Delay(Timeout.Infinite, c.Arg<CancellationToken>());
            }

            return await real.GetWirelessSensorsAsync(c.Arg<int>(), c.Arg<CancellationToken>());
        });
        _nms.Client.Devices.Returns(devices);

        var root = await Read();

        Assert.Equal(new[] { "ap-lobby", "link-a", "link-b", "link-c" }, Rows(root.GetProperty("data")).Select(d => Host(d).Split('.')[0]).Order());
        Assert.Equal((0, 0, 1), Missing(root));

        // Next time it waits until everything else has been asked.
        _nms.Time.Advance(TimeSpan.FromMinutes(6));
        devices.ClearReceivedCalls();
        await Read();
        Assert.Equal(2, devices.ReceivedCalls().Where(c => c.GetMethodInfo().Name == "GetWirelessSensorsAsync").Select(c => (int)c.GetArguments()[0]!).Last());
    }

    [Fact]
    public async Task No_more_than_three_devices_of_an_OS_are_probed()
    {
        var devices = string.Join(',', Enumerable.Range(20, 8).Select(i => $$"""{"device_id":{{i}},"hostname":"sw{{i}}.example.net","os":"ios","status":1,"disabled":0}"""));
        _nms.Transport.On("devices", $$"""{"status":"ok","devices":[{"device_id":8,"hostname":"ap-lobby.example.net","os":"airos","type":"wireless","status":1,"disabled":0},{{devices}}]}""");
        foreach (var id in Enumerable.Range(20, 8))
        {
            _nms.Transport.Fails($"devices/{id}/wireless-sensors", HttpStatusCode.Forbidden);
        }

        Assert.Equal((3, 0, 0), Missing(await Read()));
        Assert.Equal(new[] { 8, 20, 21, 22 }, Asked().Order());
    }

    [Theory]
    [InlineData("clients", 0, 25)]
    [InlineData(null, -1, 25)]
    [InlineData(null, 0, 101)]
    public async Task Bad_arguments_are_errors_before_anything_is_read(string? by, int offset, int limit)
    {
        Assert.False((await Read(by, offset, limit)).TryGetProperty("data", out _));
        Assert.Empty(_nms.Transport.Requests);
    }

    [Fact]
    public async Task What_the_network_says_goes_through_the_redactor()
    {
        _nms.Transport.On("devices/8/wireless-sensors", """
            {"status":"ok","wireless_sensors":[{"sensor_id":81,"sensor_deleted":0,"sensor_class":"power","sensor_descr":"password hunter2secret","sensor_current":-79,"sensor_limit_low":-75}]}
            """);

        var text = (await Read()).GetRawText();

        Assert.Contains("ap-lobby", text, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2secret", text, StringComparison.Ordinal);
    }

    private static Exception NoSensors()
    {
        using var body = JsonDocument.Parse(None);
        return new DesktopNMS.Core.Api.LibreNmsApiException("HTTP 404", HttpStatusCode.NotFound, body.RootElement.GetProperty("message").GetString());
    }

    private static string Link(int device, int signal, int errors) => $$"""
        {"status":"ok","wireless_sensors":[
          {"sensor_id":{{device}}0,"sensor_deleted":0,"sensor_class":"rssi","device_id":{{device}},"sensor_index":"0","sensor_descr":"Signal","sensor_current":{{signal}}},
          {"sensor_id":{{device}}1,"sensor_deleted":0,"sensor_class":"errors","device_id":{{device}},"sensor_index":"0","sensor_descr":"Rx errors","sensor_current":{{errors}}},
          {"sensor_id":{{device}}2,"sensor_deleted":0,"sensor_class":"error-ratio","device_id":{{device}},"sensor_index":"0","sensor_descr":"Rx","sensor_current":1.5},
          {"sensor_id":{{device}}3,"sensor_deleted":0,"sensor_class":"clients","device_id":{{device}},"sensor_index":"0","sensor_descr":"Clients","sensor_current":4}
        ]}
        """;

    private async Task<JsonElement> Read(string? by = null, int offset = 0, int limit = 25)
        => FakeLibreNms.Parse(await new WirelessTools(_nms.Wireless, _nms.Directory, _nms.Runner).WirelessOverview(by, offset, limit, CancellationToken.None));

    private IEnumerable<int> Asked() => _nms.Transport.Requests.Where(r => r.EndsWith("/wireless-sensors", StringComparison.Ordinal))
        .Select(r => int.Parse(r.Split('/')[1], System.Globalization.CultureInfo.InvariantCulture));

    private static (int Denied, int Failed, int NotReached) Missing(JsonElement root)
    {
        var missing = root.GetProperty("data").GetProperty("missing");
        return (missing.GetProperty("denied").GetInt32(), missing.GetProperty("failed").GetInt32(), missing.GetProperty("not_reached").GetInt32());
    }

    private static List<JsonElement> Rows(JsonElement data) => data.GetProperty("devices").EnumerateArray().ToList();

    private static string Host(JsonElement row) => Text(row.GetProperty("device"), "hostname")!;

    private static string? Text(JsonElement element, string property) => element.TryGetProperty(property, out var value) ? value.GetString() : null;

    private static double? Number(JsonElement element, string property) => element.TryGetProperty(property, out var value) ? value.GetDouble() : null;
}
