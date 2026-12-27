using System.Collections.Immutable;
using System.Text.RegularExpressions;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Redaction;
using DashyNMS.Agent.Summaries;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;

namespace DashyNMS.Agent.Vulnerabilities;

/// <summary>What to look up: one device, one CVE, both, or neither for everything in scope.</summary>
/// <param name="DeviceId">Only this device, already resolved by the host.</param>
/// <param name="Cve">Only this CVE, listing the devices it may affect.</param>
/// <param name="CoverageGaps">Lists the devices the check couldn't settle instead of vulnerabilities.</param>
public sealed record FirmwareVulnerabilitiesRequest(int? DeviceId = null, string? Cve = null, string? Group = null, string? Location = null,
    bool CoverageGaps = false, int Offset = 0, int Limit = FirmwareVulnerabilities.DefaultRows);

/// <summary>How many devices in scope the stored results cover. Affected, no known matches, and the four gaps add up to Devices.</summary>
/// <param name="Assessed">Mapped to a product, as the apps' Vulnerabilities pages count it: affected, no known matches and uncertain.</param>
/// <param name="Affected">At least one potential match.</param>
/// <param name="Uncertain">The version couldn't be compared, or the evidence didn't settle it.</param>
/// <param name="Unavailable">Not checked yet, or the check hasn't succeeded.</param>
/// <param name="Complete">Every device was settled from a current check, so no match means none is known.</param>
public sealed record VulnerabilityCoverage(int Devices, int Assessed, int Affected, int NoKnownMatches, int Uncertain, int MissingVersion,
    int Unsupported, int Unavailable, bool Complete);

/// <summary>How old the stored results are.</summary>
/// <param name="LastSuccess">When the last full check of every visible device succeeded.</param>
/// <param name="OldestCheck">The oldest NVD result behind this answer.</param>
/// <param name="NotCurrentDevices">Devices whose latest check hasn't completed, whether it failed or is still running, so an earlier result is used.</param>
/// <param name="ExploitedListPublished">When CISA published the known exploited list these flags come from; null when there's none, and then known_exploited can't be relied on.</param>
/// <param name="ExploitedListCurrent">Whether the latest read of that list succeeded.</param>
public sealed record VulnerabilityFreshness(DateTime? LastSuccess, DateTime? OldestCheck, int NotCurrentDevices,
    DateTime? ExploitedListPublished, bool ExploitedListCurrent);

/// <summary>One device's evidence for one CVE.</summary>
/// <param name="Match">potential or uncertain.</param>
/// <param name="AffectedVersions">The range NVD published that the installed version was compared with.</param>
/// <param name="MissingEvidence">Why an uncertain match couldn't be settled.</param>
/// <param name="CheckedAt">When NVD was read for this device's firmware.</param>
/// <param name="Current">False when a later check hasn't completed.</param>
public sealed record AffectedDevice(int DeviceId, string? Hostname, string? Display, string? Location, string? Os, string? Hardware,
    string? InstalledVersion, string Match, string? AffectedVersions, string? MissingEvidence, DateTime? CheckedAt, bool Current);

/// <summary>One CVE, with how many devices in scope it may affect.</summary>
/// <param name="Match">potential when any device is, otherwise uncertain.</param>
/// <param name="KnownExploited">On CISA's list. It describes the CVE, never these devices.</param>
/// <param name="Affected">The first few devices; the cve argument pages through them all.</param>
/// <param name="Sources">NVD's page first, then the references it gives.</param>
public sealed record FirmwareVulnerability(string Cve, string Severity, double? CvssScore, string? CvssVersion, bool KnownExploited,
    DateOnly? KnownExploitedAdded, string Match, int PotentialDevices, int UncertainDevices, string? Description, DateTime Published,
    DateTime LastModified, IReadOnlyList<AffectedDevice> Affected, IReadOnlyList<string> Sources);

/// <summary>A device the check couldn't settle, and why.</summary>
/// <param name="Status">uncertain, missing_version, unsupported or unavailable.</param>
public sealed record VulnerabilityGap(int DeviceId, string? Hostname, string? Display, string? Location, string? Os, string? Hardware,
    string? InstalledVersion, string Status, string Reason);

