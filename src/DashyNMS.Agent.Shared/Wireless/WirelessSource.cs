using System.Collections.Concurrent;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Devices;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Wireless;

/// <param name="Devices">Every device with a reading LibreNMS still polls, and those readings.</param>
/// <param name="Denied">Devices this account may not read.</param>
/// <param name="Failed">Devices LibreNMS couldn't answer for.</param>
/// <param name="NotReached">Devices there wasn't time for.</param>
public sealed record WirelessRead(IReadOnlyList<(Device Device, IReadOnlyList<WirelessSensor> Readings)> Devices, int Denied, int Failed, int NotReached);

/// <summary>
/// The whole network's wireless readings (#44), which LibreNMS only lists one device at a time.
/// </summary>
/// <remarks>
/// Which devices to ask is worked out as the apps do, with Core's <see cref="WirelessFleet"/>: one
/// device of each OS, then every device of the OSes that answered with readings, and any that LibreNMS
/// itself calls wireless. Asking them all would be hundreds of requests for the few that have radios.
/// Readings are kept for a poll's length, so paging doesn't read the network again and a read that
/// ran out of time carries on where it stopped. One instance belongs to one connection.
/// </remarks>
public sealed class WirelessSource(ILibreNmsClient client, AgentOptions options, TimeProvider time)
{
    /// <summary>One of LibreNMS's usual polls: asked again sooner, it would mostly give the same numbers.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>How long an OS is taken to have no radios. One that has them is never forgotten, or its last device going down would hide it.</summary>
    public static readonly TimeSpan AskOsAgainAfter = TimeSpan.FromHours(1);

    /// <summary>How many devices of an OS are asked, when they can't be read, before leaving it for next time.</summary>
    private const int ProbesPerOs = 3;

    /// <summary>The part of the time one device may take: a quarter.</summary>
    private const int SharesOfBudget = 4;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<int, (IReadOnlyList<WirelessSensor> Readings, DateTimeOffset ReadAt)> _read = new();
    /// <summary>Devices whose time, or the whole read's, ran out while they were being asked.</summary>
    private readonly ConcurrentDictionary<int, byte> _unfinished = new();

    private readonly HashSet<string> _wirelessOses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _otherOses = new(StringComparer.OrdinalIgnoreCase);

    private enum Missed
    {
        Denied,
        Failed,
        NotReached,
    }

    public async Task<WirelessRead> ReadAsync(IReadOnlyCollection<Device> fleet, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(fleet);

        // One read at a time, so parallel questions share it.
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow();
            foreach (var id in _read.Where(r => now - r.Value.ReadAt >= Lifetime).Select(r => r.Key).ToList())
            {
                _read.TryRemove(id, out _);
            }

            foreach (var os in _otherOses.Where(o => now - o.Value >= AskOsAgainAfter).Select(o => o.Key).ToList())
            {
                _otherOses.Remove(os);
            }

            using var deadline = new CancellationTokenSource(options.SensorSweepBudget ?? Timeout.InfiniteTimeSpan, time);
            var missed = new ConcurrentDictionary<int, Missed>();
            var errors = new ConcurrentQueue<Exception>();

            // What's known to be wireless first, so looking for more can't use up its time. Devices that ran
            // out of time before wait until all that is done, so a few slow ones can't hold up the rest for ever.
            var probed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var prompt = fleet.Where(d => !_unfinished.ContainsKey(d.DeviceId)).ToList();
            foreach (var among in new[] { prompt, fleet })
            {
                await FetchAsync(Known(among), missed, errors, deadline.Token, cancellationToken).ConfigureAwait(false);
                await ProbeAsync(among).ConfigureAwait(false);
                await FetchAsync(Known(among), missed, errors, deadline.Token, cancellationToken).ConfigureAwait(false);
            }

            var devices = Known(fleet);

            List<Device> Known(IReadOnlyCollection<Device> among) => WirelessFleet.DevicesToPoll(among, _wirelessOses)
                .Concat(among.Where(d => !d.Disabled && string.Equals(d.Type, "wireless", StringComparison.OrdinalIgnoreCase)))
                .DistinctBy(d => d.DeviceId)
                .ToList();

            // One that can't be asked says nothing about the rest of its OS, so another is.
            async Task ProbeAsync(IReadOnlyCollection<Device> among)
            {
                while (true)
                {
                    // Out of time, each OS not yet asked is counted once as not reached.
                    var probes = WirelessFleet.ProbeCandidates(among.Where(d => !missed.ContainsKey(d.DeviceId)),
                            _wirelessOses.Concat(_otherOses.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase))
                        .Where(d => probed.GetValueOrDefault(d.Os!) < (deadline.IsCancellationRequested ? 1 : ProbesPerOs))
                        .ToList();
                    if (probes.Count == 0)
                    {
                        return;
                    }

                    await FetchAsync(probes, missed, errors, deadline.Token, cancellationToken).ConfigureAwait(false);
                    foreach (var probe in probes)
                    {
                        probed[probe.Os!] = probed.GetValueOrDefault(probe.Os!) + 1;
                        if (_read.TryGetValue(probe.DeviceId, out var answer))
                        {
                            if (answer.Readings.Count > 0)
                            {
                                _wirelessOses.Add(probe.Os!);
                            }
                            else
                            {
                                _otherOses[probe.Os!] = now;
                            }
                        }
                    }
                }
            }

            // With any device's answer held, even from a moment ago, what failed leaves an answer in part. Left as
            // unreachable, it would have a host put back an older whole one, as if LibreNMS were down.
            foreach (var failure in errors)
            {
                if (_read.IsEmpty || failure is LibreNmsApiException { IsPermissionDenied: true })
                {
                    SourceOutcomes.Current?.Failed(failure);
                }
                else
                {
                    SourceOutcomes.Current?.Partial();
                }
            }

            // Nothing at all could be read, so there's no answer to give in part.
            if (_read.IsEmpty && errors.TryPeek(out var error))
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            }

