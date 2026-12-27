namespace DashyNMS.Mcp.Handoff;

/// <summary>What DashyNMS last said: settings to run with, or why there are none.</summary>
/// <remarks>
/// The reasons are fixed text. They go to stderr and to the model, so nothing
/// the other end of the connection sent is ever quoted in one.
/// </remarks>
internal sealed record HandoffState(IReadOnlyDictionary<string, string>? Settings, string Reason)
{
    public const string NotRunning = "DashyNMS isn't running on this computer. Open DashyNMS and sign in, then ask again.";
    public const string SignedOut = "DashyNMS is open but isn't signed in to LibreNMS. Sign in to DashyNMS, then ask again.";
    // These go to stderr too, which a Windows console can only show in plain ASCII.
    public const string TurnedOff = "DashyNMS isn't sharing its network tools with other agents. Turn them on in its Intelligence settings.";
    public const string NotReady = "DashyNMS's settings can't be used by its network tools. Open Settings in DashyNMS and correct them, then ask again.";
    public const string Refused = "DashyNMS refused to share its connection with this agent.";
    public const string DifferentUser = "DashyNMS is running as a different user of this computer, so it can't share its connection.";
    public const string Unreadable = "DashyNMS answered in a way these network tools don't understand. Update DashyNMS, then restart this agent.";
    public const string TokenRefused = "LibreNMS refused DashyNMS's sign-in. Sign in to DashyNMS again, then ask again.";
    public const string UntrustedCertificate = "LibreNMS's certificate isn't trusted by DashyNMS. Open DashyNMS to check it, then ask again.";

    public static HandoffState Without(string reason) => new(null, reason);

    /// <summary>The app's refusal codes, in words. One this build doesn't know is still a refusal.</summary>
    public static HandoffState Refusal(string? code) => Without(code switch
    {
        "signed-out" => SignedOut,
        "off" => TurnedOff,
        "settings" => NotReady,
        _ => Refused,
    });
}
