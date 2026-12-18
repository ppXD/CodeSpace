using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Persistence.Entities;

/// <summary>
/// Append-only timeline entry on a <see cref="BoardCard"/> (creation, comments, assignment, leases, delivery, status changes).
/// Carries a monotonic <see cref="Sequence"/> to enable cursor-based SSE streaming in a future slice.
/// </summary>
public class BoardCardEvent : IEntity<Guid>
{
    public Guid Id { get; set; }
    public Guid TeamId { get; set; }
    public Guid CardId { get; set; }
    public long Sequence { get; set; }

    public string EventType { get; set; } = default!;
    public BoardEventActorType ActorType { get; set; }
    public Guid? ActorId { get; set; }
    public string? ActorNameSnapshot { get; set; }
    public string? BodyMd { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public DateTimeOffset CreatedDate { get; set; }
}
