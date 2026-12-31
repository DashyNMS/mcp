using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Redaction;
using DashyNMS.Agent.Summaries;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Devices;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Routing;

public sealed record RoutingOverviewRequest(bool OnlyProblems = false, int Offset = 0, int Limit = RoutingOverview.DefaultRows);

/// <param name="Condition">Core's assessment as a word: down, recently_reset, device_down, ok or shut_down.</param>
/// <param name="EstablishedSeconds">For an established session, when the platform says.</param>
/// <param name="Vrf">The name of the VRF it's in, if any and if VRFs could be read.</param>
public sealed record RoutingSession(DeviceBrief Device, string Peer, string? Description, long RemoteAs, string? RemoteAsName, string? LocalAddress,
    string? Vrf, string? State, string Condition, long? EstablishedSeconds, string? LastError);

/// <param name="Version">2 for OSPF, 3 for OSPFv3.</param>
/// <param name="Condition">down, not_full or device_down.</param>
public sealed record RoutingNeighbour(DeviceBrief Device, int Version, string? Address, string? RouterId, string? State, string Condition, string? Port);

public sealed record RoutingVrf(DeviceBrief Device, string? Name, string? RouteDistinguisher, long? LocalAs, string? Description);

/// <summary>Every session that could be read, on every page. Each is in exactly one count after <paramref name="Total"/>.</summary>
/// <param name="DeviceDown">On devices that don't answer LibreNMS, so their states are old.</param>
public sealed record BgpTotals(int Total, int Down, int RecentlyReset, int DeviceDown, int Ok, int ShutDown);

/// <summary>As <see cref="BgpTotals"/>, for OSPF and OSPFv3 together.</summary>
public sealed record OspfTotals(int Total, int Down, int NotFull, int DeviceDown, int Ok);

/// <summary>Null where the source couldn't be read, so nothing refused or failed is taken for none.</summary>
public sealed record RoutingTotals(BgpTotals? Bgp, OspfTotals? Ospf, int? Vrfs);

/// <param name="OspfNeighbours">Only those that aren't full: a network has a great many healthy ones.</param>
/// <param name="Vrfs">Null when only problems were asked for, which a VRF never has.</param>
/// <param name="Pages">For each list that doesn't fit on one page.</param>
public sealed record RoutingOverviewData(RoutingTotals Totals, IReadOnlyList<RoutingSession>? BgpSessions, IReadOnlyList<RoutingNeighbour>? OspfNeighbours,
    IReadOnlyList<RoutingVrf>? Vrfs, IReadOnlyDictionary<string, PageInfo>? Pages, IReadOnlyList<Unavailable>? Unavailable);

public sealed record RoutingOverviewResult(string Summary, RoutingOverviewData Data)
{
    /// <summary>
    /// The same answer, already read, with half the rows in each list, for a host with a size limit: its pages then
    /// say where the next ones start, where rows cut off the end would be skipped. Null once there's one row a list.
    /// </summary>
    internal Func<RoutingOverviewResult?> Shorter { get; init; } = () => null;
}

/// <summary>
/// The whole network's BGP sessions, OSPF neighbours and VRFs (#43), one
/// request each. Core's <see cref="RoutingFleet"/> decides what's a problem, so
/// this agrees with the apps' Routing pages.
/// </summary>
public sealed class RoutingOverview(ILibreNmsClient client, FleetCache fleet, DeviceDirectory directory, Redactor redactor)
{
    public const int DefaultRows = 25;
    public const int MaxRows = 100;

