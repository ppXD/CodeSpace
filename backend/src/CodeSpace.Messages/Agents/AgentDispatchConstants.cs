namespace CodeSpace.Messages.Agents;

public static class AgentDispatchSourceKinds
{
    public const string BoardCard = nameof(BoardCard);
    public const string Trial = nameof(Trial);
}

public static class AgentDispatchStates
{
    public const string Queued = nameof(Queued);
    public const string Leased = nameof(Leased);
    public const string StartGranted = nameof(StartGranted);
    public const string Started = nameof(Started);
    public const string Uncertain = nameof(Uncertain);
    public const string Settled = nameof(Settled);
}

public static class AgentDispatchEventKinds
{
    public const string Claimed = nameof(Claimed);
    public const string StartGranted = nameof(StartGranted);
    public const string RunStarted = nameof(RunStarted);
    public const string ProgressReported = nameof(ProgressReported);
    public const string MarkedUncertain = nameof(MarkedUncertain);
    public const string ReleasedBeforeStart = nameof(ReleasedBeforeStart);
    public const string Delivered = nameof(Delivered);
    public const string Failed = nameof(Failed);
    public const string Cancelled = nameof(Cancelled);
    public const string ForceReleased = nameof(ForceReleased);
}

public static class AgentClaimModes
{
    public const string Auto = nameof(Auto);
    public const string Manual = nameof(Manual);
}