            int Count(Missed why) => missed.Values.Count(m => m == why);
            if (Count(Missed.NotReached) > 0)
            {
                SourceOutcomes.Current?.Partial();
            }

            return new WirelessRead(
                devices.Where(d => _read.TryGetValue(d.DeviceId, out var r) && r.Readings.Count > 0).Select(d => (d, _read[d.DeviceId].Readings)).ToList(),
                Count(Missed.Denied), Count(Missed.Failed), Count(Missed.NotReached));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Half the requests the host allows at once, so other questions still get through meanwhile.</summary>
    private Task FetchAsync(IReadOnlyList<Device> devices, ConcurrentDictionary<int, Missed> missed, ConcurrentQueue<Exception> errors, CancellationToken deadline, CancellationToken cancellationToken)
        => Parallel.ForEachAsync(
            devices.Select(d => d.DeviceId).Where(id => !_read.ContainsKey(id) && !missed.ContainsKey(id)).ToList(),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxConcurrentRequests / 2), CancellationToken = cancellationToken },
            async (id, _) =>
            {
                if (deadline.IsCancellationRequested)
                {
                    missed[id] = Missed.NotReached;
                    return;
                }

                // No one device gets more than a part of the time, or one that hangs could use it all on every read.
                using var share = new CancellationTokenSource(options.SensorSweepBudget / SharesOfBudget ?? Timeout.InfiniteTimeSpan, time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline, share.Token);
                var read = SourceOutcomes.BeginRead();
                try
                {
                    var sensors = await client.Devices.GetWirelessSensorsAsync(id, linked.Token).ConfigureAwait(false);
                    _read[id] = (sensors.Where(s => !s.Deleted).ToList(), time.GetUtcNow());
                    _unfinished.TryRemove(id, out byte _);
                    SourceOutcomes.Current?.Answered(read);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested || share.IsCancellationRequested)
                {
                    // Not a failure: it may only have been waiting its turn behind other questions.
                    _unfinished[id] = 0;
                    missed[id] = Missed.NotReached;
                }
                catch (Exception ex) when (ToolErrors.MessageFor(ex) is not null && ex is not LibreNmsApiException { IsAuthenticationFailure: true })
                {
                    // One device's trouble is its own; a refused token is everyone's, and ends the read.
                    errors.Enqueue(ex);
                    missed[id] = ex is LibreNmsApiException { IsPermissionDenied: true } ? Missed.Denied : Missed.Failed;
                }
            });
}
