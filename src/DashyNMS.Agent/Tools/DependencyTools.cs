using System.ComponentModel;
using System.Text.Json.Nodes;
using DashyNMS.Agent.Catalogue;
using DashyNMS.Agent.Devices;
using ModelContextProtocol.Server;

namespace DashyNMS.Agent.Tools;

/// <summary>What a device depends on and what a fault takes with it, as the apps' Dependencies pages (#53).</summary>
[McpServerToolType]
public sealed class DependencyTools(DeviceDirectory directory, DeviceResolver resolver, ToolRunner runner)
{
    [McpServerTool(Name = ToolText.DeviceDependencies.Name, Title = ToolText.DeviceDependencies.Title, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(ToolText.DeviceDependencies.Description)]
    public Task<string> DeviceDependencies(
        [Description(ToolText.DeviceDependencies.Args.Device)] string device,
        [Description(ToolText.DeviceDependencies.Args.Offset)] int offset = 0,
        [Description(ToolText.DeviceDependencies.Args.Limit)] int limit = DependencyLookup.DefaultRows,
        CancellationToken cancellationToken = default)
        => runner.RunAsync(ToolText.DeviceDependencies.Name, ct => DependenciesAsync(device, offset, limit, ct), cancellationToken);

    private async Task<JsonObject> DependenciesAsync(string query, int offset, int limit, CancellationToken cancellationToken)
    {
        Paging.Check(offset, limit, DependencyLookup.MaxRows);
        var device = await resolver.ResolveAsync(query, cancellationToken).ConfigureAwait(false);
        return PagedOutput.Fit(
            await new DependencyLookup(directory, runner.Redactor).ReadAsync(new(device.DeviceId, offset, limit), cancellationToken).ConfigureAwait(false),
            r => ToolResult.Ok(r.Summary, r.Data), r => r.Shorter(), runner.Options);
    }
}
