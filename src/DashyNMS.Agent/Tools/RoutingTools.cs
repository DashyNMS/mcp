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
    /// <summary>Room for what the runner adds after this tool returns, such as how long a call queued.</summary>
    private const int EnvelopeBytes = 256;

    [McpServerTool(Name = ToolText.RoutingOverview.Name, Title = ToolText.RoutingOverview.Title, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(ToolText.RoutingOverview.Description)]
    public Task<string> RoutingOverview(
        [Description(ToolText.RoutingOverview.Args.OnlyProblems)] bool only_problems = false,
        [Description(ToolText.RoutingOverview.Args.Offset)] int offset = 0,
        [Description(ToolText.RoutingOverview.Args.Limit)] int limit = Routing.RoutingOverview.DefaultRows,
        CancellationToken cancellationToken = default)
        => runner.RunAsync(ToolText.RoutingOverview.Name, ct => OverviewAsync(new(only_problems, offset, limit), ct), cancellationToken);

    private async Task<JsonObject> OverviewAsync(RoutingOverviewRequest request, CancellationToken cancellationToken)
    {
        var result = await new RoutingOverview(client, fleet, directory, runner.Redactor).ReadAsync(request, cancellationToken).ConfigureAwait(false);
        while (true)
        {
            var output = ToolResult.Ok(result.Summary, result.Data);

            // Shorter pages that say where the next ones start, rather than rows the runner's cap cuts and no page returns to.
            if (ToolResult.Fits(output, runner.Options.MaxResultBytes - EnvelopeBytes))
            {
                return output;
            }

            result = result.Shorter()
                ?? throw new ToolException("One row of each list is too long for this server's size limit. Whoever runs it can raise MCP_MAX_RESULT_BYTES.");
        }
    }
}
