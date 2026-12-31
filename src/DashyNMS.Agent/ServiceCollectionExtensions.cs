using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Help;
using DashyNMS.Agent.Redaction;
using DashyNMS.Agent.Requests;
using DashyNMS.Agent.Vulnerabilities;
using DashyNMS.Agent.Wireless;
using DesktopNMS.Core.Api;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DashyNMS.Agent;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers Core's LibreNMS, Unimus and Graylog clients for the tools,
    /// and the tool layer's own services (redaction, caps, device lookup).
    /// </summary>
    /// <remarks>
    /// Deliberately not <c>AddDesktopNmsCore()</c>: that also registers the
    /// settings store, notification state and update checks, which write
    /// under the user's ApplicationData (AppPaths) and mean nothing to a
    /// server. Connections are built from environment variables instead, so
    /// no token protector is needed either.
    /// </remarks>
    public static IServiceCollection AddDashyNmsAgent(this IServiceCollection services, AgentOptions? options = null)
    {
        services.AddSingleton<ServerFailover>();
        // Each source gets its own limit on requests in flight (#38).
        services.AddSingleton(sp =>
        {
            var transport = ActivatorUtilities.CreateInstance<LibreNmsTransport>(sp);
            transport.RequestGate = Limiter(sp);
            return transport;
        });
        services.AddSingleton<ILibreNmsTransport>(sp => sp.GetRequiredService<LibreNmsTransport>());
        services.AddSingleton<LibreNmsClient>();
        services.AddSingleton<ILibreNmsClient>(sp => sp.GetRequiredService<LibreNmsClient>());

        // Optional integrations: their tools say "not configured" until the
        // matching environment variables are set.
        services.AddSingleton(sp =>
        {
            var unimus = ActivatorUtilities.CreateInstance<UnimusApi>(sp);
            unimus.RequestGate = Limiter(sp);
            return unimus;
        });
        services.AddSingleton<IUnimusApi>(sp => sp.GetRequiredService<UnimusApi>());
        services.AddSingleton(sp =>
        {
            var graylog = ActivatorUtilities.CreateInstance<GraylogApi>(sp);
            graylog.RequestGate = Limiter(sp);
            return graylog;
        });
        services.AddSingleton<IGraylogApi>(sp => sp.GetRequiredService<GraylogApi>());

        services.AddSingleton(options ?? new AgentOptions());
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<Redactor>();
        services.AddSingleton<ToolRunner>();
        services.AddSingleton<DeviceDirectory>();
        services.AddSingleton<DeviceResolver>();
        services.AddSingleton<DeviceTimeline>();
        services.AddSingleton<DeviceScope>();
        services.AddSingleton<FleetCache>();
        services.AddSingleton<WirelessSource>();
        services.AddSingleton(sp => new SensorSource(
            sp.GetRequiredService<FleetCache>().GetSensorsAsync,
            sp.GetRequiredService<ILibreNmsTransport>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<DesktopNMS.Core.Sensors.SensorDefinitionStore>(),
            sp.GetRequiredService<DeviceDirectory>()));
        services.AddSingleton<UnimusDirectory>();
        services.TryAddSingleton(_ => new HelpLibrary());
        services.TryAddSingleton<IAdvisorySource, NoAdvisorySource>();

        return services;
    }

    private static RequestLimiter Limiter(IServiceProvider services)
        => new(services.GetRequiredService<AgentOptions>().MaxConcurrentRequests, services.GetRequiredService<TimeProvider>());
}
