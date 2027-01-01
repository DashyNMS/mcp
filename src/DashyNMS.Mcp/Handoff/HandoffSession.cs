using System.Text.Json;
using System.Text.Json.Nodes;

namespace DashyNMS.Mcp.Handoff;

/// <summary>
/// The agent's side of a session that outlives the servers answering it. It
/// remembers how the session began and what hasn't been answered, so a server
/// started with new settings carries on where the last one stopped.
/// </summary>
/// <remarks>
/// Agents start a stdio server once and few start it again, so ending the
/// process whenever a setting changed in DashyNMS would leave them without
/// tools. An unanswered question is asked again of the new server rather than
/// answered by the old one: every tool offered here only reads, and the old server's answer
/// would come from an account that may no longer be allowed it.
/// </remarks>
internal sealed class HandoffSession(TextWriter output)
{
    private readonly Lock _sync = new();
    private readonly List<(string Id, string Line)> _unanswered = [];
    private string? _initialize;
    private string? _initializeId;
    private string? _initialized;
    private HandoffHost? _current;
    private (HandoffHost Host, TaskCompletionSource Answered)? _joining;

    /// <summary>A line from the agent: remembered if it matters later, and passed on if a server is there to take it.</summary>
    public void FromAgent(string line)
    {
        lock (_sync)
        {
            var message = Parse(line);
            var method = Text(message, "method");
            var id = Id(message);
            if (method is not null && id is not null)
            {
                if (method == "initialize")
                {
                    (_initialize, _initializeId) = (line, id);
                }

                _unanswered.Add((id, line));
            }
            else if (method == "notifications/initialized")
            {
                _initialized = line;
            }
            else if (method == "notifications/cancelled" && message?["params"] is JsonObject parameters && parameters["requestId"] is { } cancelled)
            {
                _unanswered.RemoveAll(r => r.Id == cancelled.ToJsonString());
            }

            _current?.Send(line);
        }
    }

    /// <summary>
    /// A line from a server, passed on only while it's the current one. An
    /// answer to something the agent isn't waiting for, such as the handshake
    /// repeated for a new server, goes no further.
    /// </summary>
    public void FromServer(HandoffHost host, string line)
    {
        lock (_sync)
        {
            if (_joining is { } joining && ReferenceEquals(joining.Host, host))
            {
                if (Id(Parse(line)) == _initializeId)
                {
                    joining.Answered.TrySetResult();
                }

                return;
            }

            if (!ReferenceEquals(_current, host))
            {
                return;
            }

            var message = Parse(line);
            if (message is not null && !message.ContainsKey("method") && Id(message) is { } id && _unanswered.RemoveAll(r => r.Id == id) == 0)
            {
                return;
            }

            output.WriteLine(line);
            output.Flush();
        }
    }

    /// <summary>From here nothing the current server says reaches the agent.</summary>
    public HandoffHost? Detach()
    {
        lock (_sync)
        {
            var host = _current;
            _current = null;
            return host;
        }
    }

    public bool IsCurrent(HandoffHost host)
    {
        lock (_sync)
        {
            return ReferenceEquals(_current, host);
        }
    }

    /// <summary>Forgets a server that didn't finish joining.</summary>
    public void Abandon(HandoffHost host)
    {
        lock (_sync)
        {
            _joining = _joining?.Host == host ? null : _joining;
            _current = ReferenceEquals(_current, host) ? null : _current;
        }
    }

    /// <summary>Repeats the handshake for a new server, if the agent has had it, then gives it everything unanswered.</summary>
    public async Task AttachAsync(HandoffHost host, bool toolsChanged, CancellationToken cancellationToken)
    {
        TaskCompletionSource? answered = null;
        lock (_sync)
        {
            if (_initialize is not null && _unanswered.All(r => r.Id != _initializeId))
            {
                answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _joining = (host, answered);
                host.Send(_initialize);
            }
        }

        if (answered is not null)
        {
            await answered.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        }

        lock (_sync)
        {
            // Superseded meanwhile: these settings mustn't answer anything.
            cancellationToken.ThrowIfCancellationRequested();
            _joining = null;
            if (_initialized is not null)
            {
                host.Send(_initialized);
            }

            foreach (var (_, line) in _unanswered)
            {
                host.Send(line);
            }

            _current = host;
            if (toolsChanged && _initialized is not null)
            {
                output.WriteLine("""{"jsonrpc":"2.0","method":"notifications/tools/list_changed"}""");
                output.Flush();
            }
        }
    }

    /// <summary>The message, or null for what isn't one: that goes to the server as it is, which says so.</summary>
    private static JsonObject? Parse(string line)
    {
        try
        {
            // Counting reads it through, so a name given twice is found here rather than at each use.
            var message = JsonNode.Parse(line) as JsonObject;
            _ = message?.Count;
            _ = (message?["params"] as JsonObject)?.Count;
            return message;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject? message, string name)
        => message?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>As JSON, so 1 and "1" stay the different IDs they are.</summary>
    private static string? Id(JsonObject? message) => message?["id"]?.ToJsonString();
}
