using Autofac;
using CodeSpace.Core.Services.Agents.Instances;
using CodeSpace.Core.Services.Identity;
using CodeSpace.Messages.Agents;
using CodeSpace.Messages.Constants;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using States = CodeSpace.Messages.Agents.AgentDispatchStates;
using Events = CodeSpace.Messages.Agents.AgentDispatchEventKinds;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed partial class AgentDispatchService
{
    public Task<ReconcileReconnectResult> ReconcileReconnectAsync(AuthenticatedAgentInstance instance, ReconcileReconnectCommand command, CancellationToken cancellationToken) =>
        WithLockAsync(instance.TeamId, command.AgentRunId, new ReconcileReconnectResult("Stale"), locked =>
        {
            var row = locked.Dispatch;
            if (!instance.CanMaintainLease || row.AgentInstanceId != instance.AgentInstanceId
                || row.DispatchState is not (States.StartGranted or States.Started or States.Uncertain)
                || row.ExternalSessionRef != null && row.ExternalSessionRef != command.ExternalSessionRef)
                return Task.FromResult(new ReconcileReconnectResult("Stale"));
            row.DispatchState = locked.Run.Status == AgentRunStatus.Running ? States.Started : States.StartGranted;
            row.LeaseGeneration++;
            row.LeaseId = Guid.NewGuid();
            row.LeaseExpiresAt = locked.Now + AgentRunLiveness.LeaseDuration;
            return Task.FromResult(new ReconcileReconnectResult(null, Lease(row)));
        }, cancellationToken);

    public async Task<CancelDispatchResult> RequestCancelAsync(Guid teamId, Guid agentRunId, CancellationToken cancellationToken)
    {
        var finishRunningCancel = false;
        var result = await WithLockAsync(teamId, agentRunId, new CancelDispatchResult("NotFound"), async locked =>
        {
            var row = locked.Dispatch;
            if (row.DispatchState == States.Settled) return new();
            row.CancelRequestedAt ??= locked.Now;
            if (row.AgentHostType == AgentHostTypes.BuiltIn)
            {
                const string reason = "Built-in dispatch cancelled";
                if (locked.Run.Status == AgentRunStatus.Queued)
                {
                    if (!await locked.Scope.Resolve<IAgentRunService>().CancelQueuedAsync(agentRunId, reason, cancellationToken))
                        return new("Conflict");
                    await locked.Db.Entry(locked.Run).ReloadAsync(cancellationToken);
                    await locked.CancelAsync(Events.Cancelled, reason, cancellationToken);
                    return new();
                }
                if (locked.Run.Status == AgentRunStatus.Running)
                {
                    finishRunningCancel = await locked.Scope.Resolve<IRunningAgentCancellation>()
                        .CancelRunningRowAsync(agentRunId, reason, cancellationToken);
                    if (!finishRunningCancel) return new("Conflict");
                    await locked.Db.Entry(locked.Run).ReloadAsync(cancellationToken);
                }
                await SettleBuiltInAsync(locked, cancellationToken);
                return new();
            }
            if (row.DispatchState is States.Queued or States.Leased && locked.Run.Status == AgentRunStatus.Queued)
            {
                await locked.CancelAsync(Events.Cancelled, "Cancelled before start", cancellationToken);
                return new();
            }
            return new(null, row.AgentInstanceId);
        }, cancellationToken);
        if (finishRunningCancel)
        {
            await using var scope = owner.BeginLifetimeScope();
            await scope.Resolve<IRunningAgentCancellation>().FinishRunningCancelAsync(agentRunId,
                AgentRunAbandonCause.OperatorCancelled, CancellationToken.None);
        }
        if (result.NotifyInstanceId is { } instanceId)
            await owner.Resolve<IAgentInstanceConnectionRegistry>().TryPushAsync(instanceId,
                WsEnvelope.Create("CancelRequested", Guid.NewGuid().ToString(), new CancelRequestedNotice(agentRunId)), cancellationToken);
        return result;
    }

    public Task<ForceReleaseResult> ForceReleaseAsync(Guid teamId, Guid agentRunId, string reason, CancellationToken cancellationToken)
    {
        var user = owner.Resolve<ICurrentUser>();
        if (owner.Resolve<ICurrentTeam>().Id != teamId || user.Id is not { } userId)
            return Task.FromResult(new ForceReleaseResult("Forbidden"));
        return WithLockAsync(teamId, agentRunId, new ForceReleaseResult("NotFound"), async locked =>
        {
            if (!user.HasRole(Roles.Admin) && !await locked.Db.AgentInstance.AnyAsync(instance =>
                instance.TeamId == teamId && instance.Id == locked.Dispatch.AgentInstanceId
                && instance.OwnerUserId == userId, cancellationToken))
                return new("Forbidden");
            if (locked.Dispatch.DispatchState != States.Uncertain || string.IsNullOrWhiteSpace(reason)) return new("Conflict");
            locked.Dispatch.LeaseId = null;
            locked.Dispatch.LeaseExpiresAt = null;
            await locked.CancelAsync(Events.ForceReleased, reason, cancellationToken);
            return new();
        }, cancellationToken);
    }
}
