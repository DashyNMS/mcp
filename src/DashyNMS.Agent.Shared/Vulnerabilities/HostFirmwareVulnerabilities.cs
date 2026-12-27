using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;

namespace DashyNMS.Agent.Vulnerabilities;

/// <summary>Exactly one of Result and Error is populated.</summary>
public sealed record FirmwareVulnerabilitiesOutcome(FirmwareVulnerabilitiesResult? Result, HostFailure? Error);

/// <summary>
/// Stored firmware advisory results for in-process hosts, with fixed failures and connection
/// retirement: the same boundary as <see cref="Health.HostHealthOverview"/>. It only reads the
/// snapshot it's given, so a question never sends anything to NVD or CISA. Own one instance per
/// captured connection and dispose it on switch or sign-out.
/// </summary>
public sealed class HostFirmwareVulnerabilities : IDisposable
{
    private readonly FirmwareVulnerabilities vulnerabilities;
    private readonly CancellationTokenSource lifetime = new();

    private HostFirmwareVulnerabilities(FirmwareVulnerabilities vulnerabilities) => this.vulnerabilities = vulnerabilities;

    /// <param name="snapshot">
    /// The host's results for this same connection, read on each call. Null, or a snapshot that isn't
    /// enabled, answers that checks are off.
    /// </param>
    public static HostFirmwareVulnerabilities Create(ILibreNmsClient client, Func<AdvisorySnapshot?> snapshot, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new(FirmwareVulnerabilities.Create(client, new SnapshotSource(snapshot), time));
    }

    public async Task<FirmwareVulnerabilitiesOutcome> ReadAsync(FirmwareVulnerabilitiesRequest request, CancellationToken cancellationToken = default)
    {
        var (result, failure) = await HostBoundary.RunAsync(
            token => request is null ? throw new ToolException("A firmware vulnerabilities request is required.") : vulnerabilities.ReadAsync(request, token),
            cancellationToken, lifetime.Token).ConfigureAwait(false);
        return new(result, failure);
    }

    public void Dispose() => lifetime.Cancel();

    private sealed class SnapshotSource(Func<AdvisorySnapshot?> snapshot) : IAdvisorySource
    {
        public Task<AdvisorySnapshot?> ReadAsync(IReadOnlyList<Device> visible, CancellationToken cancellationToken) => Task.FromResult(snapshot());
    }
}
