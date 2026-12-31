using DashyNMS.Agent.Redaction;
using DashyNMS.Agent.Summaries;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Topology;

namespace DashyNMS.Agent.Devices;

public sealed record DependencyLookupRequest(int DeviceId, int Offset = 0, int Limit = DependencyLookup.DefaultRows);

/// <param name="Steps">1 for a child, 2 for a child's child, by the shortest way.</param>
/// <param name="IfDown">What happens to it if the device asked about goes down: cut_off, has_other_path or uncertain.</param>
public sealed record DependentDevice(DeviceBrief Device, int Steps, string IfDown);

/// <summary>Everything behind the device, on every page. CutOff, HasOtherPath and Uncertain add up to Behind.</summary>
/// <param name="Children">Those that depend on it directly.</param>
/// <param name="Down">Those that are down now.</param>
public sealed record DependencyTotals(int Parents, int Children, int Behind, int CutOff, int HasOtherPath, int Uncertain, int Down);

/// <param name="FaultIs">For a device that's down, ignored or not: itself, above or unknown. Null when it's up, disabled or its state isn't known.</param>
/// <param name="LikelyFaults">When the fault is above, the highest devices seen to be down. Something hidden may be above one of them.</param>
/// <param name="InLoop">It depends on itself, by way of others. LibreNMS lets this be saved.</param>
/// <param name="HiddenParentIds">Parents that aren't in the device list: hidden from this account, or deleted since.</param>
/// <param name="Pages">For each list that doesn't fit on one page.</param>
public sealed record DeviceDependenciesData(DeviceBrief Device, string? FaultIs, IReadOnlyList<DeviceBrief>? LikelyFaults, bool InLoop, DependencyTotals Totals,
    IReadOnlyList<DeviceBrief> Parents, IReadOnlyList<int>? HiddenParentIds, IReadOnlyList<DependentDevice> Dependents, IReadOnlyDictionary<string, PageInfo>? Pages);

public sealed record DependencyLookupResult(string Summary, DeviceDependenciesData Data)
{
    /// <summary>The same answer with half the rows in each list, as <see cref="Routing.RoutingOverviewResult.Shorter"/>.</summary>
    internal Func<DependencyLookupResult?> Shorter { get; init; } = () => null;
}

/// <summary>
/// What one device depends on, what depends on it, and what a fault would take with it (#53).
/// Core's <see cref="DeviceDependencies"/> holds the tree, as in the apps' Dependencies pages.
/// </summary>
public sealed class DependencyLookup(DeviceDirectory directory, Redactor redactor)
{
    public const int DefaultRows = 25;
    public const int MaxRows = 100;

    /// <summary>Whether a device can carry others, worst first, so the best of several parents is the highest.</summary>
    private enum Path
    {
        Lost,
        Unknown,
        Good,
    }

    /// <summary>One instance for each captured connection, as the device list is kept for a minute.</summary>
    public static DependencyLookup Create(ILibreNmsClient client, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(time);
        return new(new DeviceDirectory(client, time), new Redactor());
    }

