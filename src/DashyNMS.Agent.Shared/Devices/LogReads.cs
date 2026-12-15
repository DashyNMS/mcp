using DesktopNMS.Core.Api;
using DesktopNMS.Core.Logs;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Devices;

/// <summary>
/// Reads one of LibreNMS's logs back over a window, however busy it is, or
/// says how far it got and why it stopped (#70).
/// </summary>
/// <remarks>
/// <para>
/// The reading itself is Core's <see cref="LogWindowReader"/> (DashyNMS/core#156),
/// shared with desktop's graph markers so both bound and de-duplicate a window
/// the same way. This adds what only the server needs: each read is a
/// <see cref="Fetched{T}"/>, its gaps are the words tools report, and a read
/// that falls short is recorded in <see cref="SourceOutcomes"/>.
/// </para>
/// <para>
/// Entries that don't match the question's filters aren't kept, so a filtered
/// question ("reboots this week") can look through far more of the log than an
/// unfiltered one returns.
/// </para>
/// </remarks>
internal sealed class LogReads(AgentOptions options, TimeProvider time)
{
    public const int FirstPage = LogWindowReader.FirstPage;
    public const int EventPage = LogWindowReader.EventPage;

    /// <inheritdoc cref="LogWindowReader.AlertPage"/>
    public const int AlertPage = LogWindowReader.AlertPage;

    /// <inheritdoc cref="LogWindowReader.MaxPages"/>
    public const int MaxPages = LogWindowReader.MaxPages;

    /// <inheritdoc cref="LogWindowReader.MaxKept"/>
    public const int MaxKept = LogWindowReader.MaxKept;

    /// <inheritdoc cref="LogWindowReader.MaxRead"/>
    public const int MaxRead = LogWindowReader.MaxRead;

    /// <inheritdoc cref="LogWindowReader.Budget"/>
    public static readonly TimeSpan Budget = LogWindowReader.Budget;

    /// <summary>Why a log wasn't read back to the window's start.</summary>
    public const string ReadLimit = "read_limit";
    public const string TimeLimit = "time_limit";
    public const string SourceFailed = "source_failed";

    private readonly LogWindowReader _reader = new(options.ServerTimestampsAreUtc, time);

    /// <param name="keep">The entries worth keeping; null for every one.</param>
    public Task<Fetched<DeviceTimeline.ReadBack<EventLogEntry>>> EventsAsync(
        ILogsApi logs, int? deviceId, TimeWindow window, Func<EventLogEntry, bool>? keep, CancellationToken cancellationToken)
        => ReadAsync(() => _reader.ReadEventLogAsync(logs, deviceId, window.Since, window.Until, keep, cancellationToken), window, cancellationToken);

    /// <param name="toNow">
    /// Whether to read from the newest entry, as a recovery after the window says
    /// how an alert in it ended. What a change meant depends only on those before it.
    /// </param>
    public Task<Fetched<DeviceTimeline.ReadBack<AlertLogEntry>>> AlertsAsync(
        ILogsApi logs, int? deviceId, TimeWindow window, Func<AlertLogEntry, bool>? keep, bool toNow, CancellationToken cancellationToken)
        => ReadAsync(() => _reader.ReadAlertLogAsync(logs, deviceId, window.Since, window.Until, keep, toNow, cancellationToken), window, cancellationToken);

    private static Task<Fetched<DeviceTimeline.ReadBack<T>>> ReadAsync<T>(
        Func<Task<LogWindowRead<T>>> read, TimeWindow window, CancellationToken cancellationToken)
        => Sources.TryAsync(
            async () =>
            {
                var result = await read().ConfigureAwait(false);
                if (result.Error is { } error)
                {
                    // What was read still stands.
                    SourceOutcomes.Current?.Failed(error);
                }

                if (!result.Covers(window.Since))
                {
                    SourceOutcomes.Current?.Partial();
                }

                return DeviceTimeline.ReadBack<T>.From(result);
            },
            cancellationToken);

    /// <summary>The words tools use for why a read stopped.</summary>
    internal static string? Word(LogReadStop? stopped) => stopped switch
    {
        LogReadStop.ReadLimit => ReadLimit,
        LogReadStop.TimeLimit => TimeLimit,
        LogReadStop.SourceFailed => SourceFailed,
        _ => null,
    };
}
