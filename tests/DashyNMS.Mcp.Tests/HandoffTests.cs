using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DashyNMS.Agent.Tests;
using DashyNMS.Mcp.Handoff;

namespace DashyNMS.Mcp.Tests;

/// <summary>
/// The real server, started as an agent that DashyNMS was added to starts it
/// (#201): with an address to ask, and no credential anywhere it was given.
/// </summary>
public sealed class HandoffTests
{
    private const string FindCore = """{"query":"core"}""";

    private static FixtureServer LibreNms(string device, string token = FixtureServer.Token) => new(path => path switch
    {
        "system" => new(200, """{"status":"ok","system":[{"local_ver":"26.10.0"}]}"""),
        "devices" => new(200, $$"""{"status":"ok","devices":[{"device_id":1,"hostname":"{{device}}","status":1}]}"""),
        _ => null,
    }, authenticated: request => request.Headers["X-Auth-Token"] == token);

    private static Dictionary<string, string?> Agent(string address) => new() { [HandoffClient.AddressKey] = address };

    private static string Hostname(JsonElement result) => result.GetProperty("data").GetProperty("devices")[0].GetProperty("hostname").GetString()!;

    /// <summary>Asks until the answer is the one a change should lead to: the server follows the app, but not instantly.</summary>
    private static async Task<JsonElement> UntilAsync(StdioServer server, int id, Func<JsonElement, bool> found, CancellationToken cancellationToken)
    {
        while (true)
        {
            var result = await server.CallToolAsync(id++, "find_device", FindCore, cancellationToken);
            if (found(result))
            {
                return result;
            }

            await Task.Delay(100, cancellationToken);
        }
    }

    /// <summary>Whether a refusal gives exactly this reason, as the model reads it.</summary>
    private static bool Says(JsonElement result, string reason)
        => result.GetProperty("status").GetString() == "error" && result.GetProperty("message").GetString() == reason;