/// <summary>The answer. The list paged is the one that was asked for; the others are left out.</summary>
/// <param name="ChecksOn">False when nobody has turned checks on, and then nothing else is known.</param>
/// <param name="Vulnerabilities">Ranked. One entry, or none, when a CVE was asked for.</param>
/// <param name="Devices">The devices a CVE may affect, when one was asked for.</param>
/// <param name="CoverageGaps">When asked for, or when the one device asked about is a gap.</param>
public sealed record FirmwareVulnerabilitiesData(bool ChecksOn, VulnerabilityCoverage? Coverage, VulnerabilityFreshness? Freshness,
    IReadOnlyList<FirmwareVulnerability>? Vulnerabilities, IReadOnlyList<AffectedDevice>? Devices, IReadOnlyList<VulnerabilityGap>? CoverageGaps,
    PageInfo? Page);

/// <param name="Summary">Our own sentences; never device or advisory text.</param>
public sealed record FirmwareVulnerabilitiesResult(string Summary, FirmwareVulnerabilitiesData Data)
{
    internal string Lead { get; init; } = Summary;

    /// <summary>
    /// The same answer with half the page's rows, for a host whose reply has a size limit. The page's
    /// next offset moves with it, so the rows left out come next rather than going missing. The same
    /// instance when there's only one row left to show.
    /// </summary>
    public FirmwareVulnerabilitiesResult Shorter()
    {
        if (Data.Page is not { Returned: > 1 } page)
        {
            return this;
        }

        var keep = page.Returned / 2;
        var shorter = page with { Returned = keep, NextOffset = page.Offset + keep };
        var data = Data with { Page = shorter };
        data = Data.Devices is { } devices ? data with { Devices = devices.Take(keep).ToList() }
            : Data.Vulnerabilities is { } rows ? data with { Vulnerabilities = rows.Take(keep).ToList() }
            : data with { CoverageGaps = Data.CoverageGaps!.Take(keep).ToList() };
        return FirmwareVulnerabilities.Finish(Lead, data);
    }
}

/// <summary>
/// Which visible devices' firmware is in a published CVE's range, from stored results (#220): one
/// implementation for MCP, Desktop's bundled server and Mobile.
/// </summary>
/// <remarks>
/// The device list is read from LibreNMS with the caller's own connection and decides what's in the
/// answer: a stored result for a device it no longer lists is dropped, and a listed device with no
/// result is counted as unavailable rather than passed over.
/// </remarks>
public sealed partial class FirmwareVulnerabilities(IAdvisorySource source, DeviceDirectory directory, DeviceScope scopes, Redactor redactor)
{
    public const int DefaultRows = 10;
    public const int MaxRows = 50;

    /// <summary>Devices shown under each CVE in a list; its counts cover the rest.</summary>
    public const int MaxDevicesPerVulnerability = 3;

    private const int MaxDescription = 300;
    private const int MaxSources = 3;

    /// <summary>A longer link is left out: one row must always fit a reply, and a cut link goes nowhere.</summary>
    private const int MaxLink = 500;

    internal const string OffSummary =
        "Vulnerability checks are off for this connection, so no firmware has been compared. That isn't the same as finding none.";

    public static FirmwareVulnerabilities Create(ILibreNmsClient client, IAdvisorySource source, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(time);
        var directory = new DeviceDirectory(client, time);
        return new(source, directory, new DeviceScope(client, directory, time), new Redactor());
    }

