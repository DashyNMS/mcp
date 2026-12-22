using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;

namespace DashyNMS.Agent.Vulnerabilities;

/// <summary>
/// Where stored firmware advisory results come from (#220). Reading never asks NVD or CISA for
/// anything: whoever accepted Core's disclosure refreshes the results on their own schedule, so a
/// question can't cause a request that names a product and version.
/// </summary>
public interface IAdvisorySource
{
    /// <summary>
    /// The stored results for these devices, or null when nothing is set up to check them.
    /// </summary>
    /// <param name="visible">Every device the connection may read now, so a device it lost access to has no result.</param>
    Task<AdvisorySnapshot?> ReadAsync(IReadOnlyList<Device> visible, CancellationToken cancellationToken);
}

/// <summary>For a host with no advisory checks: the tool says they're off.</summary>
public sealed class NoAdvisorySource : IAdvisorySource
{
    public Task<AdvisorySnapshot?> ReadAsync(IReadOnlyList<Device> visible, CancellationToken cancellationToken)
        => Task.FromResult<AdvisorySnapshot?>(null);
}
