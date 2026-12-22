using DashyNMS.Agent.Vulnerabilities;
using DesktopNMS.Core.Services.Advisories;
using Microsoft.Extensions.DependencyInjection;

namespace DashyNMS.Mcp.Vulnerabilities;

/// <summary>Chooses where <c>firmware_vulnerabilities</c> reads from (#220).</summary>
internal static class AdvisorySourceSetup
{
    /// <summary>
    /// The host app's results when it hands them over, this server's own when the operator has turned
    /// checks on, otherwise neither. An app's handoff wins, so a bundled server never checks for itself.
    /// </summary>
    public static void AddAdvisorySource(this IServiceCollection services, McpOptions options)
    {
        if (Handoff(Environment.GetEnvironmentVariable) is { } handoff)
        {
            services.AddSingleton<IAdvisorySource>(handoff);
        }
        else if (options.VulnerabilityDirectory is not null)
        {
            services.AddSingleton<AdvisoryChecks>();
            services.AddSingleton<IAdvisorySource>(provider => provider.GetRequiredService<AdvisoryChecks>());
            services.AddHostedService(provider => provider.GetRequiredService<AdvisoryChecks>());
        }
    }

    /// <summary>
    /// The handoff follows the sensor definitions': set by the app that starts this process, not by a
    /// person, so an incomplete one is ignored rather than reported. The account and connection are the
    /// opaque scopes the app gave Core, never a credential.
    /// </summary>
    internal static AppAdvisorySource? Handoff(Func<string, string?> lookup)
    {
        var directory = lookup("DASHYNMS_ADVISORIES_DIRECTORY");
        var account = lookup("DASHYNMS_ADVISORIES_ACCOUNT");
        var connection = lookup("DASHYNMS_ADVISORIES_CONNECTION");
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(connection)
            || !Path.IsPathFullyQualified(directory))
        {
            return null;
        }

        var definitions = lookup("DASHYNMS_VULNERABILITY_DEFINITIONS_DIRECTORY");
        var settings = lookup("DASHYNMS_VULNERABILITY_DEFINITIONS_SETTINGS");
        var paths = !string.IsNullOrEmpty(definitions) && !string.IsNullOrEmpty(settings)
            && Path.IsPathFullyQualified(definitions) && Path.IsPathFullyQualified(settings)
            ? new VulnerabilityDefinitionPaths(settings, definitions) : null;
        return new AppAdvisorySource(directory, account, connection, paths);
    }
}
