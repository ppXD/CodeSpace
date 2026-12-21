using CodeSpace.Core.Persistence.Db;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Agents.Dispatch;

internal static class BoardWorkflowSource
{
    internal static Task<Guid?> FindAsync(CodeSpaceDbContext db, Guid teamId, Guid cardId,
        Guid requestId, Guid? agentRunId, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<Guid?>($"""
            SELECT event.actor_id AS "Value"
            FROM agent_dispatch_board_assignment assignment
            JOIN board_card_event event
              ON event.team_id = assignment.team_id AND event.card_id = assignment.card_id
             AND event.event_type = 'Dispatched' AND event.actor_type = 'Workflow'
             AND event.payload_jsonb->>'executionRequestId' = assignment.execution_request_id::text
            WHERE assignment.team_id = {teamId} AND assignment.card_id = {cardId}
              AND assignment.execution_request_id = {requestId}
              AND assignment.dispatch_mode = {AgentDispatchTargetModes.Builtin}
              AND assignment.current_agent_run_id IS NOT DISTINCT FROM {agentRunId}
            """).SingleOrDefaultAsync(cancellationToken);
}