    public async Task<RoutingOverviewResult> ReadAsync(RoutingOverviewRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Paging.Check(request.Offset, request.Limit, MaxRows);
        var devices = (await directory.GetAllAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(d => d.DeviceId);

        // Each has its own permission or route, so any of them can be refused or missing alone.
        var bgp = Sources.TryAsync(() => client.Routing.ListAllBgpSessionsAsync(null, cancellationToken), cancellationToken);
        var ospf = Sources.TryAsync(() => client.Routing.ListAllOspfNeighboursAsync(cancellationToken), cancellationToken);
        var ospf3 = Sources.TryAsync(() => client.Routing.ListAllOspfv3NeighboursAsync(cancellationToken), cancellationToken);
        var vrfs = Sources.TryAsync(() => client.Routing.ListAllVrfsAsync(cancellationToken), cancellationToken);
        await Task.WhenAll(bgp, ospf, ospf3, vrfs).ConfigureAwait(false);

        var unavailable = new List<Unavailable>();
        IReadOnlyList<T>? Use<T>(Fetched<IReadOnlyList<T>> read, string source, Func<T, int> deviceOf)
        {
            if (read.Error is { } error)
            {
                unavailable.Add(new Unavailable(source, error));
                return null;
            }

            // Nothing on a disabled device is polled, and one this account can't see can't be named.
            return read.Value!.Where(x => devices.TryGetValue(deviceOf(x), out var d) && !d.Disabled).ToList();
        }

        var vrfList = Use(vrfs.Result, "vrfs", v => v.DeviceId);
        var vrfNames = (vrfList ?? []).ToLookup(v => v.Id, v => v.Name);
        var sessions = Use(bgp.Result, "bgp", s => s.DeviceId)?
            .Select(s => (Session: s, Condition: RoutingFleet.Evaluate(s, devices[s.DeviceId])))
            .OrderBy(x => x.Condition)
            .ThenBy(x => NameOf(x.Session.DeviceId), StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Session.PeerAddressText, StringComparer.Ordinal)
            .ToList();

        var v2 = Use(ospf.Result, "ospf", n => n.DeviceId);
        var v3 = Use(ospf3.Result, "ospfv3", n => n.DeviceId);

        // One of the two missing and the other empty says nothing about whether there are any.
        var neighbours = (v2 is null || v3 is null) && (v2 ?? []).Count + (v3 ?? []).Count == 0 ? null
            : (v2 ?? []).Select(n => new Neighbour(n.DeviceId, 2, RoutingText.Address(n.IpAddress), n.RouterId, n.State, n.PortId,
                    RoutingFleet.Evaluate(n, devices[n.DeviceId]), RoutingFleet.Evaluate(n, null)))
                .Concat((v3 ?? []).Select(n => new Neighbour(n.DeviceId, 3, RoutingText.Address(n.Address), n.RouterId, n.State, n.PortId,
                    RoutingFleet.Evaluate(n, devices[n.DeviceId]), RoutingFleet.Evaluate(n, null))))
                .OrderBy(n => n.Condition)
                .ThenBy(n => NameOf(n.DeviceId), StringComparer.OrdinalIgnoreCase)
                .ThenBy(n => n.Address, StringComparer.Ordinal)
                .ToList();
        var wrong = neighbours?.Where(n => RoutingFleet.IsProblem(n.Condition) || (!request.OnlyProblems && RoutingFleet.IsProblem(n.LastRead))).ToList();

        // The port list is long, so only when a neighbour has one to name.
        var ports = new Dictionary<int, string?>();
        if (wrong?.Exists(n => n.PortId is not null) == true)
        {
            var read = await Sources.TryAsync(() => fleet.GetPortsAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            ports = (read.Value ?? []).ToDictionary(p => p.PortId, p => p.IfName ?? p.IfDescr);
            if (read.Error is { } error)
            {
                unavailable.Add(new Unavailable("port names", error));
            }
        }

        int Sessions(RoutingCondition condition) => sessions!.Count(x => x.Condition == condition);
        int Neighbours(RoutingCondition condition) => neighbours!.Count(n => n.Condition == condition);
        var totals = new RoutingTotals(
            sessions is null ? null : new BgpTotals(sessions.Count, Sessions(RoutingCondition.Down), Sessions(RoutingCondition.Attention),
                Sessions(RoutingCondition.DeviceDown), Sessions(RoutingCondition.Healthy), Sessions(RoutingCondition.ShutDown)),
            neighbours is null ? null : new OspfTotals(neighbours.Count, Neighbours(RoutingCondition.Down), Neighbours(RoutingCondition.Attention),
                Neighbours(RoutingCondition.DeviceDown), Neighbours(RoutingCondition.Healthy)),
            vrfList?.Count);

        var bgpRows = sessions?.Where(x => !request.OnlyProblems || RoutingFleet.IsProblem(x.Condition)).Select(x => new RoutingSession(
            Brief(x.Session.DeviceId), redactor.Redact(x.Session.PeerAddressText), Clean(x.Session.Description), x.Session.RemoteAs, Clean(x.Session.AsText),
            Clean(RoutingText.Address(x.Session.LocalAddress)), x.Session.VrfId is { } vrf ? Clean(vrfNames[vrf].FirstOrDefault()) : null,
            Clean(x.Session.State), Word(x.Condition, "recently_reset"),
            x.Session is { IsEstablished: true, EstablishedSeconds: > 0 } ? x.Session.EstablishedSeconds : null, Clean(x.Session.LastErrorText))).ToList();
        var ospfRows = wrong?.Select(n => new RoutingNeighbour(Brief(n.DeviceId), n.Version, Clean(n.Address), Clean(n.RouterId), Clean(n.State),
            Word(n.Condition, "not_full"), n.PortId is { } port ? Clean(ports.GetValueOrDefault(port)) : null)).ToList();
        var vrfRows = request.OnlyProblems ? null : vrfList?
            .OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase).ThenBy(v => NameOf(v.DeviceId), StringComparer.OrdinalIgnoreCase)
            .Select(v => new RoutingVrf(Brief(v.DeviceId), Clean(v.Name), Clean(v.RouteDistinguisher), v.LocalAs, Clean(v.Description))).ToList();
        var ospfIsPartial = neighbours is not null && (v2 is null || v3 is null);

        return Page(request.Limit);

        RoutingOverviewResult Page(int limit)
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

            var data = new RoutingOverviewData(totals, Cut("bgp_sessions", bgpRows), Cut("ospf_neighbours", ospfRows), Cut("vrfs", vrfRows),
                pages.Count > 0 ? pages : null, unavailable.Count > 0 ? unavailable : null);
            return new RoutingOverviewResult(Summarise(data, ospfIsPartial), data)
            {
                Shorter = () => limit > 1 ? Page(limit / 2) : null,
            };
        }

        string NameOf(int id) => DeviceSummary.NameOf(devices[id]) ?? string.Empty;

        DeviceBrief Brief(int id)
        {
            var d = DeviceBrief.From(devices[id]);
            return d with { Hostname = Clean(d.Hostname), Display = Clean(d.Display), Ip = Clean(d.Ip), Location = Clean(d.Location) };
        }
    }

