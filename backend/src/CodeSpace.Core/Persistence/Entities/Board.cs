using CodeSpace.Messages.Enums;

namespace CodeSpace.Core.Persistence.Entities;

/// <summary>
/// A single AI Board belonging to a <see cref="BoardGroup"/> (rendered as a tab inside the group).
/// Holds the default <see cref="BoardCompletionPolicy"/> and default lease TTL for cards created on it.
/// </summary>
public class Board : IEntity<Guid>, IAuditable
{
    public Guid Id { get; set; }
    public Guid TeamId { get; set; }
    public Guid GroupId { get; set; }
    public Guid? ProjectId { get; set; }
    public string Slug { get; set; } = default!;
    public string Name { get; set; } = default!;
    public string? Description { get; set; }

    public BoardCompletionPolicy DefaultCompletionPolicy { get; set; } = BoardCompletionPolicy.ExternalConfirm;
    public int DefaultLeaseTtlSeconds { get; set; } = 1800;

    /// <summary>Monotonic per-board sequence counter for human-readable card numbers (#1, #2, …).</summary>
    public int NextCardNumber { get; set; } = 1;

    public int SortOrder { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public Guid LastModifiedBy { get; set; }
    public DateTimeOffset? DeletedDate { get; set; }

    public BoardGroup? Group { get; set; }
}
