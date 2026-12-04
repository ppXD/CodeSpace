using System.Text.Json;
using CodeSpace.Core.Constants;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Services.Fleet;
using CodeSpace.Core.Services.Workflows.ExternalTriggers;
using CodeSpace.Messages.Dtos.Workflows;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Workflows.Dispatch;

/// <summary>
/// Selects the Hangfire queue onto which <c>IWorkflowEngine.ExecuteRunAsync</c> is dispatched:
/// <list type="bullet">
///   <item>A workflow whose definition uses <c>trigger.external</c> ALWAYS targets
///   <see cref="HangfireConstants.WorkflowQueue"/>: pre-guard workers that poll only <c>default</c> either lack
///   <c>TriggerExternalNode</c> (and would claim + permanently fail the run) or lack pre-claim node admission. If
///   the API rolls out ahead of the first current worker, waiting on <c>workflows</c> until that worker boots is
///   strictly better than letting a stale worker kill the run.</item>
///   <item>Every other workflow targets <see cref="HangfireConstants.WorkflowQueue"/> whenever at least one live
///   worker polls it (<see cref="IFleetCapabilities.AnyWorkerSupports"/>), isolating runs from any lingering
///   pre-guard or old-branch worker on <c>default</c>, and falls back to <see cref="HangfireConstants.DefaultQueue"/>
///   only when NO live worker polls <c>workflows</c> (a full worker rollback to a pre-guard image).</item>
/// </list>
/// </summary>
public static class WorkflowDispatchQueue
{
    public static string Select(WorkflowDefinition? definition, IFleetCapabilities fleet)
    {
        if (RequiresGuardedWorker(definition))
            return HangfireConstants.WorkflowQueue;

        return fleet.AnyWorkerSupports(HangfireConstants.WorkflowQueue)
            ? HangfireConstants.WorkflowQueue
            : HangfireConstants.DefaultQueue;
    }

    public static bool RequiresGuardedWorker(WorkflowDefinition? definition) =>
        definition?.Nodes.Any(n => string.Equals(n.TypeKey, ExternalTriggerSlug.TypeKey, StringComparison.Ordinal)) == true;

    public static async Task<WorkflowDefinition?> TryLoadDefinitionAsync(CodeSpaceDbContext db, Guid? workflowId, int? workflowVersion, string? definitionSnapshotJson, CancellationToken cancellationToken)
    {
        var json = definitionSnapshotJson;
        if (json is null && workflowId is { } wfId && workflowVersion is { } wfVer)
        {
            json = await db.WorkflowVersion.AsNoTracking()
                .Where(v => v.WorkflowId == wfId && v.Version == wfVer)
                .Select(v => v.DefinitionJson)
                .SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            return JsonSerializer.Deserialize<WorkflowDefinition>(json, WorkflowJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
