using DashyNMS.Agent.Alerts;
using DashyNMS.Agent.Approvals;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Help;
using DashyNMS.Agent.Redaction;
using DashyNMS.Agent.Requests;
using DashyNMS.Agent.Vulnerabilities;
using DashyNMS.Agent.Wireless;
using DesktopNMS.Core.Api;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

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

    /// <summary>
    /// Registers what <c>acknowledge_alert</c> needs (#52): a LibreNMS client of
    /// its own, for the host to connect with a token that may acknowledge.
    /// After <see cref="AddDashyNmsAgent"/>, and only when that's wanted.
    /// </summary>
    public static IServiceCollection AddDashyNmsAcknowledging(this IServiceCollection services)
    {
        services.AddSingleton<PendingApprovals>();
        services.AddSingleton(sp =>
        {
            // Its own failover, but the same gate: to LibreNMS they're one caller.
            var transport = new LibreNmsTransport(sp.GetRequiredService<ILogger<LibreNmsTransport>>(), new ServerFailover())
            {
                RequestGate = sp.GetRequiredService<LibreNmsTransport>().RequestGate,

                // Not resent to a struggling server, seconds later, when it could cover a fault that has joined since.
                // Core still repeats a request once, straight away, when the connection turns out to have been dropped.
                RetryTransientFailures = false,
            };
            return new AcknowledgeClient(new LibreNmsClient(transport, sp.GetRequiredService<ILogger<LibreNmsClient>>()));
        });
        return services;
    }

    private static RequestLimiter Limiter(IServiceProvider services)
        => new(services.GetRequiredService<AgentOptions>().MaxConcurrentRequests, services.GetRequiredService<TimeProvider>());
}
