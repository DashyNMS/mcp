using System.ComponentModel;
using System.Text.Json.Nodes;
using DashyNMS.Agent.Catalogue;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Pollers;
using DesktopNMS.Core.Api;
using ModelContextProtocol.Server;

namespace DashyNMS.Agent.Tools;

/// <summary>Whether LibreNMS's own polling is keeping up, as the apps' poller pages (#44).</summary>
[McpServerToolType]
public sealed class PollerTools(ILibreNmsClient client, DeviceDirectory directory, ToolRunner runner)
{
    [McpServerTool(Name = ToolText.PollerStatus.Name, Title = ToolText.PollerStatus.Title, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(ToolText.PollerStatus.Description)]
    public Task<string> PollerStatus(
        [Description(ToolText.PollerStatus.Args.Offset)] int offset = 0,
        [Description(ToolText.PollerStatus.Args.Limit)] int limit = Pollers.PollerStatus.DefaultRows,
        CancellationToken cancellationToken = default)
        => runner.RunAsync(ToolText.PollerStatus.Name, ct => StatusAsync(new(offset, limit), ct), cancellationToken);

    private async Task<JsonObject> StatusAsync(PollerStatusRequest request, CancellationToken cancellationToken)
        => PagedOutput.Fit(
            await new PollerStatus(client, directory, runner.Options, runner.Redactor).ReadAsync(request, cancellationToken).ConfigureAwait(false),
            r => ToolResult.Ok(r.Summary, r.Data), r => r.Shorter(), runner.Options);
}
