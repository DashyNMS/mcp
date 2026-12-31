using DashyNMS.Mcp.Handoff;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Security;
using Microsoft.Extensions.Logging;

namespace DashyNMS.Mcp;

/// <summary>
/// Checks the LibreNMS address and token before the server takes any MCP
/// traffic, and connects the shared client when they work.
/// </summary>
/// <remarks>
/// Failing here, with one plain line on stderr, beats starting anyway: an MCP
/// client only shows "server disconnected", and every tool call would fail
/// with the same error the model would then try to explain.
/// </remarks>
public sealed class LibreNmsStartup(ILibreNmsClient client, ILogger<LibreNmsStartup> logger)
{
    /// <summary>Returns null once connected, or the reason it couldn't connect.</summary>
    /// <param name="canWait">
    /// Whether to start anyway when LibreNMS doesn't answer, because there are
    /// answers from before to give meanwhile (#39). A refused token or an
    /// untrusted certificate stops the server as always.
    /// </param>
    /// <param name="tokenKey">The setting the connection's token came from, for saying which one was refused.</param>
    public async Task<string?> ConnectAsync(LibreNmsConnection connection, bool canWait, CancellationToken cancellationToken, string tokenKey = McpOptions.LibreNmsToken)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var result = await client.TestAsync(connection, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            if (!canWait || result.IsAuthenticationFailure || result.UntrustedCertificate is not null)
            {
                return Describe(connection, result, tokenKey);
            }

            client.Connect(connection, startOnBackup: false);
            logger.LogWarning(
                "LibreNMS at {Host} couldn't be reached: {Reason} Starting with the last known good answers until it can be.",
                connection.WebRoot.Host,
                result.ErrorMessage);
            return null;
        }

        client.Connect(connection, startOnBackup: result.UsedBackupAddress);
        logger.LogInformation(
            "Connected to LibreNMS {Version} at {Host}{Backup}",
            result.SystemInfo?.LocalVersion ?? "(unknown version)",
            connection.WebRoot.Host,
            result.UsedBackupAddress ? " through the backup address" : string.Empty);
        return null;
    }

    /// <summary>
    /// The same check for settings from the app (#201), which is where anything
    /// wrong is put right: a refusal says so in those terms, and a LibreNMS that
    /// doesn't answer in <paramref name="limit"/> is left for the tools to report.
    /// </summary>
    internal async Task<string?> ConnectForHandoffAsync(LibreNmsConnection connection, TimeSpan limit, CancellationToken cancellationToken)
    {
        using var check = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        check.CancelAfter(limit);
        ConnectionTestResult? result = null;
        try
        {
            result = await client.TestAsync(connection, check.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("LibreNMS hasn't answered yet.");
        }

        if (result?.UntrustedCertificate is not null)
        {
            return HandoffState.UntrustedCertificate;
        }

        if (result?.IsAuthenticationFailure == true)
        {
            return HandoffState.TokenRefused;
        }

        client.Connect(connection, startOnBackup: result?.UsedBackupAddress == true);
        return null;
    }

    internal static string Describe(LibreNmsConnection connection, ConnectionTestResult result, string tokenKey = McpOptions.LibreNmsToken)
    {
        if (result.UntrustedCertificate is { } certificate)
        {
            return DescribeCertificate(certificate);
        }

        if (result.IsAuthenticationFailure)
        {
            return $"LibreNMS at {connection.WebRoot} refused the API token. Check {tokenKey}.";
        }

        return $"Couldn't connect to LibreNMS at {connection.WebRoot}: {result.ErrorMessage}";
    }

    /// <summary>
    /// The server can't ask anyone to trust a certificate, so it prints what's
    /// needed to check it and the exact value to pin.
    /// </summary>
    private static string DescribeCertificate(CertificateDetails certificate)
    {
        var why = certificate.ReplacesTrustedCertificate
            ? $"The certificate {certificate.Host} presents isn't one listed in {McpOptions.LibreNmsTrustedCerts}. It may have been renewed, or the connection may be intercepted."
            : $"The certificate {certificate.Host} presents isn't trusted by this machine.";

        return $"{why} Subject: {certificate.Subject}; issuer: {certificate.Issuer}; valid {certificate.NotBefore:yyyy-MM-dd} to {certificate.NotAfter:yyyy-MM-dd}. " +
            $"If it is your LibreNMS server's own certificate, add this fingerprint to {McpOptions.LibreNmsTrustedCerts}: {certificate.Fingerprint}";
    }
}
