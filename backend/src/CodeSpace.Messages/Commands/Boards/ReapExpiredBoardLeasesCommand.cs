using CodeSpace.Messages.Mediation;

namespace CodeSpace.Messages.Commands.Boards;

/// <summary>
/// System-wide recurring sweep that reclaims expired AI Board card leases back to PendingDispatch.
/// Non-transactional because each expired lease is settled independently with optimistic concurrency.
/// </summary>
public sealed record ReapExpiredBoardLeasesCommand : ICommand<ReapExpiredBoardLeasesResponse>, INonTransactionalCommand;

public sealed record ReapExpiredBoardLeasesResponse
{
    public required int Reaped { get; init; }
}
