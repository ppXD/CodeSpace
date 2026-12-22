using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Agents;
using Microsoft.EntityFrameworkCore;

namespace CodeSpace.Core.Services.Agents.Dispatch;

public sealed record DispatchRequestReservation(string? Error = null, DateTimeOffset CreatedAt = default);

/// <summary>
/// 全局执行请求号的唯一登记入口。Trial 和看板请求共用同一主键，重试只能命中同一来源。
/// </summary>
public sealed class AgentDispatchRequestIdentityStore(CodeSpaceDbContext db, TimeProvider clock) : IScopedDependency
{
    public async Task<DispatchRequestReservation> ReserveAsync(Guid teamId, Guid executionRequestId,
        string sourceKind, Guid sourceId, Guid? boardId, CancellationToken cancellationToken,
        byte[]? requestFingerprint = null)
    {
        if (executionRequestId == Guid.Empty || !IsKnownSource(sourceKind))
            return new("Invalid");
        if (db.Database.CurrentTransaction == null)
            throw new InvalidOperationException("执行请求身份登记需要事务。");
        if (sourceKind == AgentDispatchSourceKinds.BoardCard && boardId == null
            || sourceKind == AgentDispatchSourceKinds.Trial && boardId != null)
            return new("Invalid");

        var createdAt = clock.GetUtcNow();
        var fingerprint = requestFingerprint ?? Array.Empty<byte>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO agent_dispatch_request
                (execution_request_id, team_id, source_kind, source_id, board_id, request_fingerprint, created_at)
            VALUES
                ({executionRequestId}, {teamId}, {sourceKind}, {sourceId}, {boardId}, {fingerprint}, {createdAt})
            ON CONFLICT (execution_request_id) DO NOTHING
            """, cancellationToken);

        var existing = await db.AgentDispatchRequest.AsNoTracking()
            .SingleAsync(row => row.ExecutionRequestId == executionRequestId, cancellationToken);
        if (existing.TeamId != teamId || existing.SourceKind != sourceKind
            || existing.SourceId != sourceId || existing.BoardId != boardId)
            return new("Conflict");
        if (existing.RequestFingerprint is { Length: > 0 } stored
            && requestFingerprint is { Length: > 0 } candidate
            && !stored.AsSpan().SequenceEqual(candidate))
            return new("Conflict");
        return new(CreatedAt: existing.CreatedAt);
    }

    public Task<AgentDispatchRequest?> GetAsync(Guid executionRequestId, CancellationToken cancellationToken) =>
        db.AgentDispatchRequest.AsNoTracking()
            .SingleOrDefaultAsync(row => row.ExecutionRequestId == executionRequestId, cancellationToken);

    private static bool IsKnownSource(string sourceKind) =>
        sourceKind is AgentDispatchSourceKinds.BoardCard or AgentDispatchSourceKinds.Trial;
}
