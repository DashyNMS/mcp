using System.Text.Json.Nodes;

namespace DashyNMS.Agent.Tools;

/// <summary>
/// Fits a paged answer to the size limit by shortening its pages, which then say where the next
/// ones start, rather than leaving the runner's cap to cut rows that no page returns to.
/// </summary>
internal static class PagedOutput
{
    /// <summary>Room for what the runner adds after a tool returns, such as how long a call queued.</summary>
    private const int EnvelopeBytes = 256;

    /// <param name="shorter">The same answer, already read, with fewer rows; null once there's one row a list.</param>
    public static JsonObject Fit<T>(T result, Func<T, JsonObject> render, Func<T, T?> shorter, AgentOptions options)
        where T : class
    {
        while (true)
        {
            var output = render(result);
            if (ToolResult.Fits(output, options.MaxResultBytes - EnvelopeBytes))
            {
                return output;
            }

            result = shorter(result)
                ?? throw new ToolException("One row of each list is too long for this server's size limit. Whoever runs it can raise MCP_MAX_RESULT_BYTES.");
        }
    }
}
