import { useEffect, useRef, useState } from "react";

import { Ic } from "@/_imported/ai-code-space/icons";
import type { BoardCardDto, BoardCardStatus } from "@/api/boards";

import { AgentAvatar } from "./AgentAvatar";
import { BOARD_COLUMNS } from "./boardColumnsMeta";
import {
  formatBoardTimestamp,
  isCardDispatchExpired,
  resolveActiveAgentName,
  resolveHistoricalAgentName,
  resolvePendingDispatchResolution,
  resolveQueuedTargetLabel,
  useDispatchExpirationNow,
} from "./boardDispatchUtils";

const CLAIM_PULSE_DURATION_MS = 900;

// Compact chip copy for a WP5 dispatch that ended without a live claim. Board tiles render no
// timeline, so these states come from the card row's dispatchClosedReason only.
const RETURNED_DISPATCH_CHIP_LABELS: Record<string, string> = {
  closed: "Dispatch closed",
  returned_review: "Returned",
  returned_blocked: "Returned · blocked",
  returned_needs_input: "Returned · needs input",
  returned_failed: "Returned · failed",
};

// Close reasons that describe a still-healthy card (delivery awaiting review, a rework via status
// change, or a closed board) must not render as a "returned/failed" chip.
const NON_ACTIONABLE_CLOSE_REASONS = new Set(["delivered", "reviewed", "statuschanged", "boarddeleted"]);

function buildStatusSnapshot(cards: readonly BoardCardDto[]): Record<string, BoardCardStatus> {
  const snapshot: Record<string, BoardCardStatus> = {};
  for (const card of cards) snapshot[card.id] = card.status;
  return snapshot;
}

