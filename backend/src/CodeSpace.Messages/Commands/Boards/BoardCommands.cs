using System.Text.Json.Serialization;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Authorization;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using CodeSpace.Messages.Mediation;
using MediatR;

namespace CodeSpace.Messages.Commands.Boards;

// ── Groups ─────────────────────────────────────────────────────────────────────

public sealed record CreateBoardGroupCommand : ICommand<BoardGroupSummary>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public required string Name { get; init; }
    public string? Description { get; init; }
    public int SortOrder { get; init; }
}

public sealed record UpdateBoardGroupCommand : ICommand<BoardGroupSummary>, IRequireTeamPermission
{
    private string? _name;
    private bool _nameAssigned;
    private bool? _nameProvided;
    private string? _description;
    private bool _descriptionAssigned;
    private bool? _descriptionProvided;

    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid GroupId { get; init; }
    public string? Name
    {
        get => _name;
        init
        {
            _name = value;
            _nameAssigned = true;
        }
    }
    [JsonIgnore]
    public bool NameProvided
    {
        get => _nameProvided ?? _nameAssigned;
        init => _nameProvided = value;
    }
    public string? Description
    {
        get => _description;
        init
        {
            _description = value;
            _descriptionAssigned = true;
        }
    }
    [JsonIgnore]
    public bool DescriptionProvided
    {
        get => _descriptionProvided ?? _descriptionAssigned;
        init => _descriptionProvided = value;
    }
    public int? SortOrder { get; init; }
}

public sealed record DeleteBoardGroupCommand : ICommand<Unit>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public required Guid GroupId { get; init; }
}

// ── Boards ─────────────────────────────────────────────────────────────────────

public sealed record CreateBoardCommand : ICommand<BoardSummary>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid GroupId { get; init; }
    public Guid? ProjectId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public BoardCompletionPolicy DefaultCompletionPolicy { get; init; } = BoardCompletionPolicy.ExternalConfirm;
    public int DefaultLeaseTtlSeconds { get; init; } = 1800;
    public int? SortOrder { get; init; }
}

public sealed record UpdateBoardCommand : ICommand<BoardSummary>, IRequireTeamPermission
{
    private string? _name;
    private bool _nameAssigned;
    private bool? _nameProvided;
    private string? _description;
    private bool _descriptionAssigned;
    private bool? _descriptionProvided;
    private Guid? _projectId;
    private bool _projectAssigned;
    private bool? _projectProvided;

    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid BoardId { get; init; }
    public Guid? ProjectId
    {
        get => _projectId;
        init
        {
            _projectId = value;
            _projectAssigned = true;
        }
    }
    [JsonIgnore]
    public bool ProjectIdProvided
    {
        get => _projectProvided ?? _projectAssigned;
        init => _projectProvided = value;
    }
    public string? Name
    {
        get => _name;
        init
        {
            _name = value;
            _nameAssigned = true;
        }
    }
    [JsonIgnore]
    public bool NameProvided
    {
        get => _nameProvided ?? _nameAssigned;
        init => _nameProvided = value;
    }
    public string? Description
    {
        get => _description;
        init
        {
            _description = value;
            _descriptionAssigned = true;
        }
    }
    [JsonIgnore]
    public bool DescriptionProvided
    {
        get => _descriptionProvided ?? _descriptionAssigned;
        init => _descriptionProvided = value;
    }
    public BoardCompletionPolicy? DefaultCompletionPolicy { get; init; }
    public int? DefaultLeaseTtlSeconds { get; init; }
    public int? SortOrder { get; init; }
}

public sealed record DeleteBoardCommand : ICommand<Unit>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public required Guid BoardId { get; init; }
}

public sealed record ReorderBoardsCommand : ICommand<IReadOnlyList<BoardSummary>>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid GroupId { get; init; }
    public required IReadOnlyList<Guid> BoardIds { get; init; }
    /// <summary>
    /// Optional optimistic-concurrency precondition: the board ID order the caller observed before
    /// reordering. When provided, the server returns 409 Conflict if the group's live order changed.
    /// </summary>
    public IReadOnlyList<Guid>? ExpectedBoardIds { get; init; }
}

// ── Cards ──────────────────────────────────────────────────────────────────────

public sealed record CreateBoardCardCommand : ICommand<BoardCardDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid BoardId { get; init; }
    public required string Title { get; init; }
    public string? DescriptionMd { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }
    public BoardCompletionPolicy? CompletionPolicyOverride { get; init; }
    public Guid? ProjectId { get; init; }
    public Guid? RepositoryId { get; init; }
    public Guid? AssigneeUserId { get; init; }
}

public sealed record CreateAndDispatchBoardCardDispatchInput
{
    public required string TargetMode { get; init; }
    public Guid? TargetUserId { get; init; }
    public Guid? TargetAgentInstanceId { get; init; }
    public Guid? TargetAgentPoolId { get; init; }
    public BoardDispatchSelector? DispatchSelector { get; init; }
    public Guid? AgentDefinitionId { get; init; }
    public Guid? ExecutionRequestId { get; init; }
    public DateTimeOffset? DispatchDeadlineAt { get; init; }
    public int? DispatchTimeoutSeconds { get; init; }
    public string? CommitSha { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public string? Harness { get; init; }
    public string? Model { get; init; }
}

public sealed record CreateAndDispatchBoardCardCommand : ICommand<CreateAndDispatchBoardCardResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid BoardId { get; init; }
    public required string Title { get; init; }
    public string? DescriptionMd { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }
    public BoardCompletionPolicy? CompletionPolicyOverride { get; init; }
    public Guid? ProjectId { get; init; }
    public Guid? RepositoryId { get; init; }
    public Guid? AssigneeUserId { get; init; }
    public required CreateAndDispatchBoardCardDispatchInput Dispatch { get; init; }
}

