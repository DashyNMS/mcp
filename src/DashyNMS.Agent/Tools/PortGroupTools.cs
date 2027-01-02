using System.ComponentModel;
using System.Text.Json.Nodes;
using DashyNMS.Agent.Catalogue;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Ports;
using DesktopNMS.Core.Api;
using ModelContextProtocol.Server;

namespace DashyNMS.Agent.Tools;

/// <summary>Port groups and their ports' traffic, errors and state added up, as the apps' Port groups pages (#238).</summary>
[McpServerToolType]
public sealed class PortGroupTools(ILibreNmsClient client, FleetCache fleet, DeviceDirectory directory, ToolRunner runner)
{
    [McpServerTool(Name = ToolText.PortGroups.Name, Title = ToolText.PortGroups.Title, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(ToolText.PortGroups.Description)]
    public Task<string> PortGroups(
        [Description(ToolText.PortGroups.Args.Group)] string? group = null,
        [Description(ToolText.PortGroups.Args.Offset)] int offset = 0,
        [Description(ToolText.PortGroups.Args.Limit)] int limit = Ports.PortGroups.DefaultRows,
        CancellationToken cancellationToken = default)
        => runner.RunAsync(ToolText.PortGroups.Name, ct => ReadAsync(new(group, offset, limit), ct), cancellationToken);

    private async Task<JsonObject> ReadAsync(PortGroupsRequest request, CancellationToken cancellationToken)
        => PagedOutput.Fit(
            await new PortGroups(client, fleet, directory, runner.Redactor).ReadAsync(request, cancellationToken).ConfigureAwait(false),
            r => ToolResult.Ok(r.Summary, r.Data), r => r.Shorter(), runner.Options);
}
