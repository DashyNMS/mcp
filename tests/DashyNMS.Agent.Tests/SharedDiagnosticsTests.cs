using System.Net;
using System.Text.Json;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Events;
using DashyNMS.Agent.Graphs;
using DashyNMS.Agent.Health;
using DashyNMS.Agent.Ports;
using DashyNMS.Agent.Tools;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Models;
using Microsoft.Extensions.DependencyInjection;

namespace DashyNMS.Agent.Tests;

/// <summary>Optical health, port discards, PoE history and past Graylog windows (#221), for MCP and hosts alike.</summary>
public sealed class SharedDiagnosticsTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Diagnostics");
    private static readonly Answer Denied = new(403, """{"status":"error","message":"This action is unauthorized."}""");

    private static Dictionary<string, Answer> Routes()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, "routes.json")));
        return json.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => new Answer(200, p.Value.GetRawText()));
    }

    private static JsonElement Case(string name)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(Folder, "cases.json")));
        return json.RootElement.GetProperty(name).Clone();
    }

    private static ServiceProvider Connected(Uri root)
    {
        var provider = new ServiceCollection().AddLogging().AddDashyNmsAgent().BuildServiceProvider();
        provider.GetRequiredService<ILibreNmsClient>().Connect(new LibreNmsConnection(root, FixtureServer.Token));
        return provider;
    }

    private static HostDeviceDetails Details(ServiceProvider host, AgentOptions? options = null) => HostDeviceDetails.Create(
        host.GetRequiredService<ILibreNmsClient>(), host.GetRequiredService<ILibreNmsTransport>(), TimeProvider.System, options);

    private static HostPortLookups Ports(ServiceProvider host) => HostPortLookups.Create(
        host.GetRequiredService<ILibreNmsClient>(), host.GetRequiredService<ILibreNmsTransport>(), TimeProvider.System, new());

    private static void AssertSame(string mcp, string summary, object data)
    {
        var expected = FakeLibreNms.Parse(mcp);
        Assert.Equal(expected.GetProperty("summary").GetString(), summary);
        Assert.True(JsonElement.DeepEquals(expected.GetProperty("data"), JsonSerializer.SerializeToElement(data, ToolResult.Json)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Modules_keep_their_ports_lanes_and_limits_for_full_and_restricted_accounts(bool restricted)
    {
        var routes = Routes();
        if (restricted) routes["resources/sensors"] = Denied;
        using var mcpServer = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var hostServer = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var mcp = Connected(mcpServer.Root);
        using var host = Connected(hostServer.Root);
        using var details = Details(host);
        var result = (await details.ReadAsync(new(1, ["optics"]))).Result!;
        AssertSame(await ActivatorUtilities.CreateInstance<DetailTools>(mcp).DeviceDetails("1", ["optics"]), result.Summary, result.Data);
        Assert.Equal(mcpServer.Requests.Order(), hostServer.Requests.Order());
        Assert.Single(hostServer.Requests, r => r == "devices/1/transceivers");
        Assert.DoesNotContain(hostServer.Requests, r => r.StartsWith("ports/", StringComparison.Ordinal));

        var expected = Case("optics");
        var optics = result.Data.Transceivers!;
        Assert.Null(result.Data.Unavailable);
        Assert.Equal(expected.GetProperty("moduleOrder").EnumerateArray().Select(s => s.GetString()), optics.Modules!.Select(m => m.Serial));
        Assert.Equal(expected.GetProperty("modulesWithProblems").GetInt32(), optics.ModulesWithProblems);

        // The four-lane module: its problem lanes, with signed values and its own limits.
        var lanes = optics.Modules![0];
        Assert.Equal(("1/1/50", 150, 4, 10000), (lanes.Port, lanes.PortId, lanes.Lanes, lanes.ReachM));
        var critical = lanes.Readings!.Single(r => r.Reading.State == "critical");
        Assert.Equal(expected.GetProperty("criticalSensor").GetInt32(), critical.Reading.SensorId);
        Assert.Equal(expected.GetProperty("criticalLane").GetInt32(), critical.Lane);
        Assert.Equal(-15.2, critical.Reading.Value);
        Assert.Equal(-14.4, critical.Reading.LowCritical);
        Assert.Equal(expected.GetProperty("criticalHeadroomDb").GetDouble(), critical.Optical!.HeadroomDb);
        Assert.Equal("sensor", critical.Optical.LimitsFrom);
        var dark = lanes.Readings!.Single(r => r.Lane == 4);
        Assert.Null(dark.Reading.Value);
        Assert.Null(dark.Optical!.HeadroomDb);
        Assert.Equal("unknown", dark.Reading.State);
        Assert.Null(dark.Optical.NoLight);
        Assert.Null(optics.Modules[1].Readings!.Single(r => r.Reading.Type == "temperature").Optical);

        // A port LibreNMS doesn't list, with nothing read for the module: known to be none.
        Assert.Equal((999, (string?)null), (optics.Modules[2].PortId, optics.Modules[2].Port));
        Assert.Empty(optics.Modules[2].Readings!);
        Assert.Null(optics.Modules[2].WavelengthNm);

        // Two modules share an index, so neither is given the reading.
        Assert.All(optics.Modules.Skip(3), m => { Assert.True(m.ReadingsAmbiguous); Assert.Null(m.Readings); });
        Assert.Equal(expected.GetProperty("unmatched").EnumerateArray().Select(s => s.GetInt32()), optics.UnmatchedReadings!.Select(r => r.Reading.SensorId));
        var defaults = optics.UnmatchedReadings![0].Optical!;
        Assert.Equal("app", defaults.LimitsFrom);
        Assert.NotNull(defaults.Limits!.LowWarning);
        Assert.True(optics.UnmatchedReadings[1].Optical!.NoLight);
    }

    [Fact]
    public async Task Modules_stay_when_their_readings_ports_or_list_are_refused()
    {
        var routes = Routes();
        routes["resources/sensors"] = routes["devices/1/health"] = Denied;
        using var server = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var host = Connected(server.Root);
        using (var details = Details(host))
        {
            var result = (await details.ReadAsync(new(1, ["transceivers"]))).Result!;
            Assert.Equal(5, result.Data.Transceivers!.Modules!.Count);
            Assert.All(result.Data.Transceivers.Modules, m => Assert.Null(m.Readings));
            Assert.Null(result.Data.Transceivers.ModulesWithProblems);
            Assert.Equal(("transceiver readings", "This account isn't allowed to read this source."),
                (Assert.Single(result.Data.Unavailable!).Source, result.Data.Unavailable![0].Message));
        }

        routes["devices/1/transceivers"] = Denied;
        using (var details = Details(host))
        {
            var result = (await details.ReadAsync(new(1, ["transceivers"]))).Result!;
            Assert.Null(result.Data.Transceivers);
            Assert.DoesNotContain("transceivers", result.ReturnedSections);
            Assert.Contains(result.Data.Unavailable!, u => u.Source == "transceivers");
        }
    }

    [Fact]
    public async Task An_older_server_is_said_to_list_no_modules_and_its_readings_are_kept()
    {
        var routes = Routes();
        routes.Remove("devices/1/transceivers");
        using var server = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var host = Connected(server.Root);
        using var details = Details(host);
        var optics = (await details.ReadAsync(new(1, ["transceivers"]))).Result!.Data.Transceivers!;
        Assert.Null(optics.Modules);
        Assert.Null(optics.ModulesWithProblems);
        Assert.Contains("26.12", optics.None!, StringComparison.Ordinal);
        Assert.Equal(9, optics.UnmatchedReadings!.Count);
        Assert.Equal("critical", optics.UnmatchedReadings[0].Reading.State);
    }

    [Fact]
    public async Task Modules_are_paged_redacted_and_left_out_unless_asked_for()
    {
        var routes = Routes();
        routes["devices/1/ports"] = new(200, routes["devices/1/ports"].Body.Replace("Uplink to core-sw2", "password: Synthetic123", StringComparison.Ordinal));
        using var server = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var host = Connected(server.Root);
        using var details = Details(host);
        var result = (await details.ReadAsync(new(1, ["transceivers"], Limit: 1))).Result!;
        Assert.DoesNotContain("Synthetic123", Assert.Single(result.Data.Transceivers!.Modules!).PortAlias!, StringComparison.Ordinal);
        Assert.Equal(1, result.Data.Transceivers.ModulesWithProblems);
        Assert.Single(result.Data.Transceivers.UnmatchedReadings!);
        Assert.Equal((5, 1), (result.Data.Pages!["transceivers"].Total, result.Data.Pages["transceivers"].NextOffset));
        Assert.Equal(2, result.Data.Pages["unmatched_readings"].Total);
        Assert.Equal(5, result.SectionTotals["transceivers"]);

        Assert.DoesNotContain("transceivers", DeviceDetails.ParseSections(null));
    }

    [Fact]
    public async Task A_switch_full_of_modules_is_read_a_page_at_a_time_without_losing_one()
    {
        var routes = Routes();
        routes["devices/1/transceivers"] = new(200, JsonSerializer.Serialize(new { status = "ok", transceivers = Enumerable.Range(1, 48).Select(i => new
        {
            id = i, device_id = 1, port_id = 1000 + i, entity_physical_index = 1000 + i, type = "SFP+SR", vendor = "Example Optics", serial = $"EXAMPLE{i:0000}",
        }) }));
        routes["resources/sensors"] = new(200, JsonSerializer.Serialize(new { status = "ok", sensors = Enumerable.Range(0, 48 * 5).Select(i => new
        {
            sensor_id = i + 1, device_id = 1, sensor_class = "dbm", sensor_descr = $"Module {1 + (i / 5)} reading {i % 5}", group = "transceiver",
            entPhysicalIndex = 1001 + (i / 5), entPhysicalIndex_measured = "ports", sensor_current = -3, sensor_limit_low = -16, sensor_limit_low_warn = -15,
        }) }));
        // A second list beside it, as every list follows the one shared offset.
        routes["devices/1/ip"] = new(200, JsonSerializer.Serialize(new { status = "ok", addresses = Enumerable.Range(1, 48).Select(i => new
        {
            ipv4_address = $"198.51.100.{i}", ipv4_prefixlen = 24, port_id = 149,
        }) }));
        using var server = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var mcp = Connected(server.Root);
        var tools = ActivatorUtilities.CreateInstance<DetailTools>(mcp);
        var addresses = new List<string?>();
        var serials = new List<string?>();
        for (int? offset = 0; offset is { } from;)
        {
            var root = FakeLibreNms.Parse(await tools.DeviceDetails("1", ["transceivers", "addresses"], from));
            Assert.False(root.TryGetProperty("truncated", out _));
            var data = root.GetProperty("data");
            serials.AddRange(data.GetProperty("transceivers").GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("serial").GetString()));
            addresses.AddRange(data.GetProperty("addresses").EnumerateArray().Select(a => a.GetProperty("address").GetString()));
            var page = data.GetProperty("pages").GetProperty("transceivers");
            Assert.Equal(page.GetRawText(), data.GetProperty("pages").GetProperty("addresses").GetRawText());
            Assert.Equal(48, page.GetProperty("total").GetInt32());
            offset = page.TryGetProperty("next_offset", out var next) ? next.GetInt32() : null;
            Assert.EndsWith(offset is null ? "." : $"pass offset {offset} for more.", root.GetProperty("summary").GetString(), StringComparison.Ordinal);
        }

        Assert.Equal(Enumerable.Range(1, 48).Select(i => $"EXAMPLE{i:0000}"), serials);
        Assert.Equal((48, 48), (addresses.Count, addresses.Distinct().Count()));
    }

    [Fact]
    public async Task A_hosts_own_thresholds_judge_a_modules_readings()
    {
        var routes = Routes();
        using var server = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var host = Connected(server.Root);
        var strict = new DbmThresholdSettings { WarningThreshold = -1, CriticalThreshold = -2 };
        using var details = Details(host, new AgentOptions { DbmThresholds = strict, OverrideSensorLimitsWithAppThresholds = true });
        var optics = (await details.ReadAsync(new(1, ["transceivers"]))).Result!.Data.Transceivers!;
        var reading = optics.Modules!.SelectMany(m => m.Readings ?? []).Single(r => r.Reading.SensorId == 501);
        Assert.Equal("critical", reading.Reading.State);
        Assert.Equal(("app", -2d, -1d), (reading.Optical!.LimitsFrom, reading.Optical.Limits!.LowCritical, reading.Optical.Limits.LowWarning));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concerning_optics_come_first_with_what_could_not_be_judged(bool restricted)
    {
        var routes = Routes();
        if (restricted) routes["resources/sensors"] = Denied;
        using var server = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var host = Connected(server.Root);
        using var health = HostHealthOverview.Create(host.GetRequiredService<ILibreNmsClient>(), host.GetRequiredService<ILibreNmsTransport>(), TimeProvider.System, new());

        // Without the network-wide list a host reads a narrowed scope, as before.
        if (restricted)
        {
            Assert.Equal(HostFailure.Refused, (await health.ReadAsync(new("optics"))).Error);
        }

        var result = (await health.ReadAsync(new("optics", Location: restricted ? "Paddock" : null))).Result!;
        var expected = Case("fleet");
        var concerning = expected.GetProperty("concerning").EnumerateArray().Select(s => s.GetInt32()).ToList();
        Assert.Equal(restricted ? concerning.Where(id => id < 600) : concerning, result.Data.Readings.Select(r => r.Reading.SensorId));
        Assert.Equal((3, -4.8), (result.Data.Readings[0].Lane, result.Data.Readings[0].Optical!.HeadroomDb));
        Assert.Contains("2 optical readings couldn't be judged", result.Summary, StringComparison.Ordinal);
        if (!restricted)
        {
            Assert.Equal(new OpticalTotals(expected.GetProperty("opticalReadings").GetInt32(), expected.GetProperty("devices").GetInt32(),
                expected.GetProperty("noReading").GetInt32(), expected.GetProperty("noLight").GetInt32(), expected.GetProperty("withoutOwnLimits").GetInt32()), result.Data.Optical);
            Assert.DoesNotContain(server.Requests, r => r.EndsWith("/transceivers", StringComparison.Ordinal));

            // Every reading: past a limit, then nearest one, and what can't be judged last.
            var all = (await health.ReadAsync(new("dbm", OnlyProblems: false))).Result!.Data.Readings;
            Assert.Equal([513, 601, 512, 501, 502, 511, 521], all.Take(7).Select(r => r.Reading.SensorId));
            Assert.All(all.Skip(7), r => Assert.Null(r.Optical!.HeadroomDb));
            var temperatures = (await health.ReadAsync(new("temperature", OnlyProblems: false))).Result!;
            Assert.Null(temperatures.Data.Optical);
            Assert.All(temperatures.Data.Readings, r => Assert.Null(r.Optical));
        }
    }

    [Fact]
    public async Task A_large_fleet_is_one_cached_sensor_request_and_a_capped_page()
    {
        var nms = new FakeLibreNms();
        nms.Transport
            .On("devices", JsonSerializer.Serialize(new { status = "ok", devices = Enumerable.Range(1, 400).Select(i => new { device_id = i, hostname = $"sw{i:000}.example.net", status = 1 }) }))
            .On("resources/sensors", JsonSerializer.Serialize(new { status = "ok", sensors = Enumerable.Range(1, 8000).Select(i => new
            {
                sensor_id = i, device_id = 1 + (i % 400), sensor_class = "dbm", sensor_descr = $"Port {i} RX Power", group = "transceiver", entPhysicalIndex = i,
                sensor_current = -10 - (i / 8000d), sensor_limit_low = -20, sensor_limit_low_warn = -10,
            }) }));
        var json = await new HealthTools(nms.Sensors, nms.Directory, nms.Resolver, nms.Scope, nms.Runner, nms.Client).HealthOverview("dbm", limit: 100);
        var root = FakeLibreNms.Parse(json);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(json) <= nms.Options.MaxResultBytes);
        Assert.Equal(8000, root.GetProperty("data").GetProperty("page").GetProperty("total").GetInt32());
        Assert.Equal(8000, root.GetProperty("data").GetProperty("readings")[0].GetProperty("reading").GetProperty("sensor_id").GetInt32());
        Assert.Equal(["devices", "resources/sensors"], nms.Transport.Requests.Select(r => r.Split('?')[0]).Order());
    }

    [Theory]
    [InlineData("1/1/49")]
    [InlineData("1/1/50")]
    [InlineData("1/1/7")]
    public async Task Discards_are_read_for_the_one_port_and_unknown_is_never_zero(string port)
    {
        var routes = Routes();
        using var mcpServer = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var hostServer = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var mcp = Connected(mcpServer.Root);
        using var host = Connected(hostServer.Root);
        using var ports = Ports(host);
        var result = (await ports.ReadStatusAsync(new(1, port))).Result!;
        AssertSame(await ActivatorUtilities.CreateInstance<PortTools>(mcp).PortStatus("1", port, CancellationToken.None), result.Summary, result.Data);
        Assert.Equal(mcpServer.HttpRequests.Order(), hostServer.HttpRequests.Order());
        Assert.Equal($"/api/v0/ports/{result.Data.Port.PortId}?with=statistics", Assert.Single(hostServer.HttpRequests, r => r.Contains("statistics", StringComparison.Ordinal)));
        Assert.Null(result.Data.Unavailable);

        var discards = result.Data.Port.Discards!;
        switch (port)
        {
            case "1/1/49":
                Assert.Equal(new DiscardCount(18446744073709551000, 300, 1, null), discards.In);
                Assert.Equal(new DiscardCount(0, 0, 0, null), discards.Out);
                Assert.Equal(300, discards.PollSeconds);
                Assert.Contains("discarding packets", result.Summary, StringComparison.Ordinal);
                break;
            case "1/1/50":
                Assert.Equal(new DiscardCount(12, null, null, true), discards.In);
                Assert.Null(discards.Out);
                Assert.DoesNotContain("discarding", result.Summary, StringComparison.Ordinal);
                break;
            default:
                Assert.Equal((null, null), (discards.In, discards.Out));
                Assert.Contains("unknown", discards.None!, StringComparison.Ordinal);
                break;
        }
    }

    [Fact]
    public async Task Refused_discards_leave_the_rest_of_the_port()
    {
        var routes = Routes();
        routes["ports/149"] = Denied;
        using var server = new FixtureServer(p => routes.GetValueOrDefault(p));
        using var host = Connected(server.Root);
        using var ports = Ports(host);
        var result = (await ports.ReadStatusAsync(new(1, "1/1/49"))).Result!;
        Assert.Equal("up", result.Data.Port.OperStatus);
        Assert.Null(result.Data.Port.Discards);
        Assert.NotNull(result.Data.Neighbours);
        Assert.Equal(("discards", "This account isn't allowed to read this source."), (Assert.Single(result.Data.Unavailable!).Source, result.Data.Unavailable![0].Message));
    }

    [Fact]
    public async Task A_port_without_PoE_history_has_no_image_and_no_watts()
    {
        var routes = Routes();
        var poe = Case("poe");
        var missing = new Answer(poe.GetProperty("missingStatus").GetInt32(), JsonSerializer.Serialize(new { status = "error", message = poe.GetProperty("missingMessage").GetString() }));
        using var server = new FixtureServer(p => routes.GetValueOrDefault(p),
            request => request.QueryString["graph_type"] is null ? null : missing);
        using var provider = Connected(server.Root);
        using var graphs = HostGraphLookup.Create(provider.GetRequiredService<ILibreNmsClient>(), provider.GetRequiredService<ILibreNmsTransport>(), TimeProvider.System);
        var outcome = await graphs.ReadAsync(new(1, Type: "poe", Port: "1/1/7"));
        Assert.Null(outcome.Error);
        Assert.Null(outcome.Result!.Image);
        Assert.Null(outcome.Result.Data.Graph);
        Assert.Equal(107, outcome.Result.Data.Port!.PortId);
        Assert.Contains("unknown", outcome.Result.Data.NoHistory!, StringComparison.Ordinal);
        Assert.DoesNotContain("poe", outcome.Result.Data.OtherTypes!);
        Assert.Contains(server.HttpRequests, r => r.Contains("/" + poe.GetProperty("path").GetString() + "?", StringComparison.Ordinal));

        var mcp = await ActivatorUtilities.CreateInstance<GraphTools>(provider).Graph("1", type: "port_poe", port: "1/1/7");
        var text = FakeLibreNms.Parse(Assert.IsType<ModelContextProtocol.Protocol.TextContentBlock>(Assert.Single(mcp.Content)).Text);
        Assert.True(JsonElement.DeepEquals(text.GetProperty("data"), JsonSerializer.SerializeToElement(outcome.Result.Data, ToolResult.Json)));

        // The same answer for another graph is still a failure: every port has those.
        Assert.Equal(HostFailure.Unavailable, (await graphs.ReadAsync(new(1, Type: "errors", Port: "1/1/7"))).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_past_Graylog_window_reads_the_same_in_what_changed_and_search_logs(bool busySince)
    {
        // Quiet in the window, busier after it; when busy enough, only the window's oldest can be read.
        var window = (Since: FakeLibreNms.Now.AddHours(-30), Until: FakeLibreNms.Now.AddHours(-26));
        List<DateTimeOffset> messages = [.. Enumerable.Range(0, 200).Select(i => window.Since.AddMinutes(i))];
        messages.AddRange(Enumerable.Range(0, busySince ? 12_000 : 50).Select(i => FakeLibreNms.Now.AddSeconds(-i)));
        var graylog = Graylog(messages);
        var nms = new FakeLibreNms();
        using var host = HostEventLookups.Create(nms.Client, Substitute.For<IUnimusApi>(), graylog, nms.Time, nms.Options);
        var changed = (await host.ReadChangesAsync(new(1, Since: window.Since.ToString("O"), Until: window.Until.ToString("O")))).Result!.Data;
        var search = FakeLibreNms.Parse(await new LogTools(nms.Client, graylog, nms.Resolver, nms.Runner, nms.Options, nms.Time)
            .SearchLogs(device: "1", since: window.Since.ToString("O"), until: window.Until.ToString("O"))).GetProperty("data");

        Assert.Equal(200, changed.Graylog.MessageCount);
        Assert.Equal(search.GetProperty("count").GetInt64(), changed.Graylog.MessageCount);
        Assert.Equal(busySince ? "the oldest 10 of the window's 200 messages" : "the newest 10 of the window's 200 messages", changed.Graylog.LinesAre);
        Assert.Equal(busySince, search.TryGetProperty("lines_are", out _));
        Assert.Equal(search.GetProperty("lines")[0].GetProperty("time").GetDateTime(), DateTime.Parse(changed.Graylog.LogLines![0].Time!, null, System.Globalization.DateTimeStyles.AdjustToUniversal));
        Assert.Null(changed.Graylog.WhyNone);
        Assert.False(changed.Unimus.Configured);
    }

    [Fact]
    public async Task No_messages_partial_history_and_a_refused_log_are_each_told_apart()
    {
        var nms = new FakeLibreNms();
        nms.Transport.Fails("logs/eventlog/1", HttpStatusCode.Forbidden);
        using var quiet = HostEventLookups.Create(nms.Client, Substitute.For<IUnimusApi>(), Graylog([]), nms.Time, nms.Options);
        var none = (await quiet.ReadChangesAsync(new(1))).Result!;
        Assert.Equal(0, none.Data.Graylog.MessageCount);
        Assert.Contains("may no longer keep", none.Data.Graylog.WhyNone!, StringComparison.Ordinal);
        Assert.Contains("index new messages", none.Data.Graylog.WhyNone!, StringComparison.Ordinal);
        Assert.Null(none.Data.Graylog.LinesAre);
        var past = (await quiet.ReadChangesAsync(new(1, Hours: 2, Until: "24h"))).Result!.Data.Graylog;
        Assert.DoesNotContain("index new messages", past.WhyNone!, StringComparison.Ordinal);

        // The LibreNMS history is partial: what was read stays, and its coverage is unknown.
        Assert.False(none.Data.Window.WindowComplete);
        Assert.Equal("event log", Assert.Single(none.Data.Librenms.Unavailable!).Source);
        Assert.Contains(none.Data.Librenms.Entries, e => e.Source == "outage");

        var refused = Substitute.For<IGraylogApi>();
        refused.IsConfigured.Returns(true);
        refused.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns<GraylogSearchResult>(_ => throw new GraylogApiException("synthetic-secret refused", HttpStatusCode.Forbidden));
        using var lost = HostEventLookups.Create(nms.Client, Substitute.For<IUnimusApi>(), refused, nms.Time, nms.Options);
        var graylog = (await lost.ReadChangesAsync(new(1))).Result!.Data.Graylog;
        Assert.Null(graylog.MessageCount);
        Assert.Null(graylog.WhyNone);
        Assert.Equal("The log source could not be read.", graylog.Error);
    }

    /// <summary>Graylog's relative search over these messages: back from now, sorted, then paged.</summary>
    private static IGraylogApi Graylog(List<DateTimeOffset> messages)
    {
        var graylog = Substitute.For<IGraylogApi>();
        graylog.IsConfigured.Returns(true);
        graylog.SearchAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var from = FakeLibreNms.Now.AddSeconds(-call.ArgAt<int>(1));
                var matched = messages.Where(m => m >= from).ToList();
                var sorted = call.ArgAt<string?>(4) == "timestamp:asc" ? matched.Order() : matched.OrderDescending();
                return new GraylogSearchResult
                {
                    TotalResults = matched.Count,
                    Messages = sorted.Skip(call.ArgAt<int>(3)).Take(call.ArgAt<int>(2)).Select(at => new GraylogMessageEnvelope
                    {
                        Message = new(new Dictionary<string, JsonElement>
                        {
                            ["timestamp"] = JsonSerializer.SerializeToElement(at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture)),
                            ["source"] = JsonSerializer.SerializeToElement("core-sw1"),
                            ["message"] = JsonSerializer.SerializeToElement("link up"),
                        }),
                    }).ToList(),
                };
            });
        return graylog;
    }
}
