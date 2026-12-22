using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeSpace.Core.DependencyInjection;
using CodeSpace.Core.Middlewares.Transactional;
using CodeSpace.Core.Persistence.Db;
using CodeSpace.Core.Persistence.Entities;
using CodeSpace.Messages.Dtos.Boards;
using CodeSpace.Messages.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace CodeSpace.Core.Services.Boards;

/// <summary>
/// Server-side lease dispatcher for local CodeSpace plugin agents.
/// Enforces:
/// 1) <c>card.labels ⊆ agent.labels</c>
/// 2) Owner isolation by default (<see cref="BoardDispatchScope.OwnerAssignedOnly"/>)
/// 3) Atomic single-winner lease acquisition (<c>FOR UPDATE SKIP LOCKED</c> on Postgres)
/// 4) Agents only report "Delivered" — completion is decided strictly by <c>card.CompletionPolicy</c>
/// 5) Lease timeout reclamation back to <c>PendingDispatch</c>.
/// </summary>
public sealed class BoardDispatchService : IBoardDispatchService, IScopedDependency
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly CodeSpaceDbContext _db;
    private readonly IBoardService _boardService;
    private readonly IBoardCardWaitNotifier _waitNotifier;
    private readonly IPostCommitActions _postCommit;
    private readonly ILogger<BoardDispatchService> _logger;

    public BoardDispatchService(
        CodeSpaceDbContext db,
        IBoardService boardService,
        IBoardCardWaitNotifier waitNotifier,
        IPostCommitActions postCommit,
        ILogger<BoardDispatchService> logger)
    {
        _db = db;
        _boardService = boardService;
        _waitNotifier = waitNotifier;
        _postCommit = postCommit;
        _logger = logger;
    }

    public async Task<ClaimBoardCardLeaseResult?> ClaimLeaseAsync(Guid teamId, Guid ownerUserId, ClaimBoardCardLeaseInput input, CancellationToken cancellationToken)
    {
        var clientInstanceId = (input.ClientInstanceId ?? string.Empty).Trim();
        if (clientInstanceId.Length == 0)
            throw BoardException.Invalid("clientInstanceId is required.");
        if (clientInstanceId.Length > BoardInputRules.ClientInstanceIdMaxLength)
            throw BoardException.Invalid($"clientInstanceId cannot exceed {BoardInputRules.ClientInstanceIdMaxLength} characters.");
        if (input.LeaseTtlSeconds is < BoardInputRules.MinLeaseTtlSeconds or > BoardInputRules.MaxLeaseTtlSeconds)
            throw BoardException.Invalid($"Lease TTL must be between {BoardInputRules.MinLeaseTtlSeconds} and {BoardInputRules.MaxLeaseTtlSeconds} seconds.");

        if (!Enum.IsDefined(input.Scope))
            throw BoardException.Invalid("Invalid dispatch scope.");

        var agentName = BoardInputRules.OptionalText(input.AgentName, BoardInputRules.AgentNameMaxLength, "agentName") ?? clientInstanceId;
        var agentLabels = BoardCardStateMachine.NormalizeLabels(input.Labels);
        var allowTeamPool = input.Scope == BoardDispatchScope.TeamPool;
        var boardFilter = input.BoardIds?.Where(id => id != Guid.Empty).Distinct().ToArray();

        // Hold an explicit transaction around SELECT ... FOR UPDATE SKIP LOCKED + SaveChanges so
        // the row lock actually spans the claim write even when called directly outside MediatR's
        // TransactionalBehavior (joins any ambient transaction via ScopedTransaction).
        await using var claimTx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        var candidateCard = await SelectNextClaimableCardAsync(teamId, ownerUserId, agentLabels, allowTeamPool, boardFilter, cancellationToken).ConfigureAwait(false);
        if (candidateCard == null) return null;

        var board = await _db.Board.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Id == candidateCard.BoardId, cancellationToken)
            .ConfigureAwait(false);

        // The board's default TTL is the ceiling: a client may ask for a shorter lease, never a longer one.
        var ttlSeconds = BoardInputRules.ResolveLeaseTtl(input.LeaseTtlSeconds, board?.DefaultLeaseTtlSeconds ?? 1800);

        var now = DateTimeOffset.UtcNow;
        var leaseToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var lease = new BoardCardLease
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            CardId = candidateCard.Id,
            AgentName = agentName,
            OwnerUserId = ownerUserId,
            ClientInstanceId = clientInstanceId,
            // Only the digest is persisted; the raw token is returned once in the claim response.
            LeaseTokenDigest = BoardInputRules.LeaseTokenDigest(leaseToken),
            Status = BoardLeaseStatus.Active,
            LeasedAt = now,
            HeartbeatAt = now,
            ExpiresAt = now.AddSeconds(ttlSeconds),
        };

        candidateCard.Status = BoardCardStatus.InProgress;
        candidateCard.ActiveLeaseId = lease.Id;
        // A fresh attempt starts from a clean delivery slate (a stale DeliveredAt would satisfy
        // board.wait_card(Delivered) before this attempt actually delivers).
        candidateCard.DeliveredAt = null;
        candidateCard.DeliverySummary = null;
        candidateCard.LastModifiedDate = now;
        candidateCard.LastModifiedBy = ownerUserId;

        _db.BoardCardLease.Add(lease);
        _db.BoardCardEvent.Add(new BoardCardEvent
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            CardId = candidateCard.Id,
            EventType = "Leased",
            ActorType = BoardEventActorType.Agent,
            ActorId = ownerUserId,
            ActorNameSnapshot = agentName,
            PayloadJson = JsonSerializer.Serialize(new
            {
                leaseId = lease.Id,
                agentName,
                ownerUserId,
                clientInstanceId,
                labels = agentLabels,
                expiresAt = lease.ExpiresAt,
            }, JsonOptions),
            CreatedDate = now,
        });

        await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        var cardDto = (await BoardCardHydrator.HydrateAsync(_db, teamId, [candidateCard], cancellationToken).ConfigureAwait(false))[0];
        if (claimTx != null)
            await claimTx.CommitAsync(cancellationToken).ConfigureAwait(false);

        var leaseDto = cardDto.ActiveLease ?? new BoardCardLeaseDto
        {
            Id = lease.Id,
            CardId = lease.CardId,
            AgentName = agentName,
            OwnerUserId = lease.OwnerUserId,
            ClientInstanceId = lease.ClientInstanceId,
            Status = lease.Status,
            LeasedAt = lease.LeasedAt,
            HeartbeatAt = lease.HeartbeatAt,
            ExpiresAt = lease.ExpiresAt,
        };

        _logger.LogInformation("Claimed board card #{CardNumber} ({CardId}) via lease {LeaseId} for local agent {AgentName} ({ClientInstanceId})",
            candidateCard.CardNumber, candidateCard.Id, lease.Id, agentName, clientInstanceId);

        return new ClaimBoardCardLeaseResult
        {
            Lease = leaseDto,
            LeaseToken = leaseToken,
            Card = cardDto,
        };
    }

    public async Task<BoardCardLeaseDto> HeartbeatLeaseAsync(Guid teamId, Guid callerUserId, Guid leaseId, string leaseToken, int? extendTtlSeconds, CancellationToken cancellationToken)
    {
        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
        {
            var targetCardId = await _db.BoardCardLease.AsNoTracking()
                .Where(l => l.Id == leaseId && l.TeamId == teamId && l.OwnerUserId == callerUserId)
                .Select(l => (Guid?)l.CardId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (targetCardId.HasValue)
                await LockCardForUpdateAsync(teamId, targetCardId.Value, cancellationToken).ConfigureAwait(false);
        }

        var lease = await LoadVerifiedActiveLeaseAsync(teamId, callerUserId, leaseId, leaseToken, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;

        if (lease.ExpiresAt <= now)
            throw BoardException.Conflict("Lease has already expired.");

        var cardState = await (
                from c in _db.BoardCard.AsNoTracking()
                join b in _db.Board.AsNoTracking() on c.BoardId equals b.Id
                join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                where c.Id == lease.CardId && c.TeamId == teamId
                select new
                {
                    c.ActiveLeaseId,
                    c.DispatchManaged,
                    c.CurrentExecutionRequestId,
                    c.CurrentAgentRunId,
                    c.DeletedDate,
                    c.ArchivedAt,
                    BoardDeletedDate = b.DeletedDate,
                    GroupDeletedDate = g.DeletedDate,
                    b.DefaultLeaseTtlSeconds,
                })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (cardState == null || cardState.DeletedDate != null || cardState.ArchivedAt != null || cardState.BoardDeletedDate != null || cardState.GroupDeletedDate != null)
            throw BoardException.Conflict("Board card is no longer active and its lease cannot be renewed.");
        if (cardState.DispatchManaged || cardState.CurrentExecutionRequestId.HasValue || cardState.CurrentAgentRunId.HasValue)
            throw BoardException.Conflict("Card is managed by WP5 dispatch and cannot be renewed via legacy lease API.");
        if (cardState.ActiveLeaseId != lease.Id)
            throw BoardException.Conflict("This lease no longer owns the card.");

        var currentWindow = (int)Math.Clamp((lease.ExpiresAt - lease.HeartbeatAt).TotalSeconds, BoardInputRules.MinLeaseTtlSeconds, BoardInputRules.MaxLeaseTtlSeconds);
        var ttl = BoardInputRules.ResolveLeaseTtl(extendTtlSeconds ?? currentWindow, cardState.DefaultLeaseTtlSeconds);

        lease.HeartbeatAt = now;
        lease.ExpiresAt = now.AddSeconds(ttl);
        await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        var dto = await MapLeaseDtoAsync(teamId, lease, cancellationToken).ConfigureAwait(false);
        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return dto;
    }

    public async Task<ReportBoardCardProgressResult> ReportProgressAsync(Guid teamId, Guid callerUserId, Guid leaseId, ReportBoardCardProgressInput input, CancellationToken cancellationToken)
    {
        var message = (input.MessageMd ?? string.Empty).Trim();
        if (message.Length == 0)
            throw BoardException.Invalid("messageMd is required.");
        if (message.Length > BoardInputRules.ProgressMessageMaxLength)
            throw BoardException.Invalid($"messageMd cannot exceed {BoardInputRules.ProgressMessageMaxLength} characters.");

        var phase = BoardInputRules.OptionalText(input.Phase, BoardInputRules.ProgressPhaseMaxLength, "phase");
        if (input.Percent is < BoardInputRules.MinProgressPercent or > BoardInputRules.MaxProgressPercent)
            throw BoardException.Invalid($"percent must be between {BoardInputRules.MinProgressPercent} and {BoardInputRules.MaxProgressPercent}.");

        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
        {
            var targetCardId = await _db.BoardCardLease.AsNoTracking()
                .Where(l => l.Id == leaseId && l.TeamId == teamId && l.OwnerUserId == callerUserId)
                .Select(l => (Guid?)l.CardId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (targetCardId.HasValue)
                await LockCardForUpdateAsync(teamId, targetCardId.Value, cancellationToken).ConfigureAwait(false);
        }

        var lease = await LoadVerifiedActiveLeaseAsync(teamId, callerUserId, leaseId, input.LeaseToken, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;

        if (lease.ExpiresAt <= now)
            throw BoardException.Conflict("Lease has already expired and cannot report progress.");

        var card = await _db.BoardCard
            .FirstOrDefaultAsync(c => c.Id == lease.CardId && c.TeamId == teamId && c.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false);

        var boardState = card == null
            ? null
            : await (
                    from b in _db.Board.AsNoTracking()
                    join g in _db.BoardGroup.AsNoTracking() on b.GroupId equals g.Id
                    where b.Id == card.BoardId && b.TeamId == teamId
                    select new { BoardDeletedDate = b.DeletedDate, GroupDeletedDate = g.DeletedDate, b.DefaultLeaseTtlSeconds })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        if (card == null || card.ArchivedAt != null || boardState == null || boardState.BoardDeletedDate != null || boardState.GroupDeletedDate != null)
            throw BoardException.Conflict("Board card is no longer active and cannot accept progress updates.");
        if (card.DispatchManaged || card.CurrentExecutionRequestId.HasValue || card.CurrentAgentRunId.HasValue)
            throw BoardException.Conflict("Card is managed by WP5 dispatch and cannot accept legacy lease progress.");
        if (card.ActiveLeaseId != lease.Id)
            throw BoardException.Conflict("This lease no longer owns the card.");

        // Renew the lease heartbeat alongside the progress report so actively streaming agents
        // never time out mid-task while still obeying the board's lease TTL ceiling.
        var currentWindow = (int)Math.Clamp((lease.ExpiresAt - lease.HeartbeatAt).TotalSeconds, BoardInputRules.MinLeaseTtlSeconds, BoardInputRules.MaxLeaseTtlSeconds);
        var ttl = BoardInputRules.ResolveLeaseTtl(input.ExtendTtlSeconds ?? currentWindow, boardState.DefaultLeaseTtlSeconds);
        lease.HeartbeatAt = now;
        lease.ExpiresAt = now.AddSeconds(ttl);
        card.LastModifiedDate = now;
        card.LastModifiedBy = callerUserId;

        var agentName = lease.AgentName ?? lease.ClientInstanceId;
        var ev = new BoardCardEvent
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            CardId = card.Id,
            EventType = "Progress",
            ActorType = BoardEventActorType.Agent,
            ActorId = lease.OwnerUserId,
            ActorNameSnapshot = agentName,
            BodyMd = message,
            PayloadJson = JsonSerializer.Serialize(new
            {
                leaseId = lease.Id,
                agentName,
                clientInstanceId = lease.ClientInstanceId,
                phase,
                percent = input.Percent,
            }, JsonOptions),
            CreatedDate = now,
        };
        _db.BoardCardEvent.Add(ev);

        await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        var leaseDto = await MapLeaseDtoAsync(teamId, lease, cancellationToken).ConfigureAwait(false);
        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new ReportBoardCardProgressResult
        {
            Event = new BoardCardEventDto
            {
                Id = ev.Id,
                CardId = ev.CardId,
                Sequence = ev.Sequence,
                EventType = ev.EventType,
                ActorType = ev.ActorType,
                ActorId = ev.ActorId,
                ActorNameSnapshot = ev.ActorNameSnapshot,
                BodyMd = ev.BodyMd,
                PayloadJson = ev.PayloadJson,
                CreatedDate = ev.CreatedDate,
            },
            Lease = leaseDto,
        };
    }

    public async Task<BoardCardDto> ReleaseLeaseAsync(Guid teamId, Guid callerUserId, Guid leaseId, string leaseToken, string? reason, CancellationToken cancellationToken)
    {
        await using var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null;

        if (_db.Database.IsNpgsql())
        {
            var targetCardId = await _db.BoardCardLease.AsNoTracking()
                .Where(l => l.Id == leaseId && l.TeamId == teamId && l.OwnerUserId == callerUserId)
                .Select(l => (Guid?)l.CardId)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (targetCardId.HasValue)
                await LockCardForUpdateAsync(teamId, targetCardId.Value, cancellationToken).ConfigureAwait(false);
        }

        var lease = await LoadVerifiedActiveLeaseAsync(teamId, callerUserId, leaseId, leaseToken, cancellationToken).ConfigureAwait(false);
        var card = await _db.BoardCard
            .FirstOrDefaultAsync(c => c.Id == lease.CardId && c.TeamId == teamId && c.DeletedDate == null, cancellationToken)
            .ConfigureAwait(false)
            ?? throw BoardException.NotFound("Board card not found.");
        if (card.DispatchManaged || card.CurrentExecutionRequestId.HasValue || card.CurrentAgentRunId.HasValue)
            throw BoardException.Conflict("Card is managed by WP5 dispatch and cannot be released via legacy lease API.");

        var now = DateTimeOffset.UtcNow;
        var agentName = lease.AgentName ?? lease.ClientInstanceId;

        lease.Status = BoardLeaseStatus.Released;
        lease.ClosedAt = now;
        lease.CloseReason = string.IsNullOrWhiteSpace(reason) ? "Released by agent" : reason.Trim();

        if (card.ActiveLeaseId == lease.Id)
        {
            card.ActiveLeaseId = null;
            if (card.Status == BoardCardStatus.InProgress)
                card.Status = BoardCardStatus.PendingDispatch;
            card.LastModifiedDate = now;
        }

        _db.BoardCardEvent.Add(new BoardCardEvent
        {
            Id = Guid.NewGuid(),
            TeamId = teamId,
            CardId = card.Id,
            EventType = "LeaseReleased",
            ActorType = BoardEventActorType.Agent,
            ActorId = lease.OwnerUserId,
            ActorNameSnapshot = agentName,
            BodyMd = lease.CloseReason,
            PayloadJson = JsonSerializer.Serialize(new { leaseId = lease.Id, agentName, clientInstanceId = lease.ClientInstanceId }, JsonOptions),
            CreatedDate = now,
        });

        await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);
        var cardDto = (await BoardCardHydrator.HydrateAsync(_db, teamId, [card], cancellationToken).ConfigureAwait(false))[0];
        if (tx != null)
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        return cardDto;
    }

    public async Task<DeliverBoardCardLeaseResult> DeliverLeaseAsync(Guid teamId, Guid callerUserId, Guid leaseId, DeliverBoardCardLeaseInput input, CancellationToken cancellationToken)
    {
        BoardCardDto cardDto;
        BoardCardLeaseDto leaseDto;
        bool completedImmediately;

        await using (var tx = _db.Database.IsNpgsql()
            ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
            : null)
        {
            if (_db.Database.IsNpgsql())
            {
                var targetCardId = await _db.BoardCardLease.AsNoTracking()
                    .Where(l => l.Id == leaseId && l.TeamId == teamId && l.OwnerUserId == callerUserId)
                    .Select(l => (Guid?)l.CardId)
                    .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                if (targetCardId.HasValue)
                    await LockCardForUpdateAsync(teamId, targetCardId.Value, cancellationToken).ConfigureAwait(false);
            }

            var lease = await LoadVerifiedActiveLeaseAsync(teamId, callerUserId, leaseId, input.LeaseToken, cancellationToken).ConfigureAwait(false);
            var card = await _db.BoardCard
                .FirstOrDefaultAsync(c => c.Id == lease.CardId && c.TeamId == teamId && c.DeletedDate == null, cancellationToken)
                .ConfigureAwait(false)
                ?? throw BoardException.NotFound("Board card not found.");

            var now = DateTimeOffset.UtcNow;
            if (lease.ExpiresAt <= now)
                throw BoardException.Conflict("Lease has already expired and cannot be delivered.");
            if (card.DispatchManaged || card.CurrentExecutionRequestId.HasValue || card.CurrentAgentRunId.HasValue)
                throw BoardException.Conflict("Card is managed by WP5 dispatch and cannot be delivered via legacy lease API.");
            if (card.ActiveLeaseId != lease.Id)
                throw BoardException.Conflict("This lease no longer owns the card and cannot deliver it.");

            var summary = (input.Summary ?? string.Empty).Trim();
            if (summary.Length == 0)
                throw BoardException.Invalid("Delivery summary is required.");
            var prUrl = BoardInputRules.OptionalHttpUrl(input.PrUrl, "prUrl");
            var agentName = lease.AgentName ?? lease.ClientInstanceId;

            lease.Status = BoardLeaseStatus.Delivered;
            lease.ClosedAt = now;
            lease.CloseReason = "Delivered by agent";

            // Core rule: agent ONLY reports Delivered. CompletionPolicy decides PendingReview vs Done.
            var nextStatus = BoardCardStateMachine.ResolveStatusOnDelivery(card.CompletionPolicy);
            completedImmediately = nextStatus == BoardCardStatus.Done && !card.CompletedAt.HasValue;

            card.ActiveLeaseId = null;
            card.DeliveredAt = now;
            card.DeliverySummary = summary;
            if (prUrl != null) card.PrUrl = prUrl;
            card.Status = nextStatus;
            if (completedImmediately) card.CompletedAt = now;
            card.LastModifiedDate = now;

            _db.BoardCardEvent.Add(new BoardCardEvent
            {
                Id = Guid.NewGuid(),
                TeamId = teamId,
                CardId = card.Id,
                EventType = "Delivered",
                ActorType = BoardEventActorType.Agent,
                ActorId = lease.OwnerUserId,
                ActorNameSnapshot = agentName,
                BodyMd = summary,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    leaseId = lease.Id,
                    agentName,
                    clientInstanceId = lease.ClientInstanceId,
                    prUrl = card.PrUrl,
                    completionPolicy = card.CompletionPolicy.ToString(),
                    resultingStatus = nextStatus.ToString(),
                }, JsonOptions),
                CreatedDate = now,
            });

            if (completedImmediately)
            {
                _db.BoardCardEvent.Add(new BoardCardEvent
                {
                    Id = Guid.NewGuid(),
                    TeamId = teamId,
                    CardId = card.Id,
                    EventType = "Completed",
                    ActorType = BoardEventActorType.System,
                    ActorNameSnapshot = "BoardService",
                    BodyMd = "Auto-completed on delivery (CompletionPolicy = OnDelivery).",
                    PayloadJson = JsonSerializer.Serialize(new { leaseId = lease.Id, policy = card.CompletionPolicy.ToString() }, JsonOptions),
                    CreatedDate = now,
                });
            }

            await _db.SaveBoardChangesAsync(cancellationToken).ConfigureAwait(false);

            cardDto = (await BoardCardHydrator.HydrateAsync(_db, teamId, [card], cancellationToken).ConfigureAwait(false))[0];
            leaseDto = await MapLeaseDtoAsync(teamId, lease, cancellationToken).ConfigureAwait(false);

            if (tx != null)
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        await _postCommit.RunAfterCommitAsync(ct => _waitNotifier.NotifyCardChangedAsync(cardDto, ct), cancellationToken).ConfigureAwait(false);

        return new DeliverBoardCardLeaseResult
        {
            Card = cardDto,
            Lease = leaseDto,
            CompletedImmediately = completedImmediately,
        };
    }

    public async Task<int> ReapExpiredLeasesAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var expiredIds = await _db.BoardCardLease.AsNoTracking()
            .Where(l => l.Status == BoardLeaseStatus.Active && l.ExpiresAt <= now)
            .OrderBy(l => l.ExpiresAt)
            .Take(100)
            .Select(l => new { l.Id, l.TeamId, l.CardId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (expiredIds.Count == 0) return 0;

        var reaped = 0;
        foreach (var candidate in expiredIds)
        {
            try
            {
                await using var tx = _db.Database.IsNpgsql()
                    ? await ScopedTransaction.OwnOrJoinAsync(_db.Database, cancellationToken).ConfigureAwait(false)
                    : null;

                if (_db.Database.IsNpgsql())
                    await LockCardForUpdateAsync(candidate.TeamId, candidate.CardId, cancellationToken).ConfigureAwait(false);

                var lease = await _db.BoardCardLease
                    .FirstOrDefaultAsync(l => l.Id == candidate.Id && l.Status == BoardLeaseStatus.Active && l.ExpiresAt <= now, cancellationToken)
                    .ConfigureAwait(false);
                if (lease == null)
                {
                    if (tx != null) await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var card = await _db.BoardCard
                    .FirstOrDefaultAsync(c => c.Id == lease.CardId, cancellationToken)
                    .ConfigureAwait(false);

                lease.Status = BoardLeaseStatus.Expired;
                lease.ClosedAt = now;
                lease.CloseReason = "Lease TTL expired; returned card to queue.";

                if (card != null && card.ActiveLeaseId == lease.Id)
                {
                    card.ActiveLeaseId = null;
                    if (card.Status == BoardCardStatus.InProgress)
                        card.Status = BoardCardStatus.PendingDispatch;
                    card.LastModifiedDate = now;
                }

                _db.BoardCardEvent.Add(new BoardCardEvent
                {
                    Id = Guid.NewGuid(),
                    TeamId = lease.TeamId,
                    CardId = lease.CardId,
                    EventType = "LeaseExpired",
                    ActorType = BoardEventActorType.System,
                    ActorNameSnapshot = "LeaseReaper",
                    BodyMd = "Lease expired; card returned to PendingDispatch.",
                    PayloadJson = JsonSerializer.Serialize(new { leaseId = lease.Id, agentName = lease.AgentName, clientInstanceId = lease.ClientInstanceId }, JsonOptions),
                    CreatedDate = now,
                });

                await _db.AssignInMemoryEventSequencesAsync(cancellationToken).ConfigureAwait(false);
                await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                if (tx != null)
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                reaped++;
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another worker or an in-flight delivery settled this lease first; skip cleanly.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "BoardLeaseReaper: failed to reclaim expired lease {LeaseId}; skipping", candidate.Id);
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }

        if (reaped > 0)
            _logger.LogInformation("BoardLeaseReaper: reclaimed {Count} expired lease(s)", reaped);

        return reaped;
    }

    private Task LockCardForUpdateAsync(Guid teamId, Guid cardId, CancellationToken cancellationToken) =>
        _db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM board_card
            WHERE id = {cardId} AND team_id = {teamId} AND deleted_date IS NULL
            FOR NO KEY UPDATE
            """).ToListAsync(cancellationToken);

    // ── Candidate selection ────────────────────────────────────────────────────

    private async Task<BoardCard?> SelectNextClaimableCardAsync(
        Guid teamId,
        Guid ownerUserId,
        IReadOnlyList<string> agentLabels,
        bool allowTeamPool,
        Guid[]? boardIds,
        CancellationToken cancellationToken)
    {
        if (_db.Database.IsNpgsql())
        {
            var agentLabelsJson = BoardCardStateMachine.SerializeLabels(agentLabels);
            var hasBoardFilter = boardIds is { Length: > 0 };

            // Notes:
            // - `c.xmin` must be selected explicitly: it is a system column (not part of `c.*`) and is mapped
            //   as BoardCard's concurrency token, so EF cannot materialize the entity without it.
            // - Cards on deleted boards/groups are never dispatched.
            // - Assignment rules (owner isolation): a card assigned to a member is only claimable by that member's
            //   local agents; a card with no assigned member is a team-pool card, claimable only when the caller
            //   opts into TeamPool. Personal agents therefore default to cards assigned to their owner.
            // - The query is executed without LINQ composition (ToListAsync) so FOR UPDATE SKIP LOCKED / LIMIT
            //   stay exactly as written.
            const string sql = """
                SELECT c.*, c.xmin FROM board_card c
                JOIN board b ON b.id = c.board_id AND b.deleted_date IS NULL
                JOIN board_group g ON g.id = b.group_id AND g.deleted_date IS NULL
                WHERE c.team_id = @teamId
                  AND c.status = 'PendingDispatch'
                  AND c.archived_at IS NULL
                  AND c.deleted_date IS NULL
                  AND c.active_lease_id IS NULL
                  AND c.dispatch_managed = FALSE
                  AND c.current_execution_request_id IS NULL
                  AND c.current_agent_run_id IS NULL
                  AND (@hasBoardFilter = FALSE OR c.board_id = ANY(@boardIds))
                  AND c.labels_jsonb <@ @agentLabels::jsonb
                  AND (c.assignee_user_id = @ownerUserId OR (@allowTeamPool = TRUE AND c.assignee_user_id IS NULL))
                ORDER BY c.created_date ASC
                LIMIT 1
                FOR UPDATE OF c SKIP LOCKED
                """;

            var parameters = new object[]
            {
                new NpgsqlParameter("teamId", teamId),
                new NpgsqlParameter("agentLabels", agentLabelsJson),
                new NpgsqlParameter("ownerUserId", ownerUserId),
                new NpgsqlParameter("allowTeamPool", allowTeamPool),
                new NpgsqlParameter("hasBoardFilter", hasBoardFilter),
                new NpgsqlParameter("boardIds", hasBoardFilter ? boardIds! : Array.Empty<Guid>()),
            };

            var rows = await _db.BoardCard.FromSqlRaw(sql, parameters)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            return rows.FirstOrDefault();
        }

        // Fallback for non-Postgres providers (e.g. EF Core InMemory unit tests). Mirrors the SQL above.
        var liveBoardIds = await (
                from b in _db.Board
                join g in _db.BoardGroup on b.GroupId equals g.Id
                where b.TeamId == teamId && b.DeletedDate == null && g.DeletedDate == null
                select b.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var query = _db.BoardCard
            .Where(c => c.TeamId == teamId
                && c.Status == BoardCardStatus.PendingDispatch
                && c.ArchivedAt == null
                && c.DeletedDate == null
                && c.ActiveLeaseId == null
                && !c.DispatchManaged
                && c.CurrentExecutionRequestId == null
                && c.CurrentAgentRunId == null
                && liveBoardIds.Contains(c.BoardId));

        if (boardIds is { Length: > 0 })
            query = query.Where(c => boardIds.Contains(c.BoardId));

        var candidates = await query.OrderBy(c => c.CreatedDate).ToListAsync(cancellationToken).ConfigureAwait(false);
        return candidates.FirstOrDefault(c =>
        {
            var ownerMatch = c.AssigneeUserId == ownerUserId || (allowTeamPool && c.AssigneeUserId == null);
            if (!ownerMatch) return false;

            var cardLabels = BoardCardStateMachine.ParseLabels(c.LabelsJson);
            return BoardCardStateMachine.LabelsMatchAgent(cardLabels, agentLabels);
        });
    }

    private async Task<BoardCardLease> LoadVerifiedActiveLeaseAsync(Guid teamId, Guid callerUserId, Guid leaseId, string leaseToken, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(leaseToken))
            throw BoardException.Invalid("leaseToken is required.");

        var lease = await _db.BoardCardLease
            .FirstOrDefaultAsync(l => l.Id == leaseId && l.TeamId == teamId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw BoardException.NotFound("Board card lease not found.");

        // Wrong owner and wrong token are indistinguishable from a missing lease (no oracle for lease ids).
        var presentedDigest = Encoding.ASCII.GetBytes(BoardInputRules.LeaseTokenDigest(leaseToken));
        var storedDigest = Encoding.ASCII.GetBytes(lease.LeaseTokenDigest.Trim());
        if (lease.OwnerUserId != callerUserId || !CryptographicOperations.FixedTimeEquals(storedDigest, presentedDigest))
            throw BoardException.NotFound("Board card lease not found.");

        if (lease.Status != BoardLeaseStatus.Active)
            throw BoardException.Conflict($"Lease is no longer active (current status: {lease.Status}).");

        return lease;
    }

    private async Task<BoardCardLeaseDto> MapLeaseDtoAsync(Guid teamId, BoardCardLease lease, CancellationToken cancellationToken)
    {
        var ownerName = await _db.User.AsNoTracking()
            .Where(u => u.Id == lease.OwnerUserId)
            .Select(u => u.Name)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        return new BoardCardLeaseDto
        {
            Id = lease.Id,
            CardId = lease.CardId,
            AgentName = lease.AgentName,
            OwnerUserId = lease.OwnerUserId,
            OwnerUserName = ownerName,
            ClientInstanceId = lease.ClientInstanceId,
            Status = lease.Status,
            LeasedAt = lease.LeasedAt,
            HeartbeatAt = lease.HeartbeatAt,
            ExpiresAt = lease.ExpiresAt,
            ClosedAt = lease.ClosedAt,
            CloseReason = lease.CloseReason,
        };
    }
}
