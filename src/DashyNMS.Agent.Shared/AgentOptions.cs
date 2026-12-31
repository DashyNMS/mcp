using DesktopNMS.Core.Configuration;

namespace DashyNMS.Agent;

/// <summary>Settings the tool layer applies to everything it reads and returns.</summary>
public sealed class AgentOptions
{
    /// <summary>Host thresholds, using Core's Health-page evaluation and defaults when omitted.</summary>
    public DbmThresholdSettings DbmThresholds { get; init; } = new();
    public SignalThresholdSettings SignalThresholds { get; init; } = new();
    public BandThresholdSettings TemperatureThresholds { get; init; } = BandThresholdSettings.TemperatureDefaults();
    public BandThresholdSettings FanSpeedThresholds { get; init; } = BandThresholdSettings.FanSpeedDefaults();
    public bool OverrideSensorLimitsWithAppThresholds { get; init; }

    /// <summary>A copy prevents a host changing mutable settings during evaluation.</summary>
    internal AppSettings SensorSettings() => new()
    {
        DbmThresholds = DbmThresholds.Clone(),
        SignalThresholds = SignalThresholds.Clone(),
        TemperatureThresholds = TemperatureThresholds.Clone(),
        FanSpeedThresholds = FanSpeedThresholds.Clone(),
        OverrideSensorLimitsWithAppThresholds = OverrideSensorLimitsWithAppThresholds,
    };

    public const int DefaultMaxResultBytes = 16 * 1024;

    /// <summary>
    /// The most JSON (UTF-8 bytes) one tool call returns. Bigger results lose
    /// list entries, then text, and say so - the MCP adapter reports omissions.
    /// </summary>
    public int MaxResultBytes { get; init; } = DefaultMaxResultBytes;

    public const int DefaultMaxConcurrentRequests = 8;

    /// <summary>
    /// The most requests the MCP adapter has in flight to each source
    /// (LibreNMS, Unimus, Graylog) at once; more queue (#38). Other hosts own
    /// their clients, so it doesn't apply to them.
    /// </summary>
    public int MaxConcurrentRequests { get; init; } = DefaultMaxConcurrentRequests;

    /// <summary>
    /// How long one network sensor question may spend reading devices one by one
    /// when LibreNMS refuses the token its network-wide list (#71). Null refuses
    /// a scope too big to read that way in full, as it does for every host but MCP.
    /// Wireless readings are only ever listed by device, so it limits those too; null reads them all.
    /// </summary>
    public TimeSpan? SensorSweepBudget { get; init; }

    /// <summary>
    /// Whether LibreNMS's zone-less timestamps are UTC (desktop's "Server
    /// stores timestamps in UTC", on by default) or the server's local time.
    /// </summary>
    public bool ServerTimestampsAreUtc { get; init; } = true;

    /// <summary>The Graylog field matched against a device's addresses, as LibreNMS's graylog.query_field.</summary>
    public string GraylogQueryField { get; init; } = "source";

    /// <summary>
    /// Whether a device's Graylog messages are matched on every address on its
    /// interfaces too, not only its hostname, display name, IP and sysName -
    /// desktop's and LibreNMS's "match any address" (graylog.match_any_address).
    /// </summary>
    public bool GraylogMatchAnyAddress { get; init; }

    /// <summary>
    /// Optional discovery-domain suffix from the host's Unimus settings. Core
    /// applies it in its existing candidate order; null preserves MCP's matching.
    /// </summary>
    public string? UnimusMyDomain { get; init; }

    /// <summary>How much of a device's configuration the tools may return (#16).</summary>
    public ConfigText ConfigText { get; init; } = ConfigText.Full;
}

/// <summary>
/// How much configuration text goes to the model. Redaction takes the
/// secrets out either way, but some organisations won't let configuration
/// leave their network at all; <see cref="Summary"/> still answers "did it
/// change, when, and by how much?" without the text.
/// </summary>
public enum ConfigText
{
    /// <summary>Backups and diffs as redacted text.</summary>
    Full,

    /// <summary>Whether and when the config changed, and how many lines, but no config text.</summary>
    Summary,

    /// <summary>No Unimus data at all.</summary>
    Off,
}
