using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Redaction;
using DashyNMS.Agent.Summaries;
using DesktopNMS.Core.Devices;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Wireless;

/// <param name="By">What ranks devices in the same condition: "signal" (the default) or "errors".</param>
public sealed record WirelessOverviewRequest(string? By = null, int Offset = 0, int Limit = WirelessOverview.DefaultRows);

/// <summary>One reading that's past a limit LibreNMS has for it.</summary>
/// <param name="State">critical or warning.</param>
public sealed record WirelessLimit(string? Type, string? Description, double? Value, string? Unit, string State);

/// <summary>A controller, access point or radio link.</summary>
/// <param name="Condition">device_down, critical, warning, ok or no_reading.</param>
/// <param name="SignalDbm">The weakest signal it receives. Like every number here, null when it reports none or is down, as LibreNMS's would be old.</param>
/// <param name="Errors">Its error counts added together.</param>
/// <param name="ErrorRatioPercent">The worst of its error ratios.</param>
/// <param name="OutsideLimits">The first <see cref="WirelessOverview.MaxLimits"/>, critical ones first.</param>
/// <param name="MoreOutsideLimits">How many more there are; null when that's all of them.</param>
public sealed record WirelessDevice(DeviceBrief Device, string Condition, double? AccessPoints, double? Clients, double? SignalDbm,
    double? Errors, double? ErrorRatioPercent, IReadOnlyList<WirelessLimit>? OutsideLimits, int? MoreOutsideLimits);

/// <summary>Every device that could be read, on every page. Each is in exactly one count from <paramref name="DeviceDown"/> to <paramref name="NoReading"/>.</summary>
/// <param name="AccessPoints">Null when no device that's up counts them, which isn't none.</param>
public sealed record WirelessTotals(int Devices, int DeviceDown, int Critical, int Warning, int Ok, int NoReading, double? AccessPoints, double? Clients);

/// <summary>Devices that may have radios and aren't in the answer.</summary>
public sealed record WirelessMissing(int Denied, int Failed, int NotReached);

/// <param name="Missing">Null when nothing is.</param>
public sealed record WirelessOverviewData(WirelessTotals Totals, IReadOnlyList<WirelessDevice> Devices, PageInfo Page, WirelessMissing? Missing);

public sealed record WirelessOverviewResult(string Summary, WirelessOverviewData Data)
{
    /// <summary>The same answer with half the rows, as <see cref="Routing.RoutingOverviewResult.Shorter"/>.</summary>
    internal Func<WirelessOverviewResult?> Shorter { get; init; } = () => null;
}

/// <summary>
/// The whole network's access points, clients and signal (#44). Core's
/// <see cref="WirelessFleet"/> sums and judges the readings, so this agrees
/// with the apps' Wireless pages.
/// </summary>
public sealed class WirelessOverview(WirelessSource source, DeviceDirectory directory, Redactor redactor)
{
    public const int DefaultRows = 25;
    public const int MaxRows = 100;

    /// <summary>A controller can have a reading for every radio, and one device's have to fit in an answer.</summary>
    public const int MaxLimits = 10;

    /// <summary>Worst first.</summary>
    private static readonly string[] Conditions = ["device_down", "critical", "warning", "ok", "no_reading"];

    /// <summary>The classes that measure a received signal, best first.</summary>
    private static readonly string[] SignalClasses = ["rssi", "rsrp", "power"];

