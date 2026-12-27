using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace DashyNMS.Mcp.Tests;

/// <summary>Stands in for the DashyNMS app's end of the handoff: hands every server that connects what it was last told to.</summary>
internal sealed class HandoffApp : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<NamedPipeServerStream> _connected = [];
    private readonly Task _serving;
    private readonly string? _folder;
    private string _line;

    private HandoffApp(string line, string address, string? folder)
    {
        (_line, Address, _folder) = (line, address, folder);
        _serving = ServeAsync();
    }

    public string Address { get; }

    public int Connections { get; private set; }

    public static HandoffApp Start(string line)
    {
        var (address, folder) = NewAddress();
        return new(line, address, folder);
    }

    /// <summary>The app opening again where an agent's configuration already points.</summary>
    public static HandoffApp StartAt(string address, string line) => new(line, address, null);

    /// <summary>Short, as a socket's path has little over 100 characters.</summary>
    public static (string Address, string? Folder) NewAddress()
    {
        if (OperatingSystem.IsWindows())
        {
            return ("dashynms-test-" + Guid.NewGuid().ToString("N"), null);
        }

        var folder = Path.Combine("/tmp", "dnms-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        return (Path.Combine(folder, "mcp.sock"), folder);
    }

    public static string Settings(string url, string token, params (string Key, string Value)[] more)
        => JsonSerializer.Serialize(new
        {
            protocol = 1,
            settings = more.Append((McpOptions.LibreNmsUrl, url)).Append((McpOptions.LibreNmsToken, token)).ToDictionary(s => s.Item1, s => s.Item2),
        });

    public static string Refusal(string code) => JsonSerializer.Serialize(new { protocol = 1, refused = code });

    public async Task TellAsync(string line)
    {
        _line = line;
        foreach (var pipe in _connected.Where(p => p.IsConnected))
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
        }
    }

    /// <summary>Closes every connection but keeps listening.</summary>
    public async Task HangUpAsync()
    {
        foreach (var pipe in _connected.ToArray())
        {
            await pipe.DisposeAsync();
        }

        _connected.Clear();
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(Address, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(_stop.Token);
                Connections++;
                _connected.Add(pipe);
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                await reader.ReadLineAsync(_stop.Token);
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(_line + "\n"), _stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                await pipe.DisposeAsync();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _serving;
        foreach (var pipe in _connected)
        {
            await pipe.DisposeAsync();
        }

        if (_folder is not null)
        {
            Directory.Delete(_folder, recursive: true);
        }
    }
}
