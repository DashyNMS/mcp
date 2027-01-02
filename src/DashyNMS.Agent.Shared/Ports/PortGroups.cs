using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Redaction;
using DashyNMS.Agent.Summaries;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Ports;

/// <param name="Group">A group's name, part of it or its id, for that group's ports; null lists the groups.</param>
public sealed record PortGroupsRequest(string? Group = null, int Offset = 0, int Limit = PortGroups.DefaultRows);

/// <summary>A group and its ports added up. Counts and rates are null when what they need couldn't be read.</summary>
/// <param name="Ports">Every port in the group that this account can see.</param>
/// <param name="PortsDown">Down while enabled, or on a device that's down.</param>
/// <param name="PortsWithErrors">Up and counting errors.</param>
/// <param name="NotMonitored">Ignored or disabled in LibreNMS, or on a disabled device. In no other count but <paramref name="Ports"/>.</param>
/// <param name="StateUnknown">Ports whose state LibreNMS doesn't have, or that aren't in its list of ports: deleted, or added within the last minute.</param>
/// <param name="InMbps">Added up over the ports that are up and have been polled.</param>
/// <param name="NoTrafficReading">Ports that are up, but missing from the traffic because LibreNMS has no rate for them.</param>
public sealed record PortGroupRow(int GroupId, string? Name, string? Description, int? Ports, int? Devices, int? PortsDown, int? PortsWithErrors,
    int? NotMonitored, int? StateUnknown, double? InMbps, double? OutMbps, double? InErrorsPerSec, double? OutErrorsPerSec, int? NoTrafficReading);

/// <param name="Condition">down, device_down, errors, unknown, up, shut_down or not_monitored.</param>
public sealed record GroupedPort(DeviceBrief? Device, int PortId, string? Port, string? Alias, string Condition, double? SpeedMbps,
    double? InMbps, double? OutMbps, double? InErrorsPerSec, double? OutErrorsPerSec);

/// <param name="Groups">The groups on this page; null when one was asked for.</param>
/// <param name="Group">The group asked for, added up over every page of its ports.</param>
/// <param name="Ports">That group's ports on this page, problems first and then the busiest.</param>
public sealed record PortGroupsData(IReadOnlyList<PortGroupRow>? Groups, PortGroupRow? Group, IReadOnlyList<GroupedPort>? Ports, PageInfo? Page,
    IReadOnlyList<Unavailable>? Unavailable);

public sealed record PortGroupsResult(string Summary, PortGroupsData Data)
{
    /// <summary>The same answer with half the rows, as <see cref="Routing.RoutingOverviewResult.Shorter"/>.</summary>
    internal Func<PortGroupsResult?> Shorter { get; init; } = () => null;
}

/// <summary>
/// LibreNMS's port groups, such as every uplink, with their ports' traffic, errors and state added up (#238).
/// LibreNMS has no such total of its own, so this uses each port's last polled rates.
/// </summary>
public sealed class PortGroups(ILibreNmsClient client, FleetCache fleet, DeviceDirectory directory, Redactor redactor)
{
    public const int DefaultRows = 25;
    public const int MaxRows = 100;

    private const string DeviceList = "device list";

    private static readonly string[] Conditions = ["down", "device_down", "errors", "unknown", "up", "shut_down", "not_monitored"];

    public async Task<PortGroupsResult> ReadAsync(PortGroupsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Paging.Check(request.Offset, request.Limit, MaxRows);
        var groups = (await client.PortGroups.ListAsync(cancellationToken).ConfigureAwait(false))
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Id).ToList();

