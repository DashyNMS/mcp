using System.Text.Json;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Tools;

namespace DashyNMS.Agent.Tests;

/// <summary>device_dependencies (#53), over a device list shaped like LibreNMS 26.12's.</summary>
public sealed class DependencyToolsTests
{
    private const int Up = 1;
    private const int Down = 0;

    private readonly FakeLibreNms _nms = new();

    /// <summary>
    /// rtr -> core-a and core-b -> dist (both) -> acc-1 -> ap; acc-2 hangs off core-a alone.
    /// </summary>
    public DependencyToolsTests() => Estate();

    [Fact]
    public async Task It_gives_every_parent_and_every_child()
    {
        var root = await Read("dist");

        var data = root.GetProperty("data");
        Assert.Equal(new[] { "core-a", "core-b" }, Names(data, "parents"));
        Assert.Equal(new[] { ("acc-1", 1, "cut_off"), ("ap", 2, "cut_off") }, Dependents(data));
        Assert.False(data.GetProperty("in_loop").GetBoolean());
        Assert.False(data.TryGetProperty("fault_is", out _));
        Assert.Equal("It depends on 2 devices directly. 2 devices behind it, 1 directly. If it goes down: 2 cut off.", Text(root, "summary"));
    }

    [Fact]
    public async Task A_device_with_another_parent_up_isnt_cut_off_and_nor_is_what_hangs_off_it()
    {
        var root = await Read("core-a");

        Assert.Equal(
            new[] { ("acc-2", 1, "cut_off"), ("dist", 1, "has_other_path"), ("acc-1", 2, "has_other_path"), ("ap", 3, "has_other_path") },
            Dependents(root.GetProperty("data")));
        var totals = root.GetProperty("data").GetProperty("totals");
        Assert.Equal((1, 2, 4, 1, 3, 0, 0), (Int(totals, "parents"), Int(totals, "children"), Int(totals, "behind"), Int(totals, "cut_off"),
            Int(totals, "has_other_path"), Int(totals, "uncertain"), Int(totals, "down")));
    }

    [Fact]
    public async Task Both_paths_through_the_same_device_are_cut_off()
    {
        Assert.All(Dependents((await Read("rtr")).GetProperty("data")), d => Assert.Equal("cut_off", d.IfDown));
    }

    [Fact]
    public async Task A_second_parent_thats_already_down_is_no_other_path()
    {
        Estate(("core-b", Down));

        Assert.All(Dependents((await Read("core-a")).GetProperty("data")), d => Assert.Equal("cut_off", d.IfDown));
    }

    [Theory]
    [InlineData("""{"device_id":3,"hostname":"core-b","status":1,"disabled":1,"ignore":0,"dependency_parent_id":"1"}""")]
    [InlineData("""{"device_id":3,"hostname":"core-b","disabled":0,"ignore":0,"dependency_parent_id":"1"}""")]
    [InlineData(null)]
    public async Task A_second_parent_whose_state_isnt_known_leaves_it_uncertain(string? coreB)
    {
        _nms.Transport.On("devices", List(
            Device(1, "rtr", Up), Device(2, "core-a", Up, "1"), coreB, Device(4, "dist", Up, "2,3")));

        var data = (await Read("core-a")).GetProperty("data");

        Assert.Equal(("dist", 1, "uncertain"), Assert.Single(Dependents(data)));
    }