    /// <summary>Our own words and counts only; the lists carry what the network says.</summary>
    private static string Summarise(RoutingOverviewData data, bool ospfIsPartial)
    {
        var parts = new List<string>();
        void Add(string head, params (int Count, string What)[] counts)
        {
            var some = counts.Where(c => c.Count > 0).Select(c => $"{c.Count} {c.What}").ToList();
            parts.Add(head + (some.Count > 0 ? ": " + string.Join(", ", some) : string.Empty) + ".");
        }

        if (data.Totals.Bgp is { } bgp)
        {
            Add(DeviceHealth.Count(bgp.Total, "BGP session"), (bgp.Down, "down"), (bgp.RecentlyReset, "up for less than an hour"),
                (bgp.DeviceDown, "on devices that are down"), (bgp.Ok, "ok"), (bgp.ShutDown, "shut down on purpose"));
        }

        if (data.Totals.Ospf is { } ospf)
        {
            Add(DeviceHealth.Count(ospf.Total, "OSPF neighbour"), (ospf.Down, "down"), (ospf.NotFull, "not full"),
                (ospf.DeviceDown, "on devices that are down"), (ospf.Ok, "ok"));
        }

        if (data.Totals.Vrfs is { } vrfs)
        {
            Add(DeviceHealth.Count(vrfs, "VRF"));
        }

        if (data.Unavailable is { } missing)
        {
            parts.Add("Couldn't read: " + string.Join(", ", missing.Select(u => u.Source)) + (ospfIsPartial ? ", so the OSPF counts are incomplete." : "."));
        }

        if (data.Pages?.Values.Select(p => p.NextOffset).Min() is { } next)
        {
            parts.Add($"There's more: pass offset {next} for the next page.");
        }

        return string.Join(" ", parts);
    }

    /// <summary>Core has one word for "worth a look", which means something different for each kind.</summary>
    private static string Word(RoutingCondition condition, string attention) => condition switch
    {
        RoutingCondition.Down => "down",
        RoutingCondition.Attention => attention,
        RoutingCondition.DeviceDown => "device_down",
        RoutingCondition.ShutDown => "shut_down",
        RoutingCondition.NotMonitored => "not_monitored",
        _ => "ok",
    };

    private string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : redactor.Redact(text);

    /// <param name="LastRead">What the state itself says, whether or not the device still answers.</param>
    private sealed record Neighbour(int DeviceId, int Version, string? Address, string? RouterId, string? State, int? PortId,
        RoutingCondition Condition, RoutingCondition LastRead);
}
