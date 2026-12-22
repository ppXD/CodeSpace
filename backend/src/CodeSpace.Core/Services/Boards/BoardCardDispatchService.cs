using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Agents.Dispatch;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Boards;

public sealed record DispatchBoardCardInput
{
    public required string TargetMode { get; init; }
    public Guid? TargetUserId { get; init; }
    public Guid? TargetAgentInstanceId { get; init; }
    public Guid? AgentDefinitionId { get; init; }
    public Guid? ExecutionRequestId { get; init; }
    public DateTimeOffset? DispatchDeadlineAt { get; init; }
    public int? DispatchTimeoutSeconds { get; init; }
    public string? CommitSha { get; init; }
    public string? AcceptanceCriteria { get; init; }
    public string? Harness { get; init; }
    public string? Model { get; init; }
}

public sealed record CloseBoardCardDispatchInput
{
    public Guid? ExecutionRequestId { get; init; }
    public required string Reason { get; init; }
    public bool ReturnToPending { get; init; } = true;
}

public sealed record CreateAndDispatchBoardCardsResult
{
    public required CreateBoardCardResult Created { get; init; }
    public required IReadOnlyList<DispatchBoardCardResult> Dispatches { get; init; }
}

public interface IBoardCardDispatchService
{
    Task<DispatchBoardCardResult> DispatchCardAsync(
        Guid teamId,
        Guid cardId,
        DispatchBoardCardInput input,
        BoardActor actor,
        CancellationToken cancellationToken);

    Task<CreateAndDispatchBoardCardsResult> CreateAndDispatchCardsAsync(
        Guid teamId,
        CreateBoardCardInput createInput,
        DispatchBoardCardInput dispatchInput,
        BoardActor actor,
        CancellationToken cancellationToken);

    Task<CloseBoardCardDispatchResult> CloseCardDispatchAsync(
        Guid teamId,
        Guid cardId,
        CloseBoardCardDispatchInput input,
        CancellationToken cancellationToken);
}

/// <summary>
/// WP5 看板派工的正式业务编排入口：统一串联团队隔离、操作人审计、卡片派工创建、内置执行端提交、关闭派工，
/// 并保证事务回滚无孤立派工/无误推通知，事务提交后再触发 <c>WorkAvailable</c> 或内置执行端入队。
/// </summary>
public sealed class BoardCardDispatchService : IBoardCardDispatchService, IScopedDependency
{
    private const int MinDispatchTimeoutSeconds = 1;
    public const int MaxDispatchTimeoutSeconds = 604_800;

    private readonly CodeSpaceDbContext _db;
    private readonly IBoardService _boardService;
    private readonly BoardDispatchLifecycleService _lifecycle;
    private readonly IAgentDispatchService _agentDispatch;
    private readonly IPostCommitActions _postCommit;

    public BoardCardDispatchService(
        CodeSpaceDbContext db,
        IBoardService boardService,
        BoardDispatchLifecycleService lifecycle,
        IAgentDispatchService agentDispatch,
        IPostCommitActions postCommit)
    {
        _db = db;
        _boardService = boardService;
        _lifecycle = lifecycle;
        _agentDispatch = agentDispatch;
        _postCommit = postCommit;
    }

    public async Task<DispatchBoardCardResult> DispatchCardAsync(
        Guid teamId,
        Guid cardId,
        DispatchBoardCardInput input,
        BoardActor actor,
        CancellationToken cancellationToken)
    {
        var normalizedMode = ValidateDispatch(input);

        var ownsTx = _db.Database.CurrentTransaction == null;
        var checkpoint = _postCommit.CreateCheckpoint();
        DispatchBoardCardResult result;

        try
        {
            await using var tx = await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false);
            result = await DispatchWithinTransactionAsync(teamId, cardId, normalizedMode, input, actor, cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _postCommit.RollbackTo(checkpoint);
            throw;
        }

        if (ownsTx)
            await _postCommit.RunAllAsync(cancellationToken).ConfigureAwait(false);

        return result;
    }