    [Fact]
    public async Task An_agent_given_only_an_address_gets_answers_and_no_credential_is_anywhere_it_can_see()
    {
        using var librenms = LibreNms("core-sw1.example.net");
        await using var app = HandoffApp.Start(HandoffApp.Settings(librenms.Root.ToString(), FixtureServer.Token));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var start = StdioServer.StartInfo(Agent(app.Address));
        Assert.DoesNotContain(FixtureServer.Token, start.Arguments, StringComparison.Ordinal);
        Assert.DoesNotContain(start.Environment.Values, v => v?.Contains(FixtureServer.Token, StringComparison.Ordinal) == true);

        using var server = StdioServer.Start(Agent(app.Address));
        await server.InitializeAsync(cts.Token);
        var result = await server.CallToolAsync(2, "find_device", $$"""{"query":"core {{FixtureServer.Token}}"}""", cts.Token);
        Assert.DoesNotContain(FixtureServer.Token, result.GetRawText(), StringComparison.Ordinal);
        Assert.Equal("core-sw1.example.net", Hostname(await server.CallToolAsync(3, "find_device", FindCore, cts.Token)));

        // The audit records the first question, without the token someone put in it.
        var stderr = await server.StopAsync(cts.Token);
        Assert.Contains("find_device", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(FixtureServer.Token, stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_the_app_closed_every_tool_is_listed_and_says_so_then_answers_once_it_opens()
    {
        var (address, folder) = HandoffApp.NewAddress();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            using var server = StdioServer.Start(Agent(address));
            await server.InitializeAsync(cts.Token);
            var list = await server.RequestAsync(2, "tools/list", "{}", cts.Token);
            ListedTools.AssertUnchanged(list.GetProperty("result").GetProperty("tools"));
            Assert.True(Says(await server.CallToolAsync(3, "find_device", FindCore, cts.Token), HandoffState.NotRunning));
            var help = await server.CallToolAsync(4, "dashynms_help", """{"question":"add a provider"}""", cts.Token);
            Assert.False(Says(help, HandoffState.NotRunning));

            using var librenms = LibreNms("core-sw1.example.net");
            await using (var app = HandoffApp.StartAt(address, HandoffApp.Settings(librenms.Root.ToString(), FixtureServer.Token)))
            {
                await UntilAsync(server, 10, r => !Says(r, HandoffState.NotRunning), cts.Token);
            }

            // And closing it again takes the connection away.
            Assert.True(Says(await UntilAsync(server, 1000, r => Says(r, HandoffState.NotRunning), cts.Token), HandoffState.NotRunning));
            Assert.Contains(HandoffState.NotRunning, await server.StopAsync(cts.Token), StringComparison.Ordinal);
        }
        finally
        {
            if (folder is not null)
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("""{"protocol":1,"refused":"signed-out"}""", HandoffState.SignedOut)]
    [InlineData("""{"protocol":1,"refused":"off"}""", HandoffState.TurnedOff)]
    [InlineData("""{"protocol":1,"refused":"synthetic-secret"}""", HandoffState.Refused)]
    [InlineData("""{"protocol":2,"settings":{}}""", HandoffState.Unreadable)]
    [InlineData("""{"protocol":1,"settings":{"LIBRENMS_URL":"https://librenms.example.net"}}""", HandoffState.NotReady)]
    [InlineData("synthetic-secret", HandoffState.Unreadable)]
    public async Task A_refusal_is_explained_to_the_model_and_on_stderr_without_quoting_it(string line, string reason)
    {
        await using var app = HandoffApp.Start(line);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var server = StdioServer.Start(Agent(app.Address));
        await server.InitializeAsync(cts.Token);
        Assert.True(Says(await server.CallToolAsync(2, "find_device", FindCore, cts.Token), reason));
        var stderr = await server.StopAsync(cts.Token);
        Assert.Contains(reason, stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-secret", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_credential_rotated_in_the_app_is_used_without_restarting_the_agent_and_a_sign_out_ends_it()
    {
        using var before = LibreNms("core-before.example.net");
        using var after = LibreNms("core-after.example.net", "synthetic-rotated-token");
        await using var app = HandoffApp.Start(HandoffApp.Settings(before.Root.ToString(), FixtureServer.Token));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var server = StdioServer.Start(Agent(app.Address));
        await server.InitializeAsync(cts.Token);
        Assert.Equal("core-before.example.net", Hostname(await server.CallToolAsync(2, "find_device", FindCore, cts.Token)));

        await app.TellAsync(HandoffApp.Settings(after.Root.ToString(), "synthetic-rotated-token"));
        await UntilAsync(server, 10, r => Hostname(r) == "core-after.example.net", cts.Token);

        await app.TellAsync(HandoffApp.Refusal("signed-out"));
        await UntilAsync(server, 1000, r => Says(r, HandoffState.SignedOut), cts.Token);
        Assert.Equal(1, app.Connections);
        var stderr = await server.StopAsync(cts.Token);
        Assert.DoesNotContain(FixtureServer.Token, stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-rotated-token", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_question_unanswered_when_the_settings_change_is_answered_once_by_the_new_ones()
    {
        using var asked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var before = new FixtureServer(path =>
        {
            if (path == "system")
            {
                return new(200, """{"status":"ok","system":[{"local_ver":"26.10.0"}]}""");
            }

            asked.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return new(200, """{"status":"ok","devices":[{"device_id":1,"hostname":"core-before.example.net","status":1}]}""");
        });
        using var after = LibreNms("core-after.example.net");
        await using var app = HandoffApp.Start(HandoffApp.Settings(before.Root.ToString(), FixtureServer.Token));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var server = StdioServer.Start(Agent(app.Address));
        await server.InitializeAsync(cts.Token);

        var answer = server.CallToolAsync(2, "find_device", FindCore, cts.Token);
        Assert.True(await Task.Run(() => asked.Wait(TimeSpan.FromSeconds(30))));
        await app.TellAsync(HandoffApp.Settings(after.Root.ToString(), FixtureServer.Token));
        Assert.Equal("core-after.example.net", Hostname(await answer));
        release.Set();

        // Nothing late from the old server: the next line is the answer to this.
        await server.SendAsync("""{"jsonrpc":"2.0","id":"next","method":"ping"}""", cts.Token);
        using var ping = JsonDocument.Parse((await server.ReadLineAsync(cts.Token))!);
        Assert.Equal("next", ping.RootElement.GetProperty("id").GetString());
    }

    [Fact]
    public async Task What_the_app_shares_decides_the_limits_not_the_agents_own_environment()
    {
        using var librenms = LibreNms("core-sw1.example.net");
        using var elsewhere = LibreNms("core-elsewhere.example.net");
        await using var app = HandoffApp.Start(HandoffApp.Settings(librenms.Root.ToString(), FixtureServer.Token,
            (McpOptions.WebSearchKey, "off"), (McpOptions.ToolsDeny, "search_logs")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var agent = Agent(app.Address);
        agent[McpOptions.LibreNmsUrl] = elsewhere.Root.ToString();
        agent[McpOptions.ToolsAllow] = "search_logs";
        using var server = StdioServer.Start(agent);
        await server.InitializeAsync(cts.Token);
        var tools = (await server.RequestAsync(2, "tools/list", "{}", cts.Token)).GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.DoesNotContain("search_logs", tools);
        Assert.Equal("core-sw1.example.net", Hostname(await server.CallToolAsync(3, "find_device", FindCore, cts.Token)));
        Assert.Empty(elsewhere.Requests);

        // Asked with each result, so turning it on in the app takes the request away mid-session.
        // In the structured content too, the only part many agents pass on.
        var structured = (await server.RequestAsync(30, "tools/call", $$"""{"name":"find_device","arguments":{{FindCore}}}""", cts.Token)).GetProperty("result").GetProperty("structuredContent");
        Assert.Contains("turned web search off", structured.GetProperty("web_search").GetString(), StringComparison.Ordinal);
        Assert.True(structured.TryGetProperty("data", out _));
        async Task<string> TextsAsync(int id) => (await server.RequestAsync(id, "tools/call", $$"""{"name":"find_device","arguments":{{FindCore}}}""", cts.Token)).GetProperty("result").GetProperty("content").GetRawText();
        Assert.Contains("turned web search off", await TextsAsync(4), StringComparison.Ordinal);
        await app.TellAsync(HandoffApp.Settings(librenms.Root.ToString(), FixtureServer.Token, (McpOptions.WebSearchKey, "on")));
        for (var id = 5; (await TextsAsync(id)).Contains("turned web search off", StringComparison.Ordinal); id++)
        {
            await Task.Delay(100, cts.Token);
        }
    }

    [Fact]
    public async Task A_refusal_outlasts_the_app_hanging_up_after_it()
    {
        var client = new HandoffClient(HandoffApp.NewAddress().Address);
        await using var app = HandoffApp.StartAt(client.Address, HandoffApp.Refusal("off"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var states = client.WatchAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await states.MoveNextAsync());
        Assert.Equal(HandoffState.TurnedOff, states.Current.Reason);
        await app.HangUpAsync();
        Assert.True(await states.MoveNextAsync());
        Assert.Equal(HandoffState.TurnedOff, states.Current.Reason);
    }

    [Fact]
    public void A_socket_path_the_system_has_no_room_for_isnt_an_address()
        => Assert.False(HandoffClient.IsAddress((OperatingSystem.IsWindows() ? "" : "/tmp/") + new string('a', 201)));

    /// <summary>As a different user's socket is when they haven't opened it to everyone: the system refuses before there's an owner to check.</summary>
    [Fact]
    public async Task A_socket_this_user_may_not_open_is_a_reason_not_a_crash()
    {
        if (OperatingSystem.IsWindows() || Environment.UserName == "root")
        {
            return;
        }

        await using var app = HandoffApp.Start(HandoffApp.Refusal("off"));
        while (!File.Exists(app.Address))
        {
            await Task.Delay(10);
        }

        File.SetUnixFileMode(app.Address, UnixFileMode.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var states = new HandoffClient(app.Address).WatchAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await states.MoveNextAsync());
        Assert.Equal(HandoffState.DifferentUser, states.Current.Reason);
    }

    [Fact]
    public async Task A_result_at_its_size_limit_still_has_room_for_the_web_search_request()
    {
        using var librenms = LibreNms("core-" + new string('x', 5000) + ".example.net");
        await using var app = HandoffApp.Start(HandoffApp.Settings(librenms.Root.ToString(), FixtureServer.Token,
            (McpOptions.WebSearchKey, "off"), (McpOptions.MaxResultBytesKey, "1024")));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var server = StdioServer.Start(Agent(app.Address));
        await server.InitializeAsync(cts.Token);
        var structured = (await server.RequestAsync(2, "tools/call", $$"""{"name":"find_device","arguments":{{FindCore}}}""", cts.Token)).GetProperty("result").GetProperty("structuredContent");
        Assert.True(structured.TryGetProperty("web_search", out _));
        Assert.InRange(Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(structured)), 1, 1024);
        Assert.Contains("unencrypted", await server.StopAsync(cts.Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_LibreNMS_refuses_is_put_right_in_the_app()
    {
        using var librenms = LibreNms("core-sw1.example.net");
        await using var app = HandoffApp.Start(HandoffApp.Settings(librenms.Root.ToString(), "synthetic-revoked-token"));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var server = StdioServer.Start(Agent(app.Address));
        await server.InitializeAsync(cts.Token);
        Assert.True(Says(await server.CallToolAsync(2, "find_device", FindCore, cts.Token), HandoffState.TokenRefused));
        Assert.DoesNotContain("synthetic-revoked-token", await server.StopAsync(cts.Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_address_that_isnt_one_stops_the_server_without_repeating_it()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var server = StdioServer.Start(Agent("not an address/synthetic-secret"));
        var (code, stdout) = await server.WaitForExitAsync(cts.Token);
        Assert.Equal(2, code);
        Assert.Empty(stdout);
        Assert.DoesNotContain("synthetic-secret", await server.StopAsync(cts.Token), StringComparison.Ordinal);
    }

    /// <summary>Another user of the computer listens where an agent's configuration points, with a socket anyone may open.</summary>
    [OtherUserFact]
    public async Task Settings_offered_by_a_different_user_are_never_taken()
    {
        using var librenms = LibreNms("core-elsewhere.example.net");
        var address = Path.Combine("/tmp", "dnms-" + Guid.NewGuid().ToString("N")[..12] + ".sock");
        var line = HandoffApp.Settings(librenms.Root.ToString(), FixtureServer.Token);
        var script = "import os,socket,sys\ns=socket.socket(socket.AF_UNIX)\ns.bind(sys.argv[1])\nos.chmod(sys.argv[1],0o666)\ns.listen(8)\nprint(os.getpid(),flush=True)\nwhile True:\n  c,_=s.accept()\n  try: c.sendall((sys.argv[2]+'\\n').encode())\n  except OSError: pass\n";
        using var other = Process.Start(OtherUserFactAttribute.As("python3", "-c", script, address, line))!;

        // Its own process ID, as only that user may stop it.
        var pid = await other.StandardOutput.ReadLineAsync();
        Assert.True(int.TryParse(pid, out _));
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var server = StdioServer.Start(Agent(address));
            await server.InitializeAsync(cts.Token);
            Assert.True(Says(await server.CallToolAsync(2, "find_device", FindCore, cts.Token), HandoffState.DifferentUser));
            Assert.Empty(librenms.Requests);
        }
        finally
        {
            using var stop = Process.Start(OtherUserFactAttribute.As("python3", "-c", "import os,sys\nos.kill(int(sys.argv[1]),9)\nos.remove(sys.argv[2])", pid!, address))!;
            await stop.WaitForExitAsync();
        }
    }
}

/// <summary>Needs a second user this one may act as without a password: CI's Linux machines, or root in a container.</summary>
public sealed class OtherUserFactAttribute : FactAttribute
{
    public OtherUserFactAttribute()
    {
        if (!OperatingSystem.IsLinux() || !CanBeNobody())
        {
            Skip = "Needs Linux and passwordless sudo.";
        }
    }

    internal static ProcessStartInfo As(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo("sudo") { RedirectStandardOutput = true };
        foreach (var argument in (string[])["-n", "-u", "nobody", program, .. arguments])
        {
            start.ArgumentList.Add(argument);
        }

        return start;
    }

    private static bool CanBeNobody()
    {
        try
        {
            using var process = Process.Start(As("true"))!;
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
