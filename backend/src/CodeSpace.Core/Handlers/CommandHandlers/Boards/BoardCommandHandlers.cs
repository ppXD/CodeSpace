using CodeSpace.Core.Services.Boards;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Messages.Commands.Boards;
using CodeSpace.Messages.Dtos.Boards;
using MediatR;

namespace CodeSpace.Core.Handlers.CommandHandlers.Boards;

public sealed class CreateBoardGroupCommandHandler : IRequestHandler<CreateBoardGroupCommand, BoardGroupSummary>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public CreateBoardGroupCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }
    public Task<BoardGroupSummary> Handle(CreateBoardGroupCommand request, CancellationToken ct) =>
        _service.CreateGroupAsync(_team.Id!.Value, new CreateBoardGroupInput { Name = request.Name, Description = request.Description, SortOrder = request.SortOrder }, _user.Id!.Value, ct);
}

public sealed class UpdateBoardGroupCommandHandler : IRequestHandler<UpdateBoardGroupCommand, BoardGroupSummary>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public UpdateBoardGroupCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }
    public Task<BoardGroupSummary> Handle(UpdateBoardGroupCommand request, CancellationToken ct) =>
        _service.UpdateGroupAsync(_team.Id!.Value, request.GroupId, new UpdateBoardGroupInput
        {
            Name = request.Name,
            NameProvided = request.NameProvided,
            Description = request.Description,
            DescriptionProvided = request.DescriptionProvided,
            SortOrder = request.SortOrder,
        }, _user.Id!.Value, ct);
}

public sealed class DeleteBoardGroupCommandHandler : IRequestHandler<DeleteBoardGroupCommand, Unit>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public DeleteBoardGroupCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }
    public async Task<Unit> Handle(DeleteBoardGroupCommand request, CancellationToken ct)
    {
        await _service.DeleteGroupAsync(_team.Id!.Value, request.GroupId, _user.Id!.Value, ct).ConfigureAwait(false);
        return Unit.Value;
    }
}

public sealed class CreateBoardCommandHandler : IRequestHandler<CreateBoardCommand, BoardSummary>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public CreateBoardCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }
    public Task<BoardSummary> Handle(CreateBoardCommand request, CancellationToken ct) =>
        _service.CreateBoardAsync(_team.Id!.Value, new CreateBoardInput
        {
            GroupId = request.GroupId,
            Name = request.Name,
            Description = request.Description,
            DefaultCompletionPolicy = request.DefaultCompletionPolicy,
            DefaultLeaseTtlSeconds = request.DefaultLeaseTtlSeconds,
            SortOrder = request.SortOrder,
        }, _user.Id!.Value, ct);
}

public sealed class UpdateBoardCommandHandler : IRequestHandler<UpdateBoardCommand, BoardSummary>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public UpdateBoardCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }
    public Task<BoardSummary> Handle(UpdateBoardCommand request, CancellationToken ct) =>
        _service.UpdateBoardAsync(_team.Id!.Value, request.BoardId, new UpdateBoardInput
        {
            Name = request.Name,
            NameProvided = request.NameProvided,
            Description = request.Description,
            DescriptionProvided = request.DescriptionProvided,
            DefaultCompletionPolicy = request.DefaultCompletionPolicy,
            DefaultLeaseTtlSeconds = request.DefaultLeaseTtlSeconds,
            SortOrder = request.SortOrder,
        }, _user.Id!.Value, ct);
}

public sealed class DeleteBoardCommandHandler : IRequestHandler<DeleteBoardCommand, Unit>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public DeleteBoardCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }
    public async Task<Unit> Handle(DeleteBoardCommand request, CancellationToken ct)
    {
        await _service.DeleteBoardAsync(_team.Id!.Value, request.BoardId, _user.Id!.Value, ct).ConfigureAwait(false);
        return Unit.Value;
    }
}

public sealed class ReorderBoardsCommandHandler : IRequestHandler<ReorderBoardsCommand, IReadOnlyList<BoardSummary>>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public ReorderBoardsCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }
    public Task<IReadOnlyList<BoardSummary>> Handle(ReorderBoardsCommand request, CancellationToken ct) =>
        _service.ReorderBoardsAsync(_team.Id!.Value, request.GroupId, request.BoardIds, _user.Id!.Value, ct, request.ExpectedBoardIds);
}

