namespace CodeSpace.Messages.Dtos.Providers;

/// <summary>
/// Live comparison between a target (base) branch and a source (head) branch on a remote repository.
/// Used as a preflight gate before creating pull/merge requests to reject missing branches or empty diffs.
/// </summary>
public sealed record RemoteBranchComparison
{
    public bool SourceBranchExists { get; init; }
    public bool TargetBranchExists { get; init; }
    public int AheadBy { get; init; }
    public int? ChangedFilesCount { get; init; }
}
