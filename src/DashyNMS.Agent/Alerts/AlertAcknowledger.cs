using System.Globalization;
using System.Text;
using DashyNMS.Agent.Devices;
using DashyNMS.Agent.Outputs;
using DashyNMS.Agent.Redaction;
using DesktopNMS.Core.Alerting;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Alerts;

/// <summary>One acknowledgement as a person is asked about it: what it covers was read from LibreNMS, not guessed.</summary>
/// <param name="Alert">The alert or fault the assistant named.</param>
/// <param name="SingleFault">Only that fault. Otherwise every open one of the same rule on the same device.</param>
/// <param name="Waiting">The IDs of the faults it would acknowledge; empty when they all are already.</param>
/// <param name="Question">What the person is shown.</param>
/// <param name="Data">The same for the assistant.</param>
internal sealed record AcknowledgeProposal(Alert Alert, bool SingleFault, IReadOnlySet<int> Waiting, string? Note, string Question, AcknowledgeAlertData Data);

/// <summary>
/// Works out what acknowledging an alert would do, and does it once a person
/// has approved exactly that (#52).
/// </summary>
/// <remarks>
/// LibreNMS 26.10 and later acknowledges every open fault of a rule on a device
/// at once, unless the rule notifies per entity and few enough are open. Core's
/// <see cref="AlertActions"/> knows which, and reads the faults back afterwards,
/// because LibreNMS also answers 200 when it changed nothing. Everything up to
/// the approval is read with the ordinary token. Only what follows it uses the
/// one that can acknowledge.
/// </remarks>
internal sealed class AlertAcknowledger(ILibreNmsClient reader, DeviceDirectory directory, Redactor redactor)
{
    /// <summary>What the audit trail records whole, so what was written can always be found there.</summary>
    public const int MaxNote = 256;

    /// <summary>Faults named in the question and the result; the rest are counted.</summary>
    public const int MaxNamed = 10;

    private const int MaxName = 100;

    /// <summary>
    /// The note as it will be sent, or null for none. One line, so it can't
    /// pass itself off as part of the question, and with no secret in it:
    /// everyone who can see the alert in LibreNMS will read it.
    /// </summary>
    public string? CheckNote(string? note)
    {
        note = note?.Trim();
        if (string.IsNullOrEmpty(note))
        {
            return null;
        }

        if (note.Length > MaxNote || note.EnumerateRunes().Any(IsHidden))
        {
            throw new ToolException($"The note must be one line of plain text, at most {MaxNote} characters.");
        }

        return redactor.Redact(note) == note
            ? note
            : throw new ToolException("The note looks as if it has a credential in it, and everyone who can see the alert would see that. Leave it out.");
    }

