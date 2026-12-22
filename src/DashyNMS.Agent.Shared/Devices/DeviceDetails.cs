using DashyNMS.Agent.Redaction;
using DashyNMS.Agent.Summaries;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Devices;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Sensors;

namespace DashyNMS.Agent.Devices;

public sealed record DeviceDetailsRequest(int DeviceId, string[]? Sections = null, int Offset = 0, int Limit = 50);
public sealed record InventoryDetail(string? Class, string? Name, string? Description, string? Model, string? Serial,
    string? Manufacturer, string? HardwareRev, string? FirmwareRev, string? SoftwareRev, bool? Replaceable);
public sealed record VlanDetail(int Vlan, string? Name, IReadOnlyList<string?> UntaggedPorts, IReadOnlyList<string?> TaggedPorts);
public sealed record FdbDetail(string? Port, int PortId, string? Mac, int? Vlan, DateTime? UpdatedAt);
public sealed record ArpDetail(string? Ip, string? Mac, string? Port);
public sealed record PoeDetailBudget(string? Label, double? UsedWatts, double? TotalWatts, double? RemainingWatts, double? UsedPercent);
public sealed record PoeDetails(IReadOnlyList<PoeDetailBudget>? Budgets, int? DevicesConnected, string? None);
public sealed record WirelessDetail(string? Type, string? Description, double? Value, string? State);
public sealed record BgpDetail(string Peer, long RemoteAs, string? RemoteAsName, string? Description, string? State,
    bool? AdminDown, long? EstablishedSeconds, string? LastError);
public sealed record OspfDetail(string? Address, string? RouterId, string? State, string? Port);
public sealed record VrfDetail(string? Name, string? RouteDistinguisher, string? Description);
public sealed record RoutingDetails(IReadOnlyList<BgpDetail> BgpSessions, IReadOnlyList<OspfDetail> OspfNeighbours, IReadOnlyList<VrfDetail> Vrfs);
public sealed record AvailabilityDetail(string Over, double Percent);
public sealed record AddressDetail(string Address, string Family, string? Port);

/// <summary>One of a module's readings, judged as device_sensors judges it.</summary>
/// <param name="Lane">The lane it measures, on a module with several.</param>
/// <param name="Optical">For optical power only.</param>
public sealed record TransceiverReadingDetail(SensorReading Reading, int? Lane, OpticalFacts? Optical);

/// <summary>A pluggable module, joined to its port and readings by LibreNMS's own ids, never by name (#221).</summary>
/// <param name="Port">The port's name; null with a <paramref name="PortId"/> when the port couldn't be found.</param>
/// <param name="Lanes">How many lanes the module has.</param>
/// <param name="Ddm">Whether it supports diagnostics; null when the device doesn't say, which isn't "no".</param>
/// <param name="Readings">Null when they couldn't be read or placed, empty when LibreNMS has none.</param>
/// <param name="ReadingsAmbiguous">True when several modules share this one's index, so their readings are under unmatched_readings.</param>
public sealed record TransceiverDetail(int? PortId, string? Port, string? PortAlias, string? Type, string? Vendor, string? Model, string? Serial,
    string? Connector, string? Cable, int? WavelengthNm, int? ReachM, int? Lanes, bool? Ddm,
    IReadOnlyList<TransceiverReadingDetail>? Readings, bool? ReadingsAmbiguous);

/// <param name="ModulesWithProblems">Modules with a reading in warning or critical, on every page; null when readings couldn't be read.</param>
/// <param name="UnmatchedReadings">Transceiver readings no single module claims, so none is lost or pinned on the wrong module.</param>
/// <param name="None">Why there's no module list.</param>
public sealed record TransceiverDetails(IReadOnlyList<TransceiverDetail>? Modules, int? ModulesWithProblems,
    IReadOnlyList<TransceiverReadingDetail>? UnmatchedReadings, string? None);
