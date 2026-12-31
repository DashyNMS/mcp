using System.ComponentModel;
using System.Text.Json.Nodes;
using DashyNMS.Agent.Catalogue;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Routing;
using DesktopNMS.Core.Api;
using ModelContextProtocol.Server;

namespace DashyNMS.Agent.Tools;

/// <summary>BGP, OSPF and VRFs across the network, as the apps' Routing pages (#43).</summary>
[McpServerToolType]
public sealed class RoutingTools(ILibreNmsClient client, FleetCache fleet, DeviceDirectory directory, ToolRunner runner)
{
    [McpServerTool(Name = ToolText.RoutingOverview.Name, Title = ToolText.RoutingOverview.Title, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(ToolText.RoutingOverview.Description)]
    public Task<string> RoutingOverview(
        [Description(ToolText.RoutingOverview.Args.OnlyProblems)] bool only_problems = false,
        [Description(ToolText.RoutingOverview.Args.Offset)] int offset = 0,
        [Description(ToolText.RoutingOverview.Args.Limit)] int limit = Routing.RoutingOverview.DefaultRows,
        CancellationToken cancellationToken = default)
        => runner.RunAsync(ToolText.RoutingOverview.Name, ct => OverviewAsync(new(only_problems, offset, limit), ct), cancellationToken);

    private async Task<JsonObject> OverviewAsync(RoutingOverviewRequest request, CancellationToken cancellationToken)
        => PagedOutput.Fit(
            await new RoutingOverview(client, fleet, directory, runner.Redactor).ReadAsync(request, cancellationToken).ConfigureAwait(false),
            r => ToolResult.Ok(r.Summary, r.Data), r => r.Shorter(), runner.Options);
}
