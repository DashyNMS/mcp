using System.Security.Cryptography;

namespace DashyNMS.Agent.Approvals;

/// <summary>
/// The changes people have been asked about and haven't answered yet (#52).
/// </summary>
/// <remarks>
/// A client carries the answer back in a call of its own, with the reference it
/// was given. What was asked is kept here rather than in that reference, so
/// what's done is what the person was shown whatever the call says. Each one is
/// good for a single answer, from the client that was asked, for a few minutes:
/// an old approval must not acknowledge the alert again after someone has
/// returned it to active.
/// </remarks>
public sealed class PendingApprovals(TimeProvider time)
{
    /// <summary>Long enough to read the question and look at the alert, short enough that it's still the same alert.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>Questions nobody answers mustn't add up. Past this a client's own oldest is forgotten, never another's.</summary>
    internal const int MaxPending = 200;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, (string? Client, object Proposal, long Asked)> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _answered = new(StringComparer.Ordinal);

    /// <summary>Remembers what a client is about to ask, and returns the reference its answer has to carry.</summary>
    /// <param name="client">The label of the caller's token, or null over stdio, which has one client.</param>
    public string Add(string? client, object proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var reference = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        lock (_sync)
        {
            foreach (var old in _pending.Where(p => IsExpired(p.Value.Asked)).Select(p => p.Key).ToList())
            {
                Forget(old);
            }

            var own = _pending.Where(p => string.Equals(p.Value.Client, client, StringComparison.Ordinal)).ToList();
            if (own.Count >= MaxPending)
            {
                Forget(own.MinBy(p => p.Value.Asked).Key);
            }

            _pending[reference] = (client, proposal, time.GetTimestamp());
        }

        return reference;
    }

    /// <summary>
    /// Whether a call with this reference brings the answer to a question this
    /// client was asked. True once: a call that never gets as far as using the
    /// reference up mustn't be able to pass as the answer again and again.
    /// </summary>
    public bool IsFirstAnswer(string? reference, string? client)
    {
        lock (_sync)
        {
            return Find(reference, client) is not null && _answered.Add(reference!);
        }
    }

    /// <summary>What was asked, once only: null when it was already answered, has expired or was another client's.</summary>
    public T? Take<T>(string? reference, string? client)
        where T : class
    {
        lock (_sync)
        {
            if (Find(reference, client) is not T proposal)
            {
                return null;
            }

            Forget(reference!);
            return proposal;
        }
    }

    private void Forget(string reference)
    {
        _pending.Remove(reference);
        _answered.Remove(reference);
    }

    private object? Find(string? reference, string? client)
        => reference is not null && _pending.TryGetValue(reference, out var asked)
            && string.Equals(asked.Client, client, StringComparison.Ordinal) && !IsExpired(asked.Asked)
            ? asked.Proposal
            : null;

    private bool IsExpired(long asked) => time.GetElapsedTime(asked) >= Lifetime;
}