public sealed record DeviceDetailsData
{
    public required DeviceBrief Device { get; init; }
    public IReadOnlyList<InventoryDetail>? Inventory { get; init; }
    public TransceiverDetails? Transceivers { get; init; }
    public IReadOnlyList<VlanDetail>? Vlans { get; init; }
    public IReadOnlyList<FdbDetail>? Fdb { get; init; }
    public IReadOnlyList<ArpDetail>? Arp { get; init; }
    public PoeDetails? Poe { get; init; }
    public IReadOnlyList<WirelessDetail>? Wireless { get; init; }
    public RoutingDetails? Routing { get; init; }
    public IReadOnlyList<AvailabilityDetail>? Availability { get; init; }
    public IReadOnlyList<AddressDetail>? Addresses { get; init; }
    public IReadOnlyDictionary<string, PageInfo>? Pages { get; init; }
    public IReadOnlyList<Unavailable>? Unavailable { get; init; }
}
public sealed record DeviceDetailsResult(string Summary, DeviceDetailsData Data, IReadOnlyList<string> ReturnedSections,
    IReadOnlyDictionary<string, int> SectionTotals)
{
    /// <summary>
    /// The same answer with half the rows and pages that say where they go on, for a host with a size limit:
    /// modules are long, and one cut off the end would read as not being there. The same instance without the
    /// transceivers section, or when there's nothing left to halve.
    /// </summary>
    public DeviceDetailsResult Shorter()
    {
        if (Data.Transceivers is not { } optics)
        {
            return this;
        }

        var keep = new[]
        {
            optics.Modules?.Count, optics.UnmatchedReadings?.Count, Data.Inventory?.Count, Data.Vlans?.Count,
            Data.Fdb?.Count, Data.Arp?.Count, Data.Wireless?.Count, Data.Addresses?.Count,
        }.Max() / 2 ?? 0;
        if (keep == 0)
        {
            return this;
        }

        // Every list is cut to one length: the next page's offset is shared, so a longer one would have
        // its rows repeated and a shorter one's would be skipped.
        var pages = Data.Pages?.ToDictionary() ?? [];
        IReadOnlyList<T>? Cut<T>(string section, IReadOnlyList<T>? rows)
        {
            if (rows is null || rows.Count <= keep)
            {
                return rows;
            }

            var offset = pages.GetValueOrDefault(section)?.Offset ?? 0;
            pages[section] = new PageInfo(offset, keep, keep, SectionTotals[section], offset + keep);
            return rows.Take(keep).ToList();
        }

        var data = Data with
        {
            Transceivers = optics with
            {
                Modules = Cut("transceivers", optics.Modules),
                UnmatchedReadings = Cut("unmatched_readings", optics.UnmatchedReadings),
            },
            Inventory = Cut("inventory", Data.Inventory),
            Vlans = Cut("vlans", Data.Vlans),
            Fdb = Cut("fdb", Data.Fdb),
            Arp = Cut("arp", Data.Arp),
            Wireless = Cut("wireless", Data.Wireless),
            Addresses = Cut("addresses", Data.Addresses),
        };
        data = data with { Pages = pages };
        return this with { Data = data, Summary = DeviceDetails.Summarise(ReturnedSections, data) };
    }
}

/// <summary>Typed device detail sections with MCP's section selection and paging.</summary>
/// <remarks>Use HostDeviceDetails for fixed failures and connection retirement.</remarks>
/// <param name="options">The host's sensor thresholds, for transceiver readings; Core's defaults when omitted.</param>
public sealed class DeviceDetails(ILibreNmsClient client, SensorSource sensorSource, DeviceDirectory directory, Redactor redactor, AgentOptions? options = null)
{
    private readonly AppSettings settings = (options ?? new AgentOptions()).SensorSettings();

    public const int DefaultRows = 50;
    public const int MaxRows = 200;
    public static readonly IReadOnlyList<string> AllSections = ["inventory", "transceivers", "vlans", "fdb", "arp", "poe", "wireless", "routing", "availability", "addresses"];
    public static readonly IReadOnlyList<string> DefaultSections = ["inventory", "vlans", "poe", "wireless", "routing", "availability", "addresses"];

    public static DeviceDetails Create(ILibreNmsClient client, ILibreNmsTransport transport, TimeProvider time,
        AgentOptions? options = null, SensorDefinitionStore? definitions = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(time);
        var directory = new DeviceDirectory(client, time);
        var fleet = new FleetCache(client, time);
        return new(client, new SensorSource(fleet.GetSensorsAsync, transport, time, definitions, directory), directory, new Redactor(), options);
    }

