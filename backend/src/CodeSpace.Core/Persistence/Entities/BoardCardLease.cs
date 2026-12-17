using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Persistence.Entities;

/// <summary>
/// Server-managed execution lease for a <see cref="BoardCard"/> claimed by a local plugin agent.
/// At most one Active lease per card (enforced by partial unique index).
/// </summary>
public class BoardCardLease : IEntity<Guid>
{
    public Guid Id { get; set; }
    public Guid TeamId { get; set; }
    public Guid CardId { get; set; }
    public string AgentName { get; set; } = default!;
    public Guid OwnerUserId { get; set; }
    public string ClientInstanceId { get; set; } = default!;

    /// <summary>Lowercase hex SHA-256 of the bearer lease token. The raw token is returned once at claim time and never stored.</summary>
    public string LeaseTokenDigest { get; set; } = default!;

    public BoardLeaseStatus Status { get; set; } = BoardLeaseStatus.Active;
    public DateTimeOffset LeasedAt { get; set; }
    public DateTimeOffset HeartbeatAt { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? CloseReason { get; set; }

    public uint Xmin { get; set; }
}