    [Fact]
    public async Task A_device_behind_a_fault_names_the_highest_device_thats_down()
    {
        Estate(("core-a", Down), ("core-b", Down), ("dist", Down), ("acc-1", Down), ("ap", Down));

        var root = await Read("ap");

        var data = root.GetProperty("data");
        Assert.Equal("above", Text(data, "fault_is"));
        Assert.Equal(new[] { "core-a", "core-b" }, Names(data, "likely_faults"));
        Assert.Contains("the fault is most likely at 2 devices above it", Text(root, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_parent_still_up_makes_the_fault_its_own()
    {
        Estate(("core-a", Down), ("dist", Down), ("acc-1", Down));

        var root = await Read("dist");

        Assert.Equal("itself", Text(root.GetProperty("data"), "fault_is"));
        Assert.False(root.GetProperty("data").TryGetProperty("likely_faults", out _));
        Assert.Equal(
            "It depends on 2 devices directly. 2 devices behind it, 1 directly. While it's down: 2 cut off. " +
            "It's down while a device it depends on is up, so the fault is most likely its own. 1 of those behind it is down now.", Text(root, "summary"));
    }

    [Fact]
    public async Task Ignoring_a_device_doesnt_hide_that_its_down()
    {
        const string ignored = """{"device_id":2,"hostname":"core-a","status":0,"disabled":0,"ignore":1,"dependency_parent_id":"1"}""";
        _nms.Transport.On("devices", List(Device(1, "rtr", Down), ignored, Device(3, "sw", Down, "2")));

        Assert.Equal("above", Text((await Read("core-a")).GetProperty("data"), "fault_is"));
        var below = (await Read("sw")).GetProperty("data");
        Assert.Equal("above", Text(below, "fault_is"));
        Assert.Equal("rtr", Assert.Single(Names(below, "likely_faults")));
        Assert.Equal(2, Int((await Read("rtr")).GetProperty("data").GetProperty("totals"), "down"));
    }

    [Fact]
    public async Task A_root_thats_down_is_its_own_fault_but_a_device_never_set_up_is_unknown()
    {
        _nms.Transport.On("devices", List(Device(1, "rtr", Down), Device(2, "core-a", Down, "1"), Device(3, "loner", Down)));

        Assert.Equal("itself", Text((await Read("rtr")).GetProperty("data"), "fault_is"));
        var loner = await Read("loner");
        Assert.Equal("unknown", Text(loner.GetProperty("data"), "fault_is"));
        Assert.StartsWith("No dependencies are set for this device in LibreNMS", Text(loner, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_hidden_parent_is_named_as_hidden_and_never_blamed_or_ignored()
    {
        _nms.Transport.On("devices", List(Device(1, "rtr", Down), Device(2, "core-a", Down, "1,99")));

        var root = await Read("core-a");

        var data = root.GetProperty("data");
        Assert.Equal("unknown", Text(data, "fault_is"));
        Assert.Equal("rtr", Assert.Single(Names(data, "parents")));
        Assert.Equal(99, Assert.Single(data.GetProperty("hidden_parent_ids").EnumerateArray()).GetInt32());
        Assert.Equal(2, Int(data.GetProperty("totals"), "parents"));
        Assert.Contains("1 parent can't be seen by this account", Text(root, "summary"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Devices_in_a_loop_end_and_dont_keep_each_other_up()
    {
        _nms.Transport.On("devices", List(Device(1, "rtr", Up), Device(2, "a", Down, "1,3"), Device(3, "b", Down, "2")));

        Assert.All(Dependents((await Read("rtr")).GetProperty("data")), d => Assert.Equal("cut_off", d.IfDown));

        _nms.Transport.On("devices", List(Device(2, "a", Down, "3"), Device(3, "b", Down, "2")));
        _nms.Time.Advance(DeviceDirectory.Lifetime);
        var data = (await Read("a")).GetProperty("data");
        Assert.True(data.GetProperty("in_loop").GetBoolean());
        Assert.Equal("unknown", Text(data, "fault_is"));
        Assert.Equal(("b", 1, "cut_off"), Assert.Single(Dependents(data)));
    }

    [Fact]
    public async Task A_list_that_leaves_parents_out_is_an_error_not_none()
    {
        _nms.Transport.On("devices", """{"status":"ok","devices":[{"device_id":1,"hostname":"rtr","status":1,"disabled":0,"ignore":0}]}""");

        var root = await Read("rtr");

        Assert.Equal("error", Text(root, "status"));
        Assert.Contains("doesn't say what devices depend on", Text(root, "message"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pages_cover_every_dependent_once()
    {
        _nms.Transport.On("devices", List([Device(1, "rtr", Up), .. Enumerable.Range(2, 7).Select(i => Device(i, $"sw-{i}", Up, "1"))]));

        var seen = new List<string>();
        int? offset = 0;
        while (offset is { } at)
        {
            var data = (await Read("rtr", at, 3)).GetProperty("data");
            Assert.Equal(7, Int(data.GetProperty("totals"), "behind"));
            seen.AddRange(Dependents(data).Select(d => d.Name));
            offset = data.GetProperty("pages").GetProperty("dependents").TryGetProperty("next_offset", out var next) && next.ValueKind == JsonValueKind.Number ? next.GetInt32() : null;
        }

        Assert.Equal(Enumerable.Range(2, 7).Select(i => $"sw-{i}"), seen);
    }

    [Fact]
    public async Task An_answer_over_the_size_limit_is_a_shorter_page_that_says_where_the_next_starts()
    {
        var nms = new FakeLibreNms(new AgentOptions { MaxResultBytes = 4096 });
        nms.Transport.On("devices", List([Device(1, "rtr", Up), .. Enumerable.Range(2, 80).Select(i => Device(i, $"access-switch-{i}.example.net", Up, "1"))]));

        var data = Json(await new DependencyTools(nms.Directory, nms.Resolver, nms.Runner).DeviceDependencies("rtr", limit: 100)).GetProperty("data");

        Assert.InRange(Dependents(data).Count, 1, 79);
        Assert.Equal(Dependents(data).Count, Int(data.GetProperty("pages").GetProperty("dependents"), "next_offset"));
    }

    [Fact]
    public async Task Names_go_through_the_redactor()
    {
        _nms.Transport.On("devices", List(Device(1, "rtr password=hunter2", Up), Device(2, "core-a", Up, "1")));

        Assert.DoesNotContain("hunter2", (await Read("core-a")).GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_host_reads_it_by_id_from_a_client()
    {
        var lookup = DependencyLookup.Create(_nms.Client, _nms.Time);

        Assert.Equal(2, (await lookup.ReadAsync(new(4))).Data.Totals.Parents);
        await Assert.ThrowsAsync<DeviceNotFoundException>(() => lookup.ReadAsync(new(404)));
    }

    private void Estate(params (string Name, int Status)[] changed)
    {
        int Status(string name) => changed.Where(c => c.Name == name).Select(c => c.Status).DefaultIfEmpty(Up).First();
        string At(int id, string name, string? parents = null) => Device(id, name, Status(name), parents);
        _nms.Transport.On("devices", List(At(1, "rtr"), At(2, "core-a", "1"), At(3, "core-b", "1"), At(4, "dist", "2,3"), At(5, "acc-1", "4"), At(6, "ap", "5"), At(7, "acc-2", "2")));
    }

    /// <summary>LibreNMS joins a device's parents with commas, and sends null for none.</summary>
    private static string Device(int id, string name, int status, string? parents = null)
        => JsonSerializer.Serialize(new { device_id = id, hostname = name, status, disabled = 0, ignore = 0, dependency_parent_id = parents });

    private static string List(params string?[] devices) => $$"""{"status":"ok","devices":[{{string.Join(',', devices.OfType<string>())}}]}""";

    private async Task<JsonElement> Read(string device, int offset = 0, int limit = DependencyLookup.DefaultRows)
        => Json(await new DependencyTools(_nms.Directory, _nms.Resolver, _nms.Runner).DeviceDependencies(device, offset, limit));

    private static JsonElement Json(string text) => FakeLibreNms.Parse(text);

    private static List<string> Names(JsonElement data, string list) => data.GetProperty(list).EnumerateArray().Select(d => Text(d, "hostname")!).ToList();

    private static List<(string Name, int Steps, string IfDown)> Dependents(JsonElement data)
        => data.GetProperty("dependents").EnumerateArray().Select(d => (Text(d.GetProperty("device"), "hostname")!, Int(d, "steps"), Text(d, "if_down")!)).ToList();

    private static string? Text(JsonElement element, string name) => element.GetProperty(name).GetString();

    private static int Int(JsonElement element, string name) => element.GetProperty(name).GetInt32();
}