        return string.IsNullOrWhiteSpace(request.Group)
            ? await ListAsync(groups, request, cancellationToken).ConfigureAwait(false)
            : await OneAsync(Pick(groups, request.Group.Trim()), request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PortGroupsResult> ListAsync(List<PortGroup> groups, PortGroupsRequest request, CancellationToken cancellationToken)
    {
        // LibreNMS only gives a group's ports one group at a time, so only this page's are asked for.
        var shown = groups.Skip(request.Offset).Take(request.Limit).ToList();
        if (shown.Count == 0)
        {
            var none = new PortGroupsData([], null, null, PageOf(groups.Count, request.Offset, request.Limit, 0), null);
            return new PortGroupsResult(Paging.Describe(none.Page!, "port group", "port groups"), none);
        }

        var membersRead = Sources.TryAsync(() => client.PortGroups.GetPortIdsByGroupAsync(shown, cancellationToken), cancellationToken);
        var portsRead = Sources.TryAsync(() => fleet.GetPortsAsync(cancellationToken), cancellationToken);
        var devicesRead = Sources.TryAsync(() => directory.GetAllAsync(cancellationToken), cancellationToken);
        await Task.WhenAll(membersRead, portsRead, devicesRead).ConfigureAwait(false);

        var unavailable = new List<Unavailable>();
        var members = Use(membersRead.Result, "ports in each group", unavailable);
        var ports = Use(portsRead.Result, "port traffic and state", unavailable)?.ToLookup(p => p.PortId);
        var devices = Devices(devicesRead.Result, unavailable);
        var refused = members is null ? 0 : shown.Count(g => !members.ContainsKey(g.Id));
        if (refused > 0)
        {
            unavailable.Add(new Unavailable($"ports in {DeviceHealth.Count(refused, "group")}", "This account isn't allowed to see them, or the group has just been deleted."));
        }

        var rows = shown.Select(g =>
        {
            if (members?.TryGetValue(g.Id, out var ids) != true)
            {
                return Row(g, null, null, devices);
            }

            var known = ports is null ? null : ids!.Select(id => ports[id].FirstOrDefault()).OfType<Port>().Where(p => !p.Deleted).ToList();
            return Row(g, known, ids!.Count, devices);
        }).ToList();

        return Page(request.Limit);

        PortGroupsResult Page(int limit)
        {
            var page = PageOf(groups.Count, request.Offset, limit, Math.Min(limit, rows.Count));
            var cut = rows.Take(limit).ToList();
            var parts = new List<string> { Paging.Describe(page, "port group", "port groups") };
            if (cut.Count(r => r.PortsDown > 0) is > 0 and var down)
            {
                parts.Add($"{down} {(down == 1 ? "has" : "have")} ports down.");
            }

            if (cut.Count(r => r.PortsWithErrors > 0) is > 0 and var errors)
            {
                parts.Add($"{errors} {(errors == 1 ? "has" : "have")} ports counting errors.");
            }

            return Result(parts, new PortGroupsData(cut, null, null, page, unavailable.Count > 0 ? unavailable : null), limit, Page);
        }
    }

    private async Task<PortGroupsResult> OneAsync(PortGroup group, PortGroupsRequest request, CancellationToken cancellationToken)
    {
        var portsRead = client.PortGroups.GetPortsAsync(group.Id, cancellationToken);
        var devicesRead = Sources.TryAsync(() => directory.GetAllAsync(cancellationToken), cancellationToken);
        await Task.WhenAll(portsRead, devicesRead).ConfigureAwait(false);

        var unavailable = new List<Unavailable>();
        var devices = Devices(devicesRead.Result, unavailable);
        var ports = portsRead.Result.Where(p => !p.Deleted).ToList();
        var row = Row(group, ports, ports.Count, devices);
        var rows = ports.Select(p => (Port: p, Condition: ConditionOf(p, devices)))
            .OrderBy(p => Array.IndexOf(Conditions, p.Condition))
            .ThenByDescending(p => (p.Port.IfInOctetsRate ?? 0) + (p.Port.IfOutOctetsRate ?? 0))
            .ThenBy(p => p.Port.PortId)
            .Select(p => PortRow(p.Port, p.Condition, devices))
            .ToList();
        return Page(request.Limit);

        PortGroupsResult Page(int limit)
        {
            var cut = Paging.Apply(rows, request.Offset, limit, out var page);
            var parts = new List<string>();
            if (row.Ports == 0)
            {
                parts.Add("The group has no ports this account can see.");
            }
            else
            {
                void Add(int? count, string what)
                {
                    if (count > 0)
                    {
                        parts.Add($"{count} {what}.");
                    }
                }

                parts.Add($"The group has {DeviceHealth.Count(row.Ports!.Value, "port")} on {DeviceHealth.Count(row.Devices!.Value, "device")}.");
                parts.Add(row.PortsDown > 0 ? $"{row.PortsDown} down." : devices is null ? "None report being down." : "None are down.");
                Add(row.PortsWithErrors, "counting errors");
                Add(row.NotMonitored, "not monitored");
                Add(row.StateUnknown, "in an unknown state");
                Add(row.NoTrafficReading, "up without a traffic reading");
                parts.Add(Paging.Describe(page, "port", "ports"));
            }

            return Result(parts, new PortGroupsData(null, row, cut, page, unavailable.Count > 0 ? unavailable : null), limit, Page);
        }
    }

    private static PortGroupsResult Result(List<string> parts, PortGroupsData data, int limit, Func<int, PortGroupsResult> page)
    {
        if (data.Unavailable is { } missing)
        {
            parts.Add("Couldn't read: " + string.Join(", ", missing.Select(u => u.Source)) + ".");
            if (missing.Any(u => u.Source == DeviceList))
            {
                // Each port keeps the state and rates of its last poll when its device stops answering.
                parts.Add("Devices that are down or disabled couldn't be checked, so more ports may be down and the traffic may include old readings.");
            }
        }

        return new PortGroupsResult(string.Join(" ", parts), data) { Shorter = () => limit > 1 ? page(limit / 2) : null };
    }

    /// <param name="ports">Null when the ports couldn't be read.</param>
    /// <param name="total">How many the group has, which can be more than could be read.</param>
    private PortGroupRow Row(PortGroup group, List<Port>? ports, int? total, IReadOnlyDictionary<int, Device>? devices)
    {
        var (name, description) = (Clean(group.Name), Clean(group.Description));
        if (ports is null || (ports.Count == 0 && total > 0))
        {
            return new PortGroupRow(group.Id, name, description, total, null, null, null, null, total, null, null, null, null, null);
        }

        var states = ports.Select(p => (Port: p, Condition: ConditionOf(p, devices))).ToList();
        int Count(params string[] conditions) => states.Count(s => conditions.Contains(s.Condition));
        var live = states.Where(s => s.Condition is "up" or "errors").Select(s => s.Port).ToList();
        var missing = live.Count(p => p.IfInOctetsRate is null || p.IfOutOctetsRate is null);

        // Nothing polled isn't the same as no traffic, so a total needs at least one reading, or no port that should have one.
        double? Sum(Func<Port, double?> rate) => live.Count > 0 && live.TrueForAll(p => rate(p) is null) ? null : Math.Round(live.Sum(p => rate(p) ?? 0), 2);

        return new PortGroupRow(group.Id, name, description, total, ports.Select(p => p.DeviceId).Distinct().Count(),
            Count("down", "device_down"), Count("errors"), Count("not_monitored"), Count("unknown") + Math.Max(0, (total ?? 0) - ports.Count),
            Sum(p => Mbps(p.IfInOctetsRate)), Sum(p => Mbps(p.IfOutOctetsRate)), Sum(p => p.IfInErrorsRate), Sum(p => p.IfOutErrorsRate), missing);
    }

    /// <summary>A port's own state is as old as its device's last poll, so a device that's down comes first.</summary>
    private static string ConditionOf(Port port, IReadOnlyDictionary<int, Device>? devices)
    {
        var device = devices?.GetValueOrDefault(port.DeviceId);
        return port.Ignore || port.Disabled || device?.Disabled == true ? "not_monitored"
            : string.Equals(port.IfAdminStatus, "down", StringComparison.OrdinalIgnoreCase) ? "shut_down"
            : device?.ReportedStatus == false ? "device_down"
            : string.IsNullOrWhiteSpace(port.IfOperStatus) ? "unknown"
            : DeviceHealth.IsDownWhileEnabled(port) ? "down"
            : !port.IsUp ? "unknown"
            : DeviceHealth.ErrorRate(port) > 0 ? "errors"
            : "up";
    }

    private GroupedPort PortRow(Port port, string condition, IReadOnlyDictionary<int, Device>? devices)
    {
        // A rate from before a port went down is no longer its traffic.
        var live = condition is "up" or "errors";
        var device = devices?.GetValueOrDefault(port.DeviceId);
        return new GroupedPort(device is null ? null : Brief(device), port.PortId, Clean(port.IfName ?? port.IfDescr),
            port.IfAlias == port.IfName ? null : Clean(port.IfAlias), condition, port.IfSpeed is > 0 ? port.IfSpeed.Value / 1_000_000d : null,
            live ? Round(Mbps(port.IfInOctetsRate)) : null, live ? Round(Mbps(port.IfOutOctetsRate)) : null,
            live ? Round(port.IfInErrorsRate) : null, live ? Round(port.IfOutErrorsRate) : null);
    }

    private static IReadOnlyDictionary<int, Device>? Devices(Fetched<IReadOnlyList<Device>> read, List<Unavailable> unavailable)
        => Use(read, DeviceList, unavailable)?.DistinctBy(d => d.DeviceId).ToDictionary(d => d.DeviceId);

    private static T? Use<T>(Fetched<T> read, string source, List<Unavailable> unavailable)
        where T : class
    {
        if (read.Error is { } error)
        {
            unavailable.Add(new Unavailable(source, error));
        }

        return read.Value;
    }

    private static PortGroup Pick(List<PortGroup> groups, string text)
    {
        // A group can be named with digits, so its name is tried before its id.
        foreach (var match in new Func<PortGroup, bool>[]
                 {
                     g => string.Equals(g.Name, text, StringComparison.OrdinalIgnoreCase),
                     g => g.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) == text,
                     g => g.Name.Contains(text, StringComparison.OrdinalIgnoreCase),
                 })
        {
            var found = groups.Where(match).ToList();
            if (found.Count == 1)
            {
                return found[0];
            }

            if (found.Count > 1)
            {
                throw Ambiguous($"{found.Count} port groups match. Ask which one is meant, or use its group ID.", found);
            }
        }

        throw Ambiguous(groups.Count == 0 ? "LibreNMS has no port groups this account can see." : "No port group matches that name.", groups);
    }

    private static ToolException Ambiguous(string message, List<PortGroup> groups)
        => new(message, groups.Count == 0 ? null : new
        {
            candidates = groups.Take(DeviceScope.MaxCandidates).Select(g => new { group_id = g.Id, name = g.Name }).ToList(),
            omitted = Math.Max(0, groups.Count - DeviceScope.MaxCandidates),
        });

    private static PageInfo PageOf(int total, int offset, int limit, int returned)
        => new(offset, limit, returned, total, returned > 0 && offset + returned < total ? offset + returned : null);

    private DeviceBrief Brief(Device device)
    {
        var d = DeviceBrief.From(device);
        return d with { Hostname = Clean(d.Hostname), Display = Clean(d.Display), Ip = Clean(d.Ip), Location = Clean(d.Location) };
    }

    private static double? Mbps(double? octetsPerSecond) => octetsPerSecond * 8 / 1_000_000;

    private static double? Round(double? value) => value is { } v ? Math.Round(v, 2) : null;

    private string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : redactor.Redact(text);
}
