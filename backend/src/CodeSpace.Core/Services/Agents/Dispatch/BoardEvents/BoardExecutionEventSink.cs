using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Core.Services.Agents.Dispatch.Ports;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Events = CodeSpace.Messages.Agents.AgentDispatchEventKinds;
using States = CodeSpace.Messages.Agents.AgentDispatchStates;

namespace CodeSpace.Core.Services.Agents.Dispatch.BoardEvents;

/// <summary>
/// 真实看板回写接收器。接收器使用独立作用域和独立事务，按 (agentRunId, eventSeq) 先占回执，
/// 再以参数化 SQL 更新真实 board_* 表；外层发件箱事件行始终不进入本事务的锁范围。
/// </summary>
public sealed class BoardExecutionEventSink : IBoardExecutionEventSink
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const string PendingDispatch = "PendingDispatch";
    private const string PendingReview = "PendingReview";
    private const string Done = "Done";
    private const string OnDelivery = "OnDelivery";
    private const string ExternalConfirm = "ExternalConfirm";
    private const string ProcessingOutcome = "Processing";
    private const string AppliedOutcome = "Applied";
    private const string HistoryOnlyOutcome = "HistoryOnly";
    private const string RequeuedOutcome = "Requeued";
    private const string StoppedOutcome = "Stopped";
    private const string TargetDeletedOutcome = "TargetDeleted";
    private const string TargetArchivedOutcome = "TargetArchived";
    private const string CompletedEventType = "Completed";

    private readonly CodeSpaceDbContext _db;
    private readonly IPostCommitActions _postCommit;
    private readonly AgentDispatchRequestIdentityStore _identities;
    private readonly BoardDispatchLifecycleService _boardDispatches;
    private readonly IReadOnlyList<IBoardExecutionEventCommittedNotifier> _committedNotifiers;
    private readonly ILogger<BoardExecutionEventSink> _logger;

    public BoardExecutionEventSink(
        CodeSpaceDbContext db,
        IPostCommitActions postCommit,
        AgentDispatchRequestIdentityStore identities,
        BoardDispatchLifecycleService boardDispatches,
        IEnumerable<IBoardExecutionEventCommittedNotifier> committedNotifiers,
        ILogger<BoardExecutionEventSink> logger)
    {
        _db = db;
        _postCommit = postCommit;
        _identities = identities;
        _boardDispatches = boardDispatches;
        _committedNotifiers = committedNotifiers?.ToArray() ?? Array.Empty<IBoardExecutionEventCommittedNotifier>();
        _logger = logger;
    }

    public async Task<BoardEventDeliveryResult> DeliverAsync(
        BoardExecutionEventEnvelope envelope,
        CancellationToken cancellationToken)
    {
        if (!BoardExecutionEventMapper.TryMap(envelope, out var projection))
        {
            _logger.LogError(
                "看板事件信封无效，拒绝回写：run {AgentRunId} seq {EventSeq} kind {EventKind}",
                envelope.AgentRunId, envelope.EventSeq, envelope.EventKind);
            return new BoardEventDeliveryResult(false);
        }

        if (!await IsBoardStorageAvailableAsync(cancellationToken).ConfigureAwait(false))
        {
            _logger.LogDebug(
                "看板表尚不可用，事件保持待投递：run {AgentRunId} seq {EventSeq}",
                envelope.AgentRunId, envelope.EventSeq);
            return new BoardEventDeliveryResult(false);
        }

        var dispatch = await _db.AgentRunDispatch.AsNoTracking()
            .SingleOrDefaultAsync(row => row.AgentRunId == envelope.AgentRunId, cancellationToken)
            .ConfigureAwait(false);
        if (dispatch == null || !Matches(envelope, dispatch))
        {
            _logger.LogError(
                "看板事件与持久派发不匹配，隔离待调查：run {AgentRunId} seq {EventSeq}",
                envelope.AgentRunId, envelope.EventSeq);
            return new BoardEventDeliveryResult(false);
        }

        var sourceEvent = await _db.AgentRunDispatchEvent.AsNoTracking()
            .Where(row => row.AgentRunId == envelope.AgentRunId && row.EventSeq == envelope.EventSeq)
            .Select(row => new { row.EventKind, row.ReportId })
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (sourceEvent == null
            || !string.Equals(sourceEvent.EventKind, envelope.EventKind, StringComparison.Ordinal))
        {
            _logger.LogError(
                "看板事件与原派发事件不一致：run {AgentRunId} seq {EventSeq} kind {EventKind}",
                envelope.AgentRunId, envelope.EventSeq, envelope.EventKind);
            return new BoardEventDeliveryResult(false);
        }

        PostCommitWork? postCommitWork = null;
        await using (var transaction = await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken)
                         .ConfigureAwait(false))
        {
            if (!await TryInsertReceiptAsync(envelope, cancellationToken).ConfigureAwait(false))
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new BoardEventDeliveryResult(true);
            }

            var card = await LockCardAsync(dispatch.TeamId, dispatch.SourceId, cancellationToken).ConfigureAwait(false);
            if (card == null || card.DeletedDate.HasValue || !card.BoardLive)
            {
                _logger.LogInformation(
                    "看板目标已删除，结束投递并留存回执：run {AgentRunId} seq {EventSeq} card {CardId}",
                    envelope.AgentRunId, envelope.EventSeq, dispatch.SourceId);
                await SetReceiptOutcomeAsync(envelope, TargetDeletedOutcome, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new BoardEventDeliveryResult(true);
            }

            if (card.ArchivedAt.HasValue)
            {
                _logger.LogInformation(
                    "看板目标已归档，结束投递并留存回执：run {AgentRunId} seq {EventSeq} card {CardId}",
                    envelope.AgentRunId, envelope.EventSeq, dispatch.SourceId);
                await SetReceiptOutcomeAsync(envelope, TargetArchivedOutcome, cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return new BoardEventDeliveryResult(true);
            }

            var assignment = await LockAssignmentAsync(envelope.ExecutionRequestId, cancellationToken)
                .ConfigureAwait(false);
            if (assignment == null || !Matches(dispatch, assignment, card))
            {
                _logger.LogError(
                    "看板卡片与分派记录不匹配，隔离待调查：run {AgentRunId} seq {EventSeq}",
                    envelope.AgentRunId, envelope.EventSeq);
                await RemoveReceiptAsync(envelope, cancellationToken).ConfigureAwait(false);
                return new BoardEventDeliveryResult(false);
            }

            var sameRequest = card.CurrentExecutionRequestId == assignment.ExecutionRequestId
                && card.AssignmentRevision == assignment.AssignmentRevision;
            var sameRun = sameRequest
                && card.CurrentAgentRunId == envelope.AgentRunId
                && assignment.CurrentAgentRunId == envelope.AgentRunId;
            var detachedAfterClose = !sameRequest
                && card.CurrentExecutionRequestId == null
                && card.AssignmentRevision == assignment.AssignmentRevision
                && card.CurrentAgentRunId == envelope.AgentRunId
                && assignment.CurrentAgentRunId == envelope.AgentRunId
                && assignment.ClosedAt.HasValue
                && string.Equals(card.Status, "InProgress", StringComparison.Ordinal);
            if (sameRequest && !sameRun)
            {
                _logger.LogError(
                    "看板当前运行与派发记录不一致，隔离待调查：run {AgentRunId} seq {EventSeq}",
                    envelope.AgentRunId, envelope.EventSeq);
                await RemoveReceiptAsync(envelope, cancellationToken).ConfigureAwait(false);
                return new BoardEventDeliveryResult(false);
            }

            var liveDispatchState = await _db.AgentRunDispatch.AsNoTracking()
                .Where(row => row.AgentRunId == envelope.AgentRunId)
                .Select(row => row.DispatchState)
                .SingleAsync(cancellationToken)
                .ConfigureAwait(false);
            var now = NormalizeTime(await NowAsync(cancellationToken).ConfigureAwait(false));
            var context = new ApplicationContext(
                envelope,
                projection,
                dispatch,
                assignment,
                card,
                sourceEvent.ReportId,
                liveDispatchState,
                now,
                sameRun,
                detachedAfterClose);

            var applied = await ApplyAsync(context, cancellationToken).ConfigureAwait(false);
            if (applied == null)
            {
                await RemoveReceiptAsync(envelope, cancellationToken).ConfigureAwait(false);
                return new BoardEventDeliveryResult(false);
            }

            await SetReceiptOutcomeAsync(envelope, applied.ReceiptOutcome, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            postCommitWork = applied.PostCommitWork;
        }

        if (postCommitWork != null)
            await RunPostCommitAsync(postCommitWork, cancellationToken).ConfigureAwait(false);

        return new BoardEventDeliveryResult(true);
    }

    private async Task<ApplicationResult?> ApplyAsync(ApplicationContext context, CancellationToken cancellationToken)
    {
        switch (context.Projection.EventType)
        {
            case Events.Claimed:
            case Events.StartGranted:
            case Events.RunStarted:
            {
                if (!IsCurrent(context))
                    return await WriteHistoryOnlyAsync(context, context.Projection.ResultingStatus, null, cancellationToken)
                        .ConfigureAwait(false);

                if (context.Card.Status == PendingDispatch)
                    await EnsureInProgressAsync(context, cancellationToken).ConfigureAwait(false);

                await InsertTimelineAsync(
                    context,
                    context.Projection.EventType,
                    ActorType(context, context.Projection.EventType),
                    ActorId(context, context.Projection.EventType),
                    ActorName(context, context.Projection.EventType),
                    context.Projection.BodyMd,
                    historyOnly: false,
                    resultingStatus: context.Projection.ResultingStatus,
                    completionPolicy: context.Card.CompletionPolicy,
                    eventSubSequence: 0,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return new ApplicationResult(AppliedOutcome);
            }
            case Events.ProgressReported:
            {
                var current = IsCurrent(context);
                await InsertTimelineAsync(
                    context,
                    context.Projection.EventType,
                    ActorType(context, context.Projection.EventType),
                    ActorId(context, context.Projection.EventType),
                    ActorName(context, context.Projection.EventType),
                    context.Projection.BodyMd,
                    historyOnly: !current,
                    resultingStatus: current ? context.Card.Status : null,
                    completionPolicy: null,
                    eventSubSequence: 0,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return new ApplicationResult(current ? AppliedOutcome : HistoryOnlyOutcome);
            }
            case Events.MarkedUncertain:
            {
                var current = IsCurrent(context);
                var liveApplied = current
                    && context.LiveDispatchState is not (States.Started or States.StartGranted or States.Settled);
                if (liveApplied && context.Card.Status == PendingDispatch)
                    await EnsureInProgressAsync(context, cancellationToken).ConfigureAwait(false);

                await InsertTimelineAsync(
                    context,
                    context.Projection.EventType,
                    ActorType(context, context.Projection.EventType),
                    ActorId(context, context.Projection.EventType),
                    ActorName(context, context.Projection.EventType),
                    context.Projection.BodyMd,
                    historyOnly: !liveApplied,
                    resultingStatus: liveApplied
                        ? context.Card.Status == PendingDispatch ? "InProgress" : context.Card.Status
                        : context.Card.Status,
                    completionPolicy: null,
                    eventSubSequence: 0,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return new ApplicationResult(liveApplied ? AppliedOutcome : HistoryOnlyOutcome);
            }
            case Events.Delivered:
                return await ApplyDeliveredAsync(context, cancellationToken).ConfigureAwait(false);
            case Events.Failed:
            case Events.Cancelled:
                return await ApplyFailureAsync(context, context.Projection.EventType, cancellationToken)
                    .ConfigureAwait(false);
            case Events.ForceReleased:
                return await ApplyForceReleasedAsync(context, cancellationToken).ConfigureAwait(false);
            case Events.ReleasedBeforeStart:
                return await ApplyReleasedBeforeStartAsync(context, cancellationToken).ConfigureAwait(false);
            default:
                return null;
        }
    }

    private async Task<ApplicationResult?> ApplyDeliveredAsync(
        ApplicationContext context,
        CancellationToken cancellationToken)
    {
        var policy = NormalizeCompletionPolicy(context.Card.CompletionPolicy);
        var resultingStatus = ResolveDeliveryStatus(policy);
        if ((!IsBoundToRun(context) && !context.DetachedAfterClose)
            || context.Card.DeliveredAt.HasValue
            || context.Card.CompletedAt.HasValue
            || context.Card.Status is PendingReview or Done)
        {
            return await WriteHistoryOnlyAsync(context, resultingStatus, policy, cancellationToken)
                .ConfigureAwait(false);
        }

        var eventTime = NormalizeTime(context.Envelope.CreatedAt);
        var completedImmediately = policy == OnDelivery && !context.Card.CompletedAt.HasValue;
        var summary = context.Projection.Summary
            ?? "系统摘要：执行端未提供交付摘要，已按成功完成处理。";

        var deliverableBranch = ResolveDeliverableBranch(context.Projection);
        var updated = context.DetachedAfterClose
            ? await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE board_card
                SET status = {resultingStatus},
                    delivered_at = {eventTime},
                    delivery_summary = {summary},
                    pr_url = COALESCE({context.Projection.PrUrl}, pr_url),
                    produced_branch = CASE WHEN NULLIF(BTRIM({deliverableBranch}), '') IS NOT NULL THEN NULLIF(BTRIM({deliverableBranch}), '') ELSE produced_branch END,
                    changed_files_count = CASE WHEN NULLIF(BTRIM({deliverableBranch}), '') IS NOT NULL THEN {context.Projection.ChangedFilesCount} ELSE changed_files_count END,
                    completed_at = CASE WHEN {completedImmediately}
                        THEN COALESCE(completed_at, {eventTime})
                        ELSE completed_at END,
                    active_lease_id = NULL,
                    current_execution_request_id = NULL,
                    current_agent_run_id = NULL,
                    dispatch_closed_at = COALESCE(dispatch_closed_at, {eventTime}),
                    dispatch_closed_reason = COALESCE(dispatch_closed_reason, 'Delivered'),
                    last_modified_date = {eventTime}
                WHERE team_id = {context.Assignment.TeamId}
                  AND id = {context.Assignment.CardId}
                  AND current_execution_request_id IS NULL
                  AND assignment_revision = {context.Assignment.AssignmentRevision}
                  AND current_agent_run_id = {context.Envelope.AgentRunId}
                  AND status = 'InProgress'
                """, cancellationToken).ConfigureAwait(false)
            : await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE board_card
                SET status = {resultingStatus},
                    delivered_at = {eventTime},
                    delivery_summary = {summary},
                    pr_url = COALESCE({context.Projection.PrUrl}, pr_url),
                    produced_branch = CASE WHEN NULLIF(BTRIM({deliverableBranch}), '') IS NOT NULL THEN NULLIF(BTRIM({deliverableBranch}), '') ELSE produced_branch END,
                    changed_files_count = CASE WHEN NULLIF(BTRIM({deliverableBranch}), '') IS NOT NULL THEN {context.Projection.ChangedFilesCount} ELSE changed_files_count END,
                    completed_at = CASE WHEN {completedImmediately}
                        THEN COALESCE(completed_at, {eventTime})
                        ELSE completed_at END,
                    active_lease_id = NULL,
                    current_execution_request_id = NULL,
                    current_agent_run_id = NULL,
                    dispatch_closed_at = COALESCE(dispatch_closed_at, {eventTime}),
                    dispatch_closed_reason = COALESCE(dispatch_closed_reason, 'Delivered'),
                    last_modified_date = {eventTime}
                WHERE team_id = {context.Assignment.TeamId}
                  AND id = {context.Assignment.CardId}
                  AND current_execution_request_id = {context.Assignment.ExecutionRequestId}
                  AND assignment_revision = {context.Assignment.AssignmentRevision}
                  AND current_agent_run_id = {context.Envelope.AgentRunId}
                """, cancellationToken).ConfigureAwait(false);
        if (updated != 1) return null;

        await _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE agent_dispatch_board_assignment
            SET closed_at = COALESCE(closed_at, {eventTime}),
                close_reason = CASE WHEN closed_at IS NULL THEN 'Delivered' ELSE close_reason END,
                updated_at = {context.Now}
            WHERE team_id = {context.Assignment.TeamId}
              AND execution_request_id = {context.Assignment.ExecutionRequestId}
            """, cancellationToken).ConfigureAwait(false);

        await InsertTimelineAsync(
            context,
            Events.Delivered,
            ActorType(context, Events.Delivered),
            ActorId(context, Events.Delivered),
            ActorName(context, Events.Delivered),
            summary,
            historyOnly: false,
            resultingStatus: resultingStatus,
            completionPolicy: policy,
            eventSubSequence: 0,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (completedImmediately)
        {
            await InsertTimelineAsync(
                context,
                CompletedEventType,
                "System",
                null,
                "WP5",
                "CompletionPolicy = OnDelivery，交付后自动完成。",
                historyOnly: false,
                resultingStatus: Done,
                completionPolicy: policy,
                eventSubSequence: 1,
                cancellationToken: cancellationToken,
                systemGenerated: true,
                eventKindOverride: CompletedEventType,
                sourceEventKind: Events.Delivered,
                sourceEventSeq: context.Envelope.EventSeq).ConfigureAwait(false);
        }

        return new ApplicationResult(
            AppliedOutcome,
            new PostCommitWork(
                context.Assignment.TeamId,
                context.Assignment.CardId,
                NotifyCardChanged: context.Projection.RequiresWaitNotification,
                ReplacementExecutionRequestId: null));
    }

    private async Task<ApplicationResult?> ApplyFailureAsync(
        ApplicationContext context,
        string eventType,
        CancellationToken cancellationToken)
    {
        var policy = NormalizeCompletionPolicy(context.Card.CompletionPolicy);
        if (!IsBoundToRun(context) && !context.DetachedAfterClose)
            return await WriteHistoryOnlyAsync(context, PendingDispatch, policy, cancellationToken).ConfigureAwait(false);

        var eventTime = NormalizeTime(context.Envelope.CreatedAt);
        if (!await ReleaseCardAsync(context, eventType, eventTime, cancellationToken).ConfigureAwait(false))
            return null;
        await CloseAssignmentAsync(context, eventTime, eventType, cancellationToken).ConfigureAwait(false);

        await InsertTimelineAsync(
            context,
            eventType,
            ActorType(context, eventType),
            ActorId(context, eventType),
            ActorName(context, eventType),
            context.Projection.BodyMd,
            historyOnly: false,
            resultingStatus: PendingDispatch,
            completionPolicy: policy,
            eventSubSequence: 0,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ApplicationResult(AppliedOutcome);
    }

    private async Task<ApplicationResult?> ApplyForceReleasedAsync(
        ApplicationContext context,
        CancellationToken cancellationToken)
    {
        var policy = NormalizeCompletionPolicy(context.Card.CompletionPolicy);
        if (!IsBoundToRun(context) && !context.DetachedAfterClose)
            return await WriteHistoryOnlyAsync(context, PendingDispatch, policy, cancellationToken).ConfigureAwait(false);

        var eventTime = NormalizeTime(context.Envelope.CreatedAt);
        if (!await ReleaseCardAsync(context, Events.ForceReleased, eventTime, cancellationToken).ConfigureAwait(false))
            return null;
        await CloseAssignmentAsync(context, eventTime, Events.ForceReleased, cancellationToken).ConfigureAwait(false);

        await InsertTimelineAsync(
            context,
            Events.ForceReleased,
            "System",
            null,
            "WP5",
            context.Projection.Reason ?? context.Projection.BodyMd,
            historyOnly: false,
            resultingStatus: PendingDispatch,
            completionPolicy: policy,
            eventSubSequence: 0,
            cancellationToken: cancellationToken,
            forceReleased: true).ConfigureAwait(false);
        return new ApplicationResult(AppliedOutcome);
    }

    private async Task<ApplicationResult?> ApplyReleasedBeforeStartAsync(
        ApplicationContext context,
        CancellationToken cancellationToken)
    {
        var policy = NormalizeCompletionPolicy(context.Card.CompletionPolicy);
        if (!IsBoundToRun(context) && !context.DetachedAfterClose)
            return await WriteHistoryOnlyAsync(context, PendingDispatch, policy, cancellationToken).ConfigureAwait(false);

        var eventTime = NormalizeTime(context.Envelope.CreatedAt);
        if (context.Assignment.ClosedAt.HasValue)
        {
            var closedAt = NormalizeTime(context.Assignment.ClosedAt.Value);
            var reason = context.Assignment.CloseReason ?? Events.ReleasedBeforeStart;
            if (!await ReleaseCardAsync(context, reason, closedAt, cancellationToken).ConfigureAwait(false))
                return null;

            await InsertTimelineAsync(
                context,
                Events.ReleasedBeforeStart,
                ActorType(context, Events.ReleasedBeforeStart),
                ActorId(context, Events.ReleasedBeforeStart),
                ActorName(context, Events.ReleasedBeforeStart),
                context.Projection.BodyMd,
                historyOnly: false,
                resultingStatus: PendingDispatch,
                completionPolicy: policy,
                eventSubSequence: 0,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return new ApplicationResult(StoppedOutcome);
        }

        var stillValid = context.Card.BoardLive
            && !context.Card.ArchivedAt.HasValue
            && !context.Card.DeletedDate.HasValue
            && context.Assignment.DispatchDeadlineAt > context.Now
            && context.Assignment.AssignmentRevision < long.MaxValue;
        if (!stillValid)
        {
            if (!await ReleaseCardAsync(context, Events.ReleasedBeforeStart, eventTime, cancellationToken)
                    .ConfigureAwait(false))
                return null;
            await CloseAssignmentAsync(context, eventTime, Events.ReleasedBeforeStart, cancellationToken)
                .ConfigureAwait(false);

            await InsertTimelineAsync(
                context,
                Events.ReleasedBeforeStart,
                ActorType(context, Events.ReleasedBeforeStart),
                ActorId(context, Events.ReleasedBeforeStart),
                ActorName(context, Events.ReleasedBeforeStart),
                context.Projection.BodyMd,
                historyOnly: false,
                resultingStatus: PendingDispatch,
                completionPolicy: policy,
                eventSubSequence: 0,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return new ApplicationResult(StoppedOutcome);
        }

        var replacementRequestId = Guid.NewGuid();
        var replacementRevision = context.Assignment.AssignmentRevision + 1;
        var fingerprint = BuildReplacementFingerprint(context, replacementRevision);
        var reservation = await _identities.ReserveAsync(
            context.Assignment.TeamId,
            replacementRequestId,
            AgentDispatchSourceKinds.BoardCard,
            context.Assignment.CardId,
            context.Assignment.BoardId,
            cancellationToken,
            fingerprint).ConfigureAwait(false);
        if (reservation.Error != null)
        {
            _logger.LogError(
                "启动前释放后生成新请求失败：{Error} run {AgentRunId} seq {EventSeq}",
                reservation.Error, context.Envelope.AgentRunId, context.Envelope.EventSeq);
            return null;
        }

        await CloseAssignmentAsync(context, eventTime, Events.ReleasedBeforeStart, cancellationToken)
            .ConfigureAwait(false);
        var insertedAssignment = await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO agent_dispatch_board_assignment (
                execution_request_id, team_id, board_id, card_id, assignment_revision, dispatch_mode,
                target_assignee_user_id, target_agent_instance_id, target_agent_pool_id,
                dispatch_selector_jsonb, dispatch_deadline_at, commit_sha, acceptance_criteria,
                created_at, updated_at)
            VALUES (
                {replacementRequestId}, {context.Assignment.TeamId}, {context.Assignment.BoardId},
                {context.Assignment.CardId}, {replacementRevision}, {context.Assignment.DispatchMode},
                {context.Assignment.TargetAssigneeUserId}, {context.Assignment.TargetAgentInstanceId},
                {context.Assignment.TargetAgentPoolId},
                CAST({context.Assignment.DispatchSelectorJson} AS jsonb),
                {context.Assignment.DispatchDeadlineAt}, {context.Assignment.CommitSha},
                {context.Assignment.AcceptanceCriteria}, {context.Now}, {context.Now})
            """, cancellationToken).ConfigureAwait(false);
        if (insertedAssignment != 1) return null;

        var updatedCard = await _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE board_card
            SET current_execution_request_id = {replacementRequestId},
                assignment_revision = {replacementRevision},
                current_agent_run_id = NULL,
                active_lease_id = NULL,
                status = 'PendingDispatch',
                delivered_at = NULL,
                delivery_summary = NULL,
                pr_url = NULL,
                dispatch_closed_at = NULL,
                dispatch_closed_reason = NULL,
                dispatch_managed = TRUE,
                last_modified_date = {context.Now}
            WHERE team_id = {context.Assignment.TeamId}
              AND id = {context.Assignment.CardId}
              AND current_execution_request_id = {context.Assignment.ExecutionRequestId}
              AND assignment_revision = {context.Assignment.AssignmentRevision}
              AND current_agent_run_id = {context.Envelope.AgentRunId}
            """, cancellationToken).ConfigureAwait(false);
        if (updatedCard != 1) return null;

        await InsertTimelineAsync(
            context,
            Events.ReleasedBeforeStart,
            ActorType(context, Events.ReleasedBeforeStart),
            ActorId(context, Events.ReleasedBeforeStart),
            ActorName(context, Events.ReleasedBeforeStart),
            context.Projection.BodyMd,
            historyOnly: false,
            resultingStatus: PendingDispatch,
            completionPolicy: policy,
            eventSubSequence: 0,
            cancellationToken: cancellationToken,
            replacementExecutionRequestId: replacementRequestId,
            replacementAssignmentRevision: replacementRevision).ConfigureAwait(false);

        return new ApplicationResult(
            RequeuedOutcome,
            new PostCommitWork(
                context.Assignment.TeamId,
                context.Assignment.CardId,
                NotifyCardChanged: false,
                ReplacementExecutionRequestId: replacementRequestId));
    }

    private async Task<ApplicationResult> WriteHistoryOnlyAsync(
        ApplicationContext context,
        string? resultingStatus,
        string? completionPolicy,
        CancellationToken cancellationToken)
    {
        await InsertTimelineAsync(
            context,
            context.Projection.EventType,
            ActorType(context, context.Projection.EventType),
            ActorId(context, context.Projection.EventType),
            ActorName(context, context.Projection.EventType),
            context.Projection.BodyMd,
            historyOnly: true,
            resultingStatus: resultingStatus,
            completionPolicy: completionPolicy,
            eventSubSequence: 0,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return new ApplicationResult(HistoryOnlyOutcome);
    }

    private async Task InsertTimelineAsync(
        ApplicationContext context,
        string eventType,
        string actorType,
        Guid? actorId,
        string actorName,
        string? bodyMd,
        bool historyOnly,
        string? resultingStatus,
        string? completionPolicy,
        int eventSubSequence,
        CancellationToken cancellationToken,
        bool systemGenerated = false,
        string? eventKindOverride = null,
        string? sourceEventKind = null,
        long? sourceEventSeq = null,
        Guid? replacementExecutionRequestId = null,
        long? replacementAssignmentRevision = null,
        bool forceReleased = false)
    {
        var payload = BuildPayload(
            context,
            eventKindOverride ?? context.Projection.EventType,
            historyOnly,
            resultingStatus,
            completionPolicy,
            eventSubSequence,
            systemGenerated,
            sourceEventKind,
            sourceEventSeq,
            replacementExecutionRequestId,
            replacementAssignmentRevision,
            forceReleased);
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        var createdDate = NormalizeTime(context.Envelope.CreatedAt);
        await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO board_card_event (
                id, team_id, card_id, event_type, actor_type, actor_id,
                actor_name_snapshot, body_md, payload_jsonb, created_date)
            VALUES (
                {Guid.NewGuid()}, {context.Assignment.TeamId}, {context.Assignment.CardId},
                {eventType}, {actorType}, {actorId}, {actorName}, {bodyMd},
                CAST({payloadJson} AS jsonb), {createdDate})
            """, cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, object?> BuildPayload(
        ApplicationContext context,
        string eventKind,
        bool historyOnly,
        string? resultingStatus,
        string? completionPolicy,
        int eventSubSequence,
        bool systemGenerated,
        string? sourceEventKind,
        long? sourceEventSeq,
        Guid? replacementExecutionRequestId,
        long? replacementAssignmentRevision,
        bool forceReleased)
    {
        var envelope = context.Envelope;
        var projection = context.Projection;
        var payload = new Dictionary<string, object?>
        {
            ["agentRunId"] = envelope.AgentRunId,
            ["eventSeq"] = envelope.EventSeq.ToString(CultureInfo.InvariantCulture),
            ["eventKind"] = eventKind,
            ["executionRequestId"] = envelope.ExecutionRequestId,
            ["assignmentRevision"] = envelope.AssignmentRevision.ToString(CultureInfo.InvariantCulture),
            ["originalEventAt"] = NormalizeTime(envelope.CreatedAt),
            ["agentHostType"] = envelope.AgentHostType,
            ["dispatchState"] = context.LiveDispatchState,
            ["snapshotDispatchState"] = envelope.DispatchState,
            ["runStatus"] = envelope.RunStatus.ToString(),
            ["historyOnly"] = historyOnly,
            ["eventSubSequence"] = eventSubSequence,
            ["returnToPending"] = projection.ReturnToPending,
        };

        if (envelope.AgentInstanceId is { } instanceId) payload["agentInstanceId"] = instanceId;
        if (context.ReportId is { } reportId) payload["reportId"] = reportId;
        if (projection.SummarySource is { } summarySource) payload["summarySource"] = summarySource;
        if (projection.Summary is { } summary) payload["summary"] = summary;
        if (projection.ProgressMessage is { } progressMessage) payload["progressMessage"] = progressMessage;
        if (projection.ReportedOutcome is { } outcome) payload["outcome"] = outcome;
        if (resultingStatus is { } status) payload["resultingStatus"] = status;
        if (completionPolicy is { } policy) payload["completionPolicy"] = policy;
        if (projection.PrUrl is { } prUrl) payload["prUrl"] = prUrl;
        if (projection.BranchName is { } branchName) payload["branchName"] = branchName;
        if (projection.ChangedFilesCount is { } changedFilesCount) payload["changedFilesCount"] = changedFilesCount;
        if (projection.Verification is { } verification) payload["verification"] = verification;
        if (projection.Reason is { } reason) payload["reason"] = reason;
        if (projection.DegradedFields.Count > 0) payload["degradedFields"] = projection.DegradedFields;
        if (systemGenerated) payload["systemGenerated"] = true;
        if (sourceEventKind is { } sourceKind) payload["sourceEventKind"] = sourceKind;
        if (sourceEventSeq is { } sourceSeq)
            payload["sourceEventSeq"] = sourceSeq.ToString(CultureInfo.InvariantCulture);
        if (replacementExecutionRequestId is { } replacement)
            payload["replacementExecutionRequestId"] = replacement;
        if (replacementAssignmentRevision is { } replacementRev)
            payload["replacementAssignmentRevision"] = replacementRev.ToString(CultureInfo.InvariantCulture);
        if (forceReleased) payload["forceReleased"] = true;
        return payload;
    }

    private static string? ResolveDeliverableBranch(BoardExecutionEventProjection projection) =>
        !string.IsNullOrWhiteSpace(projection.BranchName) && projection.ChangedFilesCount is null or > 0
            ? projection.BranchName.Trim()
            : null;

    private async Task<bool> ReleaseCardAsync(
        ApplicationContext context,
        string reason,
        DateTimeOffset closedAt,
        CancellationToken cancellationToken)
    {
        var deliverableBranch = ResolveDeliverableBranch(context.Projection);
        var updated = context.DetachedAfterClose
            ? await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE board_card
                SET status = 'PendingDispatch',
                    active_lease_id = NULL,
                    current_execution_request_id = NULL,
                    current_agent_run_id = NULL,
                    dispatch_closed_at = COALESCE(dispatch_closed_at, {closedAt}),
                    dispatch_closed_reason = COALESCE(dispatch_closed_reason, {reason}),
                    delivered_at = NULL,
                    delivery_summary = NULL,
                    pr_url = NULL,
                    produced_branch = CASE WHEN NULLIF(BTRIM({deliverableBranch}), '') IS NOT NULL THEN NULLIF(BTRIM({deliverableBranch}), '') ELSE produced_branch END,
                    changed_files_count = CASE WHEN NULLIF(BTRIM({deliverableBranch}), '') IS NOT NULL THEN {context.Projection.ChangedFilesCount} ELSE changed_files_count END,
                    last_modified_date = {closedAt}
                WHERE team_id = {context.Assignment.TeamId}
                  AND id = {context.Assignment.CardId}
                  AND current_execution_request_id IS NULL
                  AND assignment_revision = {context.Assignment.AssignmentRevision}
                  AND current_agent_run_id = {context.Envelope.AgentRunId}
                  AND status = 'InProgress'
                """, cancellationToken).ConfigureAwait(false)
            : await _db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE board_card
                SET status = 'PendingDispatch',
                    active_lease_id = NULL,
                    current_execution_request_id = NULL,
                    current_agent_run_id = NULL,
                    dispatch_closed_at = {closedAt},
                    dispatch_closed_reason = {reason},
                    delivered_at = NULL,
                    delivery_summary = NULL,
                    pr_url = NULL,
                    produced_branch = CASE WHEN NULLIF(BTRIM({deliverableBranch}), '') IS NOT NULL THEN NULLIF(BTRIM({deliverableBranch}), '') ELSE produced_branch END,
                    changed_files_count = CASE WHEN NULLIF(BTRIM({deliverableBranch}), '') IS NOT NULL THEN {context.Projection.ChangedFilesCount} ELSE changed_files_count END,
                    last_modified_date = {closedAt}
                WHERE team_id = {context.Assignment.TeamId}
                  AND id = {context.Assignment.CardId}
                  AND current_execution_request_id = {context.Assignment.ExecutionRequestId}
                  AND assignment_revision = {context.Assignment.AssignmentRevision}
                  AND current_agent_run_id = {context.Envelope.AgentRunId}
                """, cancellationToken).ConfigureAwait(false);
        return updated == 1;
    }

    private Task CloseAssignmentAsync(
        ApplicationContext context,
        DateTimeOffset closedAt,
        string closeReason,
        CancellationToken cancellationToken) =>
        _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE agent_dispatch_board_assignment
            SET closed_at = COALESCE(closed_at, {closedAt}),
                close_reason = CASE WHEN closed_at IS NULL THEN {closeReason} ELSE close_reason END,
                updated_at = {context.Now}
            WHERE team_id = {context.Assignment.TeamId}
              AND execution_request_id = {context.Assignment.ExecutionRequestId}
            """, cancellationToken);

    private Task EnsureInProgressAsync(ApplicationContext context, CancellationToken cancellationToken) =>
        _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE board_card
            SET status = 'InProgress',
                last_modified_date = {NormalizeTime(context.Envelope.CreatedAt)}
            WHERE team_id = {context.Assignment.TeamId}
              AND id = {context.Assignment.CardId}
              AND status = 'PendingDispatch'
              AND current_execution_request_id = {context.Assignment.ExecutionRequestId}
              AND assignment_revision = {context.Assignment.AssignmentRevision}
              AND current_agent_run_id = {context.Envelope.AgentRunId}
            """, cancellationToken);

    private async Task<bool> IsBoardStorageAvailableAsync(CancellationToken cancellationToken) =>
        await _db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('board_card') IS NOT NULL
               AND to_regclass('board') IS NOT NULL
               AND to_regclass('board_group') IS NOT NULL
               AND to_regclass('board_card_event') IS NOT NULL
               AND to_regclass('agent_dispatch_request') IS NOT NULL
               AND to_regclass('agent_dispatch_board_assignment') IS NOT NULL
               AND to_regclass('agent_dispatch_board_receipt') IS NOT NULL AS "Value"
            """).SingleAsync(cancellationToken).ConfigureAwait(false);

    private async Task<BoardCardRow?> LockCardAsync(
        Guid teamId,
        Guid cardId,
        CancellationToken cancellationToken)
    {
        var json = await _db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object(
                'id', c.id,
                'teamId', c.team_id,
                'boardId', c.board_id,
                'status', c.status,
                'completionPolicy', c.completion_policy,
                'archivedAt', c.archived_at,
                'deletedDate', c.deleted_date,
                'activeLeaseId', c.active_lease_id,
                'currentExecutionRequestId', c.current_execution_request_id,
                'assignmentRevision', c.assignment_revision,
                'currentAgentRunId', c.current_agent_run_id,
                'deliveredAt', c.delivered_at,
                'completedAt', c.completed_at,
                'prUrl', c.pr_url,
                'deliverySummary', c.delivery_summary,
                'boardLive', (b.deleted_date IS NULL AND g.deleted_date IS NULL)
            )::text AS "Value"
            FROM board_card c
            JOIN board b ON b.id = c.board_id AND b.team_id = c.team_id
            JOIN board_group g ON g.id = b.group_id AND g.team_id = c.team_id
            WHERE c.team_id = {teamId} AND c.id = {cardId}
            FOR UPDATE OF c
            """).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return json == null ? null : JsonSerializer.Deserialize<BoardCardRow>(json, JsonOptions);
    }

    private Task<AgentDispatchBoardAssignment?> LockAssignmentAsync(
        Guid executionRequestId,
        CancellationToken cancellationToken) =>
        _db.AgentDispatchBoardAssignment.FromSqlInterpolated($"""
            SELECT * FROM agent_dispatch_board_assignment
            WHERE execution_request_id = {executionRequestId}
            FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(cancellationToken);

    private async Task<bool> TryInsertReceiptAsync(
        BoardExecutionEventEnvelope envelope,
        CancellationToken cancellationToken)
    {
        var affected = await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO agent_dispatch_board_receipt (agent_run_id, event_seq, outcome)
            VALUES ({envelope.AgentRunId}, {envelope.EventSeq}, {ProcessingOutcome})
            ON CONFLICT (agent_run_id, event_seq) DO NOTHING
            """, cancellationToken).ConfigureAwait(false);
        return affected == 1;
    }

    private Task SetReceiptOutcomeAsync(
        BoardExecutionEventEnvelope envelope,
        string outcome,
        CancellationToken cancellationToken) =>
        _db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE agent_dispatch_board_receipt
            SET outcome = {outcome}
            WHERE agent_run_id = {envelope.AgentRunId} AND event_seq = {envelope.EventSeq}
            """, cancellationToken);

    private Task RemoveReceiptAsync(
        BoardExecutionEventEnvelope envelope,
        CancellationToken cancellationToken) =>
        _db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM agent_dispatch_board_receipt
            WHERE agent_run_id = {envelope.AgentRunId} AND event_seq = {envelope.EventSeq}
            """, cancellationToken);

    private async Task RunPostCommitAsync(PostCommitWork work, CancellationToken cancellationToken)
    {
        await _postCommit.RunAfterCommitAsync(async ct =>
        {
            if (work.NotifyCardChanged)
            {
                foreach (var notifier in _committedNotifiers)
                {
                    try
                    {
                        await notifier.NotifyCardChangedAsync(work.TeamId, work.CardId, ct).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        _logger.LogWarning(
                            error,
                            "看板等待通知失败，将由对账器补偿：card {CardId}",
                            work.CardId);
                    }
                }
            }

            if (work.ReplacementExecutionRequestId is { } replacementRequestId)
            {
                try
                {
                    await _boardDispatches.NotifyPendingAsync(work.TeamId, replacementRequestId, ct)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        error,
                        "看板重派通知失败：request {ExecutionRequestId}",
                        replacementRequestId);
                }
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private Task<DateTimeOffset> NowAsync(CancellationToken cancellationToken) =>
        _db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"")
            .SingleAsync(cancellationToken);

    private static bool Matches(BoardExecutionEventEnvelope envelope, AgentRunDispatch dispatch) =>
        dispatch.SourceKind == AgentDispatchSourceKinds.BoardCard
        && dispatch.BoardId == envelope.BoardId
        && dispatch.SourceId == envelope.CardId
        && dispatch.ExecutionRequestId == envelope.ExecutionRequestId
        && dispatch.AssignmentRevision == envelope.AssignmentRevision
        && string.Equals(dispatch.AgentHostType, envelope.AgentHostType, StringComparison.Ordinal)
        && dispatch.AgentInstanceId == envelope.AgentInstanceId;

    private static bool Matches(
        AgentRunDispatch dispatch,
        AgentDispatchBoardAssignment assignment,
        BoardCardRow card) =>
        assignment.TeamId == dispatch.TeamId
        && assignment.BoardId == dispatch.BoardId
        && assignment.CardId == dispatch.SourceId
        && assignment.AssignmentRevision == dispatch.AssignmentRevision
        && card.Id == assignment.CardId
        && card.TeamId == assignment.TeamId
        && card.BoardId == assignment.BoardId;

    private static bool IsCurrent(ApplicationContext context) =>
        context.SameRun
        && context.Assignment.ClosedAt == null
        && context.Card.Status is not (PendingReview or Done);

    private static bool IsBoundToRun(ApplicationContext context) =>
        context.SameRun
        && context.Card.Status is not (PendingReview or Done)
        && !context.Card.CompletedAt.HasValue;

    private static string NormalizeCompletionPolicy(string? policy) =>
        string.Equals(policy, OnDelivery, StringComparison.OrdinalIgnoreCase) ? OnDelivery : ExternalConfirm;

    private static byte[] BuildReplacementFingerprint(ApplicationContext context, long replacementRevision) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            teamId = context.Assignment.TeamId,
            boardId = context.Assignment.BoardId,
            cardId = context.Assignment.CardId,
            revision = replacementRevision,
            mode = context.Assignment.DispatchMode,
            targetUserId = context.Assignment.TargetAssigneeUserId,
            targetInstanceId = context.Assignment.TargetAgentInstanceId,
            targetAgentPoolId = context.Assignment.TargetAgentPoolId,
            dispatchSelector = BoardDispatchSelector.Parse(context.Assignment.DispatchSelectorJson),
            deadlineAt = context.Assignment.DispatchDeadlineAt,
            commitSha = context.Assignment.CommitSha,
            acceptanceCriteria = context.Assignment.AcceptanceCriteria,
        }, JsonOptions));

    private static string ResolveDeliveryStatus(string policy) =>
        policy == OnDelivery ? Done : PendingReview;

    private static DateTimeOffset NormalizeTime(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerMicrosecond));
    }

    private static string ActorType(ApplicationContext context, string eventType)
    {
        if (eventType is Events.MarkedUncertain or Events.ForceReleased or CompletedEventType)
            return "System";
        return string.Equals(context.Envelope.AgentHostType, AgentHostTypes.BuiltIn, StringComparison.Ordinal)
            ? "System"
            : "Agent";
    }

    private static Guid? ActorId(ApplicationContext context, string eventType) =>
        ActorType(context, eventType) == "Agent" ? context.Envelope.AgentInstanceId : null;

    private static string ActorName(ApplicationContext context, string eventType) =>
        ActorType(context, eventType) == "Agent"
            ? context.Envelope.AgentInstanceId?.ToString("D") ?? "WP5 Agent"
            : "WP5";

    private sealed record ApplicationContext(
        BoardExecutionEventEnvelope Envelope,
        BoardExecutionEventProjection Projection,
        AgentRunDispatch Dispatch,
        AgentDispatchBoardAssignment Assignment,
        BoardCardRow Card,
        Guid? ReportId,
        string LiveDispatchState,
        DateTimeOffset Now,
        bool SameRun,
        bool DetachedAfterClose);

    private sealed record ApplicationResult(
        string ReceiptOutcome,
        PostCommitWork? PostCommitWork = null);

    private sealed record PostCommitWork(
        Guid TeamId,
        Guid CardId,
        bool NotifyCardChanged,
        Guid? ReplacementExecutionRequestId);

    private sealed record BoardCardRow(
        Guid Id,
        Guid TeamId,
        Guid BoardId,
        string Status,
        string CompletionPolicy,
        DateTimeOffset? ArchivedAt,
        DateTimeOffset? DeletedDate,
        Guid? ActiveLeaseId,
        Guid? CurrentExecutionRequestId,
        long AssignmentRevision,
        Guid? CurrentAgentRunId,
        DateTimeOffset? DeliveredAt,
        DateTimeOffset? CompletedAt,
        string? PrUrl,
        string? DeliverySummary,
        bool BoardLive);
}
