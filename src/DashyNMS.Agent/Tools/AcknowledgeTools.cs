using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using DashyNMS.Agent.Alerts;
using DashyNMS.Agent.Approvals;
using DashyNMS.Agent.Catalogue;
using DashyNMS.Agent.Devices;
using DesktopNMS.Core.Api;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DashyNMS.Agent.Tools;

/// <summary>
/// The one tool that changes LibreNMS (#52): it acknowledges an alert, after a
/// person has approved it. A host has to register it, and what it needs, on purpose.
/// </summary>
/// <remarks>
/// The first call never writes: it asks the person, through the client, and
/// ends. The client's answer arrives as a second call with the reference the
/// question had. The SDK does the same exchange for clients from before the
/// 2026-07-28 revision, so there's one path to a write and it starts from an
/// answer to a question this server asked.
/// </remarks>
[McpServerToolType]
public sealed class AcknowledgeTools(
    ILibreNmsClient client,
    AcknowledgeClient acknowledge,
    DeviceDirectory directory,
    PendingApprovals pending,
    ToolRunner runner)
{
    internal const string QuestionKey = "approval";

    /// <summary>
    /// A box to tick as well as the client's own accept: a client may accept a
    /// form that asks for nothing without showing it to anyone.
    /// </summary>
    internal const string ApproveField = "approve";

    [McpServerTool(Name = ToolText.AcknowledgeAlert.Name, Title = ToolText.AcknowledgeAlert.Title, ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(ToolText.AcknowledgeAlert.Description)]
    public Task<string> AcknowledgeAlert(
        RequestContext<CallToolRequestParams> context,
        [Description(ToolText.AcknowledgeAlert.Args.AlertId)] int alert_id,
        [Description(ToolText.AcknowledgeAlert.Args.Note)] string? note = null,
        CancellationToken cancellationToken = default)
        => runner.RunAsync(ToolText.AcknowledgeAlert.Name, ct => RunAsync(context, alert_id, note, ct), cancellationToken);

    private async Task<JsonObject> RunAsync(RequestContext<CallToolRequestParams> context, int alertId, string? note, CancellationToken cancellationToken)
    {
        var acknowledger = new AlertAcknowledger(client, directory, runner.Redactor);
        var caller = context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (context.Params?.RequestState is { } reference)
        {
            // Used up before anything can fail, so no answer is good twice.
            var asked = pending.Take<AcknowledgeProposal>(reference, caller);
            return await AnsweredAsync(acknowledger, context, asked, alertId, acknowledger.CheckNote(note), cancellationToken).ConfigureAwait(false);
        }

        note = acknowledger.CheckNote(note);
        var proposal = await acknowledger.ProposeAsync(alertId, note, cancellationToken).ConfigureAwait(false);
        if (proposal.Waiting.Count == 0)
        {
            return ToolResult.Ok("It's already acknowledged, so there's nothing to do.", proposal.Data with { Outcome = "already_acknowledged" });
        }

        if (context.Server.ClientCapabilities?.Elicitation?.Form is null)
        {
            context.Items[ApprovalAnswer.Item] = ApprovalAnswer.NotPossible;
            return ToolResult.Ok(
                "Nothing was changed. This client can't ask the person to approve it, and nothing is acknowledged without that. Show them what's proposed here; they can acknowledge it themselves in LibreNMS or DashyNMS.",
                proposal.Data with { Outcome = "needs_a_person" });
        }

        throw new InputRequiredException(
            new Dictionary<string, InputRequest>(StringComparer.Ordinal)
            {
                [QuestionKey] = InputRequest.ForElicitation(new ElicitRequestParams
                {
                    Message = proposal.Question,
                    RequestedSchema = new ElicitRequestParams.RequestSchema
                    {
                        Properties =
                        {
                            [ApproveField] = new ElicitRequestParams.BooleanSchema { Title = "Acknowledge it", Description = "Tick to acknowledge the alert as described." },
                        },
                        Required = [ApproveField],
                    },
                }),
            },
            pending.Add(caller, proposal));
    }

    private async Task<JsonObject> AnsweredAsync(AlertAcknowledger acknowledger, RequestContext<CallToolRequestParams> context, AcknowledgeProposal? proposal,
        int alertId, string? note, CancellationToken cancellationToken)
    {
        // The arguments too: a client that changed them is asking for something else.
        if (proposal is null || proposal.Alert.Id != alertId || proposal.Note != note)
        {
            throw new ToolException("Nothing was changed. That approval has expired, was already used, or was for something else. Call this again to ask the person.");
        }

        if (!IsApproved(context.Params?.InputResponses))
        {
            context.Items[ApprovalAnswer.Item] = ApprovalAnswer.Refused;
            return ToolResult.Ok("The person didn't approve it, so nothing was changed. Don't ask again unless they want you to.", proposal.Data with { Outcome = "not_approved" });
        }

        context.Items[ApprovalAnswer.Item] = ApprovalAnswer.Approved;
        cancellationToken.ThrowIfCancellationRequested();

        // From here it's finished and reported whatever the client does: stopping
        // between LibreNMS's change and reading it back would leave it unknown.
        var (summary, data) = await acknowledger.AcknowledgeAsync(acknowledge.Client, proposal, CancellationToken.None).ConfigureAwait(false);
        return ToolResult.Ok(summary, data);
    }

    /// <summary>Only an accepted question with the box ticked. Anything else, including an answer that can't be read, is a no.</summary>
    private static bool IsApproved(IDictionary<string, InputResponse>? responses)
    {
        if (responses is null || !responses.TryGetValue(QuestionKey, out var response))
        {
            return false;
        }

        try
        {
            return response.Deserialize(InputResponse.ElicitResultJsonTypeInfo) is { IsAccepted: true, Content: { } content }
                && content.TryGetValue(ApproveField, out var approve) && approve.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
