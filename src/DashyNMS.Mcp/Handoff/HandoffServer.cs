using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace DashyNMS.Mcp.Handoff;

/// <summary>
/// Runs the server for an agent with settings from the running DashyNMS app
/// (#201). Whatever the app says, the agent's session carries on: with the
/// tools answering, or with each one saying why it can't.
/// </summary>
internal static class HandoffServer
{
    /// <summary>LibreNMS gets this long to answer before the agent is let in anyway: agents give up on a slow start.</summary>
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan RefusedRetryDelay = TimeSpan.FromMinutes(1);

    public static async Task<int> RunAsync(string address, Stream input, Stream output)
    {
        using var stop = new CancellationTokenSource();
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        await using var writer = new StreamWriter(output, new UTF8Encoding(false)) { NewLine = "\n" };
        var session = new HandoffSession(writer);
        var agent = Task.Run(async () =>
        {
            while (await reader.ReadLineAsync(stop.Token).ConfigureAwait(false) is { } line)
            {
                session.FromAgent(line);
            }
        });
        var serving = ServeAsync(address, session, stop.Token);

        // The agent closing its end is how a session ends.
        await Task.WhenAny(agent, serving).ConfigureAwait(false);
        var ended = agent.IsCompleted;
        await stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await serving.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Asked to stop.
        }

        if (session.Detach() is { } last)
        {
            await last.DisposeAsync().ConfigureAwait(false);
        }

        return ended ? 0 : 1;
    }

    /// <summary>Follows the app, one change at a time. Ends when cancelled, or when a server stops that nobody stopped.</summary>
    private static async Task ServeAsync(string address, HandoffSession session, CancellationToken cancellationToken)
    {
        var broken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool>? next = null;
        IReadOnlyList<string>? offered = null;
        HandoffState? now = null;
        var changing = Task.CompletedTask;
        var superseded = new CancellationTokenSource();
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            await using var states = new HandoffClient(address).WatchAsync(watching.Token).GetAsyncEnumerator(watching.Token);
            while (true)
            {
                next ??= states.MoveNextAsync().AsTask();
                var first = await Task.WhenAny(next, broken.Task, retry.Task).ConfigureAwait(false);
                if (first == retry.Task)
                {
                    retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    await FinishAsync(changing).ConfigureAwait(false);
                    changing = ChangeAsync(session.Detach(), now!, superseded.Token);
                    continue;
                }

                if (first != next)
                {
                    Console.Error.WriteLine("The network tools stopped unexpectedly.");
                    await superseded.CancelAsync().ConfigureAwait(false);

                    // An enumerator can't be disposed while it is still being waited on.
                    await watching.CancelAsync().ConfigureAwait(false);
                    await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    return;
                }

                await next.ConfigureAwait(false);
                next = null;
                if (now is not null && Same(now, states.Current))
                {
                    continue;
                }

                // Before anything that takes time: the settings in use, or the ones
                // still being tried, may just have been withdrawn.
                // Cancelled first: a server still joining then either isn't let in, or
                // already is and is the one detached.
                now = states.Current;
                await superseded.CancelAsync().ConfigureAwait(false);
                var old = session.Detach();
                await FinishAsync(changing).ConfigureAwait(false);
                superseded.Dispose();
                superseded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                // One due for the settings just replaced has nothing left to try.
                retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                changing = ChangeAsync(old, now, superseded.Token);
            }
        }
        finally
        {
            await superseded.CancelAsync().ConfigureAwait(false);
            await FinishAsync(changing).ConfigureAwait(false);
            superseded.Dispose();
        }

        async Task ChangeAsync(HandoffHost? old, HandoffState state, CancellationToken token)
        {
            HandoffHost? host = null;
            try
            {
                if (old is not null)
                {
                    await old.DisposeAsync().ConfigureAwait(false);
                }

                host = await StartAsync(state, session, token).ConfigureAwait(false);
                await session.AttachAsync(host, offered is not null && !offered.SequenceEqual(host.Options.Tools.On), token).ConfigureAwait(false);
                offered = host.Options.Tools.On;
                var attached = host;
                attached.Stopping.Register(() =>
                {
                    if (session.IsCurrent(attached))
                    {
                        broken.TrySetResult();
                    }
                });

                if (state.Settings is not null && host.Options.Unavailable is not null)
                {
                    // LibreNMS turned them down, which can be put right there without the app having anything new to say.
                    _ = RetryAsync(retry, token);
                }
            }
            catch (Exception ex)
            {
                if (host is not null)
                {
                    session.Abandon(host);
                    await host.DisposeAsync().ConfigureAwait(false);
                }

                if (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    broken.TrySetResult();
                }
            }
        }

        static async Task RetryAsync(TaskCompletionSource retry, CancellationToken token)
        {
            await Task.Delay(RefusedRetryDelay, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!token.IsCancellationRequested)
            {
                retry.TrySetResult();
            }
        }

        // It reports its own failures through broken.
        static async Task FinishAsync(Task change) => await change.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>A server with the app's settings, or one that says why it hasn't any.</summary>
    private static async Task<HandoffHost> StartAsync(HandoffState state, HandoffSession session, CancellationToken cancellationToken)
    {
        var reason = state.Reason;
        if (state.Settings is { } settings)
        {
            // Only what the app sent. Mixed with the agent's own environment, its
            // configuration could send the app's token to another address.
            // And nothing that changes LibreNMS: a session asks a new server whatever
            // is unanswered, which could be a call whose change was already made.
            var options = McpOptions.TryLoad(key => key is McpOptions.EnableWritesKey or McpOptions.LibreNmsWriteToken ? null : settings.GetValueOrDefault(key), out _);
            if (options is { Transport: McpTransport.Stdio, HasConnection: true })
            {
                options.FromApp = true;
                foreach (var warning in options.Warnings)
                {
                    Console.Error.WriteLine("Warning: " + warning);
                }

                var host = new HandoffHost(options);
                try
                {
                    if (await ConnectAsync(host, cancellationToken).ConfigureAwait(false) is not { } refused)
                    {
                        await host.StartAsync(session.FromServer, cancellationToken).ConfigureAwait(false);
                        Console.Error.WriteLine("Using the connection DashyNMS is signed in with.");
                        return host;
                    }

                    reason = refused;
                }
                catch
                {
                    await host.DisposeAsync().ConfigureAwait(false);
                    throw;
                }

                await host.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                // Not which setting: the app checks them first, so naming one here helps nobody.
                reason = HandoffState.NotReady;
            }
        }

        Console.Error.WriteLine(reason);
        var without = new HandoffHost(McpOptions.Without(reason));
        try
        {
            await without.StartAsync(session.FromServer, cancellationToken).ConfigureAwait(false);
            return without;
        }
        catch
        {
            await without.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Null once connected, or when LibreNMS isn't answering: the tools then say so, and work again when it does.</summary>
    private static async Task<string?> ConnectAsync(HandoffHost host, CancellationToken cancellationToken)
    {
        ServerSetup.ConfigureSources(host.Services, host.Options);
        return await host.Services.GetRequiredService<LibreNmsStartup>()
            .ConnectForHandoffAsync(host.Options.Connection, CheckTimeout, cancellationToken).ConfigureAwait(false);
    }

    private static bool Same(HandoffState a, HandoffState b)
        => a.Settings is null || b.Settings is null
            ? a.Settings is null && b.Settings is null && a.Reason == b.Reason
            : a.Settings.Count == b.Settings.Count && a.Settings.All(s => b.Settings.TryGetValue(s.Key, out var value) && value == s.Value);
}