public sealed class CreateBoardCardCommandHandler : IRequestHandler<CreateBoardCardCommand, BoardCardDto>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public CreateBoardCardCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }
    public async Task<BoardCardDto> Handle(CreateBoardCardCommand request, CancellationToken ct)
    {
        var actor = BoardActor.User(_user.Id!.Value, string.IsNullOrWhiteSpace(_user.Name) ? null : _user.Name);
        var result = await _service.CreateCardAsync(_team.Id!.Value, new CreateBoardCardInput
        {
            BoardId = request.BoardId,
            Title = request.Title,
            DescriptionMd = request.DescriptionMd,
            Labels = request.Labels,
            SplitMode = "single",
            CompletionPolicyOverride = request.CompletionPolicyOverride,
            RepositoryId = request.RepositoryId,
            AssigneeUserId = request.AssigneeUserId,
        }, actor, ct).ConfigureAwait(false);
        return result.Card;
    }
}

public sealed class CreateAndDispatchBoardCardCommandHandler : IRequestHandler<CreateAndDispatchBoardCardCommand, CreateAndDispatchBoardCardResult>
{
    private readonly IBoardCardDispatchService _dispatch;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public CreateAndDispatchBoardCardCommandHandler(IBoardCardDispatchService dispatch, ICurrentTeam team, ICurrentUser user) { _dispatch = dispatch; _team = team; _user = user; }

    public async Task<CreateAndDispatchBoardCardResult> Handle(CreateAndDispatchBoardCardCommand request, CancellationToken ct)
    {
        var actor = BoardActor.User(_user.Id!.Value, string.IsNullOrWhiteSpace(_user.Name) ? null : _user.Name);
        var combined = await _dispatch.CreateAndDispatchCardsAsync(
            _team.Id!.Value,
            new CreateBoardCardInput
            {
                BoardId = request.BoardId,
                Title = request.Title,
                DescriptionMd = request.DescriptionMd,
                Labels = request.Labels,
                SplitMode = "single",
                CompletionPolicyOverride = request.CompletionPolicyOverride,
                RepositoryId = request.RepositoryId,
                AssigneeUserId = request.AssigneeUserId,
            },
            new DispatchBoardCardInput
            {
                TargetMode = request.Dispatch.TargetMode,
                TargetUserId = request.Dispatch.TargetUserId,
                TargetAgentInstanceId = request.Dispatch.TargetAgentInstanceId,
                AgentDefinitionId = request.Dispatch.AgentDefinitionId,
                ExecutionRequestId = request.Dispatch.ExecutionRequestId,
                DispatchDeadlineAt = request.Dispatch.DispatchDeadlineAt,
                DispatchTimeoutSeconds = request.Dispatch.DispatchTimeoutSeconds,
                CommitSha = request.Dispatch.CommitSha,
                AcceptanceCriteria = request.Dispatch.AcceptanceCriteria,
                Harness = request.Dispatch.Harness,
                Model = request.Dispatch.Model,
            },
            actor,
            ct).ConfigureAwait(false);

        var dispatch = combined.Dispatches.Single();
        return new CreateAndDispatchBoardCardResult
        {
            Card = combined.Created.Card,
            ExecutionRequestId = dispatch.ExecutionRequestId,
            AssignmentRevision = dispatch.AssignmentRevision,
            DispatchMode = dispatch.DispatchMode,
            TargetAssigneeUserId = dispatch.TargetAssigneeUserId,
            TargetAgentInstanceId = dispatch.TargetAgentInstanceId,
            DispatchDeadlineAt = dispatch.DispatchDeadlineAt,
            CommitSha = dispatch.CommitSha,
            AcceptanceCriteria = dispatch.AcceptanceCriteria,
            AgentRunId = dispatch.AgentRunId,
            Deduplicated = combined.Created.Deduplicated,
        };
    }
}

public sealed class UpdateBoardCardCommandHandler : IRequestHandler<UpdateBoardCardCommand, BoardCardDto>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public UpdateBoardCardCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }

    public Task<BoardCardDto> Handle(UpdateBoardCardCommand request, CancellationToken ct) =>
        _service.UpdateCardAsync(_team.Id!.Value, request.CardId, new UpdateBoardCardInput
        {
            Title = request.Title,
            DescriptionMd = request.DescriptionMd,
            Labels = request.Labels,
            RepositoryId = request.RepositoryId,
            ClearRepository = request.RepositoryIdProvided && !request.RepositoryId.HasValue,
            PrUrl = request.PrUrl,
            ClearPrUrl = request.PrUrlProvided && request.PrUrl == null,
        }, BoardActor.User(_user.Id!.Value, string.IsNullOrWhiteSpace(_user.Name) ? null : _user.Name), ct);
}