    public async Task<AcknowledgeProposal> ProposeAsync(int alertId, string? note, CancellationToken cancellationToken)
    {
        if (alertId <= 0)
        {
            throw new ToolException("An alert ID must be positive.");
        }

        var found = await reader.Alerts.ListAsync(new AlertQuery { Id = alertId, States = AlertQuery.Open.States }, cancellationToken).ConfigureAwait(false);
        var alert = found.FirstOrDefault(a => a.Id == alertId && a.State != AlertState.Recovered)
            ?? throw new ToolException("No open alert has that ID. It may have cleared; active_alerts lists the current ones.");

        var open = await OpenAsync(reader.Alerts, alert, cancellationToken).ConfigureAwait(false);
        if (open.All(a => a.Id != alertId))
        {
            throw new ToolException("That alert cleared while it was being read. active_alerts lists the current ones.");
        }

        var scope = await new AlertActions(reader.Alerts, reader.Rules).GetFaultScopeAsync(alert, cancellationToken).ConfigureAwait(false);
        var covered = scope.IsSingleFault ? open.Where(a => a.Id == alertId).ToList() : open;
        var waiting = covered.Where(a => a.State != AlertState.Acknowledged).ToList();
        var device = (await directory.GetAllAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(d => d.DeviceId == alert.DeviceId);

        var named = waiting.Take(MaxNamed).Select(f => new AcknowledgeFault(f.Id, Line(AlertGrouping.EntityName(f)))).ToList();
        var data = new AcknowledgeAlertData(
            string.Empty,
            alertId,
            alert.DeviceId,
            Line(device?.Hostname ?? alert.Hostname),
            Line(alert.DisplayRuleName),
            alert.Severity.ToString().ToLowerInvariant(),
            scope.IsSingleFault ? "one_fault" : "every_fault_of_this_rule_on_the_device",
            waiting.Count,
            covered.Count - waiting.Count,
            scope.IsSingleFault ? open.Count - 1 : 0,
            named,
            waiting.Count - named.Count,
            note);
        return new(alert, scope.IsSingleFault, waiting.Select(a => a.Id).ToHashSet(), note, Question(data), data);
    }

    /// <summary>
    /// Acknowledges what <paramref name="proposal"/> says and nothing more, then
    /// reads it back. Call it only with a person's approval of that proposal.
    /// </summary>
    public async Task<(string Summary, AcknowledgeAlertData Data)> AcknowledgeAsync(ILibreNmsClient writer, AcknowledgeProposal proposal, CancellationToken cancellationToken)
    {
        var alerts = new ApprovedAlertsApi(writer.Alerts, proposal.Waiting);
        try
        {
            // It may have been minutes since the question was written.
            var open = await OpenAsync(alerts, proposal.Alert, cancellationToken).ConfigureAwait(false);
            if (open.All(a => !proposal.Waiting.Contains(a.Id)))
            {
                throw new ToolException("Nothing was acknowledged. The alert has cleared since, or the user LIBRENMS_WRITE_TOKEN belongs to can't see it.");
            }

            if (!proposal.SingleFault && open.Any(a => a.State != AlertState.Acknowledged && !proposal.Waiting.Contains(a.Id)))
            {
                throw new ToolException("Nothing was acknowledged. More faults have joined this alert since the person was asked, and LibreNMS would acknowledge those as well. Call this again to ask about them all.");
            }

            // The rule with the ordinary token: one that may acknowledge needn't be able to read rules.
            var actions = new AlertActions(alerts, reader.Rules);
            var result = proposal.SingleFault
                ? await actions.AcknowledgeFaultAsync(proposal.Alert, proposal.Note, untilClear: true, cancellationToken).ConfigureAwait(false)
                : await actions.AcknowledgeGroupAsync(new AlertGroupKey(proposal.Alert.DeviceId, proposal.Alert.RuleId), proposal.Note, untilClear: true, cancellationToken).ConfigureAwait(false);
            return Describe(proposal, result, alerts);
        }
        catch (LibreNmsApiException ex)
        {
            // As a ToolException, because this token being refused says nothing about the one the other tools use.
            throw alerts.Sent
                ? new ToolException("The acknowledgement was sent, but LibreNMS couldn't be read afterwards to see what it did. Check active_alerts.")
                : Failed(ex);
        }
    }

    private static (string Summary, AcknowledgeAlertData Data) Describe(AcknowledgeProposal proposal, AlertActionResult result, ApprovedAlertsApi alerts)
    {
        if (result.RefusedScope is not null)
        {
            throw new ToolException("Nothing was acknowledged. LibreNMS would now acknowledge more than the one fault the person was asked about. Call this again to ask about them all.");
        }

        if (result.Changed.Count == 0 && result.Unchanged.Count > 0)
        {
            throw alerts.Failure is { } failure ? Failed(failure) : new ToolException("Nothing was acknowledged. LibreNMS answered, but the alert is still active.");
        }

        var data = proposal.Data with
        {
            Outcome = result.Unchanged.Count > 0 ? "partly_acknowledged" : result.Changed.Count > 0 ? "acknowledged" : result.Gone.Count > 0 ? "cleared" : "already_acknowledged",
            Acknowledged = result.Changed.Count,
            NotAcknowledged = result.Unchanged.Count,
            NoLongerOpen = result.Gone.Count,
        };
        var parts = new List<string>();
        void Add(int count, string what)
        {
            if (count > 0)
            {
                parts.Add($"{count} {what}");
            }
        }

        Add(result.Changed.Count, "acknowledged");
        Add(result.Unchanged.Count, "still active");
        Add(result.Gone.Count, "no longer open");
        return (parts.Count == 0 ? "Someone else acknowledged it first." : $"The person approved it. Read back from LibreNMS: {string.Join(", ", parts)}.", data);
    }

    private static ToolException Failed(LibreNmsApiException ex)
    {
        const string nothing = "Nothing was acknowledged. ";
        if (ex.IsAuthenticationFailure)
        {
            return new(nothing + "LibreNMS refused the token for acknowledging. Whoever runs this server should check LIBRENMS_WRITE_TOKEN.");
        }

        if (ex.IsAdminOnlyInApi)
        {
            return new(nothing + "Before 26.10, LibreNMS lets only an administrator acknowledge through its API, and the user LIBRENMS_WRITE_TOKEN belongs to isn't one.");
        }

        if (ex.IsPermissionDenied)
        {
            return new(nothing + "The LibreNMS user LIBRENMS_WRITE_TOKEN belongs to isn't allowed to acknowledge this alert.");
        }

        var error = ToolErrors.Describe(ex)!;
        return new(nothing + error.Message, error.ServerMessage is { } server ? new { server_message = server } : null);
    }

    private static async Task<IReadOnlyList<Alert>> OpenAsync(IAlertsApi alerts, Alert alert, CancellationToken cancellationToken)
        => (await alerts.ListAsync(new AlertQuery { RuleId = alert.RuleId, States = AlertQuery.Open.States }, cancellationToken).ConfigureAwait(false))
            .Where(a => a.DeviceId == alert.DeviceId && a.RuleId == alert.RuleId && a.State != AlertState.Recovered)
            .ToList();

    /// <summary>
    /// The question, in lines whose wording is ours: whatever came from the
    /// network or the assistant is quoted, on one line, and cut short.
    /// </summary>
    private static string Question(AcknowledgeAlertData data)
    {
        var text = new StringBuilder("Acknowledge this alert in LibreNMS?\n\n");
        text.Append(CultureInfo.InvariantCulture, $"Device: {Quoted(data.Hostname)} (LibreNMS device {data.DeviceId})\n");
        text.Append(CultureInfo.InvariantCulture, $"Alert: {Quoted(data.Rule)}, {data.Severity} (ID {data.AlertId})\n");

        var names = data.Faults.Where(f => f.Entity is not null).Select(f => Quoted(f.Entity)).ToList();
        var listed = names.Count == 0 ? string.Empty : ": " + string.Join(", ", names) + (data.ToAcknowledge > names.Count ? $" and {data.ToAcknowledge - names.Count} more" : string.Empty);
        text.Append(data.ToAcknowledge == 1 ? "Covers: 1 fault" : $"Covers: all {data.ToAcknowledge} active faults of this rule on this device").Append(listed).Append('\n');
        if (data.AlreadyAcknowledged > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"Already acknowledged: {data.AlreadyAcknowledged} more, which LibreNMS may add the note to\n");
        }

        if (data.OtherFaults > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"Not covered: {data.OtherFaults} other open {(data.OtherFaults == 1 ? "fault" : "faults")} of this rule on this device\n");
        }

        // Its quotes are escaped, not replaced as a device's are: this is what will be saved.
        text.Append(data.Note is null ? "Note: none\n" : $"Note: {Quoted(data.Note.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal))}\n");
        return text.Append("\nIt stays acknowledged until the alert clears.").ToString();
    }

    private static string Quoted(string? text) => text is null ? "unknown" : $"\"{text}\"";

    /// <summary>Text from the network as it's shown to a person: secrets out, on one line, with nothing that hides or reorders the rest.</summary>
    private string? Line(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = string.Concat(redactor.Redact(text).EnumerateRunes().Select(c => IsHidden(c) ? " " : c.Value == '"' ? "'" : c.ToString())).Trim();
        if (line.Length <= MaxName)
        {
            return line;
        }

        return line[..(char.IsHighSurrogate(line[MaxName - 1]) ? MaxName - 1 : MaxName)] + ToolResult.Ellipsis;
    }

    /// <summary>Line breaks, controls, and the marks that reorder text. Not the joiner that emoji are made with. By
    /// rune, as some invisible characters are two chars that each look harmless.</summary>
    private static bool IsHidden(Rune c) => c.Value != '\u200d' && Rune.GetUnicodeCategory(c)
        is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}
