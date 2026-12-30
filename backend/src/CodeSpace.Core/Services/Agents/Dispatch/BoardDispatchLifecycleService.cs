using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Dtos.AgentInstances;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed record CreateBoardDispatchCommand(
    Guid TeamId,
    Guid CardId,
    Guid? ExecutionRequestId,
    string TargetMode,
    Guid? TargetUserId,
    Guid? TargetAgentInstanceId,
    DateTimeOffset? DispatchDeadlineAt,
    string? CommitSha,
    string? AcceptanceCriteria,
    Guid ActorUserId,
    string ActorType = "User",
    Guid? ActorId = null,
    string? ActorName = null,
    Guid? TargetAgentPoolId = null,
    BoardDispatchSelector? DispatchSelector = null);

public sealed record BindBoardDispatchCommand(Guid TeamId, Guid ExecutionRequestId, Guid AgentRunId, long AssignmentRevision);
public sealed record CloseBoardDispatchCommand(Guid TeamId, Guid ExecutionRequestId, string Reason, bool ReturnToPending, Guid? ExpectedCardId = null);

public sealed record BoardDispatchView(
    Guid ExecutionRequestId,
    Guid TeamId,
    Guid BoardId,
    Guid CardId,
    long AssignmentRevision,
    string DispatchMode,
    Guid? TargetAssigneeUserId,
    Guid? TargetAgentInstanceId,
    DateTimeOffset DispatchDeadlineAt,
    string? CommitSha,
    string? AcceptanceCriteria,
    Guid? CurrentAgentRunId,
    DateTimeOffset? ClosedAt,
    string? CloseReason,
    Guid? TargetAgentPoolId = null,
    string? DispatchSelectorJson = null);

public sealed record BoardDispatchMutationResult(string? Error, BoardDispatchView? Dispatch = null);