    public async Task<FirmwareVulnerabilitiesResult> ReadAsync(FirmwareVulnerabilitiesRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        Paging.Check(request.Offset, request.Limit, MaxRows);
        var cve = ParseCve(request.Cve);
        if (cve is not null && request.CoverageGaps)
        {
            throw new ToolException("Coverage gaps are about devices, not one CVE. Leave out cve to list them.");
        }

        var scope = await scopes.ResolveAsync(request.Group, request.Location, cancellationToken).ConfigureAwait(false);
        var visible = await directory.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await source.ReadAsync(visible, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot is not { Enabled: true })
        {
            return new(OffSummary, new(false, null, null, null, null, null, null));
        }

        var results = snapshot.Devices.GroupBy(r => r.DeviceId).ToDictionary(g => g.Key, g => g.First());
        var checks = visible.GroupBy(d => d.DeviceId).Select(g => g.First())
            .Where(d => (request.DeviceId is not { } id || d.DeviceId == id) && scope.Includes(d))
            .Select(d => new Check(d, results.GetValueOrDefault(d.DeviceId)
                ?? new DeviceAdvisoryResult(d.DeviceId, DeviceAdvisoryStatus.DataUnavailable, null, false, [], d.Os)))
            .ToList();
        if (request.DeviceId is not null && checks.Count == 0)
        {
            throw new ToolException(DeviceResolver.NoMatchMessage);
        }

        var coverage = CoverageOf(checks, snapshot);
        var freshness = FreshnessOf(checks, snapshot);
        var data = new FirmwareVulnerabilitiesData(true, coverage, freshness, null, null, null, null);
        if (request.CoverageGaps)
        {
            var gaps = checks.Where(c => GapStatus(c.Result.Status) is not null)
                .OrderBy(c => c.Result.Status).ThenBy(c => c.Device.Hostname, StringComparer.OrdinalIgnoreCase).Select(GapOf).ToList();
            var gapPage = Paging.Apply(gaps, request.Offset, request.Limit, out var gapInfo);
            return Finish(Covered(coverage, freshness), data with { CoverageGaps = gapPage, Page = gapInfo });
        }

        var found = checks
            .SelectMany(c => c.Result.Advisories.IsDefault ? [] : c.Result.Advisories.Select(a => new Finding(c, a)))
            .Where(f => cve is null || f.Advisory.CveId.Equals(cve, StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => f.Advisory.CveId, StringComparer.OrdinalIgnoreCase)
            .Select(Rank)
            // The order the apps' Vulnerabilities pages list findings in.
            .OrderByDescending(r => r.Advisory.Kev is not null)
            .ThenByDescending(r => r.Severity.Rank)
            .ThenByDescending(r => r.Severity.Score?.BaseScore ?? -1)
            .ThenBy(r => r.Advisory.CveId, StringComparer.Ordinal)
            .ToList();
        var lead = Found(found, cve, coverage) + " " + Covered(coverage, freshness);

        if (cve is not null)
        {
            var devices = Paging.Apply(found.SelectMany(r => r.Findings).ToList(), request.Offset, request.Limit, out var deviceInfo);
            return Finish(lead, data with
            {
                // The devices have a list of their own here, so they aren't repeated under the CVE.
                Vulnerabilities = found.Select(r => RowOf(r, devices: 0)).ToList(),
                Devices = devices.Select(DeviceOf).ToList(),
                CoverageGaps = OneDeviceGap(request, checks),
                Page = deviceInfo,
            });
        }

        var page = Paging.Apply(found, request.Offset, request.Limit, out var info);
        return Finish(lead, data with
        {
            Vulnerabilities = page.Select(r => RowOf(r, MaxDevicesPerVulnerability)).ToList(),
            CoverageGaps = OneDeviceGap(request, checks),
            Page = info,
        });
    }

    internal static FirmwareVulnerabilitiesResult Finish(string lead, FirmwareVulnerabilitiesData data)
    {
        var page = data.Page!;
        var paging = data.Devices is not null ? Paging.Describe(page, "device", "devices")
            : data.Vulnerabilities is not null ? Paging.Describe(page, "CVE", "CVEs")
            : Paging.Describe(page, "coverage gap", "coverage gaps");
        return new(page.Total == 0 && data.Vulnerabilities is not null ? lead : lead + " " + paging, data) { Lead = lead };
    }

    /// <summary>What was found, never more than the evidence says: a potential match isn't a compromised device.</summary>
    private static string Found(IReadOnlyList<Ranked> found, string? cve, VulnerabilityCoverage coverage)
    {
        var potential = found.Count(r => r.Potential > 0);
        var uncertain = found.Count - potential;
        if (cve is not null)
        {
            return found.Count == 0
                ? "No device in scope matches that CVE in the stored results."
                : $"{Count(found[0].Potential, "device")} potentially affected by that CVE, {found[0].Uncertain} uncertain." +
                    (found[0].Advisory.Kev is not null ? " CISA lists it as exploited somewhere, which says nothing about these devices." : string.Empty);
        }

        if (found.Count == 0)
        {
            return coverage.NoKnownMatches == 0 ? "No device in scope could be settled, so whether any is affected isn't known."
                : $"No known matches for {Count(coverage.NoKnownMatches, "device")}.";
        }

        var exploited = found.Count(r => r.Potential > 0 && r.Advisory.Kev is not null);
        return $"{Count(potential, "CVE")} potentially affecting {Count(coverage.Affected, "device")}" +
            (exploited > 0 ? $", {exploited} of them on CISA's known exploited list (about the CVE, not these devices)" : string.Empty) +
            (uncertain > 0 ? $"; {uncertain} more uncertain." : ".");
    }

    /// <summary>How far the answer reaches, in every answer: "no matches" means little without it.</summary>
    private static string Covered(VulnerabilityCoverage coverage, VulnerabilityFreshness freshness)
    {
        var gaps = new List<string>();
        void Add(int count, string what)
        {
            if (count > 0)
            {
                gaps.Add($"{count} {what}");
            }
        }

        Add(coverage.Uncertain, "uncertain");
        Add(coverage.MissingVersion, "with no firmware version");
        Add(coverage.Unsupported, "of an unsupported type");
        Add(coverage.Unavailable, "with no result yet");
        return $"The check settled {coverage.Affected + coverage.NoKnownMatches} of {Count(coverage.Devices, "device")}" +
            (gaps.Count > 0 ? $"; not settled: {string.Join(", ", gaps)}." : ".") +
            (freshness.NotCurrentDevices > 0 ? $" The latest check hasn't completed for {Count(freshness.NotCurrentDevices, "device")}, so older results are used." : string.Empty) +
            (coverage.Assessed > 0 && !freshness.ExploitedListCurrent ? " CISA's known exploited list couldn't be refreshed, so that flag may be out of date." : string.Empty);
    }

    private static VulnerabilityCoverage CoverageOf(IReadOnlyList<Check> checks, AdvisorySnapshot snapshot)
    {
        int Of(DeviceAdvisoryStatus status) => checks.Count(c => c.Result.Status == status);
        var affected = Of(DeviceAdvisoryStatus.PotentialMatches);
        var none = Of(DeviceAdvisoryStatus.NoKnownMatches);
        var uncertain = Of(DeviceAdvisoryStatus.Unresolved);
        return new(checks.Count, affected + none + uncertain, affected, none, uncertain,
            Of(DeviceAdvisoryStatus.MissingVersion), Of(DeviceAdvisoryStatus.UnsupportedProduct), Of(DeviceAdvisoryStatus.DataUnavailable),
            Complete: affected + none == checks.Count && snapshot.IsKevCurrent && checks.All(c => c.Result.IsCurrent) &&
                checks.All(c => c.Result.Advisories.IsDefaultOrEmpty || c.Result.Advisories.All(a => a.Applicability == AdvisoryApplicability.PotentialMatch)));
    }

    private static VulnerabilityFreshness FreshnessOf(IReadOnlyList<Check> checks, AdvisorySnapshot snapshot)
        => new(snapshot.LastSuccess?.UtcDateTime, checks.Min(c => c.Result.SourceRetrievedAt)?.UtcDateTime,
            checks.Count(c => c.Result.SourceRetrievedAt is not null && !c.Result.IsCurrent),
            snapshot.KevCataloguePublished?.UtcDateTime, snapshot.IsKevCurrent);

    private static Ranked Rank(IEnumerable<Finding> group)
    {
        // Two versions of a device's firmware can hold copies of the CVE read at different times: the newest describes it.
        var findings = group.OrderBy(f => f.Advisory.Applicability)
            .ThenBy(f => f.Check.Device.Hostname, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Check.Device.DeviceId).ToList();
        var advisory = findings.MaxBy(f => f.Check.Result.SourceRetrievedAt ?? DateTimeOffset.MinValue)!.Advisory;
        var potential = findings.Count(f => f.Advisory.Applicability == AdvisoryApplicability.PotentialMatch);
        return new(advisory, AdvisoryRanking.SeverityOf(advisory.Scores), findings, potential, findings.Count - potential);
    }

    private FirmwareVulnerability RowOf(Ranked ranked, int devices)
    {
        var advisory = ranked.Advisory;
        return new(advisory.CveId, ranked.Severity.Severity, ranked.Severity.Score?.BaseScore, ranked.Severity.Score?.Version,
            advisory.Kev is not null, advisory.Kev?.DateAdded, ranked.Potential > 0 ? "potential" : "uncertain", ranked.Potential, ranked.Uncertain,
            Shorten(Clean(advisory.Summary)), advisory.Published, advisory.LastModified,
            ranked.Findings.Take(devices).Select(DeviceOf).ToList(),
            advisory.EvidenceLinks.IsDefault ? [] : advisory.EvidenceLinks.Where(IsWebAddress).Take(MaxSources).Select(link => redactor.Redact(link)).ToList());
    }

    private AffectedDevice DeviceOf(Finding finding)
    {
        var (check, advisory) = finding;
        var d = Named(check.Device);
        return new(d.DeviceId, d.Hostname, d.Display, d.Location, Clean(check.Device.Os), Clean(check.Device.Hardware), Clean(check.Device.Version),
            advisory.Applicability == AdvisoryApplicability.PotentialMatch ? "potential" : "uncertain",
            Clean(AdvisoryRanking.AffectedVersions(advisory.MatchedRanges)), Clean(advisory.MissingEvidence),
            check.Result.SourceRetrievedAt?.UtcDateTime, check.Result.IsCurrent);
    }

    private VulnerabilityGap GapOf(Check check)
    {
        var d = Named(check.Device);
        var reason = check.Result.StatusReason
            ?? (check.Result.Advisories.IsDefaultOrEmpty ? null : check.Result.Advisories.Select(a => a.MissingEvidence).FirstOrDefault(m => m is not null))
            ?? "Vulnerability results aren't available for this device yet.";
        return new(d.DeviceId, d.Hostname, d.Display, d.Location, Clean(check.Device.Os), Clean(check.Device.Hardware), Clean(check.Device.Version),
            GapStatus(check.Result.Status)!, redactor.Redact(reason));
    }

    /// <summary>One device's gap comes with its answer, so "no matches" and "couldn't tell" never look alike.</summary>
    private List<VulnerabilityGap>? OneDeviceGap(FirmwareVulnerabilitiesRequest request, IReadOnlyList<Check> checks)
        => request.DeviceId is not null && GapStatus(checks[0].Result.Status) is not null ? [GapOf(checks[0])] : null;

    private static string? GapStatus(DeviceAdvisoryStatus status) => status switch
    {
        DeviceAdvisoryStatus.PotentialMatches or DeviceAdvisoryStatus.NoKnownMatches => null,
        DeviceAdvisoryStatus.Unresolved => "uncertain",
        DeviceAdvisoryStatus.MissingVersion => "missing_version",
        DeviceAdvisoryStatus.UnsupportedProduct => "unsupported",
        _ => "unavailable",
    };

    private DeviceBrief Named(Device device)
    {
        var brief = DeviceBrief.From(device);
        return brief with { Hostname = Clean(brief.Hostname), Display = Clean(brief.Display), Location = Clean(brief.Location) };
    }

    private string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : redactor.Redact(text.Trim());

    private static string? Shorten(string? text)
    {
        if (text is null || text.Length <= MaxDescription)
        {
            return text;
        }

        var keep = char.IsHighSurrogate(text[MaxDescription - 1]) ? MaxDescription - 1 : MaxDescription;
        return text[..keep] + "…";
    }

    private static bool IsWebAddress(string link)
        => link.Length <= MaxLink && Uri.TryCreate(link, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static string? ParseCve(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var cve = text.Trim().ToUpperInvariant();
        return CveId().IsMatch(cve) ? cve : throw new ToolException("A CVE looks like CVE-2026-12345. Leave cve out to list every one that matches.");
    }

    [GeneratedRegex(@"^CVE-[0-9]{4}-[0-9]{4,19}\z", RegexOptions.CultureInvariant)]
    private static partial Regex CveId();

    private static string Count(int count, string noun) => $"{count} {noun}{(count == 1 ? string.Empty : "s")}";

    private sealed record Check(Device Device, DeviceAdvisoryResult Result);

    private sealed record Finding(Check Check, DeviceAdvisory Advisory);

    private sealed record Ranked(DeviceAdvisory Advisory, (string Severity, int Rank, AdvisoryScore? Score) Severity,
        IReadOnlyList<Finding> Findings, int Potential, int Uncertain);
}
