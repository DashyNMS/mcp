using System.Net;
using System.Text;
using System.Text.Json;
using DashyNMS.Agent.Tests;

namespace DashyNMS.Mcp.Tests;

/// <summary>
/// A LibreNMS 26.10 that keeps its faults and acknowledges them as the real one
/// does: all of a rule's on a device at once. Reads need either token; a write
/// needs the one that may.
/// </summary>
internal sealed class AlertingLibreNms : IDisposable
{
    public const string WriteToken = "synthetic-write-token";

    private readonly Lock _sync = new();
    private readonly Dictionary<int, (string Entity, int State)> _faults = new() { [11] = ("Core 1", 1), [12] = ("Core 2", 1), [13] = ("Core 3", 2) };
    private readonly List<(int Id, string? Token, JsonElement Body)> _writes = [];

    public AlertingLibreNms() => Server = new FixtureServer(
        _ => null,
        Answer,
        request => request.Headers["X-Auth-Token"] is FixtureServer.Token or WriteToken);

    public FixtureServer Server { get; }

    /// <summary>Answers every write with this, changing nothing.</summary>
    public Answer? WriteAnswer { get; set; }

    /// <summary>Whether reading the faults fails once something has been written.</summary>
    public bool ReadBackFails { get; set; }

    public IReadOnlyList<(int Id, string? Token, JsonElement Body)> Writes
    {
        get
        {
            lock (_sync)
            {
                return _writes.ToArray();
            }
        }
    }

    public void Set(int id, string entity, int state)
    {
        lock (_sync)
        {
            _faults[id] = (entity, state);
        }
    }

    public void Clear(params int[] ids)
    {
        lock (_sync)
        {
            foreach (var id in ids)
            {
                _faults.Remove(id);
            }
        }
    }

    private Answer? Answer(HttpListenerRequest request)
    {
        var path = request.Url!.AbsolutePath["/api/v0/".Length..];
        lock (_sync)
        {
            if (request.HttpMethod == "PUT")
            {
                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                var id = int.Parse(path["faults/".Length..], System.Globalization.CultureInfo.InvariantCulture);
                _writes.Add((id, request.Headers["X-Auth-Token"], JsonDocument.Parse(reader.ReadToEnd()).RootElement));
                if (WriteAnswer is not null)
                {
                    return WriteAnswer;
                }

                foreach (var fault in _faults.Keys.ToList())
                {
                    _faults[fault] = (_faults[fault].Entity, 2);
                }

                return new(200, """{"status":"ok","message":"Alert has been acknowledged"}""");
            }

            return path switch
            {
                "system" => new(200, """{"status":"ok","system":[{"local_ver":"26.10.0"}]}"""),
                "devices" => new(200, """{"status":"ok","devices":[{"device_id":1,"hostname":"core-sw1.example.net","status":1}]}"""),
                "rules/5" => new(200, """{"status":"ok","rules":[{"id":5,"name":"High CPU","severity":"warning","notify_per_entity":false}]}"""),
                "faults" when ReadBackFails && _writes.Count > 0 => new(500, """{"status":"error","message":"synthetic failure"}"""),
                _ when path == "faults" || path.StartsWith("faults/", StringComparison.Ordinal) => new(200, Faults(path["faults".Length..].TrimStart('/'))),
                _ => null,
            };
        }
    }

    /// <summary>One by ID or all of them. An ID that isn't there is an empty list, as on the real one, not a 404.</summary>
    private string Faults(string id)
        => $$"""{"status":"ok","alerts":[{{string.Join(",", _faults.Where(f => id.Length == 0 || id == $"{f.Key}").Select(f => Fault(f.Key, f.Value.Entity, f.Value.State)))}}]}""";

    private static string Fault(int id, string entity, int state) => JsonSerializer.Serialize(new
    {
        id,
        device_id = 1,
        rule_id = 5,
        state,
        severity = "warning",
        name = "High CPU",
        hostname = "core-sw1.example.net",
        timestamp = "2026-10-17 09:00:00",
        entity_type = "processor",
        entity_id = id,
        entity_key = $"processor:{id}",
        details = new { rule = new[] { new { processor_id = id, processor_descr = entity, processor_usage = 95 } } },
    });

    public void Dispose() => Server.Dispose();
}
