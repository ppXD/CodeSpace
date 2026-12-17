using System.Text.Json;
using Autofac;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using States = CodeSpace.Messages.Agents.AgentDispatchStates;
using Events = CodeSpace.Messages.Agents.AgentDispatchEventKinds;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed partial class AgentDispatchService
{
    public Task<DispatchActionResult> MarkStartedAsync(AuthenticatedAgentInstance instance, MarkRunStartedCommand command, CancellationToken cancellationToken) =>
        WithLockAsync(instance.TeamId, command.AgentRunId, new DispatchActionResult("Stale"), async locked =>
        {
            if (!locked.Valid(instance, command)) return new("Stale");
            var row = locked.Dispatch;
            if (string.IsNullOrWhiteSpace(command.ExternalSessionRef)) return new("Invalid");
            if (row.DispatchState == States.Started)
                return row.ExternalSessionRef == command.ExternalSessionRef ? new() : new("Conflict");
            if (row.DispatchState != States.StartGranted) return new("Conflict");
            row.DispatchState = States.Started;
            row.ExternalSessionRef = command.ExternalSessionRef;
            locked.Run.Status = AgentRunStatus.Running;
            locked.Run.StartedAt = locked.Now;
            await locked.AppendAsync(Events.RunStarted, cancellationToken);
            return new();
        }, cancellationToken);

    public Task<ReportProgressResult> ReportProgressAsync(AuthenticatedAgentInstance instance, ReportProgressCommand command, CancellationToken cancellationToken) =>
        WithLockAsync(instance.TeamId, command.AgentRunId, new ReportProgressResult("Stale", command.ReportId), async locked =>
        {
            if (!locked.Matches(instance, command)) return new("Stale", command.ReportId);
            if (command.ReportId == Guid.Empty || string.IsNullOrWhiteSpace(command.Message)) return new("Invalid", command.ReportId);
            var previous = await locked.Db.AgentRunDispatchEvent.SingleOrDefaultAsync(row => row.AgentRunId == command.AgentRunId
                && row.ReportId == command.ReportId, cancellationToken);
            if (previous != null)
            {
                var snapshot = JsonSerializer.Deserialize<EventSnapshot>(previous.PayloadJson, AgentJson.Options)!;
                return snapshot.Progress?.Message == command.Message
                    ? new(null, command.ReportId, previous.EventSeq) : new("Conflict", command.ReportId);
            }
            if (!locked.Valid(instance, command) || locked.Dispatch.DispatchState != States.Started || locked.Run.Status != AgentRunStatus.Running)
                return new("Stale", command.ReportId);
            var seq = await locked.AppendAsync(Events.ProgressReported, cancellationToken, command.ReportId, new(command.Message));
            return new(null, command.ReportId, seq);
        }, cancellationToken);

    public Task<RenewLeaseResult> RenewLeaseAsync(AuthenticatedAgentInstance instance, RenewLeaseCommand command, CancellationToken cancellationToken) =>
        WithLockAsync(instance.TeamId, command.AgentRunId, new RenewLeaseResult("Stale"), locked =>
        {
            if (!locked.Valid(instance, command) || locked.Dispatch.DispatchState is not (States.Leased or States.StartGranted or States.Started))
                return Task.FromResult(new RenewLeaseResult("Stale"));
            locked.Dispatch.LeaseExpiresAt = locked.Now + AgentRunLiveness.LeaseDuration;
            return Task.FromResult(new RenewLeaseResult(null, locked.Dispatch.LeaseExpiresAt,
                locked.Dispatch.CancelRequestedAt != null));
        }, cancellationToken);

    private static readonly string[] TerminalEventKinds =
        [Events.Delivered, Events.Failed, Events.Cancelled, Events.ReleasedBeforeStart, Events.ForceReleased];

    private static string TerminalKind(AgentRunStatus status) => status switch
    {
        AgentRunStatus.Succeeded => Events.Delivered,
        AgentRunStatus.Cancelled => Events.Cancelled,
        _ => Events.Failed
    };

    public Task<CompleteRunResult> CompleteAsync(AuthenticatedAgentInstance instance, CompleteRunCommand command, CancellationToken cancellationToken) =>
        WithLockAsync(instance.TeamId, command.AgentRunId, new CompleteRunResult("Stale"), async locked =>
        {
            if (!locked.Matches(instance, command)) return new("Stale");
            if (command.Status is not (AgentRunStatus.Succeeded or AgentRunStatus.Failed or AgentRunStatus.Cancelled)
                || command.Result.ValueKind != JsonValueKind.Object) return new("Invalid");
            var kind = TerminalKind(command.Status);
            if (locked.Dispatch.DispatchState == States.Settled)
            {
                if (locked.Dispatch.StartGrantedAt == null) return new("Stale");
                var previous = await locked.Db.AgentRunDispatchEvent.SingleOrDefaultAsync(row => row.AgentRunId == command.AgentRunId
                    && TerminalEventKinds.Contains(row.EventKind), cancellationToken);
                if (previous == null || previous.EventKind is Events.ReleasedBeforeStart or Events.ForceReleased) return new("Stale");
                if (previous.EventKind != kind) return new("Conflict");
                var snapshot = JsonSerializer.Deserialize<EventSnapshot>(previous.PayloadJson, AgentJson.Options)!;
                return snapshot.Result is { } result && JsonElement.DeepEquals(result, command.Result)
                    ? new() : new("Conflict");
            }
            if (!locked.Valid(instance, command) || locked.Dispatch.DispatchState is not (States.StartGranted or States.Started)) return new("Stale");
            if (locked.Dispatch.DispatchState == States.StartGranted && command.Status == AgentRunStatus.Succeeded) return new("Conflict");
            var boardError = await ValidateBoardBindingAsync(locked, cancellationToken);
            if (boardError != null) return new(boardError);
            if (locked.Dispatch.SourceKind == AgentDispatchSourceKinds.BoardCard)
            {
                var task = JsonSerializer.Deserialize<AgentTask>(locked.Run.TaskJson, AgentJson.Options);
                var repositoryId = task?.RepositoryId ?? task?.Workspace?.Primary?.RepositoryId;
                var repository = repositoryId is { } id
                    ? await locked.Db.Repository.AsNoTracking()
                        .Include(row => row.ProviderInstance)
                        .SingleOrDefaultAsync(row => row.TeamId == locked.Dispatch.TeamId && row.Id == id,
                            cancellationToken)
                    : null;
                if (repositoryId != null && repository == null) return new("Stale");
                if (!AgentDispatchBoardResultRules.TryValidateFirstCompletion(command.Status, command.Result,
                        repository, repositoryId))
                    return new("Invalid");
            }
            locked.Dispatch.DispatchState = States.Settled;
            locked.Run.Status = command.Status;
            locked.Run.CompletedAt = locked.Now;
            locked.Run.ResultJson = JsonSerializer.Serialize(new AgentRunResult
            {
                Status = command.Status, ExitReason = kind,
                Summary = command.Result.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String
                    ? summary.GetString() : null
            }, AgentJson.Options);
            await locked.AppendAsync(kind, cancellationToken, result: command.Result);
            return new();
        }, cancellationToken);

    private static async Task<string?> ValidateBoardBindingAsync(LockedRun locked, CancellationToken cancellationToken)
    {
        var dispatch = locked.Dispatch;
        if (dispatch.SourceKind != AgentDispatchSourceKinds.BoardCard)
            return null;
        if (dispatch.BoardId is not { } boardId || dispatch.AssignmentRevision is not > 0)
            return await locked.Scope.Resolve<BoardDispatchLifecycleService>().IsAvailableAsync(cancellationToken)
                ? "Stale"
                : null;

        var assignment = await locked.Db.AgentDispatchBoardAssignment.AsNoTracking()
            .SingleOrDefaultAsync(row => row.TeamId == dispatch.TeamId
                && row.ExecutionRequestId == dispatch.ExecutionRequestId, cancellationToken);
        if (assignment == null)
            return await locked.Scope.Resolve<BoardDispatchLifecycleService>().IsAvailableAsync(cancellationToken)
                ? "Stale"
                : null;
        if (assignment.ClosedAt != null
            || assignment.CurrentAgentRunId != dispatch.AgentRunId
            || assignment.AssignmentRevision != dispatch.AssignmentRevision
            || assignment.CardId != dispatch.SourceId
            || assignment.BoardId != boardId)
            return "Stale";
        return null;
    }
}
