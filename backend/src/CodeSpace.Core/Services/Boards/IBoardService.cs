using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Boards;

public sealed record CreateBoardGroupInput
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public int SortOrder { get; init; }
}

public sealed record UpdateBoardGroupInput
{
    private string? _name;
    private bool _nameAssigned;
    private bool? _nameProvided;
    private string? _description;
    private bool _descriptionAssigned;
    private bool? _descriptionProvided;

    public string? Name
    {
        get => _name;
        init
        {
            _name = value;
            _nameAssigned = true;
        }
    }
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
    public bool DescriptionProvided
    {
        get => _descriptionProvided ?? _descriptionAssigned;
        init => _descriptionProvided = value;
    }
    public int? SortOrder { get; init; }
}

public sealed record CreateBoardInput
{
    public required Guid GroupId { get; init; }
    public Guid? ProjectId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public BoardCompletionPolicy DefaultCompletionPolicy { get; init; } = BoardCompletionPolicy.ExternalConfirm;
    public int DefaultLeaseTtlSeconds { get; init; } = 1800;
    public int? SortOrder { get; init; }
}

public sealed record UpdateBoardInput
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

    public Guid? ProjectId
    {
        get => _projectId;
        init
        {
            _projectId = value;
            _projectAssigned = true;
        }
    }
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
    public bool DescriptionProvided
    {
        get => _descriptionProvided ?? _descriptionAssigned;
        init => _descriptionProvided = value;
    }
    public BoardCompletionPolicy? DefaultCompletionPolicy { get; init; }
    public int? DefaultLeaseTtlSeconds { get; init; }
    public int? SortOrder { get; init; }
}

public sealed record CreateBoardCardInput
{
    public required Guid BoardId { get; init; }
    public required string Title { get; init; }
    public string? DescriptionMd { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }

    /// <summary><c>by_label</c> (default when multiple labels are passed) or <c>single</c>.</summary>
    public string SplitMode { get; init; } = "by_label";

    /// <summary>Optional per-card override of the board's default completion policy. Null inherits the board default.</summary>
    public BoardCompletionPolicy? CompletionPolicyOverride { get; init; }

    public string? SourceType { get; init; }
    public string? SourceId { get; init; }
    public string? SourceUrl { get; init; }
    public Guid? ProjectId { get; init; }
    public Guid? RepositoryId { get; init; }
    public string? PrUrl { get; init; }
    public Guid? AssigneeUserId { get; init; }
}

public sealed record UpdateBoardCardInput
{
    public string? Title { get; init; }
    public string? DescriptionMd { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }
    public Guid? ProjectId { get; init; }
    public Guid? RepositoryId { get; init; }
    public string? PrUrl { get; init; }
    public bool ClearProject { get; init; }
    public bool ClearRepository { get; init; }
    public bool ClearPrUrl { get; init; }
}

public sealed record ListBoardCardsFilter
{
    public Guid? BoardId { get; init; }
    public Guid? GroupId { get; init; }
    public BoardCardStatus? Status { get; init; }
    public string? SourceId { get; init; }
    public string? PrUrl { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }
    public bool MatchAnyLabel { get; init; }
    public string? Search { get; init; }
    public bool IncludeArchived { get; init; }
    public string? Cursor { get; init; }
    public int? Limit { get; init; }
}

public sealed record BoardActor
{
    public required BoardEventActorType Type { get; init; }
    public Guid? Id { get; init; }
    public string? Name { get; init; }

    public static BoardActor User(Guid userId, string? name = null) => new() { Type = BoardEventActorType.User, Id = userId, Name = name };
    public static BoardActor Workflow(Guid? runId = null, string? name = "Workflow") => new() { Type = BoardEventActorType.Workflow, Id = runId, Name = name };
    public static BoardActor Agent(string? name = null, Guid? ownerUserId = null) => new() { Type = BoardEventActorType.Agent, Id = ownerUserId, Name = name };
    public static BoardActor System(string name = "System") => new() { Type = BoardEventActorType.System, Name = name };
}

public sealed record BoardCardWaitEvaluation
{
    public required BoardCardDto Card { get; init; }
    public required IReadOnlyList<BoardCardWaitTransitionEvent> TransitionEvents { get; init; }
    public required bool BoardLive { get; init; }
    public DateTimeOffset? BoardDeletedAt { get; init; }
    public DateTimeOffset? GroupDeletedAt { get; init; }
    public DateTimeOffset? UnavailableAt { get; init; }
}