    public async Task<WirelessOverviewResult> ReadAsync(WirelessOverviewRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Paging.Check(request.Offset, request.Limit, MaxRows);
        var byErrors = request.By?.Trim().ToLowerInvariant() switch
        {
            null or "" or "signal" => false,
            "errors" => true,
            _ => throw new ToolException("By must be signal or errors."),
        };

        var read = await source.ReadAsync(await directory.GetAllAsync(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
        var devices = read.Devices.Select(d => Describe(d.Device, d.Readings)).ToList();
        var ranked = devices.OrderBy(d => Array.IndexOf(Conditions, d.Condition));
        ranked = byErrors
            ? ranked.ThenByDescending(d => d.Errors ?? -1).ThenByDescending(d => d.ErrorRatioPercent ?? -1).ThenBy(Signal)
            : ranked.ThenBy(Signal).ThenByDescending(d => d.Errors ?? -1).ThenByDescending(d => d.ErrorRatioPercent ?? -1);
        var rows = ranked.ThenByDescending(d => d.Clients ?? -1)
            .ThenBy(d => d.Device.Display ?? d.Device.Hostname, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.Device.DeviceId)
            .ToList();

        int Count(string condition) => devices.Count(d => d.Condition == condition);
        var totals = new WirelessTotals(devices.Count, Count("device_down"), Count("critical"), Count("warning"), Count("ok"), Count("no_reading"),
            Sum(devices.Select(d => d.AccessPoints)), Sum(devices.Select(d => d.Clients)));
        var missing = read.Denied + read.Failed + read.NotReached > 0 ? new WirelessMissing(read.Denied, read.Failed, read.NotReached) : null;

        return Page(request.Limit);

        WirelessOverviewResult Page(int limit)
        {
            var data = new WirelessOverviewData(totals, Paging.Apply(rows, request.Offset, limit, out var page), page, missing);
            return new WirelessOverviewResult(Summarise(data), data) { Shorter = () => limit > 1 ? Page(limit / 2) : null };
        }

        static double Signal(WirelessDevice device) => device.SignalDbm ?? double.MaxValue;
    }

    private WirelessDevice Describe(Device device, IReadOnlyList<WirelessSensor> readings)
    {
        var d = DeviceBrief.From(device);
        d = d with { Hostname = Clean(d.Hostname), Display = Clean(d.Display), Ip = Clean(d.Ip), Location = Clean(d.Location) };

        // Its readings are the last ones before it went down, and would pass for current ones.
        // Not its state, which for an ignored device is that it's ignored, whether or not it's down.
        if (device.ReportedStatus == false)
        {
            return new WirelessDevice(d, "device_down", null, null, null, null, null, null, null);
        }

        var summary = WirelessFleet.Summarise(device.DeviceId, readings);
        var outside = readings.Select(r => (Reading: r, State: WirelessFleet.Evaluate(r)))
            .Where(x => x.State is AlertSeverity.Critical or AlertSeverity.Warning)
            .OrderByDescending(x => x.State)
            .ThenBy(x => WirelessSensorClasses.SortRank(x.Reading.SensorClass))
            .Select(x => new WirelessLimit(Clean(x.Reading.SensorClass), Clean(x.Reading.Description), x.Reading.Current,
                WirelessSensorClasses.UnitOf(x.Reading.SensorClass) is { Length: > 0 } unit ? unit : null, x.State == AlertSeverity.Critical ? "critical" : "warning"))
            .ToList();
        return new WirelessDevice(d,
            summary.Severity switch { AlertSeverity.Critical => "critical", AlertSeverity.Warning => "warning", AlertSeverity.Ok => "ok", _ => "no_reading" },
            summary.ApCount, summary.Clients, WeakestSignal(readings),
            Sum(readings.Where(r => r.HasClass("errors")).Select(r => r.Current)),
            readings.Where(r => r.HasClass("error-ratio")).Max(r => r.Current),
            outside.Count > 0 ? outside.Take(MaxLimits).ToList() : null, outside.Count > MaxLimits ? outside.Count - MaxLimits : null);
    }

    /// <summary>
    /// The weakest signal it receives, as that's the one in trouble. LibreNMS files both what a radio
    /// receives and what it sends under "power" on some devices: only a received level is below 0 dBm,
    /// and one sent usually says so. The apps' Wireless pages choose it the same way.
    /// </summary>
    private static double? WeakestSignal(IReadOnlyList<WirelessSensor> readings)
        => SignalClasses.Select(c => readings.Where(r => r.HasClass(c) && r.Current < 0 && !IsSent(r.Description)).Min(r => r.Current))
            .FirstOrDefault(value => value is not null);

    private static bool IsSent(string? description) => description is not null
        && (description.Contains("tx", StringComparison.OrdinalIgnoreCase) || description.Contains("transmit", StringComparison.OrdinalIgnoreCase));

    private static double? Sum(IEnumerable<double?> values)
    {
        var known = values.OfType<double>().ToList();
        return known.Count > 0 ? known.Sum() : null;
    }

    /// <summary>Our own words and counts only; the list carries what the network says.</summary>
    private static string Summarise(WirelessOverviewData data)
    {
        var t = data.Totals;
        var parts = new List<string>();
        if (t.Devices == 0)
        {
            parts.Add(data.Missing is null ? "No device reports wireless readings to LibreNMS." : "No wireless readings among the devices that could be read.");
        }
        else
        {
            var counts = new (int Count, string What)[]
            {
                (t.DeviceDown, "down"), (t.Critical, "critical"), (t.Warning, "warning"), (t.Ok, "ok"), (t.NoReading, "without a current reading"),
            };
            parts.Add($"{DeviceHealth.Count(t.Devices, "wireless device")}: {string.Join(", ", counts.Where(c => c.Count > 0).Select(c => $"{c.Count} {c.What}"))}.");
            var reported = new[]
            {
                t.AccessPoints is { } aps ? FormattableString.Invariant($"{aps:0.##} {(aps == 1 ? "access point" : "access points")}") : null,
                t.Clients is { } clients ? FormattableString.Invariant($"{clients:0.##} {(clients == 1 ? "client" : "clients")}") : null,
            }.OfType<string>().ToList();
            if (reported.Count > 0)
            {
                parts.Add($"Those that are up report {string.Join(" and ", reported)}.");
            }
        }

        if (data.Missing is { } missing)
        {
            var why = new (int Count, string What)[]
            {
                (missing.Denied, "not allowed for this account"), (missing.Failed, "LibreNMS couldn't answer for"), (missing.NotReached, "not reached yet"),
            };
            parts.Add($"Not everything was read ({string.Join(", ", why.Where(w => w.Count > 0).Select(w => $"{w.Count} {w.What}"))}), so those and others like them may be missing." +
                (missing.NotReached > 0 ? " Ask again within a few minutes to carry on from here." : string.Empty));
        }

        if (data.Page.NextOffset is not null || data.Page.Offset > 0)
        {
            parts.Add(Paging.Describe(data.Page, "device", "devices"));
        }

        return string.Join(" ", parts);
    }

    private string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : redactor.Redact(text);
}
