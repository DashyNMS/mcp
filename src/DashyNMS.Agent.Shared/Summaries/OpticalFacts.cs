using DesktopNMS.Core.Configuration;
using DesktopNMS.Core.Devices;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Sensors;

namespace DashyNMS.Agent.Summaries;

/// <summary>The dBm limits that applied to a reading.</summary>
public sealed record OpticalLimits(double? LowCritical, double? LowWarning, double? HighWarning, double? HighCritical);

/// <summary>
/// What an optical power reading needs beyond its <see cref="SensorReading"/> (#221), from Core's own
/// ranking (<see cref="OpticalFleet"/>), so an answer agrees with the apps' at-risk optics list.
/// </summary>
/// <param name="HeadroomDb">
/// How many dB inside the nearest warning limit (critical when there's no warning one), negative once past
/// it. Null without a usable reading or a limit, so neither reads as safe.
/// </param>
/// <param name="LimitsFrom">
/// sensor (its own LibreNMS limits), app (DashyNMS's one dBm threshold for every optic, as this one has none
/// of its own or the host overrides them), or both.
/// </param>
/// <param name="Limits">The limits that applied, when they aren't simply the reading's own.</param>
/// <param name="NoLight">True for a value that means nothing is plugged in or lit, so it isn't judged.</param>
public sealed record OpticalFacts(double? HeadroomDb, string LimitsFrom, OpticalLimits? Limits, bool? NoLight)
{
    /// <summary>Null for a sensor that isn't optical power.</summary>
    public static OpticalFacts? From(Sensor sensor, AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(sensor);
        ArgumentNullException.ThrowIfNull(settings);
        if (!sensor.IsDbm)
        {
            return null;
        }

        var reading = OpticalFleet.Evaluate(sensor, settings);
        var applied = ((HybridThresholdEvaluator)SensorCategoryRegistry.Resolve("dbm")!.Thresholds(settings, sensor)).Bounds;
        var own = new ThresholdBounds(sensor.LimitLow, sensor.LimitLowWarn, sensor.LimitHighWarn, sensor.LimitHigh);
        return new OpticalFacts(
            reading.Headroom is { } headroom ? Math.Round(headroom, 2) : null,
            applied == own ? "sensor" : reading.UsesSensorLimits ? "both" : "app",
            applied == own ? null : new OpticalLimits(applied.LowCritical, applied.LowWarning, applied.HighWarning, applied.HighCritical),
            sensor.HasReading && reading.Severity == AlertSeverity.Unknown ? true : null);
    }
}
