using DesktopNMS.Core.Api;

namespace DashyNMS.Agent.Alerts;

/// <summary>
/// LibreNMS with the token that's allowed to acknowledge (#52), kept apart from
/// the client every other tool shares, so nothing else can use it by accident.
/// Only registered when the operator has turned acknowledging on.
/// </summary>
public sealed class AcknowledgeClient(ILibreNmsClient client) : IDisposable
{
    public ILibreNmsClient Client => client;

    public void Dispose() => (client as IDisposable)?.Dispose();
}
