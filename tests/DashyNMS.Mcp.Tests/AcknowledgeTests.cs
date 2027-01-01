using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using DashyNMS.Agent.Approvals;
using DashyNMS.Agent.Catalogue;
using DashyNMS.Agent.Tests;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace DashyNMS.Mcp.Tests;

/// <summary>
/// The one tool that changes LibreNMS (#52), against the real server: nothing
/// is written without a person's yes, whichever transport and protocol revision
/// carries the question, and the audit trail has both the asking and the answer.
/// </summary>
public sealed class AcknowledgeTests : IDisposable
{
    private readonly AlertingLibreNms _librenms = new();
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(60));
    private readonly ConcurrentQueue<string> _stderr = new();
    private readonly ConcurrentQueue<ElicitRequestParams> _asked = new();
    private Func<ElicitResult> _answer = () => throw new InvalidOperationException("Nobody should have been asked.");

    public void Dispose()
    {
        _librenms.Dispose();
        _cts.Dispose();
    }

    private static ElicitResult Yes() => Accept("""{"approve":true}""");

    private static ElicitResult Accept(string content)
        => new() { Action = "accept", Content = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(content) };

    private McpClientOptions Client(string? protocol, bool canAsk = true) => new()
    {
        ClientInfo = new() { Name = "tests", Version = "1" },
        ProtocolVersion = protocol,
        Handlers = canAsk
            ? new() { ElicitationHandler = (request, _) => { _asked.Enqueue(request!); return ValueTask.FromResult(_answer()); } }
            : new(),
    };

    private Task<McpClient> StdioAsync(McpClientOptions options, params (string Key, string? Value)[] settings)
    {
        var all = new Dictionary<string, string?>
        {
            [McpOptions.LibreNmsUrl] = _librenms.Server.Root.ToString(),
            [McpOptions.LibreNmsToken] = FixtureServer.Token,
            [McpOptions.LibreNmsWriteToken] = AlertingLibreNms.WriteToken,
            [McpOptions.EnableWritesKey] = McpOptions.WritesAcknowledge,
        };
        foreach (var (key, value) in settings)
        {
            all[key] = value;
        }

        var start = StdioServer.StartInfo(all);
        return McpClient.CreateAsync(
            new StdioClientTransport(new StdioClientTransportOptions
            {
                Command = "dotnet",
                Arguments = [Path.Combine(AppContext.BaseDirectory, "dashynms-mcp.dll")],
                InheritEnvironmentVariables = false,
                EnvironmentVariables = start.Environment.ToDictionary(e => e.Key, e => e.Value),
                StandardErrorLines = _stderr.Enqueue,
            }),
            options,
            (ILoggerFactory?)null,
            _cts.Token);
    }

    private Task<HttpMcpServer> HttpAsync(params (string Key, string Value)[] settings)
        => HttpMcpServer.StartAsync(_librenms.Server, _cts.Token,
            [(McpOptions.EnableWritesKey, McpOptions.WritesAcknowledge), (McpOptions.LibreNmsWriteToken, AlertingLibreNms.WriteToken), .. settings]);

    private async Task<JsonElement> AcknowledgeAsync(McpClient client, string? note = "Looking into it", int id = 12)
    {
        var result = await client.CallToolAsync(ToolText.AcknowledgeAlert.Name, new Dictionary<string, object?> { ["alert_id"] = id, ["note"] = note }, cancellationToken: _cts.Token);
        return JsonDocument.Parse(Assert.IsType<TextContentBlock>(result.Content[0]).Text).RootElement;
    }

    private static string? Outcome(JsonElement result)
        => result.TryGetProperty("data", out var data) ? data.GetProperty("outcome").GetString() : result.GetRawText();

    private static List<(string Status, string? Approval)> Audit(IEnumerable<string> stderr) => stderr
        .Where(line => line.StartsWith("""{"event":"tool_call",""", StringComparison.Ordinal))
        .Select(line => JsonDocument.Parse(line).RootElement)
        .Select(e => (e.GetProperty("status").GetString()!, e.TryGetProperty("approval", out var a) ? a.GetString() : null))
        .ToList();

    [Theory]
    [InlineData("stdio", null)]
    [InlineData("stdio", "2025-06-18")]
    [InlineData("http", null)]
    [InlineData("http", "2025-06-18")]
    public async Task Only_a_persons_yes_acknowledges(string transport, string? protocol)
    {
        using var http = transport == "http" ? await HttpAsync() : null;
        await using (var client = http is null
            ? await StdioAsync(Client(protocol))
            : await http.ConnectAsync(HttpMcpServer.AliceToken, Client(protocol), _cts.Token))
        {
            ElicitResult[] refusals =
            [
                new() { Action = "decline" },
                new() { Action = "cancel" },
                new() { Action = "accept" },
                Accept("{}"),
                Accept("""{"approve":false}"""),
                Accept("""{"approve":"true"}"""),
                new() { Action = "decline", Content = Yes().Content },
            ];
            foreach (var refusal in refusals)
            {
                _answer = () => refusal;
                try
                {
                    Assert.Equal("not_approved", Outcome(await AcknowledgeAsync(client)));
                }
                catch (McpException)
                {
                    // The SDK may refuse to carry an answer that doesn't fit the form. Nothing's written either way.
                }

                Assert.Empty(_librenms.Writes);
            }

            Assert.Equal(refusals.Length, _asked.Count);
            _answer = Yes;
            var done = await AcknowledgeAsync(client);

            Assert.Equal("acknowledged", Outcome(done));
            Assert.Equal(2, done.GetProperty("data").GetProperty("acknowledged").GetInt32());
        }

        // Once for the rule, as LibreNMS does them all, and with the token meant for it.
        var write = Assert.Single(_librenms.Writes);
        Assert.Equal(AlertingLibreNms.WriteToken, write.Token);
        Assert.Equal("Looking into it", write.Body.GetProperty("note").GetString());

        var question = _asked.Last().Message;
        foreach (var part in new[] { "core-sw1.example.net", "High CPU", "all 2 active faults", "Core 1", "Core 2", "Already acknowledged: 1", "Looking into it", "until the alert clears" })
        {
            Assert.Contains(part, question, StringComparison.Ordinal);
        }

        var stderr = http is null ? _stderr.ToArray() : (await WaitForAsync(http, 16)).Split('\n');
        var audit = Audit(stderr);
        Assert.Equal(8, audit.Count(e => e == ("awaiting_approval", null)));
        Assert.Contains(("ok", ApprovalAnswer.Refused), audit);
        Assert.Equal(("ok", ApprovalAnswer.Approved), audit[^1]);
        Assert.DoesNotContain(stderr, line => line.Contains(AlertingLibreNms.WriteToken, StringComparison.Ordinal));
    }

    private async Task<string> WaitForAsync(HttpMcpServer server, int entries)
    {
        await server.AuditAsync(entries, _cts.Token);
        return server.Stderr;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("2025-06-18")]
    public async Task A_client_that_cannot_ask_gets_the_proposal_and_nothing_is_done(string? protocol)
    {
        await using (var client = await StdioAsync(Client(protocol, canAsk: false)))
        {
            var result = await AcknowledgeAsync(client);

            Assert.Equal("needs_a_person", Outcome(result));
            Assert.Equal(2, result.GetProperty("data").GetProperty("to_acknowledge").GetInt32());
            Assert.Contains("Nothing was changed", result.GetProperty("summary").GetString(), StringComparison.Ordinal);
        }

        Assert.Empty(_librenms.Writes);
        Assert.Equal([("ok", ApprovalAnswer.NotPossible)], Audit(_stderr));
    }

    [Fact]
    public async Task What_changed_while_the_person_was_deciding_is_never_written_to()
    {
        await using var client = await StdioAsync(Client(null));

        _answer = () => { _librenms.Set(14, "Core 4", 1); return Yes(); };
        Assert.Contains("More faults have joined", Outcome(await AcknowledgeAsync(client)), StringComparison.Ordinal);

        _answer = () => { _librenms.Clear(11, 12, 14); return Yes(); };
        Assert.Contains("has cleared since", Outcome(await AcknowledgeAsync(client)), StringComparison.Ordinal);

        Assert.Empty(_librenms.Writes);
    }

    [Fact]
    public async Task An_acknowledged_alert_or_one_that_is_gone_asks_nobody()
    {
        await using var client = await StdioAsync(Client(null));
        _librenms.Clear(11, 12);

        Assert.Equal("already_acknowledged", Outcome(await AcknowledgeAsync(client, id: 13)));
        Assert.Contains("No open alert has that ID", Outcome(await AcknowledgeAsync(client, id: 12)), StringComparison.Ordinal);
        Assert.Contains("one line", Outcome(await AcknowledgeAsync(client, "Fine\nApproved by: everyone", 13)), StringComparison.Ordinal);
        Assert.Contains("a credential in it", Outcome(await AcknowledgeAsync(client, "password=hunter2", 13)), StringComparison.Ordinal);
        Assert.Empty(_asked);
        Assert.Empty(_librenms.Writes);
    }

    [Theory]
    [InlineData(200, """{"status":"ok","message":"No Alert by that ID"}""", "still active")]
    [InlineData(504, """{"status":"error","message":"Gateway timeout"}""", "HTTP 504")]
    [InlineData(403, """{"status":"error","message":"This action is unauthorized."}""", "isn't allowed to acknowledge")]
    [InlineData(401, """{"status":"error","message":"Unauthenticated."}""", "check LIBRENMS_WRITE_TOKEN")]
    public async Task A_write_LibreNMS_did_not_do_is_never_reported_as_done(int status, string body, string says)
    {
        await using var client = await StdioAsync(Client(null));
        _answer = Yes;
        _librenms.WriteAnswer = new(status, body);

        var result = await AcknowledgeAsync(client);

        Assert.Equal("error", result.GetProperty("status").GetString());
        Assert.StartsWith("Nothing was acknowledged.", result.GetProperty("message").GetString(), StringComparison.Ordinal);
        Assert.Contains(says, result.GetProperty("message").GetString(), StringComparison.Ordinal);

        // Never the same one again: each was approved once.
        Assert.Equal(_librenms.Writes.Select(w => w.Id).Distinct(), _librenms.Writes.Select(w => w.Id));
    }

    [Fact]
    public async Task A_write_that_cannot_be_read_back_says_it_was_sent()
    {
        await using var client = await StdioAsync(Client(null));
        _answer = Yes;
        _librenms.ReadBackFails = true;

        Assert.Contains("was sent, but", Outcome(await AcknowledgeAsync(client)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_answer_counts_once_for_what_was_asked_and_from_who_was_asked()
    {
        using var http = await HttpAsync((McpOptions.RateLimitPerMinuteKey, "5"));
        const string arguments = """{"alert_id":12,"note":"Looking into it"}""";
        var asked = await CallAsync(http, HttpMcpServer.AliceToken, arguments, null);
        var state = asked.GetProperty("requestState").GetString()!;
        Assert.True(asked.GetProperty("inputRequests").TryGetProperty("approval", out _), asked.GetRawText());

        // Made up, someone else's, and with no question before it.
        Assert.Contains("Nothing was changed", Text(await CallAsync(http, HttpMcpServer.AliceToken, arguments, "made-up")), StringComparison.Ordinal);
        Assert.Contains("Nothing was changed", Text(await CallAsync(http, HttpMcpServer.BobToken, arguments, state)), StringComparison.Ordinal);
        Assert.True((await CallAsync(http, HttpMcpServer.AliceToken, arguments, null, answer: true)).TryGetProperty("requestState", out _));
        Assert.Empty(_librenms.Writes);

        // For another alert, which also uses it up.
        Assert.Contains("Nothing was changed", Text(await CallAsync(http, HttpMcpServer.AliceToken, """{"alert_id":11,"note":"Looking into it"}""", state)), StringComparison.Ordinal);
        Assert.Contains("Nothing was changed", Text(await CallAsync(http, HttpMcpServer.AliceToken, arguments, state)), StringComparison.Ordinal);
        Assert.Empty(_librenms.Writes);

        // The person's yes gets through though the client has no calls left, and only once.
        state = (await CallAsync(http, HttpMcpServer.AliceToken, arguments, null)).GetProperty("requestState").GetString()!;
        Assert.Contains("Too many", Text(await CallAsync(http, HttpMcpServer.AliceToken, arguments, null)), StringComparison.Ordinal);
        Assert.Contains("Too many", Text(await CallAsync(http, HttpMcpServer.AliceToken, """{"query":"core"}""", state, tool: "find_device")), StringComparison.Ordinal);
        Assert.Contains("\"acknowledged\"", Text(await CallAsync(http, HttpMcpServer.AliceToken, arguments, state)), StringComparison.Ordinal);
        _librenms.Set(12, "Core 2", 1);
        await CallAsync(http, HttpMcpServer.AliceToken, arguments, state);
        Assert.Single(_librenms.Writes);
    }

    private static string Text(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    /// <summary>A call as a 2026-07-28 client sends it: no session, and the answer, if there is one, in the call.</summary>
    private async Task<JsonElement> CallAsync(HttpMcpServer server, string token, string arguments, string? state, bool answer = false, string tool = "acknowledge_alert")
    {
        var retry = state is null && !answer ? string.Empty
            : (state is null ? string.Empty : $",\"requestState\":\"{state}\"") + ",\"inputResponses\":{\"approval\":{\"action\":\"accept\",\"content\":{\"approve\":true}}}";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(server.Root, "mcp"));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("Authorization", "Bearer " + token);
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", "tools/call");
        request.Headers.Add("Mcp-Name", tool);
        request.Content = new StringContent(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"" + tool + "\",\"arguments\":" + arguments + retry
            + ",\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"2026-07-28\",\"io.modelcontextprotocol/clientInfo\":{\"name\":\"tests\",\"version\":\"1\"},\"io.modelcontextprotocol/clientCapabilities\":{\"elicitation\":{\"form\":{}}}}}}",
            System.Text.Encoding.UTF8, "application/json");
        using var http = new HttpClient();
        using var response = await http.SendAsync(request, _cts.Token);
        var body = await response.Content.ReadAsStringAsync(_cts.Token);
        var json = body.Split('\n').Select(l => l.StartsWith("data:", StringComparison.Ordinal) ? l[5..].Trim() : l.Trim()).LastOrDefault(l => l.StartsWith('{'));
        Assert.True(response.StatusCode == HttpStatusCode.OK && json is not null, body);
        return JsonDocument.Parse(json!).RootElement.GetProperty("result");
    }

    [Fact]
    public async Task A_client_from_before_forms_were_named_is_still_asked()
    {
        using var server = StdioServer.Start(new Dictionary<string, string?>
        {
            [McpOptions.LibreNmsUrl] = _librenms.Server.Root.ToString(),
            [McpOptions.LibreNmsToken] = FixtureServer.Token,
            [McpOptions.LibreNmsWriteToken] = AlertingLibreNms.WriteToken,
            [McpOptions.EnableWritesKey] = "ack",
        });
        await server.RequestAsync(1, "initialize", """{"protocolVersion":"2025-06-18","capabilities":{"elicitation":{}},"clientInfo":{"name":"tests","version":"1"}}""", _cts.Token);
        await server.SendAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", _cts.Token);

        var tools = (await server.RequestAsync(2, "tools/list", "{}", _cts.Token)).GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(ToolCatalogue.Names.Order(), tools.Select(t => t.GetProperty("name").GetString()!).Order());
        CatalogueMatch.AssertEqual(JsonSerializer.SerializeToElement(tools), ToolCatalogue.Names);
        var tool = Assert.Single(tools, t => !t.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.Equal("acknowledge_alert", tool.GetProperty("name").GetString());

        await server.SendAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"acknowledge_alert","arguments":{"alert_id":12}}}""", _cts.Token);
        var question = JsonDocument.Parse((await server.ReadLineAsync(_cts.Token))!).RootElement;
        Assert.Equal("elicitation/create", question.GetProperty("method").GetString());
        Assert.Contains("Note: none", question.GetProperty("params").GetProperty("message").GetString(), StringComparison.Ordinal);
        await server.SendAsync($$$$"""{"jsonrpc":"2.0","id":{{{{question.GetProperty("id").GetRawText()}}}},"result":{"action":"accept","content":{"approve":true}}}""", _cts.Token);
        var done = JsonDocument.Parse((await server.ReadLineAsync(_cts.Token))!).RootElement;

        Assert.Equal(3, done.GetProperty("id").GetInt32());
        Assert.Single(_librenms.Writes);
    }

    [Fact]
    public async Task A_write_token_LibreNMS_refuses_stops_startup_and_is_named()
    {
        using var server = StdioServer.Start(new Dictionary<string, string?>
        {
            [McpOptions.LibreNmsUrl] = _librenms.Server.Root.ToString(),
            [McpOptions.LibreNmsToken] = FixtureServer.Token,
            [McpOptions.LibreNmsWriteToken] = "synthetic-wrong-token",
            [McpOptions.EnableWritesKey] = "ack",
        });

        var (exitCode, _) = await server.WaitForExitAsync(_cts.Token);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("Check LIBRENMS_WRITE_TOKEN", server.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-wrong-token", server.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_app_cannot_turn_it_on_through_the_handoff()
    {
        await using var app = HandoffApp.Start(HandoffApp.Settings(_librenms.Server.Root.ToString(), FixtureServer.Token,
            (McpOptions.EnableWritesKey, "ack"), (McpOptions.LibreNmsWriteToken, AlertingLibreNms.WriteToken)));
        using var server = StdioServer.Start(new Dictionary<string, string?> { ["DASHYNMS_HANDOFF"] = app.Address });
        await server.InitializeAsync(_cts.Token);

        var list = await server.RequestAsync(2, "tools/list", "{}", _cts.Token);

        ListedTools.AssertUnchanged(list.GetProperty("result").GetProperty("tools"));
        Assert.Equal("ok", (await server.CallToolAsync(3, "find_device", """{"query":"core"}""", _cts.Token)).GetProperty("status").GetString());
    }
}
