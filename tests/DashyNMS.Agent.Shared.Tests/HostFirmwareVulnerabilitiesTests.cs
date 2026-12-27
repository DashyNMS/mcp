using System.Collections.Immutable;
using System.Text.Json;
using DashyNMS.Agent.Vulnerabilities;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;

namespace DashyNMS.Agent.Shared.Tests;

/// <summary>Stored advisory results as the assistant reads them (#220): what's affected, what isn't known, and how old it is.</summary>
public sealed class HostFirmwareVulnerabilitiesTests
{
    private static readonly DateTimeOffset Checked = new(2026, 10, 17, 6, 0, 0, TimeSpan.Zero);

    private static readonly Device[] Fleet =
    [
        Device(1, "edge-1.example.net", "7.0(3)I7(8)"),
        Device(2, "edge-2.example.net", "7.0(3)I7(9)"),
        Device(3, "edge-3.example.net", "9.3(1)"),
        Device(4, "edge-4.example.net", null),
        Device(5, "printer.example.net", "1.0"),
        Device(6, "edge-6.example.net", "9.3(2)"),
        Device(7, "edge-7.example.net", "9.3(3)"),
    ];

    private static Device Device(int id, string host, string? version) => new() { DeviceId = id, Hostname = host, Os = "nxos", Version = version, Hardware = "Synthetic 9000" };

