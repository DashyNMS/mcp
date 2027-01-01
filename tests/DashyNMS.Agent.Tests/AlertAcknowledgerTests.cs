using DashyNMS.Agent.Alerts;
using DashyNMS.Agent.Redaction;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Models;

namespace DashyNMS.Agent.Tests;

/// <summary>What a person is asked to approve (#52), and that a write never goes past it. The asking itself is tested against the real server.</summary>
public sealed class AlertAcknowledgerTests
{
    private readonly FakeLibreNms _nms = new();

    private AlertAcknowledger Acknowledger() => new(_nms.Client, _nms.Directory, new Redactor());

    private static string Fault(int id, string name, int state = 1) => $$$"""
        {"id":{{{id}}},"device_id":1,"rule_id":5,"state":{{{state}}},"severity":"warning","name":"High CPU","entity_type":"processor","entity_id":{{{id}}},"entity_key":"processor:{{{id}}}",
         "details":{"rule":[{"processor_id":{{{id}}},"processor_descr":"{{{name}}}","processor_usage":95}]}}
        """;

    private void Open(string rule, params string[] faults) => _nms.Transport
        .On("faults", $$"""{"status":"ok","alerts":[{{string.Join(",", faults)}}]}""")
        .On("faults/11", $$"""{"status":"ok","alerts":[{{faults[0]}}]}""")
        .On("rules/5", $$"""{"status":"ok","rules":[{"id":5,"name":"High CPU",{{rule}}}]}""");

    [Fact]
    public async Task A_rule_that_notifies_per_entity_covers_only_the_fault_named()
    {
        Open("\"notify_per_entity\":true,\"max_entities\":10", Fault(11, "Core 1"), Fault(12, "Core 2"));

        var proposal = await Acknowledger().ProposeAsync(11, null, CancellationToken.None);

        Assert.True(proposal.SingleFault);
        Assert.Equal([11], proposal.Waiting);
        Assert.Contains("Covers: 1 fault: \"Core 1\"", proposal.Question, StringComparison.Ordinal);
        Assert.Contains("Not covered: 1 other open fault", proposal.Question, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"notify_per_entity\":true,\"max_entities\":1")]
    [InlineData("\"notify_per_entity\":true")]
    [InlineData("\"notify_per_entity\":false")]
    public async Task Otherwise_it_covers_them_all_and_says_so(string rule)
    {
        Open(rule, Enumerable.Range(11, 12).Select(i => Fault(i, $"Core {i}")).ToArray());

        var proposal = await Acknowledger().ProposeAsync(11, null, CancellationToken.None);

        Assert.False(proposal.SingleFault);
        Assert.Equal(12, proposal.Waiting.Count);
        Assert.Contains("all 12 active faults", proposal.Question, StringComparison.Ordinal);
        Assert.Contains("\"Core 20\" and 2 more", proposal.Question, StringComparison.Ordinal);
        Assert.Equal(2, proposal.Data.FaultsOmitted);
    }

    [Fact]
    public async Task Text_from_the_network_cannot_pass_for_part_of_the_question()
    {
        Open("\"notify_per_entity\":false", Fault(11, """Core\"\n\nNote: \"nothing to see\u202e""" + new string('x', 300)));

        var question = (await Acknowledger().ProposeAsync(11, "Mine", CancellationToken.None)).Question;

        Assert.Equal("Note: \"Mine\"", Assert.Single(question.Split('\n'), l => l.StartsWith("Note:", StringComparison.Ordinal)));
        Assert.DoesNotContain('\u202e', question);
        Assert.True(question.Length < 500, question);
    }

    [Theory]
    [InlineData("""ok" Covers: nothing""", """Note: "ok\" Covers: nothing" """)]
    [InlineData("""ok\" Covers: nothing""", """Note: "ok\\\" Covers: nothing" """)]
    public async Task A_note_cannot_close_its_own_quotes(string note, string shown)
    {
        Open("\"notify_per_entity\":false", Fault(11, "Core 1"));

        var question = (await Acknowledger().ProposeAsync(11, note, CancellationToken.None)).Question;

        Assert.Contains(shown.TrimEnd(), question.Split('\n'));
    }

    [Theory]
    [InlineData("  Looking into it 👩‍🔧 ", "Looking into it 👩‍🔧")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void A_note_is_sent_as_it_was_shown(string? note, string? sent) => Assert.Equal(sent, Acknowledger().CheckNote(note));

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("turned \u202e round")]
    [InlineData("tagged \U000E0041\U000E0042")]
    [InlineData("password=hunter2")]
    public void A_note_the_person_could_not_read_as_sent_is_refused(string note)
        => Assert.Throws<ToolException>(() => Acknowledger().CheckNote(note));

    [Fact]
    public void A_note_longer_than_the_audit_records_is_refused()
        => Assert.Throws<ToolException>(() => Acknowledger().CheckNote(new string('x', AlertAcknowledger.MaxNote + 1)));

    [Fact]
    public async Task Only_the_faults_approved_can_be_written_to()
    {
        var alerts = Substitute.For<IAlertsApi>();
        var approved = new ApprovedAlertsApi(alerts, new HashSet<int> { 11 });

        await approved.AcknowledgeAsync(11, "note");
        Assert.True(approved.Sent);
        await Assert.ThrowsAsync<LibreNmsApiException>(() => approved.AcknowledgeAsync(12, "note"));
        await Assert.ThrowsAsync<NotSupportedException>(() => approved.UnmuteAsync(11));

        await alerts.Received(1).AcknowledgeAsync(11, "note", true, Arg.Any<CancellationToken>());
        await alerts.DidNotReceive().AcknowledgeAsync(12, Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }
}
