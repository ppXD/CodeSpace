using CodeSpace.Messages.Failures;

namespace CodeSpace.Messages.Dtos.AgentInstances;

public static class AgentInstanceErrorCodes
{
    public const string VersionConflict = FailureCodes.AgentInstanceVersionConflict;
    public const string StateConflict = FailureCodes.AgentInstanceStateConflict;
    public const string TrialRequestExpired = FailureCodes.AgentInstanceTrialRequestExpired;

    public static FailureKind KindFor(string code) => code switch
    {
        FailureCodes.InvalidRequest => FailureKind.Invalid,
        FailureCodes.Unauthorized => FailureKind.Unauthenticated,
        FailureCodes.Forbidden => FailureKind.Forbidden,
        FailureCodes.NotFound => FailureKind.NotFound,
        VersionConflict or StateConflict or TrialRequestExpired => FailureKind.Conflict,
        _ => throw new ArgumentOutOfRangeException(nameof(code))
    };
}