    private static DeviceAdvisory Cve(string id, double? score, bool exploited = false, AdvisoryApplicability match = AdvisoryApplicability.PotentialMatch, string? summary = "Synthetic advisory.")
        => new(id, summary, new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), new(2026, 9, 2, 0, 0, 0, DateTimeKind.Utc),
            score is { } value ? [new AdvisoryScore("3.1", value, null)] : [], exploited ? new AdvisoryKev(new(2026, 9, 3), Checked, Checked) : null,
            ["https://nvd.nist.gov/vuln/detail/" + id, "javascript:alert(1)", "https://example.net/" + new string('x', 600)], match,
            [new("cpe:2.3:o:cisco:nx-os:*:*:*:*:*:*:*:*", @"7.0\(3\)I7\(7\)", null, null, "7.0(3)I7(10)")],
            match == AdvisoryApplicability.Unresolved ? "The hardware model isn't known." : null);

    private static DeviceAdvisoryResult Result(int id, DeviceAdvisoryStatus status, params DeviceAdvisory[] advisories)
        => new(id, status, status is DeviceAdvisoryStatus.MissingVersion or DeviceAdvisoryStatus.UnsupportedProduct or DeviceAdvisoryStatus.DataUnavailable ? null : Checked,
            true, [.. advisories], "nxos", status == DeviceAdvisoryStatus.UnsupportedProduct ? "This product isn't covered." : null);

    private static AdvisorySnapshot Snapshot(params DeviceAdvisoryResult[] devices)
        => new(true, true, Checked, Checked, Checked, Checked, true, [.. devices]);

    /// <summary>Two affected, one patched, one of each gap; device 7 has no stored result and device 99 isn't visible.</summary>
    private static AdvisorySnapshot Mixed() => Snapshot(
        Result(1, DeviceAdvisoryStatus.PotentialMatches, Cve("CVE-2026-1001", 9.8), Cve("CVE-2026-1002", 5.0, exploited: true)),
        Result(2, DeviceAdvisoryStatus.PotentialMatches, Cve("CVE-2026-1001", 9.8), Cve("CVE-2026-1003", 7.5, match: AdvisoryApplicability.Unresolved)),
        Result(3, DeviceAdvisoryStatus.NoKnownMatches),
        Result(4, DeviceAdvisoryStatus.MissingVersion),
        Result(5, DeviceAdvisoryStatus.UnsupportedProduct),
        Result(6, DeviceAdvisoryStatus.Unresolved, Cve("CVE-2026-1003", 7.5, match: AdvisoryApplicability.Unresolved)),
        Result(99, DeviceAdvisoryStatus.PotentialMatches, Cve("CVE-2026-9999", 10)));

    private static HostFirmwareVulnerabilities Host(Func<AdvisorySnapshot?> snapshot, params Device[] visible)
    {
        var client = Substitute.For<ILibreNmsClient>();
        client.Devices.ListAsync(Arg.Any<CancellationToken>()).Returns(visible.Length > 0 ? visible : Fleet);
        return HostFirmwareVulnerabilities.Create(client, snapshot, TimeProvider.System);
    }

    private static async Task<FirmwareVulnerabilitiesResult> Ask(AdvisorySnapshot? snapshot, FirmwareVulnerabilitiesRequest request, params Device[] visible)
    {
        using var host = Host(() => snapshot, visible);
        var outcome = await host.ReadAsync(request);
        Assert.Null(outcome.Error);
        return outcome.Result!;
    }

    [Fact]
    public async Task Known_exploited_comes_first_then_severity_as_on_the_apps_pages()
    {
        var result = await Ask(Mixed(), new());

        Assert.Equal(["CVE-2026-1002", "CVE-2026-1001", "CVE-2026-1003"], result.Data.Vulnerabilities!.Select(v => v.Cve));
        var (exploited, critical, uncertain) = (result.Data.Vulnerabilities![0], result.Data.Vulnerabilities[1], result.Data.Vulnerabilities[2]);
        Assert.Equal((true, "medium", 1), (exploited.KnownExploited, exploited.Severity, exploited.PotentialDevices));
        Assert.Equal((false, "critical", 2, "potential"), (critical.KnownExploited, critical.Severity, critical.PotentialDevices, critical.Match));
        Assert.Equal((0, 2, "uncertain"), (uncertain.PotentialDevices, uncertain.UncertainDevices, uncertain.Match));
        Assert.All(uncertain.Affected, d => Assert.Equal("The hardware model isn't known.", d.MissingEvidence));
        // The range as published, never as a fixed version, and only web links.
        Assert.Equal(">= 7.0(3)I7(7), < 7.0(3)I7(10)", critical.Affected[0].AffectedVersions);
        Assert.Equal(["https://nvd.nist.gov/vuln/detail/CVE-2026-1001"], critical.Sources);
        Assert.Contains("1 of them on CISA's known exploited list (about the CVE, not these devices)", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Coverage_counts_every_visible_device_once_and_drops_the_rest()
    {
        var result = await Ask(Mixed(), new());

        Assert.Equal(new VulnerabilityCoverage(7, 4, 2, 1, 1, 1, 1, 1, false), result.Data.Coverage);
        Assert.Contains("The check settled 3 of 7 devices; not settled: 1 uncertain, 1 with no firmware version, 1 of an unsupported type, 1 with no result yet.", result.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("CVE-2026-9999", JsonSerializer.Serialize(result.Data), StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_cve_lists_every_device_it_may_affect()
    {
        var first = await Ask(Mixed(), new(Cve: " cve-2026-1001 ", Limit: 1));
        var second = await Ask(Mixed(), new(Cve: "CVE-2026-1001", Offset: 1, Limit: 1));

        Assert.Equal((2, 1), (first.Data.Page!.Total, first.Data.Page.NextOffset!.Value));
        Assert.Empty(Assert.Single(first.Data.Vulnerabilities!).Affected);
        Assert.Equal([1, 2], first.Data.Devices!.Concat(second.Data.Devices!).Select(d => d.DeviceId));
        Assert.Equal("7.0(3)I7(8)", first.Data.Devices![0].InstalledVersion);
    }

    [Fact]
    public async Task A_cve_nothing_matches_still_says_how_far_the_check_reached()
    {
        var result = await Ask(Mixed(), new(Cve: "CVE-2026-4242"));

        Assert.Empty(result.Data.Vulnerabilities!);
        Assert.StartsWith("No device in scope matches that CVE in the stored results. The check settled 3 of 7 devices", result.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4, "missing_version")]
    [InlineData(5, "unsupported")]
    [InlineData(6, "uncertain")]
    [InlineData(7, "unavailable")]
    public async Task One_device_that_could_not_be_settled_says_why(int device, string status)
    {
        var gap = Assert.Single((await Ask(Mixed(), new(DeviceId: device))).Data.CoverageGaps!);

        Assert.Equal((device, status), (gap.DeviceId, gap.Status));
        Assert.NotEmpty(gap.Reason);
    }

    [Fact]
    public async Task A_patched_device_has_no_known_matches_and_no_gap()
    {
        var result = await Ask(Mixed(), new(DeviceId: 3));

        Assert.True(result.Data.Coverage!.Complete);
        Assert.Null(result.Data.CoverageGaps);
        Assert.Equal("No known matches for 1 device. The check settled 1 of 1 device.", result.Summary);
    }

    [Fact]
    public async Task A_version_that_could_not_be_compared_never_reads_as_no_matches()
    {
        var result = await Ask(Snapshot(Result(1, DeviceAdvisoryStatus.Unresolved)), new(DeviceId: 1));

        Assert.Equal("No device in scope could be settled, so whether any is affected isn't known. The check settled 0 of 1 device; not settled: 1 uncertain.", result.Summary);
    }

    [Fact]
    public async Task Gaps_are_listed_when_asked_for()
    {
        var result = await Ask(Mixed(), new(CoverageGaps: true));

        Assert.Equal([4, 5, 6, 7], result.Data.CoverageGaps!.Select(g => g.DeviceId).Order());
        Assert.Null(result.Data.Vulnerabilities);
    }

    [Fact]
    public async Task Checks_that_are_off_never_read_as_nothing_found()
    {
        foreach (var snapshot in new[] { null, Mixed() with { Enabled = false } })
        {
            var result = await Ask(snapshot, new());

            Assert.False(result.Data.ChecksOn);
            Assert.Null(result.Data.Vulnerabilities);
            Assert.Equal("Vulnerability checks are off for this connection, so no firmware has been compared. That isn't the same as finding none.", result.Summary);
        }
    }

    [Fact]
    public async Task Results_a_later_check_could_not_refresh_are_marked()
    {
        var stale = Mixed() with { IsKevCurrent = false, Devices = [Result(1, DeviceAdvisoryStatus.PotentialMatches, Cve("CVE-2026-1001", 9.8)) with { IsCurrent = false }] };
        var result = await Ask(stale, new(DeviceId: 1));

        Assert.False(result.Data.Coverage!.Complete);
        Assert.Equal((1, false), (result.Data.Freshness!.NotCurrentDevices, result.Data.Freshness.ExploitedListCurrent));
        Assert.False(result.Data.Vulnerabilities![0].Affected[0].Current);
        Assert.Contains("The latest check hasn't completed for 1 device, so older results are used.", result.Summary, StringComparison.Ordinal);
        Assert.Contains("CISA's known exploited list couldn't be refreshed", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Advisory_and_device_text_is_redacted_and_stays_out_of_the_summary()
    {
        const string text = "password=Sup3rSecretValue";
        var device = Device(1, "edge-1.example.net", "7.0(3)I7(8) " + text);
        var result = await Ask(Snapshot(Result(1, DeviceAdvisoryStatus.PotentialMatches, Cve("CVE-2026-1001", 9.8, summary: text + new string('x', 400)))), new(), device);

        Assert.DoesNotContain("Sup3rSecretValue", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.True(result.Data.Vulnerabilities![0].Description!.Length <= 301);
        Assert.DoesNotContain("edge-1", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_shorter_answer_pages_on_from_where_it_stopped()
    {
        var full = await Ask(Mixed(), new());
        var shorter = full.Shorter();

        Assert.Equal("CVE-2026-1002", Assert.Single(shorter.Data.Vulnerabilities!).Cve);
        Assert.Equal((3, 1, 1), (shorter.Data.Page!.Total, shorter.Data.Page.Returned, shorter.Data.Page.NextOffset!.Value));
        Assert.Same(shorter, shorter.Shorter());
        Assert.Equal("CVE-2026-1001", (await Ask(Mixed(), new(Offset: 1))).Data.Vulnerabilities![0].Cve);
    }

    [Fact]
    public async Task Requests_that_cannot_be_answered_are_refused()
    {
        using var host = Host(Mixed);
        foreach (var request in new FirmwareVulnerabilitiesRequest[]
            { new(Cve: "log4shell"), new(Cve: "CVE-2026-1001", CoverageGaps: true), new(Limit: 0), new(Limit: 51), new(Offset: -1) })
        {
            Assert.Equal(HostFailure.InvalidRequest, (await host.ReadAsync(request)).Error);
        }
    }

    [Fact]
    public async Task Each_question_reads_the_results_as_they_are_now_and_none_after_sign_out()
    {
        AdvisorySnapshot? current = Mixed();
        var host = Host(() => current);
        Assert.True((await host.ReadAsync(new())).Result!.Data.ChecksOn);

        current = null;
        Assert.False((await host.ReadAsync(new())).Result!.Data.ChecksOn);

        host.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.ReadAsync(new()));
    }
}
