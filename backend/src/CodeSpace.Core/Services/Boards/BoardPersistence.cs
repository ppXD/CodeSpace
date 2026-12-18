using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Persistence helpers shared by the board services.
/// <para>Board cards and leases carry an <c>xmin</c> concurrency token. When two writers race (a manual
/// status change vs. an agent delivery, two concurrent <c>set_status(Done)</c>, ...) the loser's
/// <c>SaveChanges</c> throws <see cref="DbUpdateConcurrencyException"/>. Left alone that surfaces as an
/// opaque 500; these helpers discard the loser's pending board writes and turn it into a 409 the caller
/// (or a workflow node) can reason about. Likewise, any other <see cref="DbUpdateException"/> (such as a
/// <c>ux_board_card_source_labels</c> unique-index violation on card update) discards pending board
/// writes and rolls back a Postgres savepoint when inside an ambient transaction so a shared workflow
/// <see cref="CodeSpaceDbContext"/> can still persist failure records and run error branches.</para>
/// </summary>
internal static class BoardPersistence
{
    public const string ConcurrentModificationMessage = "The card was modified concurrently. Reload and try again.";
    public const string DuplicateSourceLabelsMessage = "Another card from the same source already has this label set.";
    internal const string SourceDedupeIndexName = "ux_board_card_source_labels";
    internal const string GroupSlugIndexName = "ux_board_group_team_slug";
    internal const string BoardSlugIndexName = "ux_board_group_slug";

    internal static bool IsUniqueConstraintViolation(DbUpdateException exception, string constraintName) =>
        exception.InnerException is PostgresException pg
        && pg.SqlState == PostgresErrorCodes.UniqueViolation
        && string.Equals(pg.ConstraintName, constraintName, StringComparison.Ordinal);

    internal static bool IsSourceDedupeUniqueViolation(DbUpdateException exception) =>
        IsUniqueConstraintViolation(exception, SourceDedupeIndexName);

    /// <summary>
    /// SaveChanges that maps an optimistic-concurrency loss to <see cref="BoardException.Conflict"/>,
    /// maps a <c>ux_board_card_source_labels</c> unique violation to <see cref="BoardException.Duplicate"/>,
    /// and discards pending board writes on any <see cref="DbUpdateException"/>.
    /// </summary>
    public static async Task SaveBoardChangesAsync(this CodeSpaceDbContext db, CancellationToken cancellationToken)
    {
        string? savepoint = null;
        if (db.Database.CurrentTransaction != null && db.Database.IsNpgsql())
        {
            savepoint = $"board_save_{Guid.NewGuid():N}";
            await db.Database.CurrentTransaction.CreateSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await db.AssignInMemoryEventSequencesAsync(cancellationToken).ConfigureAwait(false);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            if (savepoint != null)
                await db.Database.CurrentTransaction!.ReleaseSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            if (savepoint != null)
                await db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
            db.DiscardPendingBoardChanges();
            throw BoardException.Conflict(ConcurrentModificationMessage);
        }
        catch (DbUpdateException ex)
        {
            if (savepoint != null)
                await db.Database.CurrentTransaction!.RollbackToSavepointAsync(savepoint, cancellationToken).ConfigureAwait(false);
            db.DiscardPendingBoardChanges();
            if (IsSourceDedupeUniqueViolation(ex))
                throw BoardException.Duplicate(DuplicateSourceLabelsMessage);
            throw;
        }
    }

    /// <summary>
    /// Postgres assigns <c>board_card_event.sequence</c> via <c>GENERATED ALWAYS AS IDENTITY</c>.
    /// Non-Postgres providers (EF Core InMemory in unit tests) leave non-key <c>ValueGeneratedOnAdd</c>
    /// properties at 0, so emulate monotonic identity assignment there for faithful cursor tests.
    /// No-op on Postgres.
    /// </summary>
    public static async Task AssignInMemoryEventSequencesAsync(this CodeSpaceDbContext db, CancellationToken cancellationToken)
    {
        if (db.Database.IsNpgsql()) return;

        var pendingEvents = db.ChangeTracker.Entries<BoardCardEvent>()
            .Where(e => e.State == EntityState.Added && e.Entity.Sequence == 0)
            .Select(e => e.Entity)
            .ToList();
        if (pendingEvents.Count == 0) return;

        var maxSeq = await db.BoardCardEvent.AsNoTracking()
            .Select(e => (long?)e.Sequence)
            .MaxAsync(cancellationToken)
            .ConfigureAwait(false) ?? 0;
        foreach (var ev in pendingEvents)
            ev.Sequence = ++maxSeq;
    }

    /// <summary>
    /// Detaches every pending board-domain write so a failed save does not replay on the next
    /// <c>SaveChanges</c> of the same (possibly shared, e.g. workflow-engine) context. Only board entity
    /// types are touched — unrelated tracked entities are left alone.
    /// </summary>
    public static void DiscardPendingBoardChanges(this CodeSpaceDbContext db)
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            if (entry.Entity is not (BoardCard or BoardCardLease or BoardCardEvent or Board or BoardGroup)) continue;
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                entry.State = EntityState.Detached;
        }
    }
}