    public async Task<CreateAndDispatchBoardCardsResult> CreateAndDispatchCardsAsync(
        Guid teamId,
        CreateBoardCardInput createInput,
        DispatchBoardCardInput dispatchInput,
        BoardActor actor,
        CancellationToken cancellationToken)
    {
        var normalizedMode = ValidateDispatch(dispatchInput);

        var ownsTx = _db.Database.CurrentTransaction == null;
        var checkpoint = _postCommit.CreateCheckpoint();
        CreateAndDispatchBoardCardsResult result;

        var hasExplicitRequestId = dispatchInput.ExecutionRequestId is { } explicitRequestId && explicitRequestId != Guid.Empty;
        try
        {
            await using var tx = await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false);

            if (hasExplicitRequestId)
            {
                var existingView = await _lifecycle.GetAsync(teamId, dispatchInput.ExecutionRequestId!.Value, cancellationToken).ConfigureAwait(false);
                if (existingView != null)
                {
                    if (existingView.TeamId != teamId || existingView.BoardId != createInput.BoardId)
                        throw BoardException.Conflict("executionRequestId is already bound to another board or card.");
                    if (!MatchesExistingDispatchRequest(existingView, dispatchInput))
                        throw BoardException.Conflict("executionRequestId was already used with different dispatch parameters.");

                    var existingCard = await _boardService.GetCardAsync(teamId, existingView.CardId, cancellationToken).ConfigureAwait(false)
                        ?? throw BoardException.Conflict("The card created for this executionRequestId is no longer available.");
                    if (!MatchesExistingCreateRequest(existingCard, createInput))
                        throw BoardException.Conflict("executionRequestId was already used with different card parameters.");
                    if (!await MatchesExistingBuiltinOptionsAsync(teamId, existingView, dispatchInput, cancellationToken).ConfigureAwait(false))
                        throw BoardException.Conflict("executionRequestId was already used with different dispatch parameters.");
                    var existingDispatch = new DispatchBoardCardResult
                    {
                        Card = existingCard,
                        ExecutionRequestId = existingView.ExecutionRequestId,
                        AssignmentRevision = existingView.AssignmentRevision,
                        DispatchMode = existingView.DispatchMode,
                        TargetAssigneeUserId = existingView.TargetAssigneeUserId,
                        TargetAgentInstanceId = existingView.TargetAgentInstanceId,
                        DispatchDeadlineAt = existingView.DispatchDeadlineAt,
                        CommitSha = existingView.CommitSha,
                        AcceptanceCriteria = existingView.AcceptanceCriteria,
                        AgentRunId = existingView.CurrentAgentRunId,
                    };
                    result = new CreateAndDispatchBoardCardsResult
                    {
                        Created = new CreateBoardCardResult
                        {
                            Card = existingCard,
                            Cards = [existingCard],
                            SplitBatchId = existingCard.SplitBatchId,
                            Deduplicated = true,
                        },
                        Dispatches = [existingDispatch],
                    };
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    if (ownsTx)
                        await _postCommit.RunAllAsync(cancellationToken).ConfigureAwait(false);
                    return result;
                }
            }

            var created = await _boardService.CreateCardAsync(teamId, createInput, actor, cancellationToken).ConfigureAwait(false);
            if (hasExplicitRequestId && created.Cards.Count > 1)
                throw BoardException.Invalid("executionRequestId cannot be reused across multiple split cards; set splitMode='single' or omit executionRequestId.");

            var dispatches = new List<DispatchBoardCardResult>(created.Cards.Count);
            var updatedCards = new List<BoardCardDto>(created.Cards.Count);
            foreach (var card in created.Cards)
            {
                if (!hasExplicitRequestId
                    && (created.Deduplicated
                        || card.DispatchManaged
                        || card.Status != BoardCardStatus.PendingDispatch
                        || card.CurrentExecutionRequestId.HasValue
                        || card.ActiveLeaseId.HasValue))
                {
                    var existingDispatch = await BuildExistingDispatchResultAsync(teamId, card, normalizedMode, cancellationToken)
                        .ConfigureAwait(false);
                    dispatches.Add(existingDispatch);
                    updatedCards.Add(card);
                    continue;
                }

                var dispatched = await DispatchWithinTransactionAsync(teamId, card.Id, normalizedMode, dispatchInput, actor, cancellationToken).ConfigureAwait(false);
                dispatches.Add(dispatched);
                updatedCards.Add(dispatched.Card);
            }

            result = new CreateAndDispatchBoardCardsResult
            {
                Created = created with
                {
                    Card = updatedCards[0],
                    Cards = updatedCards,
                },
                Dispatches = dispatches,
            };

            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            _postCommit.RollbackTo(checkpoint);
            throw;
        }

        if (ownsTx)
            await _postCommit.RunAllAsync(cancellationToken).ConfigureAwait(false);

