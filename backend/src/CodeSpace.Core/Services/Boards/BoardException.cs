using CodeSpace.Messages.Failures;

namespace CodeSpace.Core.Services.Boards;

public sealed class BoardException : Exception, IFailure
{
    private readonly string? _code;

    public BoardException(FailureKind kind, string code, string message) : base(message)
    {
        Kind = kind;
        _code = code;
    }

    public FailureKind Kind { get; }
    public string Code => _code ?? FailureCodes.InvalidRequest;

    public static BoardException NotFound(string message) =>
        new(FailureKind.NotFound, FailureCodes.NotFound, message);

    public static BoardException Invalid(string message) =>
        new(FailureKind.Invalid, FailureCodes.InvalidRequest, message);

    public static BoardException Duplicate(string message) =>
        new(FailureKind.Conflict, FailureCodes.DuplicateResource, message);

    public static BoardException Conflict(string message) =>
        new(FailureKind.Conflict, FailureCodes.InvalidRequest, message);
}
