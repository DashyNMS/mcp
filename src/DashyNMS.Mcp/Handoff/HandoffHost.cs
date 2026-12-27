using System.IO.Pipelines;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DashyNMS.Mcp.Handoff;

/// <summary>One server and the settings it was started with, spoken to in memory as an agent would over stdio.</summary>
internal sealed class HandoffHost : IAsyncDisposable
{
    private readonly Pipe _input = new(new PipeOptions(pauseWriterThreshold: 0));
    private readonly Pipe _output = new();
    private readonly Stream _toServer;
    private readonly IHost _host;
    private Task _reading = Task.CompletedTask;

    public HandoffHost(McpOptions options)
    {
        Options = options;
        _toServer = _input.Writer.AsStream();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.AddDashyNmsLogging();
        builder.Services.AddDashyNmsServer(options).WithStreamServerTransport(_input.Reader.AsStream(), _output.Writer.AsStream());

        // A signal ends the process. Each server listening for it as well would only stop itself.
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        _host = builder.Build();
    }

    public McpOptions Options { get; }

    public IServiceProvider Services => _host.Services;

    /// <summary>Cancelled when the server stops, whoever stopped it.</summary>
    public CancellationToken Stopping => _host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

    public async Task StartAsync(Action<HandoffHost, string> onLine, CancellationToken cancellationToken)
    {
        _reading = Task.Run(async () =>
        {
            using var reader = new StreamReader(_output.Reader.AsStream(), new UTF8Encoding(false));
            while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                onLine(this, line);
            }
        }, CancellationToken.None);
        await _host.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Never waits: the pipe has no limit, and what an agent sends is small.</summary>
    public void Send(string line)
    {
        try
        {
            _toServer.Write(Encoding.UTF8.GetBytes(line + "\n"));
            _toServer.Flush();
        }
        catch (InvalidOperationException)
        {
            // Stopping. Whatever is unanswered goes to the next one.
        }
    }

    public async ValueTask DisposeAsync()
    {
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            try
            {
                await _host.StopAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Long enough. Nothing it says from here is passed on.
            }
        }

        await _input.Writer.CompleteAsync().ConfigureAwait(false);
        _host.Dispose();
        await _output.Writer.CompleteAsync().ConfigureAwait(false);
        await _reading.ConfigureAwait(false);
    }

    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