public sealed record UpdateBoardCardCommand : ICommand<BoardCardDto>, IRequireTeamPermission
{
    private Guid? _projectId;
    private bool _projectAssigned;
    private bool? _projectProvided;
    private Guid? _repositoryId;
    private bool _repositoryAssigned;
    private bool? _repositoryProvided;
    private string? _prUrl;
    private bool _prUrlAssigned;
    private bool? _prUrlProvided;

    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid CardId { get; init; }
    public string? Title { get; init; }
    public string? DescriptionMd { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }

    public Guid? ProjectId
    {
        get => _projectId;
        init
        {
            _projectId = value;
            _projectAssigned = true;
        }
    }

    [JsonIgnore]
    public bool ProjectIdProvided
    {
        get => _projectProvided ?? _projectAssigned;
        init => _projectProvided = value;
    }

    public Guid? RepositoryId
    {
        get => _repositoryId;
        init
        {
            _repositoryId = value;
            _repositoryAssigned = true;
        }
    }

    [JsonIgnore]
    public bool RepositoryIdProvided
    {
        get => _repositoryProvided ?? _repositoryAssigned;
        init => _repositoryProvided = value;
    }

    public string? PrUrl
    {
        get => _prUrl;
        init
        {
            _prUrl = value;
            _prUrlAssigned = true;
        }
    }

    [JsonIgnore]
    public bool PrUrlProvided
    {
        get => _prUrlProvided ?? _prUrlAssigned;
        init => _prUrlProvided = value;
    }
}

public sealed record ArchiveBoardCardCommand : ICommand<BoardCardDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid CardId { get; init; }
    public string? Reason { get; init; }
}

public sealed record ConfirmBoardCardReviewCommand : ICommand<ConfirmBoardCardReviewResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid CardId { get; init; }
    public long ExpectedAssignmentRevision { get; init; }
    public DateTimeOffset? ExpectedDeliveredAt { get; init; }
    public string? Reason { get; init; }
}

public sealed record ReturnBoardCardReviewCommand : ICommand<ReturnBoardCardReviewResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid CardId { get; init; }
    public long ExpectedAssignmentRevision { get; init; }
    public DateTimeOffset? ExpectedDeliveredAt { get; init; }
    public required string Reason { get; init; }
}

// ── Dispatch / Leases (Local Plugin) ───────────────────────────────────────────

public sealed record ClaimBoardCardLeaseCommand : ICommand<ClaimBoardCardLeaseResult?>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public required string ClientInstanceId { get; init; }
    public string? AgentName { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }
    public BoardDispatchScope Scope { get; init; } = BoardDispatchScope.OwnerAssignedOnly;
    public IReadOnlyList<Guid>? BoardIds { get; init; }
    public int? LeaseTtlSeconds { get; init; }
}

public sealed record HeartbeatBoardCardLeaseCommand : ICommand<BoardCardLeaseDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid LeaseId { get; init; }
    public required string LeaseToken { get; init; }
    public int? ExtendTtlSeconds { get; init; }
}

public sealed record ReleaseBoardCardLeaseCommand : ICommand<BoardCardDto>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid LeaseId { get; init; }
    public required string LeaseToken { get; init; }
    public string? Reason { get; init; }
}

public sealed record DeliverBoardCardLeaseCommand : ICommand<DeliverBoardCardLeaseResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid LeaseId { get; init; }
    public required string LeaseToken { get; init; }
    public required string Summary { get; init; }
    public string? PrUrl { get; init; }
}

public sealed record ReportBoardCardProgressCommand : ICommand<ReportBoardCardProgressResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid LeaseId { get; init; }
    public required string LeaseToken { get; init; }
    public required string MessageMd { get; init; }
    public string? Phase { get; init; }
    public int? Percent { get; init; }
    public int? ExtendTtlSeconds { get; init; }
}

// ── WP5 Dispatch Entry ─────────────────────────────────────────────────────────

public sealed record DispatchBoardCardCommand : ICommand<DispatchBoardCardResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid CardId { get; init; }
    public required string TargetMode { get; init; }
    public Guid? TargetUserId { get; init; }
    public Guid? TargetAgentInstanceId { get; init; }
    public Guid? TargetAgentPoolId { get; init; }
    public BoardDispatchSelector? DispatchSelector { get; init; }
    public Guid? AgentDefinitionId { get; init; }
    public Guid? ExecutionRequestId { get; init; }
    public DateTimeOffset? DispatchDeadlineAt { get; init; }
    public int? DispatchTimeoutSeconds { get; init; }
    public string? CommitSha { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public string? Harness { get; init; }
    public string? Model { get; init; }
}

public sealed record CloseBoardCardDispatchCommand : ICommand<CloseBoardCardDispatchResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid CardId { get; init; }
    public Guid? ExecutionRequestId { get; init; }
    public required string Reason { get; init; }
    public bool ReturnToPending { get; init; } = true;
}

public sealed record OpenBoardCardPullRequestResult
{
    public required string PrUrl { get; init; }
    public required int Number { get; init; }
    public required string TargetBranch { get; init; }
    public required string SourceBranch { get; init; }
    public required bool Reused { get; init; }
}

public sealed record OpenBoardCardPullRequestCommand : ICommand<OpenBoardCardPullRequestResult>, IRequireTeamPermission
{
    public string RequiredPermission => TeamPermissions.BoardsWrite;
    public Guid CardId { get; init; }
    public string? SourceBranch { get; init; }
    public string? TargetBranch { get; init; }
    public string? Title { get; init; }
    public string? Body { get; init; }
    public bool? Draft { get; init; }
}
