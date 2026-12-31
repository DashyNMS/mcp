using System.Net;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Redaction;
using DashyNMS.Agent.Summaries;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Pollers;

public sealed record PollerStatusRequest(int Offset = 0, int Limit = PollerStatus.DefaultRows);

/// <param name="Condition">not_reporting, overloaded or ok.</param>
/// <param name="Primary">Hands out the cluster's maintenance work; null for a poller that isn't in a cluster.</param>
/// <param name="Groups">The poller groups it serves; null when it doesn't say.</param>
/// <param name="IntervalSeconds">How often it says it polls; null when it doesn't, and five minutes is assumed.</param>
/// <param name="Devices">How many it polled in its last run or interval.</param>
/// <param name="Pending">How many were still waiting when it reported.</param>
/// <param name="LoadPercent">The share of its workers' time that polling used.</param>
/// <param name="RunSeconds">How long a poller that isn't in a cluster took over its last run.</param>
public sealed record PollerRow(string? Name, string Condition, bool? Primary, IReadOnlyList<string>? Groups, DateTime? LastContact,
    double? IntervalSeconds, int? Devices, int? Pending, double? LoadPercent, double? RunSeconds);

/// <param name="Condition">not_served, behind or ok; null when what was needed to tell couldn't be read.</param>
/// <param name="Pollers">Those that serve it, silent ones included; null when the pollers don't say or couldn't be read.</param>
/// <param name="Overdue">Devices that are up and overdue a poll.</param>
public sealed record PollerGroupRow(int GroupId, string? Name, string? Condition, IReadOnlyList<string>? Pollers, int? Devices, int? Overdue, int? NeverPolled);

/// <param name="Device">Null when it isn't in the device list, and <paramref name="Hostname"/> names it.</param>
/// <param name="Condition">overdue, status_unknown (overdue, but it may be down), never_polled or device_down.</param>
/// <param name="PollSeconds">How long its last poll took.</param>
public sealed record OverdueDevice(DeviceBrief? Device, string? Hostname, string Condition, DateTime? LastPolled, double? PollSeconds, string? Group);

public sealed record PollerTotals(int Total, int NotReporting, int Overloaded, int Ok);

/// <summary>Each device is in exactly one count after <paramref name="Total"/>. Disabled and ignored ones are in none.</summary>
/// <param name="StatusUnknown">Overdue, but whether they're up couldn't be read, so it may not be a poller's fault.</param>
/// <param name="DeviceDown">Overdue because they're down: LibreNMS only records a poll that a device answers.</param>
public sealed record DevicePollTotals(int Total, int Overdue, int StatusUnknown, int NeverPolled, int DeviceDown, int OnTime);

/// <summary>Null where the source couldn't be read, so nothing refused or failed is taken for none.</summary>
public sealed record PollerStatusTotals(PollerTotals? Pollers, DevicePollTotals? Devices);

/// <param name="KeepingUp">Null when nothing is known to be wrong but something couldn't be read.</param>
/// <param name="Pages">For each list that doesn't fit on one page.</param>
public sealed record PollerStatusData(bool? KeepingUp, PollerStatusTotals Totals, IReadOnlyList<PollerRow>? Pollers, IReadOnlyList<PollerGroupRow>? PollerGroups,
    IReadOnlyList<OverdueDevice>? OverdueDevices, IReadOnlyDictionary<string, PageInfo>? Pages, IReadOnlyList<Unavailable>? Unavailable);

public sealed record PollerStatusResult(string Summary, PollerStatusData Data)
{
    /// <summary>The same answer with half the rows in each list, as <see cref="Routing.RoutingOverviewResult.Shorter"/>.</summary>
    internal Func<PollerStatusResult?> Shorter { get; init; } = () => null;
}

/// <summary>
/// Whether LibreNMS's pollers are being heard from and polling every device in time (#44).
/// Core's <see cref="Poller"/> decides when one is silent, so this agrees with the apps' Poller Status.
/// </summary>
public sealed class PollerStatus(ILibreNmsClient client, DeviceDirectory directory, AgentOptions options, Redactor redactor)
{
    public const int DefaultRows = 25;
    public const int MaxRows = 100;