public sealed class ArchiveBoardCardCommandHandler : IRequestHandler<ArchiveBoardCardCommand, BoardCardDto>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public ArchiveBoardCardCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }

    public Task<BoardCardDto> Handle(ArchiveBoardCardCommand request, CancellationToken ct) =>
        _service.ArchiveCardAsync(_team.Id!.Value, request.CardId, request.Reason,
            BoardActor.User(_user.Id!.Value, string.IsNullOrWhiteSpace(_user.Name) ? null : _user.Name), ct);
}

public sealed class ConfirmBoardCardReviewCommandHandler : IRequestHandler<ConfirmBoardCardReviewCommand, ConfirmBoardCardReviewResult>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public ConfirmBoardCardReviewCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }

    public Task<ConfirmBoardCardReviewResult> Handle(ConfirmBoardCardReviewCommand request, CancellationToken ct) =>
        _service.ConfirmCardReviewAsync(_team.Id!.Value, request.CardId, request.ExpectedAssignmentRevision,
            request.ExpectedDeliveredAt, request.Reason,
            BoardActor.User(_user.Id!.Value, string.IsNullOrWhiteSpace(_user.Name) ? null : _user.Name), ct);
}

public sealed class ReturnBoardCardReviewCommandHandler : IRequestHandler<ReturnBoardCardReviewCommand, ReturnBoardCardReviewResult>
{
    private readonly IBoardService _service;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public ReturnBoardCardReviewCommandHandler(IBoardService service, ICurrentTeam team, ICurrentUser user) { _service = service; _team = team; _user = user; }

    public Task<ReturnBoardCardReviewResult> Handle(ReturnBoardCardReviewCommand request, CancellationToken ct) =>
        _service.ReturnCardReviewAsync(_team.Id!.Value, request.CardId, request.ExpectedAssignmentRevision,
            request.ExpectedDeliveredAt, request.Reason,
            BoardActor.User(_user.Id!.Value, string.IsNullOrWhiteSpace(_user.Name) ? null : _user.Name), ct);
}

public sealed class ClaimBoardCardLeaseCommandHandler : IRequestHandler<ClaimBoardCardLeaseCommand, ClaimBoardCardLeaseResult?>
{
    private readonly IBoardDispatchService _dispatch;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public ClaimBoardCardLeaseCommandHandler(IBoardDispatchService dispatch, ICurrentTeam team, ICurrentUser user) { _dispatch = dispatch; _team = team; _user = user; }
    public Task<ClaimBoardCardLeaseResult?> Handle(ClaimBoardCardLeaseCommand request, CancellationToken ct) =>
        _dispatch.ClaimLeaseAsync(_team.Id!.Value, _user.Id!.Value, new ClaimBoardCardLeaseInput
        {
            ClientInstanceId = request.ClientInstanceId,
            AgentName = request.AgentName,
            Labels = request.Labels,
            Scope = request.Scope,
            BoardIds = request.BoardIds,
            LeaseTtlSeconds = request.LeaseTtlSeconds,
        }, ct);
}

public sealed class HeartbeatBoardCardLeaseCommandHandler : IRequestHandler<HeartbeatBoardCardLeaseCommand, BoardCardLeaseDto>
{
    private readonly IBoardDispatchService _dispatch;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public HeartbeatBoardCardLeaseCommandHandler(IBoardDispatchService dispatch, ICurrentTeam team, ICurrentUser user) { _dispatch = dispatch; _team = team; _user = user; }
    public Task<BoardCardLeaseDto> Handle(HeartbeatBoardCardLeaseCommand request, CancellationToken ct) =>
        _dispatch.HeartbeatLeaseAsync(_team.Id!.Value, _user.Id!.Value, request.LeaseId, request.LeaseToken, request.ExtendTtlSeconds, ct);
}

public sealed class ReleaseBoardCardLeaseCommandHandler : IRequestHandler<ReleaseBoardCardLeaseCommand, BoardCardDto>
{
    private readonly IBoardDispatchService _dispatch;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public ReleaseBoardCardLeaseCommandHandler(IBoardDispatchService dispatch, ICurrentTeam team, ICurrentUser user) { _dispatch = dispatch; _team = team; _user = user; }
    public Task<BoardCardDto> Handle(ReleaseBoardCardLeaseCommand request, CancellationToken ct) =>
        _dispatch.ReleaseLeaseAsync(_team.Id!.Value, _user.Id!.Value, request.LeaseId, request.LeaseToken, request.Reason, ct);
}

