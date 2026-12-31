using System.ComponentModel;
using System.Text.Json.Nodes;
using DashyNMS.Agent.Catalogue;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Wireless;
using ModelContextProtocol.Server;

namespace DashyNMS.Agent.Tools;

/// <summary>Access points, clients and signal across the network, as the apps' Wireless pages (#44).</summary>
[McpServerToolType]
public sealed class WirelessTools(WirelessSource source, DeviceDirectory directory, ToolRunner runner)
{
    [McpServerTool(Name = ToolText.WirelessOverview.Name, Title = ToolText.WirelessOverview.Title, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(ToolText.WirelessOverview.Description)]
    public Task<string> WirelessOverview(
        [Description(ToolText.WirelessOverview.Args.By)] string? by = null,
        [Description(ToolText.WirelessOverview.Args.Offset)] int offset = 0,
        [Description(ToolText.WirelessOverview.Args.Limit)] int limit = Wireless.WirelessOverview.DefaultRows,
        CancellationToken cancellationToken = default)
        => runner.RunAsync(ToolText.WirelessOverview.Name, ct => OverviewAsync(new(by, offset, limit), ct), cancellationToken);

    private async Task<JsonObject> OverviewAsync(WirelessOverviewRequest request, CancellationToken cancellationToken)
        => PagedOutput.Fit(
            await new WirelessOverview(source, directory, runner.Redactor).ReadAsync(request, cancellationToken).ConfigureAwait(false),
            r => ToolResult.Ok(r.Summary, r.Data), r => r.Shorter(), runner.Options);
}
