namespace CodeSpace.Messages.Enums;

/// <summary>
/// Fixed 4-column status of an AI Board card. All writes flow through <c>BoardCardStateMachine</c>.
/// </summary>
public enum BoardCardStatus
{
    PendingDispatch = 0,
    InProgress = 1,
    PendingReview = 2,
    Done = 3,
}

/// <summary>
/// Determines whether an agent's "delivered" report completes the card immediately or moves it to PendingReview.
/// Configured at Board level (default) and optionally overridden at card creation; never decided by AI/Agent.
/// </summary>
public enum BoardCompletionPolicy
{
    OnDelivery = 0,
    ExternalConfirm = 1,
}

/// <summary>Lifecycle of a card execution lease held by a local CodeSpace plugin agent.</summary>
public enum BoardLeaseStatus
{
    Active = 0,
    Delivered = 1,
    Released = 2,
    Revoked = 3,
    Expired = 4,
}

/// <summary>Which kind of actor recorded a timeline event on a board card.</summary>
public enum BoardEventActorType
{
    User = 0,
    Agent = 1,
    Workflow = 2,
    System = 3,
}

/// <summary>Dispatch scope declared by a local plugin agent when claiming a card.</summary>
public enum BoardDispatchScope
{
    /// <summary>Default on personal machines: only claim cards explicitly assigned to the signed-in owner (or directly to this agent).</summary>
    OwnerAssignedOnly = 0,

    /// <summary>Also allow claiming unassigned cards in the team pool whose labels match.</summary>
    TeamPool = 1,
}

/// <summary>Target condition for <c>board.wait_card</c>.</summary>
public enum BoardCardWaitCondition
{
    /// <summary>Wake once the card has been delivered (PendingReview or Done, or delivered_at set).</summary>
    Delivered = 0,

    /// <summary>Wake when the card reaches PendingReview (or Done if it completed directly).</summary>
    PendingReview = 1,

    /// <summary>Wake only when the card reaches Done.</summary>
    Done = 2,
}
