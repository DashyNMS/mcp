using System.Collections.Immutable;
using DesktopNMS.Core.Services.Advisories;

namespace DashyNMS.Agent.Vulnerabilities;

/// <summary>
/// A CVE's severity and affected range in words, by the rules Desktop's and Mobile's Vulnerabilities
/// pages use, so an answer and the page beside it never disagree.
/// </summary>
internal static class AdvisoryRanking
{
    /// <summary>The newest CVSS version's score, then the highest: NVD can list several for one CVE.</summary>
    public static (string Severity, int Rank, AdvisoryScore? Score) SeverityOf(ImmutableArray<AdvisoryScore> scores)
    {
        if (scores.IsDefaultOrEmpty)
        {
            return ("unknown", 0, null);
        }

        var best = scores.OrderByDescending(s => VersionRank(s.Version)).ThenByDescending(s => s.BaseScore).First();
        var rank = best.Severity?.Trim().ToUpperInvariant() switch
        {
            "CRITICAL" => 4,
            "HIGH" => 3,
            "MEDIUM" => 2,
            "LOW" => 1,
            _ => best.BaseScore switch
            {
                >= 9.0 => 4,
                >= 7.0 => 3,
                >= 4.0 => 2,
                > 0.0 => 1,
                _ => 0,
            },
        };
        return (rank switch { 4 => "critical", 3 => "high", 2 => "medium", 1 => "low", _ => "unknown" }, rank, best);
    }

    /// <summary>
    /// The published range as NVD bounds it. An excluded upper bound stays "&lt; 17.3.2": calling it
    /// a fixed version would be our claim, not the source's.
    /// </summary>
    public static string? AffectedVersions(ImmutableArray<AdvisoryRange> ranges)
        => ranges.IsDefaultOrEmpty ? null : string.Join("; ", ranges.Select(Describe).Distinct(StringComparer.Ordinal).Take(MaxRanges))
            // CPE escapes punctuation, so 9.3(1) arrives as 9.3\\(1\\).
            .Replace("\\", string.Empty, StringComparison.Ordinal);

    private const int MaxRanges = 5;

    private static string Describe(AdvisoryRange range)
    {
        var bounds = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(range.StartIncluding))
        {
            bounds.Add($">= {range.StartIncluding}");
        }
        else if (!string.IsNullOrWhiteSpace(range.StartExcluding))
        {
            bounds.Add($"> {range.StartExcluding}");
        }

        if (!string.IsNullOrWhiteSpace(range.EndIncluding))
        {
            bounds.Add($"<= {range.EndIncluding}");
        }
        else if (!string.IsNullOrWhiteSpace(range.EndExcluding))
        {
            bounds.Add($"< {range.EndExcluding}");
        }

        if (bounds.Count > 0)
        {
            return string.Join(", ", bounds);
        }

        // An exact version is only in the CPE name itself.
        var parts = range.CpeCriteria.Split(':');
        return parts.Length > 5 && parts[5] is not ("*" or "-" or "") ? $"= {parts[5]}" : "every version NVD lists for the product";
    }

    private static int VersionRank(string? version) => version?.Trim() switch
    {
        "4.0" => 40,
        "3.1" => 31,
        "3.0" => 30,
        "2.0" => 20,
        _ => 10,
    };
}