    public async Task<DependencyLookupResult> ReadAsync(DependencyLookupRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Paging.Check(request.Offset, request.Limit, MaxRows);
        var list = await directory.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var devices = list.ToDictionary(d => d.DeviceId);
        var device = devices.GetValueOrDefault(request.DeviceId) ?? throw new DeviceNotFoundException();

        // LibreNMS says for every device or for none. Not saying must never be answered as "no dependencies".
        if (list.Any(d => d.ParentIds is null))
        {
            throw new ToolException("This LibreNMS server's device list doesn't say what devices depend on, so their dependencies can't be read.");
        }

        var tree = DeviceDependencies.Build(list);
        var id = device.DeviceId;
        var parents = tree.ParentsOf(id).Distinct().ToList();
        var steps = StepsBelow(tree, id);
        var paths = PathsWithout(tree, devices, id, steps.Keys);

        var fault = FaultOf(tree, devices, device);
        var parentRows = Briefs(parents);
        var faultRows = fault == "above" ? Briefs(TopFaults(tree, devices, id)) : null;
        var hidden = parents.Where(p => !devices.ContainsKey(p)).Order().ToList();
        var dependents = steps
            .Select(s => new DependentDevice(Brief(devices[s.Key]), s.Value, paths[s.Key] switch
            {
                Path.Lost => "cut_off",
                Path.Good => "has_other_path",
                _ => "uncertain",
            }))
            .OrderBy(d => d.Steps)
            .ThenBy(d => d.Device.Display ?? d.Device.Hostname, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Device.DeviceId)
            .ToList();

        int Would(string what) => dependents.Count(d => d.IfDown == what);
        var totals = new DependencyTotals(parents.Count, dependents.Count(d => d.Steps == 1), dependents.Count, Would("cut_off"), Would("has_other_path"), Would("uncertain"),
            steps.Keys.Count(d => HealthOf(devices, d) == Path.Lost));
        var isInLoop = tree.GapsOf(id).HasFlag(DependencyGaps.InLoop);
        return Page(request.Limit);

        DependencyLookupResult Page(int limit)
        {
            var pages = new Dictionary<string, PageInfo>();
            IReadOnlyList<T> Cut<T>(string name, IReadOnlyList<T> rows)
            {
                var page = Paging.Apply(rows, request.Offset, limit, out var info);
                if (info.NextOffset is not null || (info.Offset > 0 && info.Total > 0))
                {
                    pages[name] = info;
                }

                return page;
            }

            var data = new DeviceDependenciesData(Brief(device), fault, faultRows is null ? null : Cut("likely_faults", faultRows), isInLoop, totals,
                Cut("parents", parentRows), hidden.Count > 0 ? hidden : null, Cut("dependents", dependents), pages.Count > 0 ? pages : null);
            return new DependencyLookupResult(Summarise(data, faultRows?.Count ?? 0), data) { Shorter = () => limit > 1 ? Page(limit / 2) : null };
        }

        List<DeviceBrief> Briefs(IEnumerable<int> ids) => ids
            .Where(devices.ContainsKey)
            .Select(d => Brief(devices[d]))
            .OrderBy(d => d.Display ?? d.Hostname, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.DeviceId)
            .ToList();
    }

    /// <summary>
    /// Whether a device answers LibreNMS. A disabled device isn't polled, so its last status says nothing;
    /// an ignored one still is, so its status stands even though it raises no alerts.
    /// </summary>
    private static Path HealthOf(IReadOnlyDictionary<int, Device> devices, int id)
        => devices.TryGetValue(id, out var device) && device.ReportedDisabled == false && device.ReportedStatus is { } isUp
            ? isUp ? Path.Good : Path.Lost
            : Path.Unknown;

    /// <summary>Everything that depends on the device, with how many steps below it is.</summary>
    private static Dictionary<int, int> StepsBelow(DeviceDependencies tree, int from)
    {
        var steps = new Dictionary<int, int>();
        var queue = new Queue<(int Id, int Steps)>([(from, 0)]);
        while (queue.TryDequeue(out var at))
        {
            foreach (var child in tree.ChildrenOf(at.Id).Where(c => c != from && steps.TryAdd(c, at.Steps + 1)))
            {
                queue.Enqueue((child, at.Steps + 1));
            }
        }

        return steps;
    }

    /// <summary>
    /// The best path each dependent would have left without the device. Everything starts out lost and is
    /// raised by a parent that still carries it, so devices in a loop can't keep each other up. A parent
    /// that's already down is no path, whatever is above it.
    /// </summary>
    private static Dictionary<int, Path> PathsWithout(DeviceDependencies tree, IReadOnlyDictionary<int, Device> devices, int without, IEnumerable<int> dependents)
    {
        var paths = dependents.ToDictionary(d => d, _ => Path.Lost);
        var queue = new Queue<int>(paths.Keys);
        while (queue.TryDequeue(out var id))
        {
            var best = tree.ParentsOf(id)
                .Where(p => p != without)
                .Select(p => (Path)Math.Min((int)HealthOf(devices, p), (int)paths.GetValueOrDefault(p, Path.Good)))
                .DefaultIfEmpty(Path.Lost)
                .Max();
            if (best > paths[id])
            {
                paths[id] = best;
                foreach (var child in tree.ChildrenOf(id).Where(paths.ContainsKey))
                {
                    queue.Enqueue(child);
                }
            }
        }

        return paths;
    }

