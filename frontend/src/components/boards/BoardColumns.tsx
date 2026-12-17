import { Ic } from "@/_imported/ai-code-space/icons";
import type { BoardCardDto, BoardCardStatus } from "@/api/boards";

import { BOARD_COLUMNS } from "./boardColumnsMeta";

export function BoardColumns({
  cards,
  selectedCardId,
  onSelectCard,
}: {
  cards: BoardCardDto[];
  selectedCardId: string | null;
  onSelectCard: (card: BoardCardDto) => void;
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
  onClick,
}: {
  card: BoardCardDto;
  selected: boolean;
  onClick: () => void;
}) {
  const prTag = extractPrTag(card.prUrl);
  const showActiveLease = card.status === "InProgress" && Boolean(card.activeLease);
  const showPrTag = card.status === "PendingReview" && Boolean(prTag);
  const showDone = card.status === "Done";
  const showAssignee = card.status === "PendingDispatch" && Boolean(card.assigneeUserName);
  const showArchived = Boolean(card.archivedAt);
  const hasFooter = showActiveLease || showPrTag || showDone || showAssignee || showArchived;

  return (
    <button
      type="button"
      className="brd-card"
      data-selected={selected || undefined}
      data-archived={card.archivedAt != null || undefined}
      onClick={onClick}
    >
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
          {showActiveLease && card.activeLease && (
            <span className="brd-card-chip" data-tone="live" title={`Leased by ${card.activeLease.agentName ?? card.activeLease.clientInstanceId}`}>
              <Ic.Bot size={12} />
              {card.activeLease.agentName ?? card.activeLease.clientInstanceId}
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

          {showAssignee && card.assigneeUserName && (
            <span className="brd-card-chip">
              <Ic.Users size={12} />
              {card.assigneeUserName}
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
