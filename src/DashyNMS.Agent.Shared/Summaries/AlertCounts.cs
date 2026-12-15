using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Summaries;

/// <summary>
/// What each alert log row means for its alert (#77), so a fault coming or
/// going isn't read as the whole alert starting or recovering: on LibreNMS
/// 26.10 one core recovering is <c>fault_cleared</c> while others are still
/// open, and only the last one clearing is <c>recovered</c>.
/// </summary>
/// <remarks>Worked out by Core's <see cref="AlertLogChanges"/> (DashyNMS/core#156), shared with desktop's graph markers; this keeps the words tools report.</remarks>
public static class AlertLogKinds
{
    /// <summary>Each entry's kind: active, fault_added, fault_cleared, recovered, acknowledged, worse, better or changed - the alert's own state words, plus the two for one fault of several.</summary>
    public static IReadOnlyDictionary<AlertLogEntry, string> Describe(IEnumerable<AlertLogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var kinds = new Dictionary<AlertLogEntry, string>(ReferenceEqualityComparer.Instance);
        foreach (var (entry, change) in AlertLogChanges.Describe(entries))
        {
            kinds[entry] = Word(change);
        }

        return kinds;
    }

    private static string Word(AlertLogChange change) => change switch
    {
        AlertLogChange.Raised => "active",
        AlertLogChange.FaultAdded => "fault_added",
        AlertLogChange.FaultCleared => "fault_cleared",
        AlertLogChange.Recovered => "recovered",
        AlertLogChange.Acknowledged => "acknowledged",
        AlertLogChange.Worse => "worse",
        AlertLogChange.Better => "better",
        _ => "changed",
    };
}
