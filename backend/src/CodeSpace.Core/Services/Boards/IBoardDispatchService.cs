using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Services.Boards;

public sealed record ClaimBoardCardLeaseInput
{
    public required string ClientInstanceId { get; init; }
    public string? AgentName { get; init; }
    public IReadOnlyList<string>? Labels { get; init; }
    public BoardDispatchScope Scope { get; init; } = BoardDispatchScope.OwnerAssignedOnly;
    public IReadOnlyList<Guid>? BoardIds { get; init; }
    public int? LeaseTtlSeconds { get; init; }
}

public sealed record DeliverBoardCardLeaseInput
{
    public required string LeaseToken { get; init; }
    public required string Summary { get; init; }
    public string? PrUrl { get; init; }
}

public sealed record ReportBoardCardProgressInput
{
    public required string LeaseToken { get; init; }
    public required string MessageMd { get; init; }
    public string? Phase { get; init; }
    public int? Percent { get; init; }
    public int? ExtendTtlSeconds { get; init; }
}

public interface IBoardDispatchService
{
    Task<ClaimBoardCardLeaseResult?> ClaimLeaseAsync(Guid teamId, Guid ownerUserId, ClaimBoardCardLeaseInput input, CancellationToken cancellationToken);
    // Lease operations require BOTH the bearer lease token and that the caller owns the lease (defense in depth).
    Task<BoardCardLeaseDto> HeartbeatLeaseAsync(Guid teamId, Guid callerUserId, Guid leaseId, string leaseToken, int? extendTtlSeconds, CancellationToken cancellationToken);
    Task<ReportBoardCardProgressResult> ReportProgressAsync(Guid teamId, Guid callerUserId, Guid leaseId, ReportBoardCardProgressInput input, CancellationToken cancellationToken);
    Task<BoardCardDto> ReleaseLeaseAsync(Guid teamId, Guid callerUserId, Guid leaseId, string leaseToken, string? reason, CancellationToken cancellationToken);
    Task<DeliverBoardCardLeaseResult> DeliverLeaseAsync(Guid teamId, Guid callerUserId, Guid leaseId, DeliverBoardCardLeaseInput input, CancellationToken cancellationToken);
    Task<int> ReapExpiredLeasesAsync(CancellationToken cancellationToken);
}
