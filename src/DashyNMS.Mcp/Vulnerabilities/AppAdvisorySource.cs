using DashyNMS.Agent.Vulnerabilities;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;

namespace DashyNMS.Mcp.Vulnerabilities;

/// <summary>
/// The results of the app that bundles this server, read from its cache and never written (#220).
/// </summary>
/// <remarks>
/// Core's service only writes when it's told to enable, refresh or sign out, so one that is created,
/// given the devices and disposed is a reader. It's made for each call, along with the definitions that
/// map firmware to products, because the app may have refreshed, turned checks off or signed out since
/// the last one.
/// </remarks>
internal sealed class AppAdvisorySource(string directory, string account, string connection, VulnerabilityDefinitionPaths? definitions) : IAdvisorySource
{
    /// <summary>The app replaces the file in one step, but on Windows a read in that instant is refused.</summary>
    private static readonly TimeSpan SecondLook = TimeSpan.FromMilliseconds(100);

    public async Task<AdvisorySnapshot?> ReadAsync(IReadOnlyList<Device> visible, CancellationToken cancellationToken)
    {
        using var store = definitions is null ? null : new VulnerabilityDefinitionStore(definitions, readOnly: true);
        if (store is not null)
        {
            await store.InitialiseAsync(cancellationToken).ConfigureAwait(false);
        }

        var snapshot = Read(visible, store);
        if (!snapshot.Enabled)
        {
            // Core reads a refused file as checks being off, which is too strong an answer to give on one try.
            await Task.Delay(SecondLook, cancellationToken).ConfigureAwait(false);
            snapshot = Read(visible, store);
        }

        return snapshot;
    }

    private AdvisorySnapshot Read(IReadOnlyList<Device> visible, VulnerabilityDefinitionStore? store)
    {
        using var results = new AdvisoryRefreshService(directory, account, connection, store);
        results.UpdateVisibleDevices(visible, isComplete: true);
        return results.Snapshot;
    }
}
