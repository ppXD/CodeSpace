using CodeSpace.Core.DependencyInjection;
using CodeSpace.Messages.Commands.Boards;

namespace CodeSpace.Core.Services.Boards;

public sealed record OpenBoardCardPullRequestInput
{
    public required Guid TeamId { get; init; }
    public required Guid CardId { get; init; }
    public required string SourceBranch { get; init; }
    public string? TargetBranch { get; init; }
    public required string Title { get; init; }
    public string? Body { get; init; }
    public bool? Draft { get; init; }
    public Guid? ActorUserId { get; init; }
    public required string ActorLabel { get; init; }
}

public interface IBoardPullRequestService : IScopedDependency
{
    Task<OpenBoardCardPullRequestResult> OpenForCardAsync(
        OpenBoardCardPullRequestInput input,
        CancellationToken cancellationToken);
}