    public async Task<DeviceDetailsResult> ReadAsync(DeviceDetailsRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.DeviceId <= 0) throw new ToolException("A device ID must be positive.");
        Paging.Check(request.Offset, request.Limit, MaxRows);
        var sections = ParseSections(request.Sections);
        var device = (await directory.GetAllAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(d => d.DeviceId == request.DeviceId)
            ?? throw new DeviceNotFoundException();
        return await ReadAsync(device, sections, request.Offset, request.Limit, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<DeviceDetailsResult> ReadAsync(Device device, HashSet<string> sections, int offset, int limit, CancellationToken cancellationToken)
    {
        var id = device.DeviceId;

        bool Wants(string s) => sections.Contains(s);
        var needsPorts = Wants("vlans") || Wants("fdb") || Wants("arp") || Wants("addresses") || Wants("routing") || Wants("transceivers");

        var ports = needsPorts ? Sources.TryAsync(() => client.Ports.ListForDeviceAsync(id, cancellationToken), cancellationToken) : null;
        var vlans = Wants("vlans") ? Sources.TryAsync(() => client.Vlans.ListAsync(cancellationToken), cancellationToken) : null;
        var inventory = Wants("inventory") ? Sources.TryAsync(() => client.Devices.GetInventoryAsync(id, cancellationToken), cancellationToken) : null;
        var transceivers = Wants("transceivers") ? Sources.TryAsync(() => client.Devices.GetTransceiversAsync(id, cancellationToken), cancellationToken) : null;
        var fdb = Wants("fdb") ? Sources.TryAsync(() => client.Fdb.ListForDeviceAsync(id, cancellationToken), cancellationToken) : null;
        var arp = Wants("arp") ? Sources.TryAsync(() => client.Arp.ListForDeviceAsync(id, cancellationToken), cancellationToken) : null;
        var sensors = Wants("poe") || Wants("transceivers") ? Sources.TryAsync(() => sensorSource.GetForDeviceAsync(id, cancellationToken), cancellationToken) : null;
        var wireless = Wants("wireless") ? Sources.TryAsync(() => client.Devices.GetWirelessSensorsAsync(id, cancellationToken), cancellationToken) : null;
        var bgp = Wants("routing") ? Sources.TryAsync(() => client.Routing.ListBgpSessionsAsync(id, cancellationToken), cancellationToken) : null;
        var ospf = Wants("routing") ? Sources.TryAsync(() => client.Routing.ListOspfNeighboursAsync(id, cancellationToken), cancellationToken) : null;
        var ospf3 = Wants("routing") ? Sources.TryAsync(() => client.Routing.ListOspfv3NeighboursAsync(id, cancellationToken), cancellationToken) : null;
        var vrfs = Wants("routing") ? Sources.TryAsync(() => client.Routing.ListVrfsAsync(id, cancellationToken), cancellationToken) : null;
        var availability = Wants("availability") ? Sources.TryAsync(() => client.Devices.GetAvailabilityAsync(id, cancellationToken), cancellationToken) : null;
        var addresses = Wants("addresses") ? Sources.TryAsync(() => client.Ports.ListIpAddressesAsync(id, cancellationToken), cancellationToken) : null;

        await Task.WhenAll(new Task?[] { ports, vlans, inventory, transceivers, fdb, arp, sensors, wireless, bgp, ospf, ospf3, vrfs, availability, addresses }.Where(t => t is not null)!).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        // LibreNMS 26.11 sends FDB VLAN numbers itself; only an older server's
        // internal ids need the fleet-wide VLAN table (core#86).
        if (vlans is null && fdb?.Result.Value is { } fdbRows && FdbVlanResolver.NeedsVlanTable(fdbRows))
        {
            vlans = Sources.TryAsync(() => client.Vlans.ListAsync(cancellationToken), cancellationToken);
            await vlans.ConfigureAwait(false);
        }

        var unavailable = new List<Unavailable>();
        T? Use<T>(Task<Fetched<T>>? task, string source)
        {
            if (task is null)
            {
                return default;
            }

            if (task.Result.Error is { } error)
            {
                unavailable.Add(new Unavailable(source, error));
            }

            return task.Result.Value;
        }

        var portList = Use(ports, "ports") ?? [];
        var portName = portList.ToDictionary(p => p.PortId, p => p.IfName ?? p.IfDescr);
        var vlanList = (Use(vlans, "vlans") ?? []).Where(v => v.DeviceId == id).ToList();
        var pages = new Dictionary<string, PageInfo>();
        var totals = new Dictionary<string, int>();

        IReadOnlyList<T> Paged<T>(string section, IReadOnlyList<T> rows)
        {
            totals[section] = rows.Count;
            var page = Paging.Apply(rows, offset, limit, out var info);
            if (info.NextOffset is not null || info.Offset > 0)
            {
                pages[section] = info;
            }

            return page;
        }

        var data = new DeviceDetailsData { Device = DeviceBrief.FromSummary(DeviceSummary.Redacted(device, new AgentOptions(), redactor)) };
        if (Use(inventory, "inventory") is { } entries)
        {
            string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : Clean(value);
            data = data with { Inventory = Paged("inventory", entries.Where(e => !e.IsPort)
                .Where(e => !string.Equals(e.Class, "container", StringComparison.OrdinalIgnoreCase) || Blank(e.Model) is not null || Blank(e.Serial) is not null)
                .OrderBy(e => e.Index).Select(e => new InventoryDetail(Clean(e.Class), Clean(e.Name), e.Description == e.Name ? null : Blank(e.Description),
                    Blank(e.Model), Blank(e.Serial), Blank(e.Manufacturer), Blank(e.HardwareRev), Blank(e.FirmwareRev), Blank(e.SoftwareRev),
                    e.IsFieldReplaceable ? true : null)).ToList()) };
        }
        if (transceivers is not null)
        {
            var modules = Use(transceivers, "transceivers");
            var readings = Use(sensors, "transceiver readings");
            if (transceivers.Result.Error is null)
            {
                data = data with { Transceivers = Transceivers(id, modules, readings, portList,
                    rows => Paged("transceivers", rows), rows => Paged("unmatched_readings", rows)) };
            }
        }
        if (Wants("vlans") && vlans is not null && vlans.Result.Error is null)
            data = data with { Vlans = Paged("vlans", vlanList.OrderBy(v => v.VlanNumber).Select(v => new VlanDetail(v.VlanNumber, Clean(v.VlanName),
                portList.Where(p => p.Vlans.Any(m => m.Vlan == v.VlanNumber && m.Untagged) || (p.Vlans.Count == 0 && p.IfVlan == v.VlanNumber)).Select(p => Clean(portName[p.PortId])).ToList(),
                portList.Where(p => p.Vlans.Any(m => m.Vlan == v.VlanNumber && !m.Untagged)).Select(p => Clean(portName[p.PortId])).ToList())).ToList()) };
        if (Use(fdb, "fdb") is { } macs)
        {
            // 26.11 sends the VLAN number itself; older servers an internal id
            // resolved through the VLAN table (core#86). A failed VLAN read
            // still leaves 26.11's numbers.
            var vlanResolver = new FdbVlanResolver(vlanList);
            data = data with { Fdb = Paged("fdb", macs.OrderBy(m => portName.GetValueOrDefault(m.PortId), StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.MacAddress, StringComparer.OrdinalIgnoreCase).Select(m => new FdbDetail(Clean(portName.GetValueOrDefault(m.PortId)), m.PortId,
                    Clean(MacText(m.MacAddress)), vlanResolver.NumberOf(m), m.UpdatedAt)).ToList()) };
        }
        if (Use(arp, "arp") is { } arpEntries)
            data = data with { Arp = Paged("arp", arpEntries.OrderBy(a => a.Ipv4Address, StringComparer.Ordinal)
                .Select(a => new ArpDetail(Clean(a.Ipv4Address), Clean(MacText(a.MacAddress)), Clean(portName.GetValueOrDefault(a.PortId)))).ToList()) };
        if (Wants("poe") && Use(sensors, "poe") is { } allSensors)
        {
            var poe = PoeBudget.FromSensors(allSensors);
            data = data with { Poe = poe.HasAny
                ? new(poe.Budgets.Select(b => new PoeDetailBudget(Clean(b.Label), b.UsedWatts, b.TotalWatts, b.RemainingWatts,
                    b.Percent is { } p ? Math.Round(p, 1) : null)).ToList(), poe.DevicesConnected, null)
                : new(null, null, "LibreNMS has no PoE budget sensors for this device.") };
        }
        if (Use(wireless, "wireless") is { } radios)
            data = data with { Wireless = Paged("wireless", radios.Where(r => !r.Deleted)
                .OrderBy(r => r.SensorClass, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Description, StringComparer.OrdinalIgnoreCase)
                .Select(r => new WirelessDetail(Clean(r.SensorClass), Clean(r.Description), r.Current,
                    WirelessFleet.Evaluate(r).ToString().ToLowerInvariant() switch { "unknown" => null, var state => state })).ToList()) };
        if (Wants("routing") && bgp is not null)
        {
            var sessions = Use(bgp, "bgp") ?? [];
            var neighbours = Use(ospf, "ospf") ?? [];
            var neighbours3 = Use(ospf3, "ospfv3") ?? [];
            data = data with { Routing = new RoutingDetails(sessions.OrderBy(s => s.IsEstablished).ThenBy(s => s.PeerIdentifier, StringComparer.Ordinal)
                .Select(s => new BgpDetail(redactor.Redact(s.PeerAddressText), s.RemoteAs, Clean(s.AsText), Clean(s.Description), Clean(s.State),
                    s.IsAdminDown ? true : null, s.IsEstablished ? s.EstablishedSeconds : null, string.IsNullOrWhiteSpace(s.LastErrorText) ? null : Clean(s.LastErrorText))).ToList(),
                neighbours.Select(n => new OspfDetail(Clean(n.IpAddress), Clean(n.RouterId), Clean(n.State), n.PortId is { } p ? Clean(portName.GetValueOrDefault(p)) : null))
                    .Concat(neighbours3.Select(n => new OspfDetail(Clean(n.Address), Clean(n.RouterId), Clean(n.State), n.PortId is { } p ? Clean(portName.GetValueOrDefault(p)) : null))).ToList(),
                (Use(vrfs, "vrfs") ?? []).Select(v => new VrfDetail(Clean(v.Name), Clean(v.RouteDistinguisher), Clean(v.Description))).ToList()) };
        }
        if (Use(availability, "availability") is { } windows)
            data = data with { Availability = windows.OrderBy(w => w.DurationSeconds)
                .Select(w => new AvailabilityDetail(Period(w.DurationSeconds), Math.Round(w.Percent, 3, MidpointRounding.AwayFromZero))).ToList() };
        if (Use(addresses, "addresses") is { } ips)
            data = data with { Addresses = Paged("addresses", ips.Select(a => new AddressDetail(
                a.IsIpv6 ? $"{a.Ipv6Compressed ?? a.Ipv6Address}/{a.Ipv6PrefixLength}" : $"{a.Ipv4Address}/{a.Ipv4PrefixLength}",
                a.IsIpv6 ? "ipv6" : "ipv4", portName.GetValueOrDefault(a.PortId)))
                .OrderBy(a => a.Family).ThenBy(a => a.Address, StringComparer.Ordinal)
                .Select(a => a with { Address = redactor.Redact(a.Address), Port = Clean(a.Port) }).ToList()) };

        if (data.Poe is { } poeDetails) totals["poe"] = poeDetails.Budgets?.Count ?? 0;
        if (data.Routing is { } routingDetails) totals["routing"] = routingDetails.BgpSessions.Count + routingDetails.OspfNeighbours.Count + routingDetails.Vrfs.Count;
        if (data.Availability is { } availabilityDetails) totals["availability"] = availabilityDetails.Count;
        data = data with { Pages = pages.Count > 0 ? pages : null, Unavailable = unavailable.Count > 0 ? unavailable : null };
        bool Returned(string section) => section switch
        {
            "inventory" => data.Inventory is not null, "transceivers" => data.Transceivers is not null, "vlans" => data.Vlans is not null, "fdb" => data.Fdb is not null,
            "arp" => data.Arp is not null, "poe" => data.Poe is not null, "wireless" => data.Wireless is not null,
            "routing" => data.Routing is not null, "availability" => data.Availability is not null, "addresses" => data.Addresses is not null,
            _ => false,
        };
        var returned = sections.Where(Returned).ToList();
        return new(Summarise(returned, data), data, returned, totals);
    }

    internal static string Summarise(IReadOnlyCollection<string> returned, DeviceDetailsData data)
    {
        var nextOffset = data.Pages?.Values.Where(p => p.NextOffset is not null).Select(p => p.NextOffset).Min();
        return $"{DeviceHealth.Count(returned.Count, "section")}: {string.Join(", ", returned)}" +
            (data.Unavailable is { } unavailable ? $"; {DeviceHealth.Count(unavailable.Count, "part")} couldn't be read" : string.Empty) +
            (nextOffset is not null ? $". Some lists continue: pass offset {nextOffset} for more." : ".");
    }

    /// <summary>
    /// The modules, those with a problem first so a short page starts with what matters, then as LibreNMS
    /// lists them. Core does the joining (<see cref="TransceiverModules"/>).
    /// </summary>
    private TransceiverDetails Transceivers(int deviceId, IReadOnlyList<Transceiver>? modules, IReadOnlyList<Sensor>? sensors,
        IReadOnlyList<Port> ports, Func<IReadOnlyList<TransceiverDetail>, IReadOnlyList<TransceiverDetail>> pageModules,
        Func<IReadOnlyList<TransceiverReadingDetail>, IReadOnlyList<TransceiverReadingDetail>> pageReadings)
    {
        var match = TransceiverModules.Match(deviceId, modules ?? [], sensors ?? [], ports);
        var rows = match.Modules.Select(module =>
        {
            var ambiguous = module.Transceiver.EntityPhysicalIndex is { } index && match.AmbiguousIndices.Contains(index);
            return new TransceiverDetail(module.Transceiver.PortId, Clean(module.Port?.IfName ?? module.Port?.IfDescr), Clean(module.Port?.IfAlias),
                Clean(module.Transceiver.Type), Clean(module.Transceiver.Vendor), Clean(module.Transceiver.Model), Clean(module.Transceiver.Serial),
                Clean(module.Transceiver.Connector), Clean(module.Transceiver.Cable), module.Transceiver.Wavelength, module.Transceiver.Distance,
                module.Transceiver.Channels, module.Transceiver.Ddm,
                sensors is null || ambiguous ? null : module.Readings.Select(Reading).ToList(), ambiguous ? true : null);
        }).ToList();
        bool HasProblem(TransceiverDetail module) => module.Readings?.Any(r => r.Reading.State is "critical" or "warning") == true;
        int Worst(TransceiverDetail module) => HasProblem(module) ? module.Readings!.Min(r => r.Reading.Rank) : int.MaxValue;
        return new TransceiverDetails(
            modules is null ? null : pageModules(rows.OrderBy(Worst).ToList()),
            modules is null || sensors is null ? null : rows.Count(HasProblem),
            match.Unmatched.Count == 0 ? null : pageReadings(match.Unmatched.Select(Reading).OrderBy(r => r.Reading.Rank).ToList()),
            modules is null ? "This LibreNMS server doesn't list transceivers: that needs LibreNMS 26.12 or later. Its inventory section may still show them." : null);
    }

    private TransceiverReadingDetail Reading(TransceiverReading reading)
    {
        var judged = SensorReading.From(reading.Sensor, settings);
        return new(judged with { Type = redactor.Redact(judged.Type), Description = Clean(judged.Description), StateLabel = Clean(judged.StateLabel) },
            reading.Lane, OpticalFacts.From(reading.Sensor, settings));
    }

    internal static HashSet<string> ParseSections(string[]? requested)
    {
        if (requested?.Any(r => r is null) == true) throw new ToolException("Every section must be text.");
        if (requested is not { Length: > 0 })
        {
            return DefaultSections.ToHashSet();
        }

        var sections = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in requested.SelectMany(r => r.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            var name = raw.ToLowerInvariant() switch
            {
                "all" => null,
                "mac" or "macs" or "mac_table" or "cam" => "fdb",
                "transceiver" or "optic" or "optics" or "sfp" or "sfps" => "transceivers",
                "vlan" => "vlans",
                "bgp" or "ospf" or "vrf" or "vrfs" => "routing",
                "address" or "ip" or "ips" => "addresses",
                "uptime" => "availability",
                var other => other,
            };

            if (name is null)
            {
                sections.UnionWith(AllSections);
            }
            else if (AllSections.Contains(name))
            {
                sections.Add(name);
            }
            else
            {
                throw new ToolException($"There's no section called that. The sections are: {string.Join(", ", AllSections)}.");
            }
        }

        return sections;
    }

    /// <summary>"aa:bb:cc:dd:ee:ff", whatever form LibreNMS stored it in.</summary>
    internal static string? MacText(string? mac)
    {
        if (mac is null)
        {
            return null;
        }

        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToLowerInvariant();
        return hex.Length == 12 ? string.Join(':', Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2))) : mac;
    }

    private static string Period(long seconds) => seconds switch
    {
        86_400 => "day",
        604_800 => "week",
        2_592_000 or 2_678_400 => "month",
        31_536_000 or 31_622_400 => "year",
        _ => $"{seconds / 86_400} days",
    };
    private string? Clean(string? value) => value is null ? null : redactor.Redact(value);
}
