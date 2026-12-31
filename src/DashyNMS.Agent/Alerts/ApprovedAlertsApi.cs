using System.Net;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Alerts;

/// <summary>
/// The alerts API as Core's acknowledging sees it for one approval: reads pass
/// through, and only the faults the person approved can be written to.
/// </summary>
/// <remarks>
/// Core works out what still needs a write from what it reads as it goes, so a
/// fault that appeared a moment ago would otherwise get one nobody approved.
/// It also remembers whether anything was sent and how it failed, which Core's
/// result only has as text.
/// </remarks>
internal sealed class ApprovedAlertsApi(IAlertsApi alerts, IReadOnlySet<int> approved) : IAlertsApi
{
    /// <summary>Whether a write went out, so a failure afterwards can't say that nothing changed.</summary>
    public bool Sent { get; private set; }

    /// <summary>The last write's failure. Not LibreNMS finding nothing to acknowledge, which it also says of an alert that's still open: the read-back tells.</summary>
    public LibreNmsApiException? Failure { get; private set; }

    public Task<AlertSource> GetSourceAsync(CancellationToken cancellationToken = default) => alerts.GetSourceAsync(cancellationToken);

    public Task<IReadOnlyList<Alert>> ListAsync(AlertQuery? query = null, CancellationToken cancellationToken = default) => alerts.ListAsync(query, cancellationToken);

    public Task<Alert?> GetAsync(int alertId, CancellationToken cancellationToken = default) => alerts.GetAsync(alertId, cancellationToken);

    public async Task AcknowledgeAsync(int alertId, string? note = null, bool untilClear = true, CancellationToken cancellationToken = default)
    {
        if (!approved.Contains(alertId))
        {
            // Core reads this as nothing to write to, and reports the fault as unchanged.
            throw new LibreNmsApiException("Not approved.", HttpStatusCode.NotFound);
        }

        Sent = true;
        try
        {
            await alerts.AcknowledgeAsync(alertId, note, untilClear, cancellationToken).ConfigureAwait(false);
        }
        catch (LibreNmsApiException ex) when (ex.StatusCode != HttpStatusCode.NotFound)
        {
            Failure = ex;
            throw;
        }
    }

    public Task UnmuteAsync(int alertId, string? note = null, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Nobody approves returning an alert to active.");
}