    /// <summary>
    /// A device is behind the fault when every parent is down, as LibreNMS decides for its alerts. Where a parent's
    /// state isn't known, or nobody has said what the device depends on, it's unknown rather than its own fault.
    /// </summary>
    private static string? FaultOf(DeviceDependencies tree, IReadOnlyDictionary<int, Device> devices, Device device)
    {
        if (HealthOf(devices, device.DeviceId) != Path.Lost)
        {
            return null;
        }

        var parents = tree.ParentsOf(device.DeviceId);
        return parents.Count == 0 ? (tree.ChildrenOf(device.DeviceId).Count > 0 ? "itself" : "unknown")
            : parents.Any(p => HealthOf(devices, p) == Path.Good) ? "itself"
            : IsBehindFault(tree, devices, device.DeviceId) ? "above"
            : "unknown";
    }

    /// <summary>
    /// Core's IsUnreachable, except that it takes a status LibreNMS left out as down and an ignored parent as
    /// not down: right for whether an alert is sent, but not for where a fault is. As there, devices in a loop
    /// don't excuse each other.
    /// </summary>
    private static bool IsBehindFault(DeviceDependencies tree, IReadOnlyDictionary<int, Device> devices, int id)
    {
        var parents = tree.ParentsOf(id);
        var below = tree.DependentsOf(id);
        return parents.Count > 0 && parents.All(p => p != id && !below.Contains(p) && HealthOf(devices, p) == Path.Lost);
    }

    /// <summary>Up through the down devices to those that aren't behind a fault themselves.</summary>
    private static HashSet<int> TopFaults(DeviceDependencies tree, IReadOnlyDictionary<int, Device> devices, int id)
    {
        var faults = new HashSet<int>();
        var seen = new HashSet<int> { id };
        var queue = new Queue<int>([id]);
        while (queue.TryDequeue(out var at))
        {
            foreach (var parent in tree.ParentsOf(at).Where(seen.Add))
            {
                if (IsBehindFault(tree, devices, parent))
                {
                    queue.Enqueue(parent);
                }
                else
                {
                    faults.Add(parent);
                }
            }
        }

        return faults;
    }

    /// <summary>Our own words and counts only; the lists carry what the network says.</summary>
    private static string Summarise(DeviceDependenciesData data, int faults)
    {
        var t = data.Totals;
        var parts = new List<string>();
        if (t is { Parents: 0, Behind: 0 })
        {
            parts.Add("No dependencies are set for this device in LibreNMS, so what it relies on and what relies on it aren't known.");
        }
        else
        {
            parts.Add(t.Parents == 0 ? "It has no parents, so it's at the top of its tree." : $"It depends on {DeviceHealth.Count(t.Parents, "device")} directly.");
            parts.Add(t.Behind == 0 ? "No visible device depends on it."
                : $"{DeviceHealth.Count(t.Behind, "device")} behind it, {t.Children} directly. {(data.FaultIs is null ? "If it goes down" : "While it's down")}: " + string.Join(", ", new[]
                {
                    (Count: t.CutOff, What: "cut off"), (Count: t.HasOtherPath, What: "with another path"), (Count: t.Uncertain, What: "uncertain"),
                }.Where(c => c.Count > 0).Select(c => $"{c.Count} {c.What}")) + ".");
        }

        if (data.FaultIs is { } fault)
        {
            parts.Add(fault switch
            {
                "itself" when t.Parents == 0 => "It's down, and nothing is set above it, so the fault is most likely its own.",
                "itself" => "It's down while a device it depends on is up, so the fault is most likely its own.",
                "above" => $"It's down because everything it depends on is down: the fault is most likely at {DeviceHealth.Count(faults, "device")} above it.",
                _ => "It's down, but whether the fault is its own or above it can't be told.",
            });
        }

        if (t.Down > 0)
        {
            parts.Add($"{t.Down} of those behind it {(t.Down == 1 ? "is" : "are")} down now.");
        }

        if (data.HiddenParentIds is { } hidden)
        {
            parts.Add($"{DeviceHealth.Count(hidden.Count, "parent")} can't be seen by this account, or no longer {(hidden.Count == 1 ? "exists" : "exist")}.");
        }

        if (data.InLoop)
        {
            parts.Add("Its dependencies go round in a loop, which should be corrected in LibreNMS.");
        }

        if (data.Pages?.Values.Select(p => p.NextOffset).Min() is { } next)
        {
            parts.Add($"There's more: pass offset {next} for the next page.");
        }

        return string.Join(" ", parts);
    }

    private DeviceBrief Brief(Device device)
    {
        string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : redactor.Redact(text);
        var d = DeviceBrief.From(device);
        return d with { Hostname = Clean(d.Hostname), Display = Clean(d.Display), Ip = Clean(d.Ip), Location = Clean(d.Location) };
    }
}
