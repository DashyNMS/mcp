using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Text.Json;

namespace DashyNMS.Mcp.Handoff;

/// <summary>
/// Asks the running DashyNMS app for this server's settings (#201), so an
/// agent that starts the server never has to be given a credential.
/// </summary>
/// <remarks>
/// <para>
/// The address is a named pipe on Windows and a Unix domain socket's full path
/// elsewhere. <see cref="PipeOptions.CurrentUserOnly"/> checks who owns the
/// other end before anything is read, so another user who takes the name first
/// can't point an agent at a network of their own.
/// </para>
/// <para>
/// One line of JSON each way, then the connection stays open: the app sends
/// another line when a setting changes, and its closing means the settings
/// are no longer this server's to use.
/// </para>
/// </remarks>
internal sealed class HandoffClient(string address)
{
    public string Address { get; } = address;

    /// <summary>Set by the app in an agent's configuration. Not a secret: it only says where to ask.</summary>
    public const string AddressKey = "DASHYNMS_HANDOFF";

    public const int Protocol = 1;

    /// <summary>Far more than the settings need, so a line without end can't fill memory.</summary>
    private const int MaximumLine = 1024 * 1024;

    /// <summary>The system's own limit, less its closing zero: macOS has room for 104 bytes and Linux 108.</summary>
    private static int MaximumSocketPath => OperatingSystem.IsMacOS() ? 103 : 107;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    /// <summary>A pipe's name or, off Windows, a socket's full path: a relative one would depend on where the agent started this.</summary>
    public static bool IsAddress(string text) => OperatingSystem.IsWindows()
        ? text.Length <= 200 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_')
        : Path.IsPathFullyQualified(text) && Encoding.UTF8.GetByteCount(text) <= MaximumSocketPath;

    /// <summary>Every change to what this server may use, starting with how things are now. Ends only when cancelled.</summary>
    public async IAsyncEnumerable<HandoffState> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (true)
        {
            var (pipe, problem) = await ConnectAsync(cancellationToken).ConfigureAwait(false);
            if (pipe is null)
            {
                yield return HandoffState.Without(problem);
            }
            else
            {
                HandoffState? last = null;
                await using (pipe.ConfigureAwait(false))
                {
                    var lines = new LineReader(pipe);
                    var state = await FirstAsync(pipe, lines, cancellationToken).ConfigureAwait(false);
                    while (state is not null)
                    {
                        yield return last = state;
                        state = await NextAsync(lines, cancellationToken).ConfigureAwait(false);
                    }
                }

                // The app closed, so its settings go at once, not after the retry. A
                // refusal stands until then: it says more than that the app hung up.
                if (last is not { Settings: null })
                {
                    yield return HandoffState.Without(HandoffState.NotRunning);
                }
            }

            await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<(NamedPipeClientStream? Pipe, string Problem)> ConnectAsync(CancellationToken cancellationToken)
    {
        var pipe = new NamedPipeClientStream(".", Address, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(ConnectTimeout, cancellationToken).ConfigureAwait(false);
            return (pipe, string.Empty);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or SecurityException or SocketException)
        {
            // A socket this user may not even open is a SocketException, not the others.
            await pipe.DisposeAsync().ConfigureAwait(false);
            return (null, ex is UnauthorizedAccessException or SecurityException or SocketException { SocketErrorCode: SocketError.AccessDenied }
                ? HandoffState.DifferentUser : HandoffState.NotRunning);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<HandoffState?> FirstAsync(NamedPipeClientStream pipe, LineReader lines, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(AnswerTimeout);
        try
        {
            await pipe.WriteAsync(Encoding.UTF8.GetBytes($$"""{"protocol":{{Protocol}}}""" + "\n"), timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            return await NextAsync(lines, timeout.Token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HandoffState.Without(HandoffState.Unreadable);
        }
    }

    private static async Task<HandoffState?> NextAsync(LineReader lines, CancellationToken cancellationToken)
    {
        try
        {
            return await lines.ReadAsync(cancellationToken).ConfigureAwait(false) is { } line ? Read(line) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>One line from the app. Anything unexpected is no settings at all, never some of them.</summary>
    internal static HandoffState Read(string line)
    {
        try
        {
            using var json = JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("protocol", out var protocol) || protocol.ValueKind != JsonValueKind.Number
                || !protocol.TryGetInt32(out var version) || version != Protocol)
            {
                return HandoffState.Without(HandoffState.Unreadable);
            }

            if (root.TryGetProperty("refused", out var refused))
            {
                return HandoffState.Refusal(refused.ValueKind == JsonValueKind.String ? refused.GetString() : null);
            }

            if (!root.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Object)
            {
                return HandoffState.Without(HandoffState.Unreadable);
            }

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var setting in settings.EnumerateObject())
            {
                if (setting.Value.ValueKind != JsonValueKind.String)
                {
                    return HandoffState.Without(HandoffState.Unreadable);
                }

                values[setting.Name] = setting.Value.GetString()!;
            }

            return new HandoffState(values, string.Empty);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return HandoffState.Without(HandoffState.Unreadable);
        }
    }

    /// <summary>Lines from the pipe, up to <see cref="MaximumLine"/> each; null once it closes.</summary>
    private sealed class LineReader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[16 * 1024];
        private readonly MemoryStream _line = new();
        private int _start;
        private int _end;

        public async Task<string?> ReadAsync(CancellationToken cancellationToken)
        {
            while (true)
            {
                var newline = _buffer.AsSpan(_start, _end - _start).IndexOf((byte)'\n');
                var length = newline >= 0 ? newline : _end - _start;
                if (_line.Length + length > MaximumLine)
                {
                    throw new IOException("The line is too long.");
                }

                _line.Write(_buffer, _start, length);
                _start += length;
                if (newline >= 0)
                {
                    _start++;
                    var text = Encoding.UTF8.GetString(_line.GetBuffer(), 0, (int)_line.Length);
                    _line.SetLength(0);
                    return text;
                }

                _start = 0;
                _end = await stream.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
                if (_end == 0)
                {
                    return null;
                }
            }
        }
    }
}