    /// <summary>LibreNMS's own name for the group of devices that are in none.</summary>
    private const string GeneralGroup = "General";

    private static readonly string[] PollerConditions = ["not_reporting", "overloaded", "ok"];
    private static readonly string[] GroupConditions = ["not_served", "behind", "ok"];
    private static readonly string[] DeviceConditions = ["overdue", "status_unknown", "never_polled", "device_down"];

    public async Task<PollerStatusResult> ReadAsync(PollerStatusRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Paging.Check(request.Offset, request.Limit, MaxRows);
        // Devices, pollers, their groups and the log each have a permission of their own.
        var deviceList = directory.GetAllAsync(cancellationToken);
        var devicesRead = Sources.TryAsync(() => deviceList, cancellationToken);
        var pollersRead = Sources.TryAsync(() => Since264(() => client.Pollers.ListAsync(cancellationToken)), cancellationToken);
        var groupsRead = Sources.TryAsync(() => client.PollerGroups.ListAsync(cancellationToken), cancellationToken);
        var logRead = Sources.TryAsync(() => Since264(() => client.Pollers.ListDevicePollsAsync(cancellationToken: cancellationToken)), cancellationToken);
        var overdueRead = Sources.TryAsync(() => Since264(() => client.Pollers.ListDevicePollsAsync(overdueOnly: true, cancellationToken)), cancellationToken);
        await Task.WhenAll(devicesRead, pollersRead, groupsRead, logRead, overdueRead).ConfigureAwait(false);

        if (!devicesRead.Result.Ok && !pollersRead.Result.Ok && !groupsRead.Result.Ok && !logRead.Result.Ok && !overdueRead.Result.Ok)
        {
            // Nothing could be read, so there's no answer to give in part: this throws why.
            await deviceList.ConfigureAwait(false);
        }

        var unavailable = new List<Unavailable>();
        IReadOnlyList<T>? Use<T>(Fetched<IReadOnlyList<T>> read, string source)
        {
            if (read.Error is { } error)
            {
                unavailable.Add(new Unavailable(source, error));
            }

            return read.Value;
        }

        var devices = (Use(devicesRead.Result, "device list") ?? [])
            .Where(d => !string.IsNullOrEmpty(d.Hostname))
            .ToLookup(d => d.Hostname!, StringComparer.OrdinalIgnoreCase);
        var pollers = Use(pollersRead.Result, "pollers")?.Select(p => (Poller: p, Condition: ConditionOf(p))).ToList();
        var groupNames = (Use(groupsRead.Result, "poller group names") ?? []).ToLookup(g => g.Id, g => g.GroupName);
        var log = Use(logRead.Result, "device polls");
        var overdueLog = Use(overdueRead.Result, "overdue devices");

        // The log leaves out who's overdue, and the overdue list leaves out who has never been polled.
        // Without the log, those that are overdue are still known, but nothing else about the rest.
        List<(DevicePoll Poll, Device? Device, string? Condition)>? polls = null;
        if (overdueLog is not null)
        {
            var overdue = overdueLog.Select(d => d.Hostname).ToHashSet(StringComparer.OrdinalIgnoreCase);
            polls = (log ?? overdueLog).Select(poll =>
            {
                var device = devices[poll.Hostname].FirstOrDefault();
                var late = poll.LastPolled is null || overdue.Contains(poll.Hostname);
                return (poll, device, !late ? null : device?.ReportedStatus == false ? "device_down" : poll.LastPolled is null ? "never_polled"
                    : device?.ReportedStatus == true ? "overdue" : "status_unknown");
            }).ToList();
        }

        string GroupName(int id) => groupNames[id].FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))
            ?? (log ?? overdueLog)?.FirstOrDefault(p => p.PollerGroupId == id && !string.IsNullOrWhiteSpace(p.PollerGroup))?.PollerGroup
            ?? (id == 0 ? GeneralGroup : $"Group {id}");

        // Plain pollers and queue workers don't say which groups they serve, so nothing can be said to be unserved.
        var saysGroups = pollers is { Count: > 0 } && pollers.TrueForAll(p => p.Poller.GroupIds.Count > 0);
        var groups = new[] { 0 }.Concat(groupNames.Select(g => g.Key))
            .Concat((log ?? overdueLog ?? []).Select(p => p.PollerGroupId))
            .Concat((pollers ?? []).SelectMany(p => p.Poller.GroupIds))
            .Distinct()
            .Select(id =>
            {
                var serving = pollers?.Where(p => p.Poller.GroupIds.Contains(id)).ToList();
                var own = polls?.Where(p => p.Poll.PollerGroupId == id).ToList();
                var count = log?.Count(p => p.PollerGroupId == id);
                var late = own?.Count(p => p.Condition == "overdue");
                var isServed = !saysGroups || serving!.Exists(p => p.Condition != "not_reporting");
                var condition = count == 0 ? "ok"
                    : !isServed ? (count > 0 || own?.Count > 0 ? "not_served" : null)
                    : late > 0 ? "behind"
                    : own is null || pollers is null || own.Exists(p => p.Condition == "status_unknown") ? null : "ok";
                return new PollerGroupRow(id, Clean(GroupName(id)), condition,
                    serving is null || (!saysGroups && serving.Count == 0) ? null : serving.Select(p => Clean(p.Poller.Name)).OfType<string>().ToList(),
                    count, late, log is null ? null : own?.Count(p => p.Condition == "never_polled"));
            })
            .OrderBy(g => g.Condition is null ? GroupConditions.Length : Array.IndexOf(GroupConditions, g.Condition))
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var pollerRows = pollers?
            .OrderBy(p => Array.IndexOf(PollerConditions, p.Condition))
            .ThenBy(p => p.Poller.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => new PollerRow(Clean(p.Poller.Name), p.Condition, p.Poller.IsClusterNode ? p.Poller.IsMaster : null,
                p.Poller.GroupIds.Count > 0 ? p.Poller.GroupIds.Select(id => Clean(GroupName(id))).OfType<string>().ToList() : null,
                Sources.Utc(p.Poller.LastContact, options),
                p.Poller.FrequencySeconds is > 0 || p.Poller.PollingJob is { FrequencySeconds: > 0 } ? p.Poller.Interval.TotalSeconds : null,
                p.Poller.PollingJob?.Devices ?? p.Poller.Devices, p.Poller.PollingJob?.Pending,
                p.Poller.PollingJob?.Load is { } load ? Math.Round(load * 100, 1) : null, p.Poller.TimeTakenSeconds))
            .ToList();
        var lateRows = polls?.Where(p => p.Condition is not null)
            .OrderBy(p => Array.IndexOf(DeviceConditions, p.Condition))
            .ThenBy(p => p.Poll.LastPolled)
            .ThenBy(p => p.Poll.Hostname, StringComparer.OrdinalIgnoreCase)
            .Select(p => new OverdueDevice(Brief(p.Device), p.Device is null ? Clean(p.Poll.Hostname) : null, p.Condition!, Sources.Utc(p.Poll.LastPolled, options),
                p.Poll.LastPolled is null ? null : p.Poll.TimeTakenSeconds, Clean(p.Poll.PollerGroup)))
            .ToList();

        int Pollers(string condition) => pollers!.Count(p => p.Condition == condition);
        int Polls(string? condition) => polls!.Count(p => p.Condition == condition);
        var totals = new PollerStatusTotals(
            pollers is null ? null : new PollerTotals(pollers.Count, Pollers("not_reporting"), Pollers("overloaded"), Pollers("ok")),
            polls is null || log is null ? null : new DevicePollTotals(polls.Count, Polls("overdue"), Polls("status_unknown"), Polls("never_polled"), Polls("device_down"), Polls(null)));

        // One silent poller isn't a failure when another does its work; every one of them is.
        var overdueCount = polls is null ? 0 : Polls("overdue");
        var isBehind = overdueCount > 0 || totals.Pollers?.Overloaded > 0 || groups.Exists(g => g.Condition is "not_served" or "behind")
            || (totals.Pollers is { Total: > 0 } t && t.NotReporting == t.Total);
        bool? keepingUp = isBehind ? false : totals.Pollers is null || totals.Devices is null or { StatusUnknown: > 0 } ? null : true;

        return Page(request.Limit);

        PollerStatusResult Page(int limit)
        {
            var pages = new Dictionary<string, PageInfo>();
            IReadOnlyList<T>? Cut<T>(string list, IReadOnlyList<T>? rows)
            {
                if (rows is null)
                {
                    return null;
                }

                var page = Paging.Apply(rows, request.Offset, limit, out var info);
                if (info.Offset > 0 || info.NextOffset is not null)
                {
                    pages[list] = info;
                }

                return page;
            }

            var data = new PollerStatusData(keepingUp, totals, Cut("pollers", pollerRows), Cut("poller_groups", groups), Cut("overdue_devices", lateRows),
                pages.Count > 0 ? pages : null, unavailable.Count > 0 ? unavailable : null);
            return new PollerStatusResult(Summarise(data, groups.Count(g => g.Condition == "not_served"), overdueCount), data) { Shorter = () => limit > 1 ? Page(limit / 2) : null };
        }
    }

    /// <summary>Older servers answer these with a bare 404, which says nothing about what to do.</summary>
    private static async Task<IReadOnlyList<T>> Since264<T>(Func<Task<IReadOnlyList<T>>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ToolException("LibreNMS doesn't offer this. It needs LibreNMS 26.4 or later.");
        }
    }

    /// <summary>Polling that needs a whole interval or more can't be done by the time the next one starts.</summary>
    private string ConditionOf(Poller poller)
        => !poller.IsReporting(options.ServerTimestampsAreUtc) ? "not_reporting"
            : poller.PollingJob?.Load >= 1 || poller.TimeTakenSeconds >= poller.Interval.TotalSeconds ? "overloaded"
            : "ok";

    private DeviceBrief? Brief(Device? device)
    {
        if (device is null)
        {
            return null;
        }

        var d = DeviceBrief.From(device);
        return d with { Hostname = Clean(d.Hostname), Display = Clean(d.Display), Ip = Clean(d.Ip), Location = Clean(d.Location) };
    }

    /// <summary>Our own words and counts only; the lists carry what the network says.</summary>
    private static string Summarise(PollerStatusData data, int notServed, int overdue)
    {
        var parts = new List<string>
        {
            data.KeepingUp switch
            {
                true => "Polling is keeping up.",
                false => "Polling isn't keeping up.",
                _ => "Whether polling is keeping up isn't certain, because not everything could be read.",
            },
        };
        void Add(string head, params (int Count, string What)[] counts)
        {
            var some = counts.Where(c => c.Count > 0).Select(c => $"{c.Count} {c.What}").ToList();
            parts.Add(head + (some.Count > 0 ? ": " + string.Join(", ", some) : string.Empty) + ".");
        }

        if (data.Totals.Pollers is { } pollers)
        {
            Add(DeviceHealth.Count(pollers.Total, "poller"), (pollers.NotReporting, "not reporting"), (pollers.Overloaded, "overloaded"), (pollers.Ok, "ok"));
        }

        if (notServed > 0)
        {
            parts.Add($"No reporting poller serves {DeviceHealth.Count(notServed, "poller group")}.");
        }

        if (data.Totals.Devices is { } devices)
        {
            Add(DeviceHealth.Count(devices.Total, "device"), (devices.Overdue, "overdue a poll"), (devices.StatusUnknown, "overdue that may be down"), (devices.NeverPolled, "never polled"),
                (devices.DeviceDown, "not polled because they're down"), (devices.OnTime, "polled on time"));
        }
        else if (overdue > 0)
        {
            parts.Add($"{DeviceHealth.Count(overdue, "device")} overdue a poll.");
        }

        if (data.Unavailable is { } missing)
        {
            parts.Add("Couldn't read: " + string.Join(", ", missing.Select(u => u.Source)) + ".");
        }

        if (data.Pages?.Values.Select(p => p.NextOffset).Min() is { } next)
        {
            parts.Add($"There's more: pass offset {next} for the next page.");
        }

        return string.Join(" ", parts);
    }

    private string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : redactor.Redact(text);
}