function statusSnapshotEquals(prev: Record<string, BoardCardStatus>, cards: readonly BoardCardDto[]): boolean {
  if (Object.keys(prev).length !== cards.length) return false;
  for (const card of cards) {
    if (prev[card.id] !== card.status) return false;
  }
  return true;
}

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
  const nowMs = useDispatchExpirationNow(cards);

  // When a parent does not pass `justClaimedIds` (e.g. standalone BoardColumns), still detect live
  // PendingDispatch -> InProgress transitions locally so both legacy and WP5 claims pulse smoothly.
  const [prevStatuses, setPrevStatuses] = useState<Record<string, BoardCardStatus>>(() => buildStatusSnapshot(cards));
  const [localJustClaimedIds, setLocalJustClaimedIds] = useState<ReadonlySet<string>>(() => new Set());
  const claimTimersRef = useRef<Map<string, ReturnType<typeof setTimeout>>>(new Map());

  if (justClaimedIds === undefined && !statusSnapshotEquals(prevStatuses, cards)) {
    const newlyClaimed: string[] = [];
    for (const card of cards) {
      if (prevStatuses[card.id] === "PendingDispatch" && card.status === "InProgress") {
        newlyClaimed.push(card.id);
      }
    }
    setPrevStatuses(buildStatusSnapshot(cards));
    if (newlyClaimed.length > 0) {
      setLocalJustClaimedIds((prev) => {
        const next = new Set(prev);
        for (const id of newlyClaimed) next.add(id);
        return next;
      });
    }
  }

  useEffect(() => {
    const timers = claimTimersRef.current;
    for (const [id, timer] of timers.entries()) {
      if (!localJustClaimedIds.has(id)) {
        clearTimeout(timer);
        timers.delete(id);
      }
    }
    for (const id of localJustClaimedIds) {
      if (timers.has(id)) continue;
      const timer = setTimeout(() => {
        timers.delete(id);
        setLocalJustClaimedIds((prev) => {
          if (!prev.has(id)) return prev;
          const next = new Set(prev);
          next.delete(id);
          return next;
        });
      }, CLAIM_PULSE_DURATION_MS);
      timers.set(id, timer);
    }
  }, [localJustClaimedIds]);

  useEffect(() => {
    const timers = claimTimersRef.current;
    return () => {
      for (const timer of timers.values()) clearTimeout(timer);
      timers.clear();
    };
  }, []);

  const effectiveJustClaimedIds = justClaimedIds ?? localJustClaimedIds;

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
                    nowMs={nowMs}
                    selected={selectedCardId === card.id}
                    unread={Boolean(unreadCardIds?.has(card.id)) && selectedCardId !== card.id}
                    justClaimed={Boolean(effectiveJustClaimedIds.has(card.id))}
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
  nowMs,
  selected,
  unread,
  justClaimed,
  onClick,
}: {
  card: BoardCardDto;
  nowMs: number;
  selected: boolean;
  unread: boolean;
  justClaimed: boolean;
  onClick: () => void;
}) {
  const prTag = extractPrTag(card.prUrl);
  const activeAgentName = resolveActiveAgentName(card);
  const historicalAgentName = !activeAgentName ? resolveHistoricalAgentName(card) : null;
  const queuedAgentName = resolveQueuedTargetLabel(card);
  const dispatchExpired = isCardDispatchExpired(card, nowMs);

  const showActiveAgent = card.status === "InProgress" && Boolean(activeAgentName);
  const showHistoricalAgent = !showActiveAgent && (card.status === "PendingReview" || card.status === "Done") && Boolean(historicalAgentName);
  const showPrTag = card.status === "PendingReview" && Boolean(prTag);
  const showDone = card.status === "Done";
  const showQueuedAgent = card.status === "PendingDispatch" && Boolean(queuedAgentName);
  const showAwaitingClaim = card.status === "PendingDispatch"
    && card.dispatchManaged === true
    && Boolean(card.currentExecutionRequestId)
    && !dispatchExpired
    && (card.dispatchMode === "Member" || card.dispatchMode === "Instance");
  const showArchived = Boolean(card.archivedAt);
  // Board lists load no timeline, so a returned or explicitly closed WP5 dispatch is only visible
  // through the card row (dispatchClosedReason). Expired and awaiting-claim already have their own chips.
  const closedReason = card.dispatchClosedReason?.trim().toLowerCase() ?? "";
  const pendingResolution = showArchived || !closedReason || NON_ACTIONABLE_CLOSE_REASONS.has(closedReason)
    ? null
    : resolvePendingDispatchResolution(card, [], nowMs);
  const returnedChip = pendingResolution
    && pendingResolution.state !== "pending"
    && pendingResolution.state !== "expired"
      ? RETURNED_DISPATCH_CHIP_LABELS[pendingResolution.state] ?? null
      : null;
  const projectLabel = card.projectName ?? card.projectSlug ?? null;
  const hasChangedFiles = card.changedFilesCount != null;
  const hasFooter = showActiveAgent || showHistoricalAgent || showPrTag || showDone || showQueuedAgent
    || showAwaitingClaim || dispatchExpired || Boolean(returnedChip) || showArchived
    || Boolean(projectLabel) || Boolean(card.producedBranch) || hasChangedFiles;

  return (
    <button
      type="button"
      className="brd-card"
      data-selected={selected || undefined}
      data-working={showActiveAgent || undefined}
      data-dispatch-expired={dispatchExpired || undefined}
      data-just-claimed={justClaimed || undefined}
      data-unread={unread || undefined}
      data-archived={card.archivedAt != null || undefined}
      onClick={onClick}
    >
      {showActiveAgent && <span className="brd-card-activity" aria-hidden="true" />}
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
          {showActiveAgent && activeAgentName && (
            <span
              className="brd-card-chip brd-card-agent-chip"
              data-tone="live"
              title={card.activeLease ? `Active local agent: ${activeAgentName}` : `Active dispatched agent: ${activeAgentName}`}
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

          {showQueuedAgent && queuedAgentName && (
            <span
              className="brd-card-chip brd-card-agent-chip"
              title={`Queued for ${queuedAgentName}`}
            >
              <AgentAvatar name={queuedAgentName} muted />
              <span className="brd-card-agent-name">{queuedAgentName}</span>
            </span>
          )}

          {showAwaitingClaim && (
            <span className="brd-card-chip" data-tone="queued" title="Waiting for a matching team member or agent instance to claim">
              <Ic.Zap size={11} />
              Awaiting claim
            </span>
          )}

          {dispatchExpired && (
            <span
              className="brd-card-chip brd-dispatch-expired-chip"
              data-tone="warn"
              title={
                card.dispatchDeadlineAt
                  ? `Dispatch deadline expired at ${formatBoardTimestamp(card.dispatchDeadlineAt)}`
                  : "Dispatch deadline expired"
              }
            >
              <Ic.Clock size={11} />
              Dispatch expired
            </span>
          )}

          {returnedChip && pendingResolution && (
            <span
              className="brd-card-chip"
              data-tone="warn"
              data-dispatch-resolution={pendingResolution.state}
              title={pendingResolution.reason ?? pendingResolution.nextStep}
            >
              <Ic.Triangle size={11} />
              {returnedChip}
            </span>
          )}

          {projectLabel && (
            <span className="brd-card-chip" title={card.projectSlug ? `Project: ${projectLabel} (${card.projectSlug})` : `Project: ${projectLabel}`}>
              {projectLabel}
            </span>
          )}

          {card.producedBranch && (
            <span className="brd-card-chip" title={`Produced branch: ${card.producedBranch}`}>
              <code style={{ fontSize: 11 }}>{card.producedBranch}</code>
            </span>
          )}

          {hasChangedFiles && (
            <span className="brd-card-chip" title={`${card.changedFilesCount} changed ${card.changedFilesCount === 1 ? "file" : "files"}`}>
              {card.changedFilesCount} {card.changedFilesCount === 1 ? "file" : "files"}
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
