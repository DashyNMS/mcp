namespace DashyNMS.Agent.Approvals;

/// <summary>What became of a call that needs a person's approval, for the host's audit trail (#52).</summary>
public static class ApprovalAnswer
{
    /// <summary>Where a tool leaves it among the call's items, before anything is written.</summary>
    public const string Item = "DashyNMS.Approval";

    /// <summary>The person approved it.</summary>
    public const string Approved = "approved";

    /// <summary>The person declined, closed the question, or sent it back without choosing to approve.</summary>
    public const string Refused = "refused";

    /// <summary>The client can't ask a person, so nobody was asked and nothing was done.</summary>
    public const string NotPossible = "not_possible";
}