public sealed class DeliverBoardCardLeaseCommandHandler : IRequestHandler<DeliverBoardCardLeaseCommand, DeliverBoardCardLeaseResult>
{
    private readonly IBoardDispatchService _dispatch;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public DeliverBoardCardLeaseCommandHandler(IBoardDispatchService dispatch, ICurrentTeam team, ICurrentUser user) { _dispatch = dispatch; _team = team; _user = user; }
    public Task<DeliverBoardCardLeaseResult> Handle(DeliverBoardCardLeaseCommand request, CancellationToken ct) =>
        _dispatch.DeliverLeaseAsync(_team.Id!.Value, _user.Id!.Value, request.LeaseId, new DeliverBoardCardLeaseInput
        {
            LeaseToken = request.LeaseToken,
            Summary = request.Summary,
            PrUrl = request.PrUrl,
        }, ct);
}

public sealed class ReportBoardCardProgressCommandHandler : IRequestHandler<ReportBoardCardProgressCommand, ReportBoardCardProgressResult>
{
    private readonly IBoardDispatchService _dispatch;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public ReportBoardCardProgressCommandHandler(IBoardDispatchService dispatch, ICurrentTeam team, ICurrentUser user) { _dispatch = dispatch; _team = team; _user = user; }
    public Task<ReportBoardCardProgressResult> Handle(ReportBoardCardProgressCommand request, CancellationToken ct) =>
        _dispatch.ReportProgressAsync(_team.Id!.Value, _user.Id!.Value, request.LeaseId, new ReportBoardCardProgressInput
        {
            LeaseToken = request.LeaseToken,
            MessageMd = request.MessageMd,
            Phase = request.Phase,
            Percent = request.Percent,
            ExtendTtlSeconds = request.ExtendTtlSeconds,
        }, ct);
}

public sealed class DispatchBoardCardCommandHandler : IRequestHandler<DispatchBoardCardCommand, DispatchBoardCardResult>
{
    private readonly IBoardCardDispatchService _dispatch;
    private readonly ICurrentTeam _team;
    private readonly ICurrentUser _user;
    public DispatchBoardCardCommandHandler(IBoardCardDispatchService dispatch, ICurrentTeam team, ICurrentUser user) { _dispatch = dispatch; _team = team; _user = user; }
    public Task<DispatchBoardCardResult> Handle(DispatchBoardCardCommand request, CancellationToken ct) =>
        _dispatch.DispatchCardAsync(_team.Id!.Value, request.CardId, new DispatchBoardCardInput
        {
            TargetMode = request.TargetMode,
            TargetUserId = request.TargetUserId,
            TargetAgentInstanceId = request.TargetAgentInstanceId,
            AgentDefinitionId = request.AgentDefinitionId,
            ExecutionRequestId = request.ExecutionRequestId,
            DispatchDeadlineAt = request.DispatchDeadlineAt,
            DispatchTimeoutSeconds = request.DispatchTimeoutSeconds,
            CommitSha = request.CommitSha,
            AcceptanceCriteria = request.AcceptanceCriteria,
            Harness = request.Harness,
            Model = request.Model,
        }, BoardActor.User(_user.Id!.Value, _user.Name), ct);
}

public sealed class CloseBoardCardDispatchCommandHandler : IRequestHandler<CloseBoardCardDispatchCommand, CloseBoardCardDispatchResult>
{
    private readonly IBoardCardDispatchService _dispatch;
    private readonly ICurrentTeam _team;
    public CloseBoardCardDispatchCommandHandler(IBoardCardDispatchService dispatch, ICurrentTeam team) { _dispatch = dispatch; _team = team; }
    public Task<CloseBoardCardDispatchResult> Handle(CloseBoardCardDispatchCommand request, CancellationToken ct) =>
        _dispatch.CloseCardDispatchAsync(_team.Id!.Value, request.CardId, new CloseBoardCardDispatchInput
        {
            ExecutionRequestId = request.ExecutionRequestId,
            Reason = request.Reason,
            ReturnToPending = request.ReturnToPending,
        }, ct);
}