public interface IBoardService
{
    Task<IReadOnlyList<BoardGroupSummary>> ListGroupsAsync(Guid teamId, CancellationToken cancellationToken);
    Task<BoardGroupDetail?> GetGroupByRefAsync(Guid teamId, string idOrSlug, CancellationToken cancellationToken);
    Task<BoardGroupSummary> CreateGroupAsync(Guid teamId, CreateBoardGroupInput input, Guid actorUserId, CancellationToken cancellationToken);
    Task<BoardGroupSummary> UpdateGroupAsync(Guid teamId, Guid groupId, UpdateBoardGroupInput input, Guid actorUserId, CancellationToken cancellationToken);
    Task DeleteGroupAsync(Guid teamId, Guid groupId, Guid actorUserId, CancellationToken cancellationToken);

    Task<IReadOnlyList<BoardSummary>> ListBoardsAsync(Guid teamId, Guid? groupId, CancellationToken cancellationToken);
    Task<BoardSummary?> GetBoardAsync(Guid teamId, Guid boardId, CancellationToken cancellationToken);
    Task<BoardSummary> CreateBoardAsync(Guid teamId, CreateBoardInput input, Guid actorUserId, CancellationToken cancellationToken);
    Task<BoardSummary> UpdateBoardAsync(Guid teamId, Guid boardId, UpdateBoardInput input, Guid actorUserId, CancellationToken cancellationToken);
    Task<IReadOnlyList<BoardSummary>> ReorderBoardsAsync(Guid teamId, Guid groupId, IReadOnlyList<Guid> boardIds, Guid actorUserId, CancellationToken cancellationToken, IReadOnlyList<Guid>? expectedBoardIds = null);
    Task DeleteBoardAsync(Guid teamId, Guid boardId, Guid actorUserId, CancellationToken cancellationToken);

    Task<IReadOnlyList<BoardCardDto>> ListCardsAsync(Guid teamId, ListBoardCardsFilter filter, CancellationToken cancellationToken);
    Task<BoardCardPage> ListCardsPageAsync(Guid teamId, ListBoardCardsFilter filter, CancellationToken cancellationToken);
    Task<BoardCardDto?> GetCardAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken);
    Task<BoardCardDetailDto?> GetCardDetailAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken);
    Task<BoardCardWaitEvaluation?> GetCardForWaitEvaluationAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken);
    Task<CreateBoardCardResult> CreateCardAsync(Guid teamId, CreateBoardCardInput input, BoardActor actor, CancellationToken cancellationToken);
    Task<BoardCardDto> UpdateCardAsync(Guid teamId, Guid cardId, UpdateBoardCardInput input, BoardActor actor, CancellationToken cancellationToken);
    Task<BoardCardDto> AssignCardAsync(Guid teamId, Guid cardId, Guid? assigneeUserId, BoardActor actor, CancellationToken cancellationToken);
    Task<BoardCardEventDto> CommentCardAsync(Guid teamId, Guid cardId, string bodyMd, BoardActor actor, CancellationToken cancellationToken);
    Task<SetBoardCardStatusResult> SetCardStatusAsync(Guid teamId, Guid cardId, BoardCardStatus targetStatus, string? reason, BoardActor actor, CancellationToken cancellationToken);
    Task<SetBoardCardStatusResult> SetCardStatusAsync(Guid teamId, Guid cardId, BoardCardStatus targetStatus, string? reason, BoardActor actor, string? expectedPrUrl, CancellationToken cancellationToken);
    Task<ConfirmBoardCardReviewResult> ConfirmCardReviewAsync(Guid teamId, Guid cardId, long expectedAssignmentRevision, DateTimeOffset? expectedDeliveredAt, string? reason, BoardActor actor, CancellationToken cancellationToken);
    Task<ReturnBoardCardReviewResult> ReturnCardReviewAsync(Guid teamId, Guid cardId, long expectedAssignmentRevision, DateTimeOffset? expectedDeliveredAt, string reason, BoardActor actor, CancellationToken cancellationToken);
    Task<BoardCardDto> ArchiveCardAsync(Guid teamId, Guid cardId, string? reason, BoardActor actor, CancellationToken cancellationToken);
}
