using DashyNMS.Agent.Approvals;
using Microsoft.Extensions.Time.Testing;

namespace DashyNMS.Agent.Tests;

/// <summary>How long a question waits for its answer (#52). What an answer can do is tested against the real server.</summary>
public sealed class PendingApprovalsTests
{
    [Fact]
    public void An_approval_expires_and_only_so_many_wait()
    {
        var time = new FakeTimeProvider();
        var pending = new PendingApprovals(time);
        var old = pending.Add("alice", "a");
        Assert.Null(pending.Take<string>(old, null));
        Assert.False(pending.IsFirstAnswer(old, null));
        time.Advance(PendingApprovals.Lifetime);
        Assert.False(pending.IsFirstAnswer(old, "alice"));
        Assert.Null(pending.Take<string>(old, "alice"));

        var another = pending.Add("bob", "d");
        var first = pending.Add(null, "b");
        time.Advance(TimeSpan.FromSeconds(1));
        var rest = Enumerable.Range(0, 200).Select(_ => pending.Add(null, "c")).ToList();
        Assert.Null(pending.Take<string>(first, null));
        Assert.Equal("d", pending.Take<string>(another, "bob"));
        Assert.All(rest, r => Assert.Equal("c", pending.Take<string>(r, null)));
        Assert.All(rest, r => Assert.Null(pending.Take<string>(r, null)));
    }

    [Fact]
    public void An_answer_passes_the_rate_limit_once_even_if_it_is_never_used_up()
    {
        var pending = new PendingApprovals(new FakeTimeProvider());
        var reference = pending.Add("alice", "a");

        Assert.True(pending.IsFirstAnswer(reference, "alice"));
        Assert.False(pending.IsFirstAnswer(reference, "alice"));
        Assert.Equal("a", pending.Take<string>(reference, "alice"));
    }
}
