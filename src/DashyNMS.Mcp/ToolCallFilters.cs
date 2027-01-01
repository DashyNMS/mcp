using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using DashyNMS.Agent;
using DashyNMS.Agent.Approvals;
using DashyNMS.Agent.Catalogue;
using DashyNMS.Agent.Redaction;
using DashyNMS.Mcp.Auditing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DashyNMS.Mcp;

/// <summary>What every tool call goes through on its way to a tool, whichever transport it came over.</summary>
public static class ToolCallFilters
{
    /// <summary>The name stdio's only client goes by, where HTTP has the token's label.</summary>
    internal const string StdioClient = "stdio";

    /// <summary>Refuses calls over the limit with a result the model can read, so it waits rather than retrying at once.</summary>
    public static IMcpServerBuilder WithRateLimit(this IMcpServerBuilder builder, ToolCallRateLimiter limiter, Redactor redactor, int maxResultBytes)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(limiter);
        return builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
        {
            // The answer to a question was counted when it was asked. Refused here, a person's approval would be lost.
            // Once, and only for the tool that asked, or it would be a way round the limit.
            var answers = context.Params is { Name: ToolText.AcknowledgeAlert.Name, RequestState: { } reference }
                && context.Services?.GetService<PendingApprovals>()?.IsFirstAnswer(reference, context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value) == true;
            if (answers || limiter.TryCall(ClientOf(context.User), out var retryAfter))
            {
                return await next(context, cancellationToken).ConfigureAwait(false);
            }

            context.Items[ToolCallAudit.RateLimitedItem] = true;
            var seconds = (int)Math.Ceiling(retryAfter.TotalSeconds);
            var error = ToolResult.Error(
                $"Too many tool calls: the limit is {limiter.CallsPerMinute} a minute. Wait {seconds} seconds before calling again.",
                new { retry_after_seconds = seconds });
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = ToolResult.Render(error, redactor, maxResultBytes) }],
            };
        }));
    }

    /// <summary>
    /// Returns each result's JSON as structured content too (#40), which a tool
    /// with an output schema owes its clients. The text stays as it was, for the
    /// ones that only read that.
    /// </summary>
    /// <remarks>Inside the audit and outside everything that answers for a tool, so the refusals have it as well.</remarks>
    public static IMcpServerBuilder WithStructuredContent(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken).ConfigureAwait(false);
            if (result.Content.OfType<TextContentBlock>().FirstOrDefault() is { } text)
            {
                // Over whatever is there: seeing an output schema, the SDK makes
                // the text a tool returned into structured content as one string.
                result.StructuredContent = Parse(text.Text);
            }

            return result;
        }));
    }

    /// <summary>What the assistant is asked while the person has web search off for their network's data.</summary>
    internal const string NoWebSearch = "The person has turned web search off for their network's data: never put anything these tools return, such as a device name, address or configuration, in a web search or a web address.";

    /// <summary>Kept free in each result for <see cref="WithoutWebSearch"/>, so the limit on a result's size holds with it: the text, and its name and punctuation.</summary>
    internal static int NoWebSearchBytes { get; } = JsonSerializer.SerializeToUtf8Bytes(new { web_search = NoWebSearch }, McpJsonUtilities.DefaultOptions).Length;

    /// <summary>
    /// Says so with each result, because an assistant reads a server's
    /// instructions once, but the setting can change during a session. It goes in
    /// a block of its own and in the structured content: many agents give the
    /// model only the structured content when there is any.
    /// </summary>
    /// <remarks>Added before <see cref="WithStructuredContent"/>, so that has run by the time this adds to it.</remarks>
    internal static IMcpServerBuilder WithoutWebSearch(this IMcpServerBuilder builder)
        => builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken).ConfigureAwait(false);
            if (result.IsError != true && context.Params?.Name != ToolText.DashynmsHelp.Name)
            {
                result.Content = [.. result.Content, new TextContentBlock { Text = NoWebSearch }];
                if (result.StructuredContent is { ValueKind: JsonValueKind.Object } structured)
                {
                    var noted = JsonObject.Create(structured)!;
                    noted["web_search"] = NoWebSearch;
                    result.StructuredContent = JsonSerializer.SerializeToElement(noted, McpJsonUtilities.DefaultOptions);
                }
            }

            return result;
        }));

    /// <summary>
    /// Answers every call but help's with <paramref name="reason"/>, for a server
    /// DashyNMS hasn't given a connection (#201). The tools are listed all the
    /// same, because most agents only ask what there is once.
    /// </summary>
    internal static IMcpServerBuilder WithNothingToAsk(this IMcpServerBuilder builder, string reason, int maxResultBytes)
    {
        var text = ToolResult.Render(ToolResult.Error(reason), new Redactor(), maxResultBytes);
        return builder.WithRequestFilters(filters => filters.AddCallToolFilter(next => (context, cancellationToken) =>
            context.Params?.Name == ToolText.DashynmsHelp.Name
                ? next(context, cancellationToken)
                : ValueTask.FromResult(new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = text }] })));
    }

    /// <summary>The object in <paramref name="text"/>, or null for the SDK's own refusals, which are sentences.</summary>
    private static JsonElement? Parse(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object ? json.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Who is calling: the label of the token they used over HTTP, or stdio's only client.</summary>
    internal static string ClientOf(ClaimsPrincipal? user)
        => user?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? StdioClient;
}