/// <summary>
/// WP5 看板分派的真实写入口。B 侧不引用 A 的实体类型，所有看板读写都通过参数化 PostgreSQL SQL 完成。
/// </summary>
public sealed class BoardDispatchLifecycleService(CodeSpaceDbContext db,
    AgentDispatchRequestIdentityStore identities,
    IPostCommitActions postCommit,
    IAgentInstanceConnectionRegistry connections,
    AgentInstancePresencePolicy presencePolicy,
    ILogger<BoardDispatchLifecycleService> logger) : IScopedDependency
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public static readonly TimeSpan DefaultDispatchWindow = TimeSpan.FromHours(24);
    private const string PendingDispatchStatus = "PendingDispatch";

    public async Task<BoardDispatchMutationResult> CreateAsync(CreateBoardDispatchCommand command,
        CancellationToken cancellationToken)
    {
        if (command.TeamId == Guid.Empty || command.CardId == Guid.Empty || command.ActorUserId == Guid.Empty
            || !AgentDispatchTargetModes.IsDefined(command.TargetMode)
            || command.ActorType is not ("User" or "Workflow" or "System"))
            return new("Invalid");
        if (!await IsAvailableAsync(cancellationToken)) return new("BoardUnavailable");

        DateTimeOffset? requestedDeadline = command.DispatchDeadlineAt is { } value ? Normalize(value) : null;
        var commitSha = NormalizeCommitSha(command.CommitSha, out var commitValid);
        if (!commitValid) return new("Invalid");
        var acceptance = NormalizeText(command.AcceptanceCriteria, 20_000);
        if (acceptance.TooLong) return new("Invalid");
        var target = await ResolveTargetAsync(command, cancellationToken);
        if (target.Error != null) return new(target.Error);
        var requestId = command.ExecutionRequestId is { } supplied && supplied != Guid.Empty
            ? supplied
            : Guid.NewGuid();

        await using var transaction = await ScopedTransaction.OwnOrJoinAsync(db.Database, cancellationToken);
        var card = await LockCardAsync(command.TeamId, command.CardId, cancellationToken);
        if (card == null) return new("NotFound");
        if (!card.BoardLive || card.DeletedDate != null) return new("NotFound");
        if (card.ArchivedAt != null) return new("Conflict");

        if (card.CurrentExecutionRequestId == requestId)
        {
            if (!Matches(card, command.TargetMode, target.AssigneeUserId, target.InstanceId,
                    target.PoolId, target.SelectorJson, requestedDeadline, commitSha, acceptance.Value))
                return new("Conflict");
            return new((string?)null, await RequireViewAsync(command.TeamId, requestId, cancellationToken));
        }

        var existing = await db.AgentDispatchBoardAssignment.AsNoTracking()
            .SingleOrDefaultAsync(row => row.ExecutionRequestId == requestId, cancellationToken);
        if (existing != null)
        {
            return existing.TeamId == command.TeamId
                && existing.BoardId == card.BoardId
                && existing.CardId == command.CardId
                && Matches(Map(existing), command.TargetMode, target.AssigneeUserId, target.InstanceId,
                    target.PoolId, target.SelectorJson, requestedDeadline, commitSha, acceptance.Value)
                ? new((string?)null, Map(existing))
                : new("Conflict");
        }

        var identity = await identities.GetAsync(requestId, cancellationToken);
        if (identity != null)
        {
            if (identity.TeamId != command.TeamId || identity.SourceKind != AgentDispatchSourceKinds.BoardCard
                || identity.SourceId != command.CardId || identity.BoardId != card.BoardId)
                return new("Conflict");
            return new("Conflict");
        }

        var previous = card.CurrentExecutionRequestId is { } previousId
            ? await LockAssignmentAsync(command.TeamId, previousId, cancellationToken)
            : null;
        var now = await NowAsync(cancellationToken);
        if (card.CurrentExecutionRequestId != null
            && (previous == null || previous.CardId != card.Id || previous.BoardId != card.BoardId
                || previous.AssignmentRevision != card.AssignmentRevision || previous.ClosedAt != null
                || previous.CurrentAgentRunId != null || card.CurrentAgentRunId != null
                || previous.DispatchDeadlineAt > now || card.DispatchDeadlineAt != previous.DispatchDeadlineAt))
            return new("AlreadyDispatched");
        if (card.Status != PendingDispatchStatus) return new("Conflict");
        if (card.ActiveLeaseId != null) return new("Busy");

        if (command.TargetMode == AgentDispatchTargetModes.Pool)
        {
            // 按 board_card -> agent_pool 顺序加 FOR KEY SHARE，防止与 AgentPoolService.DeleteAsync 并发软删。
            var livePoolId = await db.Database.SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM agent_pool
                WHERE team_id = {command.TeamId} AND id = {target.PoolId} AND deleted_date IS NULL
                FOR KEY SHARE
                """).SingleOrDefaultAsync(cancellationToken);
            if (livePoolId == Guid.Empty) return new("NotFound");
        }

        // 只有新派工才生成截止时间，重试不延长首次派工的有效期。
        var deadline = requestedDeadline ?? now.Add(DefaultDispatchWindow);
        if (deadline <= now) return new("Stale");
        if (card.AssignmentRevision == long.MaxValue) return new("Invalid");
        var revision = card.AssignmentRevision + 1;
        var fingerprint = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            teamId = command.TeamId,
            boardId = card.BoardId,
            cardId = command.CardId,
            revision,
            mode = command.TargetMode,
            targetUserId = target.AssigneeUserId,
            targetInstanceId = target.InstanceId,
            targetAgentPoolId = target.PoolId,
            dispatchSelector = target.Selector,
            deadlineAt = deadline,
            commitSha,
            acceptanceCriteria = acceptance.Value
        }, JsonOptions));

        var ambient = db.Database.CurrentTransaction;
        var savepoint = ambient == null ? null : $"wp5_board_dispatch_{Guid.NewGuid():N}";
        if (savepoint != null)
            await ambient!.CreateSavepointAsync(savepoint, cancellationToken);
        try
        {
            var reserved = await identities.ReserveAsync(command.TeamId, requestId,
                AgentDispatchSourceKinds.BoardCard, command.CardId, card.BoardId, cancellationToken, fingerprint);
            if (reserved.Error != null)
            {
                if (savepoint != null)
                    await ambient!.RollbackToSavepointAsync(savepoint, cancellationToken);
                return new("Conflict");
            }

            if (previous != null)
            {
                // 与新版本共用保存点：新派工失败时不能单独关闭旧请求。
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE agent_dispatch_board_assignment
                    SET closed_at = {now}, close_reason = 'Expired', updated_at = {now}
                    WHERE team_id = {command.TeamId} AND execution_request_id = {previous.ExecutionRequestId}
                    """, cancellationToken);
            }

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE board_card
                SET dispatch_managed = TRUE,
                    current_execution_request_id = {requestId},
                    assignment_revision = {revision},
                    dispatch_mode = {command.TargetMode},
                    target_assignee_user_id = {target.AssigneeUserId},
                    target_agent_instance_id = {target.InstanceId},
                    target_agent_pool_id = {target.PoolId},
                    dispatch_selector_jsonb = CAST({target.SelectorJson} AS jsonb),
                    dispatch_deadline_at = {deadline},
                    dispatch_commit_sha = {commitSha},
                    dispatch_acceptance_criteria = {acceptance.Value},
                    current_agent_run_id = NULL,
                    dispatch_closed_at = NULL,
                    dispatch_closed_reason = NULL,
                    status = 'PendingDispatch',
                    last_modified_date = {now},
                    last_modified_by = {command.ActorUserId}
                WHERE team_id = {command.TeamId} AND id = {command.CardId}
                  AND deleted_date IS NULL AND archived_at IS NULL
                """, cancellationToken);

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO agent_dispatch_board_assignment (
                    execution_request_id, team_id, board_id, card_id, assignment_revision, dispatch_mode,
                    target_assignee_user_id, target_agent_instance_id, target_agent_pool_id,
                    dispatch_selector_jsonb, dispatch_deadline_at, commit_sha, acceptance_criteria,
                    created_at, updated_at
                )
                VALUES (
                    {requestId}, {command.TeamId}, {card.BoardId}, {command.CardId}, {revision},
                    {command.TargetMode}, {target.AssigneeUserId}, {target.InstanceId}, {target.PoolId},
                    CAST({target.SelectorJson} AS jsonb), {deadline}, {commitSha}, {acceptance.Value},
                    {now}, {now}
                )
                ON CONFLICT (execution_request_id) DO NOTHING
                """, cancellationToken);

            var payload = JsonSerializer.Serialize(new
            {
                executionRequestId = requestId,
                assignmentRevision = revision,
                dispatchMode = command.TargetMode,
                targetUserId = target.AssigneeUserId,
                targetAgentInstanceId = target.InstanceId,
                targetAgentPoolId = target.PoolId,
                dispatchSelector = target.Selector,
                dispatchDeadlineAt = deadline,
                commitSha,
                acceptanceCriteria = acceptance.Value
            }, JsonOptions);
            var eventActorId = command.ActorType == "User" ? command.ActorUserId : command.ActorId;
            var eventActorName = string.IsNullOrWhiteSpace(command.ActorName) ? "WP5" : command.ActorName.Trim();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO board_card_event (
                    id, team_id, card_id, event_type, actor_type, actor_id,
                    actor_name_snapshot, payload_jsonb, created_date
                )
                VALUES (
                    {Guid.NewGuid()}, {command.TeamId}, {command.CardId}, 'Dispatched', {command.ActorType},
                    {eventActorId}, {eventActorName}, CAST({payload} AS jsonb), {now}
                )
                """, cancellationToken);
            if (savepoint != null)
                await ambient!.ReleaseSavepointAsync(savepoint, cancellationToken);
        }
        catch (Exception error) when (error is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }
               or DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } })
        {
            if (savepoint != null)
                await ambient!.RollbackToSavepointAsync(savepoint, cancellationToken);
            return new("AlreadyDispatched");
        }
        catch
        {
            if (savepoint != null)
                await ambient!.RollbackToSavepointAsync(savepoint, cancellationToken);
            throw;
        }

        var result = await RequireViewAsync(command.TeamId, requestId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await transaction.DisposeAsync();
        if (command.TargetMode != AgentDispatchTargetModes.Builtin)
            await postCommit.RunAfterCommitAsync(ct => NotifyPendingAsync(command.TeamId, requestId, ct), cancellationToken);
        return new((string?)null, result);
    }

    public async Task<BoardDispatchMutationResult> BindRunAsync(BindBoardDispatchCommand command,
        CancellationToken cancellationToken)
    {
        if (command.TeamId == Guid.Empty || command.ExecutionRequestId == Guid.Empty
            || command.AgentRunId == Guid.Empty || command.AssignmentRevision <= 0)
            return new("Invalid");
        if (!await IsAvailableAsync(cancellationToken)) return new("BoardUnavailable");

        await using var transaction = await ScopedTransaction.OwnOrJoinAsync(db.Database, cancellationToken);
        var snapshot = await db.AgentDispatchBoardAssignment.AsNoTracking()
            .SingleOrDefaultAsync(row => row.TeamId == command.TeamId
                && row.ExecutionRequestId == command.ExecutionRequestId, cancellationToken);
        if (snapshot == null) return new("NotFound");
        if (snapshot.ClosedAt != null) return new("Stale");
        if (snapshot.AssignmentRevision != command.AssignmentRevision) return new("Stale");
        if (snapshot.CurrentAgentRunId == command.AgentRunId) return new((string?)null, Map(snapshot));
        if (snapshot.CurrentAgentRunId != null) return new("AlreadyClaimed");

        var card = await LockCardAsync(command.TeamId, snapshot.CardId, cancellationToken);
        if (card == null || !card.BoardLive || card.DeletedDate != null || card.ArchivedAt != null)
            return new("Stale");
        if (card.CurrentExecutionRequestId != command.ExecutionRequestId
            || card.AssignmentRevision != command.AssignmentRevision
            || card.BoardId != snapshot.BoardId)
            return new("Stale");
        if (card.CurrentAgentRunId != null || card.ActiveLeaseId != null) return new("AlreadyClaimed");
        if (card.Status != PendingDispatchStatus) return new("Stale");

        var assignment = await LockAssignmentAsync(command.TeamId, command.ExecutionRequestId, cancellationToken);
        if (assignment == null || assignment.ClosedAt != null
            || assignment.AssignmentRevision != command.AssignmentRevision
            || assignment.BoardId != snapshot.BoardId)
            return new("Stale");
        if (assignment.CurrentAgentRunId == command.AgentRunId) return new((string?)null, Map(assignment));
        if (assignment.CurrentAgentRunId != null) return new("AlreadyClaimed");
        var now = await NowAsync(cancellationToken);
        if (assignment.DispatchDeadlineAt <= now) return new("Stale");

        var updated = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE board_card
            SET status = 'InProgress',
                current_agent_run_id = {command.AgentRunId},
                last_modified_date = {now}
            WHERE team_id = {command.TeamId} AND id = {snapshot.CardId}
              AND current_execution_request_id = {command.ExecutionRequestId}
              AND current_agent_run_id IS NULL AND active_lease_id IS NULL
            """, cancellationToken);
        if (updated != 1) return new("AlreadyClaimed");

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE agent_dispatch_board_assignment
            SET current_agent_run_id = {command.AgentRunId}, updated_at = {now}
            WHERE team_id = {command.TeamId} AND execution_request_id = {command.ExecutionRequestId}
              AND current_agent_run_id IS NULL AND closed_at IS NULL
            """, cancellationToken);
        var result = await RequireViewAsync(command.TeamId, command.ExecutionRequestId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new((string?)null, result);
    }

    /// <summary>
    /// 关闭一次分派。运行终止后才能回到待派；交付路径只关闭请求，由接收器写入最终卡片状态。
    /// </summary>
    public async Task<BoardDispatchMutationResult> CloseAsync(CloseBoardDispatchCommand command,
        CancellationToken cancellationToken)
    {
        var reason = NormalizeText(command.Reason, 64);
        if (command.TeamId == Guid.Empty || command.ExecutionRequestId == Guid.Empty
            || reason.Value == null || reason.TooLong)
            return new("Invalid");
        if (!await IsAvailableAsync(cancellationToken)) return new("BoardUnavailable");

        await using var transaction = await ScopedTransaction.OwnOrJoinAsync(db.Database, cancellationToken);
        var snapshot = await db.AgentDispatchBoardAssignment.AsNoTracking()
            .SingleOrDefaultAsync(row => row.TeamId == command.TeamId
                && row.ExecutionRequestId == command.ExecutionRequestId, cancellationToken);
        if (snapshot == null) return new("NotFound");
        if (command.ExpectedCardId is { } expectedCardId && snapshot.CardId != expectedCardId) return new("Stale");

        var card = await LockCardAsync(command.TeamId, snapshot.CardId, cancellationToken);
        if (card == null || card.CurrentExecutionRequestId != command.ExecutionRequestId) return new("Stale");
        if (command.ReturnToPending && card.ActiveLeaseId != null) return new("Conflict");

        var assignment = await LockAssignmentAsync(command.TeamId, command.ExecutionRequestId, cancellationToken);
        if (assignment == null) return new("Stale");
        if (assignment.ClosedAt != null) return new((string?)null, Map(assignment));
        if (assignment.CardId != card.Id || assignment.BoardId != card.BoardId) return new("Stale");

        var now = await NowAsync(cancellationToken);
        if (assignment.CurrentAgentRunId is { } runId)
        {
            var statusText = await db.Database.SqlQuery<string>($"""
                SELECT status::text AS "Value" FROM agent_run
                WHERE team_id = {command.TeamId} AND id = {runId}
                """).SingleOrDefaultAsync(cancellationToken);
            if (!Enum.TryParse<AgentRunStatus>(statusText, false, out var status)
                || status is not (AgentRunStatus.Succeeded or AgentRunStatus.Failed or AgentRunStatus.Cancelled
                    or AgentRunStatus.TimedOut or AgentRunStatus.NeedsReview))
                return new("Conflict");
            if (!command.ReturnToPending
                && string.Equals(card.Status, "InProgress", StringComparison.Ordinal)
                && status != AgentRunStatus.Succeeded)
                return new("Conflict");
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE board_card
            SET current_execution_request_id = NULL,
                current_agent_run_id = CASE WHEN {command.ReturnToPending} THEN NULL ELSE current_agent_run_id END,
                dispatch_closed_at = {now},
                dispatch_closed_reason = {reason.Value},
                status = CASE WHEN {command.ReturnToPending} THEN 'PendingDispatch' ELSE status END,
                delivered_at = CASE WHEN {command.ReturnToPending} THEN NULL ELSE delivered_at END,
                delivery_summary = CASE WHEN {command.ReturnToPending} THEN NULL ELSE delivery_summary END,
                pr_url = CASE WHEN {command.ReturnToPending} THEN NULL ELSE pr_url END,
                last_modified_date = {now}
            WHERE team_id = {command.TeamId} AND id = {assignment.CardId}
              AND current_execution_request_id = {command.ExecutionRequestId}
            """, cancellationToken);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE agent_dispatch_board_assignment
            SET closed_at = {now}, close_reason = {reason.Value}, updated_at = {now}
            WHERE team_id = {command.TeamId} AND execution_request_id = {command.ExecutionRequestId}
              AND closed_at IS NULL
            """, cancellationToken);

        var payload = JsonSerializer.Serialize(new
        {
            executionRequestId = command.ExecutionRequestId,
            assignmentRevision = assignment.AssignmentRevision,
            reason = reason.Value,
            returnToPending = command.ReturnToPending
        }, JsonOptions);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO board_card_event (
                id, team_id, card_id, event_type, actor_type,
                actor_name_snapshot, payload_jsonb, created_date
            )
            VALUES (
                {Guid.NewGuid()}, {command.TeamId}, {assignment.CardId}, 'DispatchClosed', 'System',
                'WP5', CAST({payload} AS jsonb), {now}
            )
            """, cancellationToken);

        var result = await RequireViewAsync(command.TeamId, command.ExecutionRequestId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new((string?)null, result);
    }

    /// <summary>
    /// Closes the unclaimed assignment that belongs to a card being archived and records the same
    /// <c>DispatchClosed</c> timeline event the manual close path writes. Mutates tracked rows only:
    /// the caller's <c>SaveChanges</c>/transaction decides durability so archive stays one atomic write,
    /// and Postgres plus InMemory share this path instead of an inline SQL statement elsewhere.
    /// </summary>
    public static Task<bool> CloseUnclaimedForArchiveAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        Guid cardId,
        Guid executionRequestId,
        DateTimeOffset now,
        CancellationToken cancellationToken) =>
        CloseUnclaimedAssignmentAsync(db, teamId, cardId, executionRequestId, "Archived", returnToPending: false, now, cancellationToken);

    public static async Task<bool> CloseUnclaimedAssignmentAsync(
        CodeSpaceDbContext db,
        Guid teamId,
        Guid cardId,
        Guid executionRequestId,
        string reason,
        bool returnToPending,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var assignment = await db.AgentDispatchBoardAssignment
            .FirstOrDefaultAsync(row => row.TeamId == teamId
                && row.CardId == cardId
                && row.ExecutionRequestId == executionRequestId, cancellationToken).ConfigureAwait(false);
        if (assignment == null || assignment.ClosedAt != null) return false;

        assignment.ClosedAt = now;
        assignment.CloseReason = reason;
        assignment.UpdatedAt = now;

        var payload = JsonSerializer.Serialize(new
        {
            executionRequestId,
            assignmentRevision = assignment.AssignmentRevision,
            reason,
            returnToPending,
        }, JsonOptions);
        db.BoardCardEvent.Add(new BoardCardEvent
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            CardId = cardId,
            EventType = "DispatchClosed",
            ActorType = BoardEventActorType.System,
            ActorId = null,
            ActorNameSnapshot = "WP5",
            PayloadJson = payload,
            CreatedDate = now,
        });
        return true;
    }

    public async Task<BoardDispatchView?> GetAsync(Guid teamId, Guid executionRequestId,
        CancellationToken cancellationToken)
    {
        var row = await db.AgentDispatchBoardAssignment.AsNoTracking()
            .SingleOrDefaultAsync(item => item.TeamId == teamId
                && item.ExecutionRequestId == executionRequestId, cancellationToken);
        return row == null ? null : Map(row);
    }

    /// <summary>
    /// 阶段 3 认领的只读候选入口。固定按实例、卡片、当前分派加锁，并重验目标、状态、标签、仓库授权与实例槽位。
    /// </summary>
    public async Task<AgentInstanceEligibilityResult> CheckClaimAsync(AgentInstanceEligibilityQuery query,
        CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction == null) return new(null, "Ineligible");
        var instance = await AgentInstanceAccess.LockAsync(db, query.Instance.TeamId,
            query.Instance.AgentInstanceId, cancellationToken);
        if (instance == null || instance.OwnerUserId != query.Instance.OwnerUserId
            || instance.LifecycleStatus != "Active"
            || query.Mode == AgentClaimModes.Auto && !instance.AutoAcceptEnabled
            || query.Mode is not (AgentClaimModes.Auto or AgentClaimModes.Manual)
            || !await IsAvailableAsync(cancellationToken))
            return new(null, "Ineligible");

        var view = await GetAsync(instance.TeamId, query.ExecutionRequestId, cancellationToken);
        if (view == null || view.ClosedAt != null
            || view.DispatchMode == AgentDispatchTargetModes.Builtin
            || !BoardDispatchEligibility.TargetsInstance(view, instance))
            return new(null, "Ineligible");
        if (view.CurrentAgentRunId != null)
        {
            if (!await IsTargetPoolMemberAsync(instance, view.DispatchMode, view.TargetAgentPoolId, cancellationToken))
                return new(null, BoardDispatchEligibility.NotInPool);
            return new(null, "AlreadyClaimed");
        }
        var now = await NowAsync(cancellationToken);
        if (view.DispatchDeadlineAt <= now) return new(null, "Stale");

        var card = await LockCardAsync(instance.TeamId, view.CardId, cancellationToken);
        if (card == null || !card.BoardLive || !card.DispatchManaged
            || card.DeletedDate != null || card.ArchivedAt != null
            || card.CurrentExecutionRequestId != view.ExecutionRequestId
            || card.AssignmentRevision != view.AssignmentRevision)
            return new(null, "Stale");
        if (card.CurrentAgentRunId != null || card.ActiveLeaseId != null)
        {
            if (!await IsTargetPoolMemberAsync(instance, view.DispatchMode, view.TargetAgentPoolId, cancellationToken))
                return new(null, BoardDispatchEligibility.NotInPool);
            return new(null, "AlreadyClaimed");
        }
        if (card.Status != PendingDispatchStatus)
            return new(null, "Stale");

        var assignment = await LockAssignmentAsync(instance.TeamId, query.ExecutionRequestId, cancellationToken);
        if (assignment == null || assignment.ClosedAt != null
            || assignment.AssignmentRevision != card.AssignmentRevision
            || assignment.BoardId != card.BoardId || assignment.CardId != card.Id)
            return new(null, "Stale");

        var memberOfPool = assignment.DispatchMode == AgentDispatchTargetModes.Pool
            && assignment.TargetAgentPoolId is { } targetPoolId
            && await IsMemberOfActivePoolAsync(instance.TeamId, targetPoolId, instance.Id, cancellationToken);
        if (assignment.CurrentAgentRunId != null)
        {
            if (assignment.DispatchMode == AgentDispatchTargetModes.Pool && !memberOfPool)
                return new(null, BoardDispatchEligibility.NotInPool);
            return new(null, "AlreadyClaimed");
        }

        var writer = await IsWriterMemberAsync(instance.TeamId, instance.OwnerUserId, cancellationToken);
        var state = await BuildEligibilityStateAsync(instance,
            new BoardEligibilityAssignment(assignment.ExecutionRequestId, assignment.BoardId,
                assignment.CardId, assignment.AssignmentRevision, assignment.DispatchMode,
                assignment.TargetAssigneeUserId, assignment.TargetAgentInstanceId,
                assignment.DispatchDeadlineAt, assignment.CommitSha, assignment.AcceptanceCriteria,
                assignment.TargetAgentPoolId, assignment.DispatchSelectorJson),
            new BoardEligibilityCard(card.RepositoryId, card.LabelsJson ?? "[]", card.Title,
                card.DescriptionMd, card.RepositoryVisible),
            writer, memberOfPool, cancellationToken);
        var verdict = BoardDispatchEligibility.Evaluate(state, query.Mode, now, forClaim: true);
        return verdict.Eligible ? new(verdict.Dispatch) : new(null, verdict.Reason ?? "Ineligible");
    }

    public async Task<IReadOnlyList<BoardDispatchView>> ListPendingAsync(Guid teamId, Guid? boardId = null,
        Guid? targetUserId = null, Guid? targetInstanceId = null, CancellationToken cancellationToken = default)
    {
        if (teamId == Guid.Empty || !await IsAvailableAsync(cancellationToken))
            return Array.Empty<BoardDispatchView>();
        var now = await NowAsync(cancellationToken);
        var query = db.AgentDispatchBoardAssignment.AsNoTracking()
            .Where(row => row.TeamId == teamId && row.ClosedAt == null
                && row.CurrentAgentRunId == null && row.DispatchDeadlineAt > now);
        if (boardId.HasValue) query = query.Where(row => row.BoardId == boardId.Value);
        if (targetUserId.HasValue)
            query = query.Where(row => row.TargetAssigneeUserId == targetUserId.Value);
        if (targetInstanceId.HasValue)
            query = query.Where(row => row.TargetAgentInstanceId == targetInstanceId.Value);
        var rows = await query.OrderBy(row => row.CreatedAt).ThenBy(row => row.CardId)
            .ToListAsync(cancellationToken);
        return rows.Select(Map).ToArray();
    }

    /// <summary>
    /// 个人看板待办。可见性（团队、看板组、看板、卡片、仓库）与归属过滤在分页之前执行，再逐条复用共用资格规则。
    /// </summary>
    public async Task<AgentInstanceBoardTaskPage> ListBoardTasksAsync(AgentInstance instance, Guid? boardId,
        string? cursor, int limit, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 500 || boardId == Guid.Empty) throw AgentInstanceException.Invalid();
        if (!await IsAvailableAsync(cancellationToken))
            throw AgentInstanceException.Conflict("看板能力尚不可用。");

        var ownerUserId = instance.OwnerUserId ?? throw AgentInstanceException.Missing();
        var decoded = BoardTaskCursor.Decode(cursor, instance.TeamId, ownerUserId, instance.Id, boardId);
        var now = await NowAsync(cancellationToken);
        var rows = await QueryBoardTasksAsync(instance, ownerUserId, boardId, decoded, limit + 1, now, cancellationToken);
        var hasMore = rows.Count > limit;
        var pageRows = hasMore ? rows.Take(limit).ToArray() : rows.ToArray();

        var writer = await IsWriterMemberAsync(instance.TeamId, ownerUserId, cancellationToken);
        var labels = await LoadInstanceLabelsAsync(instance, cancellationToken);
        var grants = await LoadActiveRepositoryGrantsAsync(instance, cancellationToken);
        var mappedRepositoryIds = await LoadMappedRepositoryIdsAsync(instance, cancellationToken);
        var capabilities = BoardDispatchEligibility.ParseCapabilities(instance.ProfileSummaryJson);
        var busy = await IsInstanceBusyAsync(instance, cancellationToken);
        var items = new List<AgentInstanceBoardTaskDto>(pageRows.Length);
        foreach (var row in pageRows)
        {
            var verdict = BoardDispatchEligibility.Evaluate(
                new BoardEligibilityState(instance, row.ToAssignment(), row.ToCard(), labels, grants, busy, writer,
                    MemberOfTargetPool: row.DispatchMode == AgentDispatchTargetModes.Pool,
                    MappedRepositoryIds: mappedRepositoryIds,
                    InstanceCapabilities: capabilities),
                AgentClaimModes.Manual, now, forClaim: false);
            items.Add(new AgentInstanceBoardTaskDto
            {
                ExecutionRequestId = row.ExecutionRequestId,
                CardId = row.CardId,
                BoardId = row.BoardId,
                Title = row.Title,
                RepositoryId = row.RepositoryId,
                CommitSha = row.CommitSha,
                AssignmentRevision = row.AssignmentRevision.ToString(CultureInfo.InvariantCulture),
                AcceptanceCriteria = row.AcceptanceCriteria,
                CardNumber = row.CardNumber,
                BoardName = row.BoardName,
                RepositoryFullPath = row.RepositoryFullPath,
                CanClaim = verdict.Eligible,
                IneligibleReason = verdict.Eligible ? null : verdict.Reason
            });
        }

        var next = hasMore
            ? BoardTaskCursor.Encode(instance.TeamId, ownerUserId, instance.Id, boardId,
                pageRows[^1].CardCreatedDate, pageRows[^1].CardId)
            : null;
        return new AgentInstanceBoardTaskPage(items, next);
    }

    /// <summary>
    /// 分派事务提交后的即时推送。只对合格且空闲的自动接单实例发送仅含请求号的 WorkAvailable；
    /// 跨进程时本进程连接表为空，请求保留在库内，由持连接的 API 通过认证重放或空闲心跳补推。
    /// </summary>
    public async Task NotifyPendingAsync(Guid teamId, Guid executionRequestId, CancellationToken cancellationToken)
    {
        try
        {
            await NotifyPendingCoreAsync(teamId, executionRequestId, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // 推送失败不改变已提交的分派，请求保留给认证重放或空闲心跳补推。
        }
    }

    private async Task NotifyPendingCoreAsync(Guid teamId, Guid executionRequestId, CancellationToken cancellationToken)
    {
        if (teamId == Guid.Empty || executionRequestId == Guid.Empty) return;
        if (!await IsAvailableAsync(cancellationToken)) return;

        var view = await GetAsync(teamId, executionRequestId, cancellationToken);
        if (view == null || view.ClosedAt != null || view.CurrentAgentRunId != null
            || view.DispatchMode == AgentDispatchTargetModes.Builtin)
            return;
        var now = await NowAsync(cancellationToken);
        if (view.DispatchDeadlineAt <= now) return;

        var card = await LoadVisibleCardAsync(teamId, view, cancellationToken);
        if (card == null) return;
        var assignment = BoardDispatchEligibility.ToAssignment(view);
        if (view.DispatchMode == AgentDispatchTargetModes.Pool)
        {
            await NotifyPoolPendingAsync(teamId, executionRequestId, view, assignment, card.ToCard(), now, cancellationToken);
            return;
        }

        var candidates = await LoadNotificationCandidatesAsync(view, cancellationToken);
        foreach (var candidate in candidates)
        {
            if (candidate.LifecycleStatus != "Active" || !candidate.AutoAcceptEnabled) continue;
            if (!BoardDispatchEligibility.TargetsInstance(assignment, candidate)) continue;
            if (!await IsWriterMemberAsync(candidate.TeamId, candidate.OwnerUserId, cancellationToken)) continue;
            var state = await BuildEligibilityStateAsync(candidate, assignment, card.ToCard(),
                writerMember: true, memberOfTargetPool: false, cancellationToken);
            var verdict = BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: false);
            if (!verdict.Eligible) continue;
            try
            {
                await connections.TryPushAsync(candidate.Id,
                    WsEnvelope.BoardWorkAvailable(executionRequestId),
                    cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // 单个设备发送失败不影响其余候选，请求仍可在该实例重连后补推。
            }
        }
    }

    private async Task NotifyPoolPendingAsync(
        Guid teamId,
        Guid executionRequestId,
        BoardDispatchView view,
        BoardEligibilityAssignment assignment,
        BoardEligibilityCard card,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (view.TargetAgentPoolId is not { } poolId) return;
        var onlineSince = now - presencePolicy.Threshold;
        var candidates = await (
                from pm in db.AgentPoolMember.AsNoTracking()
                join p in db.AgentPool.AsNoTracking()
                    on new { pm.TeamId, Id = pm.PoolId } equals new { p.TeamId, p.Id }
                join i in db.AgentInstance.AsNoTracking()
                    on new { pm.TeamId, Id = pm.AgentInstanceId } equals new { i.TeamId, i.Id }
                join pr in db.AgentInstancePresence.AsNoTracking()
                    on new { i.TeamId, AgentInstanceId = i.Id } equals new { pr.TeamId, pr.AgentInstanceId }
                where pm.TeamId == teamId
                    && pm.PoolId == poolId
                    && p.DeletedDate == null
                    && i.LifecycleStatus == "Active"
                    && i.AutoAcceptEnabled
                    && i.DispatchScope == AgentInstanceDispatchScopes.TeamPool
                    && pr.LastSeenAt >= onlineSince
                select new
                {
                    Instance = i,
                    pr.LastSeenAt,
                    pr.ReportedCapabilitiesJson,
                })
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0) return;

        var instanceIds = candidates.Select(c => c.Instance.Id).ToArray();
        var ownerIds = candidates
            .Where(c => c.Instance.OwnerUserId.HasValue)
            .Select(c => c.Instance.OwnerUserId!.Value)
            .Distinct()
            .ToArray();
        var activeWriterOwners = ownerIds.Length == 0
            ? new HashSet<Guid>()
            : (await db.TeamMembership.AsNoTracking()
                .Where(row => row.TeamId == teamId
                    && ownerIds.Contains(row.UserId)
                    && row.Team.DeletedDate == null
                    && !row.User.IsBot
                    && row.User.DeletedDate == null
                    && row.User.DeactivatedAt == null
                    && (row.Role == TeamRole.Member || row.Role == TeamRole.Admin || row.Role == TeamRole.Owner))
                .Select(row => row.UserId)
                .ToListAsync(cancellationToken))
                .ToHashSet();
        var activeCounts = await CountActiveDispatchesBatchAsync(teamId, instanceIds, cancellationToken);
        var labelsByInstance = (await db.AgentInstanceLabel.AsNoTracking()
                .Where(row => row.TeamId == teamId && instanceIds.Contains(row.AgentInstanceId))
                .Select(row => new { row.AgentInstanceId, row.LabelKey })
                .ToListAsync(cancellationToken))
            .GroupBy(row => row.AgentInstanceId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.LabelKey).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var grantsByInstance = (await db.AgentInstanceRepositoryGrant.AsNoTracking()
                .Where(row => row.TeamId == teamId && instanceIds.Contains(row.AgentInstanceId) && row.RevokedAt == null)
                .Select(row => new { row.AgentInstanceId, row.RepositoryId })
                .ToListAsync(cancellationToken))
            .GroupBy(row => row.AgentInstanceId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.RepositoryId).ToHashSet());

        var emptyLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var emptyGrants = new HashSet<Guid>();
        var eligible = new List<LeastBusyCandidate>();
        foreach (var entry in candidates)
        {
            var instance = entry.Instance;
            if (instance.OwnerUserId is not { } ownerId || !activeWriterOwners.Contains(ownerId)) continue;
            var activeCount = activeCounts.GetValueOrDefault(instance.Id);
            var labels = labelsByInstance.GetValueOrDefault(instance.Id) ?? emptyLabels;
            var grants = grantsByInstance.GetValueOrDefault(instance.Id) ?? emptyGrants;
            var mappedRepoIds = AgentInstanceProfileMetadata.ParseMappedRepositoryIds(entry.ReportedCapabilitiesJson);
            var capabilities = BoardDispatchEligibility.ParseCapabilities(instance.ProfileSummaryJson);
            var state = new BoardEligibilityState(
                instance,
                assignment,
                card,
                labels,
                grants,
                InstanceBusy: activeCount >= instance.MaxConcurrentRuns,
                WriterMember: true,
                MemberOfTargetPool: true,
                MappedRepositoryIds: mappedRepoIds,
                InstanceCapabilities: capabilities);
            if (!BoardDispatchEligibility.Evaluate(state, AgentClaimModes.Auto, now, forClaim: false).Eligible)
                continue;
            eligible.Add(new LeastBusyCandidate(
                instance.Id,
                instance.Harness,
                activeCount,
                instance.MaxConcurrentRuns,
                entry.LastSeenAt));
        }

        var preferredHarness = BoardDispatchSelector.Parse(view.DispatchSelectorJson)?.PreferredHarness;
        eligible.Sort((left, right) => BoardDispatchEligibility.CompareLeastBusy(left, right, preferredHarness));
        foreach (var candidate in eligible)
        {
            try
            {
                if (await connections.TryPushAsync(
                        candidate.InstanceId,
                        WsEnvelope.BoardWorkAvailable(executionRequestId),
                        cancellationToken))
                    break;
            }
            catch (Exception error) when (error is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // 首选设备推送异常时顺延下一合格候选。
            }
        }
    }

    /// <summary>
    /// 持连接 API 在认证重放或空闲心跳时查询本实例可自动领取的待办请求号。
    /// 复用列表分派读取与共用资格规则，不修改数据库状态。
    /// </summary>
    public async Task<(Guid[] Ids, string? NextCursor)> ListPendingNotificationsAsync(
        AuthenticatedAgentInstance instance, string? cursor, CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        if (!instance.CanClaim || !instance.AutoAcceptEnabled || !await IsAvailableAsync(cancellationToken))
            return ([], null);
        var stored = await db.AgentInstance.AsNoTracking().SingleOrDefaultAsync(row =>
            row.TeamId == instance.TeamId && row.Id == instance.AgentInstanceId, cancellationToken);
        if (stored is not { LifecycleStatus: "Active", AutoAcceptEnabled: true, OwnerUserId: { } owner }
            || owner != instance.OwnerUserId || !await IsWriterMemberAsync(stored.TeamId, owner, cancellationToken)
            || await IsInstanceBusyAsync(stored, cancellationToken))
            return ([], null);

        // 每次只查一页。按最后扫描的卡片前进，即使整页均不可领，也不会挡住后续请求。
        var decoded = BoardTaskCursor.Decode(cursor, stored.TeamId, owner, stored.Id, null);
        var now = await NowAsync(cancellationToken);
        var rows = await QueryBoardTasksAsync(stored, owner, null, decoded, pageSize + 1, now, cancellationToken);
        if (rows.Count == 0) return ([], null);
        var labels = await LoadInstanceLabelsAsync(stored, cancellationToken);
        var grants = await LoadActiveRepositoryGrantsAsync(stored, cancellationToken);
        var mappedRepositoryIds = await LoadMappedRepositoryIdsAsync(stored, cancellationToken);
        var capabilities = BoardDispatchEligibility.ParseCapabilities(stored.ProfileSummaryJson);
        var ids = rows.Take(pageSize).Where(row => BoardDispatchEligibility.Evaluate(
                new BoardEligibilityState(stored, row.ToAssignment(), row.ToCard(), labels, grants,
                    InstanceBusy: false, WriterMember: true,
                    MemberOfTargetPool: row.DispatchMode == AgentDispatchTargetModes.Pool,
                    MappedRepositoryIds: mappedRepositoryIds,
                    InstanceCapabilities: capabilities), AgentClaimModes.Auto, now, forClaim: false).Eligible)
            .Select(row => row.ExecutionRequestId).ToArray();
        var next = rows.Count > pageSize
            ? BoardTaskCursor.Encode(stored.TeamId, owner, stored.Id, null,
                rows[pageSize - 1].CardCreatedDate, rows[pageSize - 1].CardId)
            : null;
        return (ids, next);
    }

    /// <summary>
    /// 扫描已超过 <c>dispatch_deadline_at</c> 但仍停留在 <c>PendingDispatch</c> 的 WP5 派工记录，
    /// 按 <c>executionRequestId</c> 幂等补写 <c>DispatchExpired</c> 时间线事件，保持卡片状态与派工字段不变以支持一键重派。
    /// </summary>
    public async Task<int> RecordExpiredDispatchesAsync(CancellationToken cancellationToken = default)
    {
        const int batchSize = 100;
        if (!db.Database.IsNpgsql() || !await IsAvailableAsync(cancellationToken))
            return 0;

        var now = await NowAsync(cancellationToken);
        var candidateJsons = await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object(
                'executionRequestId', a.execution_request_id,
                'teamId', a.team_id,
                'cardId', a.card_id
            )::text AS "Value"
            FROM agent_dispatch_board_assignment a
            JOIN board_card c ON c.id = a.card_id AND c.team_id = a.team_id
            JOIN board b ON b.id = c.board_id
            JOIN board_group g ON g.id = b.group_id
            WHERE a.closed_at IS NULL
              AND a.current_agent_run_id IS NULL
              AND a.dispatch_deadline_at <= {now}
              AND c.deleted_date IS NULL
              AND c.archived_at IS NULL
              AND b.deleted_date IS NULL
              AND g.deleted_date IS NULL
              AND c.status = {PendingDispatchStatus}
              AND c.dispatch_managed = TRUE
              AND c.current_execution_request_id = a.execution_request_id
              AND c.current_agent_run_id IS NULL
              AND c.dispatch_deadline_at <= {now}
              AND NOT EXISTS (
                  SELECT 1
                  FROM board_card_event e
                  WHERE e.team_id = a.team_id
                    AND e.card_id = a.card_id
                    AND e.event_type = 'DispatchExpired'
                    AND e.payload_jsonb->>'executionRequestId' = a.execution_request_id::text
              )
            ORDER BY a.dispatch_deadline_at, a.execution_request_id
            LIMIT {batchSize}
            """).ToListAsync(cancellationToken);
        var candidates = candidateJsons
            .Select(json => JsonSerializer.Deserialize<ExpiredDispatchCandidate>(json, JsonOptions))
            .Where(item => item != null)
            .Cast<ExpiredDispatchCandidate>()
            .ToList();

        var recorded = 0;
        foreach (var candidate in candidates)
        {
            try
            {
                await using var transaction = await ScopedTransaction.OwnOrJoinAsync(db.Database, cancellationToken);
                var card = await LockCardAsync(candidate.TeamId, candidate.CardId, cancellationToken);
                if (card == null || !card.BoardLive || card.DeletedDate != null || card.ArchivedAt != null)
                    continue;
                if (!card.DispatchManaged || card.Status != PendingDispatchStatus
                    || card.CurrentExecutionRequestId != candidate.ExecutionRequestId
                    || card.CurrentAgentRunId != null)
                    continue;

                var assignment = await LockAssignmentAsync(candidate.TeamId, candidate.ExecutionRequestId, cancellationToken);
                if (assignment == null || assignment.ClosedAt != null || assignment.CurrentAgentRunId != null)
                    continue;

                var currentNow = await NowAsync(cancellationToken);
                if (assignment.DispatchDeadlineAt > currentNow || card.DispatchDeadlineAt == null || card.DispatchDeadlineAt > currentNow)
                    continue;

                var requestIdText = candidate.ExecutionRequestId.ToString("D");
                var alreadyRecorded = await db.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (
                        SELECT 1
                        FROM board_card_event e
                        WHERE e.team_id = {candidate.TeamId}
                          AND e.card_id = {candidate.CardId}
                          AND e.event_type = 'DispatchExpired'
                          AND e.payload_jsonb->>'executionRequestId' = {requestIdText}
                    ) AS "Value"
                    """).SingleAsync(cancellationToken);
                if (alreadyRecorded)
                    continue;

                var payload = JsonSerializer.Serialize(new
                {
                    executionRequestId = assignment.ExecutionRequestId,
                    assignmentRevision = assignment.AssignmentRevision,
                    dispatchMode = assignment.DispatchMode,
                    dispatchDeadlineAt = assignment.DispatchDeadlineAt
                }, JsonOptions);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO board_card_event (
                        id, team_id, card_id, event_type, actor_type, actor_id,
                        actor_name_snapshot, body_md, payload_jsonb, created_date
                    )
                    VALUES (
                        {Guid.NewGuid()}, {candidate.TeamId}, {candidate.CardId}, 'DispatchExpired', 'System',
                        {(Guid?)null}, 'DispatchReaper', 'Dispatch deadline expired; awaiting re-dispatch.',
                        CAST({payload} AS jsonb), {currentNow}
                    )
                    """, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                recorded++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex,
                    "记录过期看板派工失败，跳过并继续处理其余候选：team {TeamId} card {CardId} request {ExecutionRequestId}",
                    candidate.TeamId, candidate.CardId, candidate.ExecutionRequestId);
            }
        }

        return recorded;
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken) =>
        await db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('board_card') IS NOT NULL
               AND to_regclass('agent_dispatch_board_assignment') IS NOT NULL AS "Value"
            """).SingleAsync(cancellationToken);

    private Task<AgentDispatchBoardAssignment?> LockAssignmentAsync(Guid teamId, Guid requestId, CancellationToken ct) =>
        db.AgentDispatchBoardAssignment.FromSql($"""
            SELECT * FROM agent_dispatch_board_assignment
            WHERE team_id = {teamId} AND execution_request_id = {requestId}
            FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(ct);

    private async Task<CardDispatchRow?> LockCardAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken)
    {
        var json = await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object(
                'id', c.id,
                'teamId', c.team_id,
                'boardId', c.board_id,
                'status', c.status,
                'title', c.title,
                'descriptionMd', c.description_md,
                'repositoryId', c.repository_id,
                'labelsJson', c.labels_jsonb::text,
                'archivedAt', c.archived_at,
                'deletedDate', c.deleted_date,
                'activeLeaseId', c.active_lease_id,
                'currentExecutionRequestId', c.current_execution_request_id,
                'assignmentRevision', c.assignment_revision,
                'dispatchMode', c.dispatch_mode,
                'targetAssigneeUserId', c.target_assignee_user_id,
                'targetAgentInstanceId', c.target_agent_instance_id,
                'targetAgentPoolId', c.target_agent_pool_id,
                'dispatchSelectorJson', c.dispatch_selector_jsonb::text,
                'dispatchDeadlineAt', c.dispatch_deadline_at,
                'dispatchCommitSha', c.dispatch_commit_sha,
                'dispatchAcceptanceCriteria', c.dispatch_acceptance_criteria,
                'currentAgentRunId', c.current_agent_run_id,
                'dispatchManaged', c.dispatch_managed,
                'repositoryVisible', (c.repository_id IS NULL OR r.id IS NOT NULL),
                'boardLive', b.deleted_date IS NULL AND g.deleted_date IS NULL
            )::text AS "Value"
            FROM board_card c
            JOIN board b ON b.id = c.board_id
            JOIN board_group g ON g.id = b.group_id
            LEFT JOIN repository r ON r.id = c.repository_id AND r.team_id = c.team_id
                AND r.deleted_date IS NULL AND r.status = 'Active'
            WHERE c.team_id = {teamId} AND c.id = {cardId}
            FOR UPDATE OF c
            """).SingleOrDefaultAsync(cancellationToken);
        return json == null ? null : JsonSerializer.Deserialize<CardDispatchRow>(json, JsonOptions);
    }

    private async Task<(Guid? AssigneeUserId, Guid? InstanceId, Guid? PoolId, string? SelectorJson,
        BoardDispatchSelector? Selector, string? Error)> ResolveTargetAsync(
        CreateBoardDispatchCommand command, CancellationToken cancellationToken)
    {
        switch (command.TargetMode)
        {
            case AgentDispatchTargetModes.Member:
                if (command.TargetUserId is not { } userId || userId == Guid.Empty
                    || command.TargetAgentInstanceId != null
                    || command.TargetAgentPoolId != null
                    || command.DispatchSelector != null)
                    return (null, null, null, null, null, "Invalid");
                var member = await db.TeamMembership.AsNoTracking().AnyAsync(row =>
                    row.TeamId == command.TeamId && row.UserId == userId
                    && row.Team.DeletedDate == null && row.User.DeletedDate == null
                    && row.User.DeactivatedAt == null && !row.User.IsBot, cancellationToken);
                return member ? (userId, null, null, null, null, null) : (null, null, null, null, null, "NotFound");

            case AgentDispatchTargetModes.Instance:
                if (command.TargetAgentInstanceId is not { } instanceId || instanceId == Guid.Empty
                    || command.TargetUserId != null
                    || command.TargetAgentPoolId != null
                    || command.DispatchSelector != null)
                    return (null, null, null, null, null, "Invalid");
                var instance = await db.AgentInstance.AsNoTracking().SingleOrDefaultAsync(row =>
                    row.TeamId == command.TeamId && row.Id == instanceId
                    && row.LifecycleStatus != "Revoked", cancellationToken);
                return instance == null ? (null, null, null, null, null, "NotFound")
                    : (instance.OwnerUserId, instanceId, null, null, null, null);

            case AgentDispatchTargetModes.Builtin:
                return command.TargetUserId == null && command.TargetAgentInstanceId == null
                    && command.TargetAgentPoolId == null && command.DispatchSelector == null
                    ? (null, null, null, null, null, null)
                    : (null, null, null, null, null, "Invalid");

            case AgentDispatchTargetModes.Pool:
                if (command.TargetAgentPoolId is not { } poolId || poolId == Guid.Empty
                    || command.TargetUserId != null || command.TargetAgentInstanceId != null)
                    return (null, null, null, null, null, "Invalid");
                var pool = await db.AgentPool.AsNoTracking().SingleOrDefaultAsync(row =>
                    row.TeamId == command.TeamId && row.Id == poolId && row.DeletedDate == null,
                    cancellationToken);
                if (pool == null) return (null, null, null, null, null, "NotFound");

                var poolDefault = BoardDispatchSelector.Parse(pool.DefaultSelectorJson)
                    ?? new BoardDispatchSelector { Strategy = pool.RoutingStrategy };
                if (string.IsNullOrWhiteSpace(poolDefault.Strategy))
                    poolDefault = poolDefault with { Strategy = pool.RoutingStrategy };
                var mergedSelector = BoardDispatchSelector.NormalizeAndValidate(
                    poolDefault, command.DispatchSelector, out var selectorError);
                if (selectorError != null || mergedSelector == null)
                    return (null, null, null, null, null, "Invalid");
                return (null, null, poolId, BoardDispatchSelector.Serialize(mergedSelector), mergedSelector, null);

            default:
                return (null, null, null, null, null, "Invalid");
        }
    }

    private async Task<BoardDispatchView> RequireViewAsync(Guid teamId, Guid requestId,
        CancellationToken cancellationToken) =>
        Map(await db.AgentDispatchBoardAssignment.AsNoTracking()
            .SingleAsync(row => row.TeamId == teamId && row.ExecutionRequestId == requestId, cancellationToken));

    private async Task<List<BoardTaskRow>> QueryBoardTasksAsync(AgentInstance instance, Guid ownerUserId,
        Guid? boardId, (DateTimeOffset CreatedDate, Guid CardId)? cursor, int take, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? cursorTime = cursor?.CreatedDate;
        Guid? cursorCardId = cursor?.CardId;
        var allowPool = instance.DispatchScope == AgentInstanceDispatchScopes.TeamPool;
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object(
                'executionRequestId', a.execution_request_id,
                'boardId', a.board_id,
                'cardId', a.card_id,
                'assignmentRevision', a.assignment_revision,
                'dispatchMode', a.dispatch_mode,
                'targetAssigneeUserId', a.target_assignee_user_id,
                'targetAgentInstanceId', a.target_agent_instance_id,
                'targetAgentPoolId', a.target_agent_pool_id,
                'dispatchSelectorJson', a.dispatch_selector_jsonb::text,
                'dispatchDeadlineAt', a.dispatch_deadline_at,
                'commitSha', a.commit_sha,
                'acceptanceCriteria', a.acceptance_criteria,
                'title', c.title,
                'descriptionMd', c.description_md,
                'repositoryId', c.repository_id,
                'repositoryFullPath', r.full_path,
                'labelsJson', c.labels_jsonb::text,
                'cardNumber', c.card_number,
                'boardName', b.name,
                'cardCreatedDate', c.created_date
            )::text AS "Value"
            FROM agent_dispatch_board_assignment a
            JOIN board_card c ON c.team_id = a.team_id AND c.id = a.card_id AND c.board_id = a.board_id
            JOIN board b ON b.id = c.board_id AND b.team_id = a.team_id
            JOIN board_group g ON g.id = b.group_id AND g.team_id = a.team_id
            JOIN team t ON t.id = a.team_id
            LEFT JOIN repository r ON r.id = c.repository_id AND r.team_id = a.team_id
                AND r.deleted_date IS NULL AND r.status = 'Active'
            WHERE a.team_id = {instance.TeamId}
              AND t.deleted_date IS NULL
              AND b.deleted_date IS NULL
              AND g.deleted_date IS NULL
              AND c.deleted_date IS NULL
              AND c.archived_at IS NULL
              AND c.status = 'PendingDispatch'
              AND c.dispatch_managed = TRUE
              AND c.current_execution_request_id = a.execution_request_id
              AND c.assignment_revision = a.assignment_revision
              AND c.active_lease_id IS NULL
              AND c.current_agent_run_id IS NULL
              AND a.closed_at IS NULL
              AND a.current_agent_run_id IS NULL
              AND a.dispatch_deadline_at > {now}
              AND NOT EXISTS (
                  SELECT 1 FROM agent_run_dispatch d
                  WHERE d.team_id = a.team_id AND d.source_kind = 'BoardCard'
                    AND d.source_id = c.id AND d.dispatch_state <> 'Settled')
              AND (c.repository_id IS NULL OR r.id IS NOT NULL)
              AND (
                  (a.dispatch_mode = 'Member' AND a.target_assignee_user_id = {ownerUserId}
                      AND a.target_agent_instance_id IS NULL)
                  OR (a.dispatch_mode = 'Instance' AND a.target_agent_instance_id = {instance.Id}
                      AND (a.target_assignee_user_id IS NULL OR a.target_assignee_user_id = {ownerUserId}))
                  OR ({allowPool}
                      AND a.dispatch_mode = 'Pool'
                      AND a.target_agent_pool_id IS NOT NULL
                      AND a.target_assignee_user_id IS NULL
                      AND a.target_agent_instance_id IS NULL
                      AND EXISTS (
                          SELECT 1 FROM agent_pool_member pm
                          JOIN agent_pool p ON p.id = pm.pool_id AND p.team_id = pm.team_id
                          WHERE pm.team_id = a.team_id
                            AND pm.pool_id = a.target_agent_pool_id
                            AND pm.agent_instance_id = {instance.Id}
                            AND p.deleted_date IS NULL
                      ))
              )
              AND (CAST({boardId} AS uuid) IS NULL OR a.board_id = CAST({boardId} AS uuid))
              AND (CAST({cursorTime} AS timestamptz) IS NULL
                   OR c.created_date > CAST({cursorTime} AS timestamptz)
                   OR (c.created_date = CAST({cursorTime} AS timestamptz)
                       AND c.id > CAST({cursorCardId} AS uuid)))
            ORDER BY c.created_date ASC, c.id ASC
            LIMIT {take}
            """).ToListAsync(cancellationToken);
        return rows.Select(item => JsonSerializer.Deserialize<BoardTaskRow>(item, JsonOptions)!).ToList();
    }

    private async Task<VisibleCardRow?> LoadVisibleCardAsync(Guid teamId, BoardDispatchView view,
        CancellationToken cancellationToken)
    {
        var json = await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object(
                'cardId', c.id,
                'boardId', c.board_id,
                'title', c.title,
                'descriptionMd', c.description_md,
                'repositoryId', c.repository_id,
                'repositoryFullPath', r.full_path,
                'labelsJson', c.labels_jsonb::text,
                'cardNumber', c.card_number,
                'boardName', b.name,
                'createdDate', c.created_date,
                'repositoryVisible', (c.repository_id IS NULL OR r.id IS NOT NULL)
            )::text AS "Value"
            FROM board_card c
            JOIN board b ON b.id = c.board_id AND b.team_id = c.team_id
            JOIN board_group g ON g.id = b.group_id AND g.team_id = c.team_id
            JOIN team t ON t.id = c.team_id
            LEFT JOIN repository r ON r.id = c.repository_id AND r.team_id = c.team_id
                AND r.deleted_date IS NULL AND r.status = 'Active'
            WHERE c.team_id = {teamId} AND c.id = {view.CardId}
              AND t.deleted_date IS NULL
              AND b.deleted_date IS NULL
              AND g.deleted_date IS NULL
              AND c.deleted_date IS NULL
              AND c.archived_at IS NULL
              AND c.status = 'PendingDispatch'
              AND c.dispatch_managed = TRUE
              AND c.current_execution_request_id = {view.ExecutionRequestId}
              AND c.assignment_revision = {view.AssignmentRevision}
              AND c.board_id = {view.BoardId}
              AND c.active_lease_id IS NULL
              AND c.current_agent_run_id IS NULL
              AND NOT EXISTS (
                  SELECT 1 FROM agent_run_dispatch d
                  WHERE d.team_id = c.team_id AND d.source_kind = 'BoardCard'
                    AND d.source_id = c.id AND d.dispatch_state <> 'Settled')
              AND (c.repository_id IS NULL OR r.id IS NOT NULL)
            """).SingleOrDefaultAsync(cancellationToken);
        return json == null ? null : JsonSerializer.Deserialize<VisibleCardRow>(json, JsonOptions);
    }

    private async Task<List<AgentInstance>> LoadNotificationCandidatesAsync(BoardDispatchView view,
        CancellationToken cancellationToken)
    {
        var query = db.AgentInstance.AsNoTracking()
            .Where(row => row.TeamId == view.TeamId && row.LifecycleStatus != "Revoked");
        if (view.DispatchMode == AgentDispatchTargetModes.Instance)
        {
            if (view.TargetAgentInstanceId is not { } instanceId) return [];
            query = query.Where(row => row.Id == instanceId);
        }
        else if (view.DispatchMode == AgentDispatchTargetModes.Member)
        {
            if (view.TargetAssigneeUserId is not { } userId) return [];
            query = query.Where(row => row.OwnerUserId == userId);
        }
        else
        {
            return [];
        }
        return await query.ToListAsync(cancellationToken);
    }

    private async Task<BoardEligibilityState> BuildEligibilityStateAsync(AgentInstance instance,
        BoardEligibilityAssignment assignment, BoardEligibilityCard card, bool writerMember,
        bool memberOfTargetPool, CancellationToken cancellationToken)
    {
        var labels = await LoadInstanceLabelsAsync(instance, cancellationToken);
        var grants = await LoadActiveRepositoryGrantsAsync(instance, cancellationToken);
        var mappedRepositoryIds = await LoadMappedRepositoryIdsAsync(instance, cancellationToken);
        var capabilities = BoardDispatchEligibility.ParseCapabilities(instance.ProfileSummaryJson);
        var busy = await IsInstanceBusyAsync(instance, cancellationToken);
        return new(instance, assignment, card, labels, grants, busy, writerMember,
            MemberOfTargetPool: memberOfTargetPool,
            MappedRepositoryIds: mappedRepositoryIds,
            InstanceCapabilities: capabilities);
    }

    private async Task<IReadOnlySet<Guid>?> LoadMappedRepositoryIdsAsync(AgentInstance instance,
        CancellationToken cancellationToken)
    {
        var json = await db.AgentInstancePresence.AsNoTracking()
            .Where(row => row.TeamId == instance.TeamId && row.AgentInstanceId == instance.Id)
            .Select(row => row.ReportedCapabilitiesJson)
            .SingleOrDefaultAsync(cancellationToken);
        return AgentInstanceProfileMetadata.ParseMappedRepositoryIds(json);
    }

    private async Task<bool> IsTargetPoolMemberAsync(AgentInstance instance, string dispatchMode,
        Guid? targetPoolId, CancellationToken cancellationToken) =>
        dispatchMode != AgentDispatchTargetModes.Pool
        || (targetPoolId is { } poolId
            && await IsMemberOfActivePoolAsync(instance.TeamId, poolId, instance.Id, cancellationToken));

    private Task<bool> IsMemberOfActivePoolAsync(Guid teamId, Guid poolId, Guid instanceId,
        CancellationToken cancellationToken) =>
        (from pm in db.AgentPoolMember.AsNoTracking()
         join p in db.AgentPool.AsNoTracking()
             on new { pm.TeamId, Id = pm.PoolId } equals new { p.TeamId, p.Id }
         where pm.TeamId == teamId
             && pm.PoolId == poolId
             && pm.AgentInstanceId == instanceId
             && p.DeletedDate == null
         select pm.PoolId).AnyAsync(cancellationToken);

    private async Task<HashSet<string>> LoadInstanceLabelsAsync(AgentInstance instance, CancellationToken cancellationToken)
    {
        var labels = await db.AgentInstanceLabel.AsNoTracking()
            .Where(row => row.TeamId == instance.TeamId && row.AgentInstanceId == instance.Id)
            .Select(row => row.LabelKey).ToListAsync(cancellationToken);
        return labels.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private async Task<HashSet<Guid>> LoadActiveRepositoryGrantsAsync(AgentInstance instance,
        CancellationToken cancellationToken)
    {
        var grants = await db.AgentInstanceRepositoryGrant.AsNoTracking()
            .Where(row => row.TeamId == instance.TeamId && row.AgentInstanceId == instance.Id
                && row.RevokedAt == null)
            .Select(row => row.RepositoryId).ToListAsync(cancellationToken);
        return grants.ToHashSet();
    }

    public Task<int> CountActiveDispatchesAsync(Guid teamId, Guid instanceId, CancellationToken cancellationToken) =>
        db.AgentRunDispatch.AsNoTracking().CountAsync(row => row.TeamId == teamId
            && row.AgentInstanceId == instanceId && row.LeaseGeneration > 0
            && (row.DispatchState == AgentDispatchStates.Leased
                || row.DispatchState == AgentDispatchStates.StartGranted
                || row.DispatchState == AgentDispatchStates.Started
                || row.DispatchState == AgentDispatchStates.Uncertain), cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, int>> CountActiveDispatchesBatchAsync(Guid teamId,
        IReadOnlyCollection<Guid> instanceIds, CancellationToken cancellationToken)
    {
        if (instanceIds.Count == 0) return new Dictionary<Guid, int>();
        var ids = instanceIds.Distinct().ToArray();
        var rows = await db.AgentRunDispatch.AsNoTracking()
            .Where(row => row.TeamId == teamId
                && row.AgentInstanceId != null
                && ids.Contains(row.AgentInstanceId.Value)
                && row.LeaseGeneration > 0
                && (row.DispatchState == AgentDispatchStates.Leased
                    || row.DispatchState == AgentDispatchStates.StartGranted
                    || row.DispatchState == AgentDispatchStates.Started
                    || row.DispatchState == AgentDispatchStates.Uncertain))
            .GroupBy(row => row.AgentInstanceId!.Value)
            .Select(group => new { InstanceId = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(row => row.InstanceId, row => row.Count);
    }

    private async Task<bool> IsInstanceBusyAsync(AgentInstance instance, CancellationToken cancellationToken) =>
        await CountActiveDispatchesAsync(instance.TeamId, instance.Id, cancellationToken) >= instance.MaxConcurrentRuns;

    private async Task<bool> IsWriterMemberAsync(Guid teamId, Guid? userId, CancellationToken cancellationToken) =>
        userId is { } owner && await db.TeamMembership.AsNoTracking().AnyAsync(row => row.TeamId == teamId
            && row.UserId == owner && row.Team.DeletedDate == null && !row.User.IsBot
            && row.User.DeletedDate == null && row.User.DeactivatedAt == null
            && (row.Role == TeamRole.Member || row.Role == TeamRole.Admin || row.Role == TeamRole.Owner),
            cancellationToken);

    private async Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken)
    {
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("""
            SELECT clock_timestamp() AS "Value"
            """).SingleAsync(cancellationToken);
        return Normalize(now);
    }

    private static DateTimeOffset Normalize(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    private static string? NormalizeCommitSha(string? value, out bool valid)
    {
        valid = true;
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim().ToLowerInvariant();
        if (normalized.Length is < 7 or > 64 || normalized.Any(ch => !Uri.IsHexDigit(ch)))
        {
            valid = false;
            return null;
        }
        return normalized;
    }

    private static (string? Value, bool TooLong) NormalizeText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return (null, false);
        var normalized = value.Trim();
        return normalized.Length > maxLength ? (null, true) : (normalized, false);
    }

    private static string? CanonicalizeSelectorJson(string? json) =>
        json == null ? null : BoardDispatchSelector.Serialize(BoardDispatchSelector.Parse(json));

    private static bool Matches(CardDispatchRow row, string mode, Guid? assigneeUserId, Guid? instanceId,
        Guid? poolId, string? selectorJson, DateTimeOffset? deadline, string? commitSha, string? acceptance) =>
        row.DispatchMode == mode
        && row.TargetAssigneeUserId == assigneeUserId
        && row.TargetAgentInstanceId == instanceId
        && row.TargetAgentPoolId == poolId
        && string.Equals(CanonicalizeSelectorJson(row.DispatchSelectorJson), CanonicalizeSelectorJson(selectorJson), StringComparison.Ordinal)
        && row.DispatchDeadlineAt.HasValue && (deadline == null || row.DispatchDeadlineAt == deadline)
        && string.Equals(row.DispatchCommitSha, commitSha, StringComparison.Ordinal)
        && string.Equals(row.DispatchAcceptanceCriteria, acceptance, StringComparison.Ordinal);

    private static bool Matches(BoardDispatchView row, string mode, Guid? assigneeUserId, Guid? instanceId,
        Guid? poolId, string? selectorJson, DateTimeOffset? deadline, string? commitSha, string? acceptance) =>
        row.DispatchMode == mode
        && row.TargetAssigneeUserId == assigneeUserId
        && row.TargetAgentInstanceId == instanceId
        && row.TargetAgentPoolId == poolId
        && string.Equals(CanonicalizeSelectorJson(row.DispatchSelectorJson), CanonicalizeSelectorJson(selectorJson), StringComparison.Ordinal)
        && (deadline == null || row.DispatchDeadlineAt == deadline)
        && string.Equals(row.CommitSha, commitSha, StringComparison.Ordinal)
        && string.Equals(row.AcceptanceCriteria, acceptance, StringComparison.Ordinal);

    private static BoardDispatchView Map(AgentDispatchBoardAssignment row) => new(
        row.ExecutionRequestId, row.TeamId, row.BoardId, row.CardId, row.AssignmentRevision,
        row.DispatchMode, row.TargetAssigneeUserId, row.TargetAgentInstanceId,
        row.DispatchDeadlineAt, row.CommitSha, row.AcceptanceCriteria,
        row.CurrentAgentRunId, row.ClosedAt, row.CloseReason,
        row.TargetAgentPoolId, row.DispatchSelectorJson);

    private sealed record CardDispatchRow(
        Guid Id,
        Guid TeamId,
        Guid BoardId,
        string Status,
        string Title,
        string DescriptionMd,
        Guid? RepositoryId,
        string? LabelsJson,
        DateTimeOffset? ArchivedAt,
        DateTimeOffset? DeletedDate,
        Guid? ActiveLeaseId,
        Guid? CurrentExecutionRequestId,
        long AssignmentRevision,
        string? DispatchMode,
        Guid? TargetAssigneeUserId,
        Guid? TargetAgentInstanceId,
        Guid? TargetAgentPoolId,
        string? DispatchSelectorJson,
        DateTimeOffset? DispatchDeadlineAt,
        string? DispatchCommitSha,
        string? DispatchAcceptanceCriteria,
        Guid? CurrentAgentRunId,
        bool DispatchManaged,
        bool RepositoryVisible,
        bool BoardLive);

    private sealed record BoardTaskRow(
        Guid ExecutionRequestId,
        Guid BoardId,
        Guid CardId,
        long AssignmentRevision,
        string DispatchMode,
        Guid? TargetAssigneeUserId,
        Guid? TargetAgentInstanceId,
        Guid? TargetAgentPoolId,
        string? DispatchSelectorJson,
        DateTimeOffset DispatchDeadlineAt,
        string? CommitSha,
        string? AcceptanceCriteria,
        string Title,
        string DescriptionMd,
        Guid? RepositoryId,
        string? RepositoryFullPath,
        string LabelsJson,
        int CardNumber,
        string BoardName,
        DateTimeOffset CardCreatedDate)
    {
        public BoardEligibilityAssignment ToAssignment() => new(
            ExecutionRequestId, BoardId, CardId, AssignmentRevision, DispatchMode,
            TargetAssigneeUserId, TargetAgentInstanceId, DispatchDeadlineAt, CommitSha, AcceptanceCriteria,
            TargetAgentPoolId, DispatchSelectorJson);

        public BoardEligibilityCard ToCard() => new(
            RepositoryId, LabelsJson, Title, DescriptionMd, RepositoryId == null || RepositoryFullPath != null);
    }

    private sealed record VisibleCardRow(
        Guid CardId,
        Guid BoardId,
        string Title,
        string DescriptionMd,
        Guid? RepositoryId,
        string? RepositoryFullPath,
        string LabelsJson,
        int CardNumber,
        string BoardName,
        DateTimeOffset CreatedDate,
        bool RepositoryVisible)
    {
        public BoardEligibilityCard ToCard() => new(RepositoryId, LabelsJson, Title, DescriptionMd, RepositoryVisible);
    }

    private sealed record ExpiredDispatchCandidate(
        Guid ExecutionRequestId,
        Guid TeamId,
        Guid CardId);
}