        return result;
    }

    public async Task<CloseBoardCardDispatchResult> CloseCardDispatchAsync(
        Guid teamId,
        Guid cardId,
        CloseBoardCardDispatchInput input,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(input.Reason))
            throw BoardException.Invalid("Close reason is required.");

        await using var tx = await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false);

        var card = await (
                from c in _db.BoardCard.AsNoTracking()
                join b in _db.Board.AsNoTracking() on c.BoardId equals b.Id
                join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                where c.TeamId == teamId && c.Id == cardId
                    && c.DeletedDate == null && b.DeletedDate == null && g.DeletedDate == null
                select new { c.Id, c.CurrentExecutionRequestId, c.ArchivedAt })
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false)
            ?? throw BoardException.NotFound("Board card not found.");

        if (card.ArchivedAt != null)
            throw BoardException.Conflict("Archived board cards cannot close dispatch.");

        Guid requestId;
        if (input.ExecutionRequestId is { } supplied && supplied != Guid.Empty)
        {
            if (card.CurrentExecutionRequestId != supplied)
                throw BoardException.Conflict("Dispatch request does not match the active dispatch on this card.");
            requestId = supplied;
        }
        else
        {
            requestId = card.CurrentExecutionRequestId
                ?? throw BoardException.Conflict("Card has no active WP5 dispatch to close.");
        }

        var closed = await _lifecycle.CloseAsync(
            new CloseBoardDispatchCommand(teamId, requestId, input.Reason, input.ReturnToPending, cardId),
            cancellationToken).ConfigureAwait(false);
        if (closed.Error != null || closed.Dispatch == null)
            throw MapLifecycleError(closed.Error);
        if (closed.Dispatch.CardId != cardId)
            throw BoardException.Conflict("Dispatch request does not belong to this card.");

        var hydrated = await _boardService.GetCardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false)
            ?? throw BoardException.NotFound("Board card not found.");

        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new CloseBoardCardDispatchResult
        {
            Card = hydrated,
            ExecutionRequestId = closed.Dispatch.ExecutionRequestId,
            AssignmentRevision = closed.Dispatch.AssignmentRevision,
            ClosedAt = closed.Dispatch.ClosedAt ?? DateTimeOffset.UtcNow,
            CloseReason = closed.Dispatch.CloseReason ?? input.Reason.Trim(),
        };
    }

    private async Task<DispatchBoardCardResult> DispatchWithinTransactionAsync(
        Guid teamId,
        Guid cardId,
        string normalizedMode,
        DispatchBoardCardInput input,
        BoardActor actor,
        CancellationToken cancellationToken)
    {
        var effectiveDeadline = await ResolveEffectiveDeadlineAsync(teamId, input, cancellationToken).ConfigureAwait(false);
        var (auditUserId, actorType, actorId, actorName) = ResolveActor(actor);
        var workflowRunId = normalizedMode == AgentDispatchTargetModes.Builtin && actor.Type == BoardEventActorType.Workflow
            ? actor.Id ?? throw BoardException.Invalid("A workflow run is required to dispatch a builtin task.")
            : (Guid?)null;

        var created = await _lifecycle.CreateAsync(new CreateBoardDispatchCommand(
            teamId,
            cardId,
            input.ExecutionRequestId,
            normalizedMode,
            input.TargetUserId,
            input.TargetAgentInstanceId,
            effectiveDeadline,
            input.CommitSha,
            input.AcceptanceCriteria,
            auditUserId,
            actorType,
            actorId,
            actorName), cancellationToken).ConfigureAwait(false);
        if (created.Error != null || created.Dispatch == null)
            throw MapLifecycleError(created.Error);

        var view = created.Dispatch;
        var agentRunId = view.CurrentAgentRunId;

        if (view.DispatchMode == AgentDispatchTargetModes.Builtin && view.ClosedAt != null)
        {
            var originalDefinition = agentRunId.HasValue
                ? await _db.AgentRun.AsNoTracking()
                    .Where(run => run.TeamId == teamId && run.Id == agentRunId.Value)
                    .Select(run => run.AgentDefinitionId)
                    .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false)
                : null;
            var originalSource = await BoardWorkflowSource.FindAsync(_db, teamId, cardId, view.ExecutionRequestId, agentRunId, cancellationToken)
                .ConfigureAwait(false);
            if (originalDefinition != input.AgentDefinitionId || originalSource != workflowRunId)
                throw BoardException.Conflict("The original dispatch used a different agent definition or workflow run.");
        }

        if (view.DispatchMode == AgentDispatchTargetModes.Builtin && view.ClosedAt == null)
        {
            var cardRow = await _db.BoardCard.AsNoTracking()
                .Where(c => c.TeamId == teamId && c.Id == cardId && c.DeletedDate == null)
                .Select(c => new { c.Title, c.DescriptionMd, c.RepositoryId })
                .SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false)
                ?? throw BoardException.NotFound("Board card not found.");

            var goal = string.IsNullOrWhiteSpace(cardRow.DescriptionMd) ? cardRow.Title : cardRow.DescriptionMd;
            var task = new AgentTask
            {
                Goal = goal,
                DisplayTitle = cardRow.Title,
                RepositoryId = cardRow.RepositoryId,
                AgentDefinitionId = input.AgentDefinitionId,
                Harness = string.IsNullOrWhiteSpace(input.Harness) ? "codex-cli" : input.Harness.Trim(),
                AgentHostType = AgentHostTypes.BuiltIn,
                Model = string.IsNullOrWhiteSpace(input.Model) ? null : input.Model.Trim(),
                ExecutionRequestId = view.ExecutionRequestId,
                BoardCardId = view.CardId,
                BoardId = view.BoardId,
                AssignmentRevision = view.AssignmentRevision,
                CommitSha = view.CommitSha,
                AcceptanceCriteria = view.AcceptanceCriteria,
            };
            var assignment = new DispatchAssignment(
                AgentDispatchSourceKinds.BoardCard,
                view.CardId,
                view.BoardId,
                view.AssignmentRevision,
                task,
                view.DispatchDeadlineAt);

            var submitted = await _agentDispatch.SubmitBuiltInDispatchAsync(
                new SubmitBuiltInDispatchCommand(teamId, view.ExecutionRequestId, assignment) { WorkflowRunId = workflowRunId },
                cancellationToken).ConfigureAwait(false);
            if (submitted.Error != null || !submitted.AgentRunId.HasValue)
                throw MapLifecycleError(submitted.Error);

            agentRunId = submitted.AgentRunId;
        }

        var hydrated = await _boardService.GetCardAsync(teamId, cardId, cancellationToken).ConfigureAwait(false)
            ?? throw BoardException.NotFound("Board card not found.");

        return new DispatchBoardCardResult
        {
            Card = hydrated,
            ExecutionRequestId = view.ExecutionRequestId,
            AssignmentRevision = view.AssignmentRevision,
            DispatchMode = view.DispatchMode,
            TargetAssigneeUserId = view.TargetAssigneeUserId,
            TargetAgentInstanceId = view.TargetAgentInstanceId,
            DispatchDeadlineAt = view.DispatchDeadlineAt,
            CommitSha = view.CommitSha,
            AcceptanceCriteria = view.AcceptanceCriteria,
            AgentRunId = agentRunId,
        };
    }

    private async Task<DispatchBoardCardResult> BuildExistingDispatchResultAsync(
        Guid teamId,
        BoardCardDto card,
        string fallbackMode,
        CancellationToken cancellationToken)
    {
        BoardDispatchView? existing = null;
        if (card.CurrentExecutionRequestId is { } currentRequestId && currentRequestId != Guid.Empty)
        {
            existing = await _lifecycle.GetAsync(teamId, currentRequestId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var latest = await _db.AgentDispatchBoardAssignment.AsNoTracking()
                .Where(row => row.TeamId == teamId && row.CardId == card.Id)
                .OrderByDescending(row => row.AssignmentRevision)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (latest != null)
            {
                existing = new BoardDispatchView(
                    latest.ExecutionRequestId,
                    latest.TeamId,
                    latest.BoardId,
                    latest.CardId,
                    latest.AssignmentRevision,
                    latest.DispatchMode,
                    latest.TargetAssigneeUserId,
                    latest.TargetAgentInstanceId,
                    latest.DispatchDeadlineAt,
                    latest.CommitSha,
                    latest.AcceptanceCriteria,
                    latest.CurrentAgentRunId,
                    latest.ClosedAt,
                    latest.CloseReason);
            }
        }

        return new DispatchBoardCardResult
        {
            Card = card,
            ExecutionRequestId = existing?.ExecutionRequestId ?? card.CurrentExecutionRequestId ?? Guid.Empty,
            AssignmentRevision = existing?.AssignmentRevision ?? card.AssignmentRevision,
            DispatchMode = existing?.DispatchMode ?? card.DispatchMode ?? fallbackMode,
            TargetAssigneeUserId = existing?.TargetAssigneeUserId ?? card.AssigneeUserId,
            TargetAgentInstanceId = existing?.TargetAgentInstanceId ?? card.TargetAgentInstanceId,
            DispatchDeadlineAt = existing?.DispatchDeadlineAt ?? card.DispatchDeadlineAt ?? DateTimeOffset.UtcNow,
            CommitSha = existing?.CommitSha,
            AcceptanceCriteria = existing?.AcceptanceCriteria,
            AgentRunId = existing?.CurrentAgentRunId ?? card.CurrentAgentRunId,
        };
    }

    private async Task<DateTimeOffset?> ResolveEffectiveDeadlineAsync(
        Guid teamId,
        DispatchBoardCardInput input,
        CancellationToken cancellationToken)
    {
        if (input.DispatchDeadlineAt.HasValue)
            return input.DispatchDeadlineAt.Value;
        if (!input.DispatchTimeoutSeconds.HasValue)
            return null;

        // 同请求号重试时绝不按当前时间延长截止时间；沿用已持久化派工的原始截止时间。
        if (input.ExecutionRequestId is { } requestId && requestId != Guid.Empty)
        {
            var existing = await _lifecycle.GetAsync(teamId, requestId, cancellationToken).ConfigureAwait(false);
            if (existing != null)
                return null;
        }

        return DateTimeOffset.UtcNow.AddSeconds(input.DispatchTimeoutSeconds.Value);
    }

    private static bool MatchesExistingDispatchRequest(BoardDispatchView existing, DispatchBoardCardInput input)
    {
        if (!string.Equals(existing.DispatchMode, input.TargetMode, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(existing.DispatchMode, AgentDispatchTargetModes.Member, StringComparison.OrdinalIgnoreCase)
            && existing.TargetAssigneeUserId != input.TargetUserId)
            return false;
        if (string.Equals(existing.DispatchMode, AgentDispatchTargetModes.Instance, StringComparison.OrdinalIgnoreCase)
            && existing.TargetAgentInstanceId != input.TargetAgentInstanceId)
            return false;
        if (string.Equals(existing.DispatchMode, AgentDispatchTargetModes.Builtin, StringComparison.OrdinalIgnoreCase)
            && (input.TargetUserId.HasValue || input.TargetAgentInstanceId.HasValue))
            return false;

        var commitSha = string.IsNullOrWhiteSpace(input.CommitSha) ? null : input.CommitSha.Trim().ToLowerInvariant();
        var acceptance = string.IsNullOrWhiteSpace(input.AcceptanceCriteria) ? null : input.AcceptanceCriteria.Trim();
        return string.Equals(existing.CommitSha, commitSha, StringComparison.Ordinal)
            && string.Equals(existing.AcceptanceCriteria, acceptance, StringComparison.Ordinal);
    }

    private static bool MatchesExistingCreateRequest(
        BoardCardDto existingCard,
        CreateBoardCardInput createInput)
    {
        var expectedTitle = (createInput.Title ?? string.Empty).Trim();
        var expectedDescription = createInput.DescriptionMd ?? string.Empty;
        if (!string.Equals(existingCard.Title, expectedTitle, StringComparison.Ordinal)
            || !string.Equals(existingCard.DescriptionMd, expectedDescription, StringComparison.Ordinal)
            || existingCard.RepositoryId != createInput.RepositoryId
            || existingCard.AssigneeUserId != createInput.AssigneeUserId)
            return false;

        var expectedLabels = BoardCardStateMachine.NormalizeLabels(createInput.Labels);
        var existingLabels = existingCard.Labels ?? [];
        if (!expectedLabels.SequenceEqual(existingLabels, StringComparer.Ordinal))
            return false;

        return !createInput.CompletionPolicyOverride.HasValue
            || existingCard.CompletionPolicy == createInput.CompletionPolicyOverride.Value;
    }

    private async Task<bool> MatchesExistingBuiltinOptionsAsync(
        Guid teamId,
        BoardDispatchView existing,
        DispatchBoardCardInput input,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(existing.DispatchMode, AgentDispatchTargetModes.Builtin, StringComparison.OrdinalIgnoreCase))
            return true;
        if (existing.CurrentAgentRunId is not { } runId) return true;

        var run = await _db.AgentRun.AsNoTracking()
            .Where(r => r.Id == runId && r.TeamId == teamId)
            .Select(r => new { r.AgentDefinitionId, r.Harness, r.TaskJson })
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (run == null) return true;
        if (run.AgentDefinitionId != input.AgentDefinitionId) return false;

        if (input.AgentDefinitionId.HasValue)
            return string.IsNullOrWhiteSpace(input.Harness) && string.IsNullOrWhiteSpace(input.Model);

        var expectedHarness = string.IsNullOrWhiteSpace(input.Harness) ? "codex-cli" : input.Harness.Trim();
        if (!string.Equals(run.Harness, expectedHarness, StringComparison.OrdinalIgnoreCase))
            return false;

        string? taskModel = null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(run.TaskJson);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("model", out var modelProp)
                && modelProp.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                taskModel = string.IsNullOrWhiteSpace(modelProp.GetString()) ? null : modelProp.GetString()!.Trim();
            }
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        var expectedModel = string.IsNullOrWhiteSpace(input.Model) ? null : input.Model.Trim();
        return string.Equals(taskModel, expectedModel, StringComparison.Ordinal);
    }

    private static string NormalizeTargetMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw BoardException.Invalid("targetMode is required and must be Member, Instance, or Builtin.");
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, AgentDispatchTargetModes.Member, StringComparison.OrdinalIgnoreCase))
            return AgentDispatchTargetModes.Member;
        if (string.Equals(trimmed, AgentDispatchTargetModes.Instance, StringComparison.OrdinalIgnoreCase))
            return AgentDispatchTargetModes.Instance;
        if (string.Equals(trimmed, AgentDispatchTargetModes.Builtin, StringComparison.OrdinalIgnoreCase))
            return AgentDispatchTargetModes.Builtin;
        throw BoardException.Invalid($"Invalid targetMode '{raw}'. Expected Member, Instance, or Builtin.");
    }

    private static string ValidateDispatch(DispatchBoardCardInput input)
    {
        var mode = NormalizeTargetMode(input.TargetMode);
        if (input.DispatchTimeoutSeconds is < MinDispatchTimeoutSeconds or > MaxDispatchTimeoutSeconds)
            throw BoardException.Invalid($"dispatchTimeoutSeconds must be between {MinDispatchTimeoutSeconds} and {MaxDispatchTimeoutSeconds}.");
        if (!input.AgentDefinitionId.HasValue) return mode;
        if (input.AgentDefinitionId == Guid.Empty || mode != AgentDispatchTargetModes.Builtin)
            throw BoardException.Invalid("agentDefinitionId must be a non-empty ID and requires Builtin dispatch.");
        if (!string.IsNullOrWhiteSpace(input.Harness) || !string.IsNullOrWhiteSpace(input.Model))
            throw BoardException.Invalid("agentDefinitionId cannot be combined with harness or model.");
        return mode;
    }

    private static (Guid AuditUserId, string ActorType, Guid? ActorId, string ActorName) ResolveActor(BoardActor actor)
    {
        if (actor.Type == BoardEventActorType.User && actor.Id is { } userId && userId != Guid.Empty)
            return (userId, "User", userId, string.IsNullOrWhiteSpace(actor.Name) ? "WP5" : actor.Name.Trim());
        if (actor.Type == BoardEventActorType.Workflow)
            return (SystemUsers.SeederId, "Workflow", actor.Id, string.IsNullOrWhiteSpace(actor.Name) ? "Workflow" : actor.Name.Trim());
        return (SystemUsers.SeederId, "System", actor.Id, string.IsNullOrWhiteSpace(actor.Name) ? "System" : actor.Name.Trim());
    }

    private static BoardException MapLifecycleError(string? error) => error switch
    {
        "Invalid" => BoardException.Invalid("Invalid board dispatch parameters."),
        "InvalidAgentDefinition" => BoardException.Invalid("The selected agentDefinitionId is not available for this team."),
        "NotFound" => BoardException.NotFound("Board card or dispatch target not found."),
        "BoardUnavailable" => BoardException.Conflict("Board dispatch capability is currently unavailable."),
        "AlreadyDispatched" => BoardException.Conflict("Card already has an active dispatch."),
        "Busy" => BoardException.Conflict("Card currently holds an active legacy lease."),
        "Stale" => BoardException.Conflict("Board dispatch request is stale or deadline has passed."),
        "CapacityExceeded" => BoardException.Conflict("Built-in agent execution capacity exceeded."),
        "Ineligible" => BoardException.Conflict("Target is ineligible for this board dispatch."),
        _ => BoardException.Conflict($"Board dispatch rejected ({error ?? "Conflict"})."),
    };
}
