using System.Security.Cryptography;
using System.Text;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Vulnerabilities;
using DesktopNMS.Core.Models;
using DesktopNMS.Core.Services.Advisories;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DashyNMS.Mcp.Vulnerabilities;

/// <summary>
/// A standalone server's own firmware checks, once its operator has accepted what they send (#220).
/// Only this schedule asks NVD and CISA for anything: a tool call reads what's stored.
/// </summary>
internal sealed class AdvisoryChecks : BackgroundService, IAdvisorySource
{
    /// <summary>How often to look for firmware that's due. Core asks about each product and version at most once a day.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly DeviceDirectory _devices;
    private readonly TimeProvider _time;
    private readonly ILogger<AdvisoryChecks> _logger;
    private readonly AdvisoryRefreshService _results;

    public AdvisoryChecks(McpOptions options, DeviceDirectory devices, TimeProvider time, ILogger<AdvisoryChecks> logger)
    {
        _devices = devices;
        _time = time;
        _logger = logger;

        // Another token may see other devices, so it never reads this one's results.
        var account = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(options.Connection.ApiToken)));
        _results = new AdvisoryRefreshService(options.VulnerabilityDirectory!, account, options.Connection.WebRoot.AbsoluteUri.TrimEnd('/').ToLowerInvariant());
    }

    public Task<AdvisorySnapshot?> ReadAsync(IReadOnlyList<Device> visible, CancellationToken cancellationToken)
    {
        _results.UpdateVisibleDevices(visible, isComplete: true);
        return Task.FromResult<AdvisorySnapshot?>(_results.Snapshot);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _results.EnableAfterDisclosure();
                _results.UpdateVisibleDevices(await _devices.GetAllAsync(stoppingToken).ConfigureAwait(false), isComplete: true);
                await _results.RefreshAsync(manual: false, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // LibreNMS being down or the folder being full mustn't stop the server. The type only: a path or address isn't needed to act on it.
                _logger.LogWarning("Vulnerability checks couldn't run ({ErrorType}); trying again in an hour. Check LibreNMS and the {Setting} folder.",
                    ex.GetType().Name, McpOptions.VulnerabilityDirectoryKey);
            }

            try
            {
                await Task.Delay(Interval, _time, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public override void Dispose()
    {
        _results.Dispose();
        base.Dispose();
    }
}
