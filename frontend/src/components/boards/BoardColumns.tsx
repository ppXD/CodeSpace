import { Ic } from "@/_imported/ai-code-space/icons";
import type { BoardCardDto, BoardCardStatus } from "@/api/boards";

import { AgentAvatar } from "./AgentAvatar";
import { BOARD_COLUMNS } from "./boardColumnsMeta";

export function BoardColumns({
  cards,
  selectedCardId,
  onSelectCard,
  unreadCardIds,
  justClaimedIds,
}: {
  cards: BoardCardDto[];
  selectedCardId: string | null;
  onSelectCard: (card: BoardCardDto) => void;
  unreadCardIds?: ReadonlySet<string>;
  justClaimedIds?: ReadonlySet<string>;
}) {
  const grouped = new Map<BoardCardStatus, BoardCardDto[]>();
  for (const col of BOARD_COLUMNS) grouped.set(col.status, []);
  for (const card of cards) {
    const bucket = grouped.get(card.status);
    if (bucket) bucket.push(card);
  }

  return (
    <div className="brd-columns" role="region" aria-label="AI Board columns">
      {BOARD_COLUMNS.map((col) => {
        const items = grouped.get(col.status) ?? [];
        return (
          <div key={col.status} className="brd-col" data-status={col.status}>
            <div className="brd-col-head">
              <span className="brd-col-title">
                <span className="brd-col-dot" aria-hidden="true" />
                {col.title}
              </span>
              <span className="brd-col-count">{items.length}</span>
            </div>
            <div className="brd-col-body">
              {items.length === 0 ? (
                <div className="brd-col-empty">No cards</div>
              ) : (
                items.map((card) => (
                  <BoardCardTile
                    key={card.id}
                    card={card}
                    selected={selectedCardId === card.id}
                    unread={Boolean(unreadCardIds?.has(card.id)) && selectedCardId !== card.id}
                    justClaimed={Boolean(justClaimedIds?.has(card.id))}
                    onClick={() => onSelectCard(card)}
                  />
                ))
              )}
            </div>
          </div>
        );
      })}
    </div>
  );
}

function BoardCardTile({
  card,
  selected,
  unread,
  justClaimed,
  onClick,
}: {
  card: BoardCardDto;
  selected: boolean;
  unread: boolean;
  justClaimed: boolean;
  onClick: () => void;
}) {
  const prTag = extractPrTag(card.prUrl);
  const activeAgentName = card.activeLease
    ? (card.activeLease.agentName ?? card.activeLease.clientInstanceId)
    : null;
  const historicalAgentName = !activeAgentName ? (card.lastAgentName ?? null) : null;

  const showActiveLease = card.status === "InProgress" && Boolean(activeAgentName);
  const showHistoricalAgent = !showActiveLease && (card.status === "PendingReview" || card.status === "Done") && Boolean(historicalAgentName);
  const showPrTag = card.status === "PendingReview" && Boolean(prTag);
  const showDone = card.status === "Done";
  const showQueuedAgent = card.status === "PendingDispatch" && Boolean(card.assigneeUserName);
  const showArchived = Boolean(card.archivedAt);
  const hasFooter = showActiveLease || showHistoricalAgent || showPrTag || showDone || showQueuedAgent || showArchived;

  return (
    <button
      type="button"
      className="brd-card"
      data-selected={selected || undefined}
      data-working={showActiveLease || undefined}
      data-just-claimed={justClaimed || undefined}
      data-unread={unread || undefined}
      data-archived={card.archivedAt != null || undefined}
      onClick={onClick}
    >
      {showActiveLease && <span className="brd-card-activity" aria-hidden="true" />}
      {unread && (
        <>
          <span className="brd-unread-dot" aria-hidden="true" title="New updates" />
          <span className="sr-only">Unread updates</span>
        </>
      )}

      <div className="brd-card-top">
        <span className="brd-card-num">#{card.cardNumber}</span>
        <span className="brd-card-title">{card.title}</span>
      </div>

      {card.labels.length > 0 && (
        <div className="brd-labels">
          {card.labels.map((label) => (
            <span key={label} className="brd-label">{label}</span>
          ))}
        </div>
      )}

      {hasFooter && (
        <div className="brd-card-foot">
          {showActiveLease && activeAgentName && (
            <span
              className="brd-card-chip brd-card-agent-chip"
              data-tone="live"
              title={`Active local agent: ${activeAgentName}`}
            >
              <AgentAvatar name={activeAgentName} working />
              <span className="brd-card-agent-name">{activeAgentName}</span>
              <span className="brd-working-pill">
                <span className="brd-working-dot" aria-hidden="true" />
                Working
              </span>
            </span>
          )}

          {showHistoricalAgent && historicalAgentName && (
            <span
              className="brd-card-chip brd-card-agent-chip"
              title={`Handled by ${historicalAgentName}`}
            >
              <AgentAvatar name={historicalAgentName} />
              <span className="brd-card-agent-name">{historicalAgentName}</span>
            </span>
          )}

          {showPrTag && prTag && (
            <span className="brd-card-chip" data-tone="warn">
              <Ic.PrOpen size={12} />
              {prTag}
            </span>
          )}

          {showDone && (
            <span className="brd-card-chip" data-tone="good">
              <Ic.Check size={12} />
              {prTag ? `${prTag} · Done` : "Done"}
            </span>
          )}

          {showQueuedAgent && card.assigneeUserName && (
            <span
              className="brd-card-chip brd-card-agent-chip"
              title={`Queued for ${card.assigneeUserName}'s local agent`}
            >
              <AgentAvatar name={card.assigneeUserName} muted />
              <span className="brd-card-agent-name">{card.assigneeUserName}&apos;s agent</span>
            </span>
          )}

          {showArchived && (
            <span className="brd-card-chip">
              <Ic.Archive size={11} /> Archived
            </span>
          )}
        </div>
      )}
    </button>
  );
}

function extractPrTag(prUrl: string | null): string | null {
  if (!prUrl) return null;
  const m = prUrl.match(/(?:pull|merge_requests)\/(\d+)/i);
  return m ? `PR #${m[1]}` : "PR";
}
