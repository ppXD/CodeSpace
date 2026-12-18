import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";

import { Ic } from "@/_imported/ai-code-space/icons";
import type { BoardCardEventDto } from "@/api/boards";
import { ApiError } from "@/api/request";
import { useBoardCardEventStream } from "@/hooks/use-board-card-stream";
import { useBoardCardDetail } from "@/hooks/use-boards";
import { TeamPermissions, useTeamPermissions } from "@/hooks/use-team-management";

import { AgentAvatar } from "./AgentAvatar";
import { statusLabel } from "./boardColumnsMeta";
import { CloseCardDispatchModal, DispatchCardModal } from "./BoardDispatchModals";
import {
  formatBoardTimestamp,
  formatDispatchMode,
  hasActiveExecutionRequest,
  hasOpenWp5Dispatch,
  isCardDispatchExpired,
  resolveActiveAgentName,
  resolveHistoricalAgentName,
  resolveQueuedTargetLabel,
  useDispatchExpirationNow,
} from "./boardDispatchUtils";
import { CardMarkdown } from "./CardMarkdown";
import { isHttpUrl, parseProgressMeta, parseStatusChange } from "./cardMarkdownUtils";

const CARD_MUTATION_EVENTS = new Set([
  "Leased",
  "Delivered",
  "LeaseReleased",
  "LeaseRevoked",
  "LeaseExpired",
  "Dispatched",
  "DispatchClosed",
  "DispatchExpired",
  "StatusChanged",
  "Completed",
  "Updated",
  "Assigned",
  "Archived",
  "Restored",
]);

const FRESH_EVENT_HIGHLIGHT_MS = 2600;
const AUTO_SCROLL_THRESHOLD_PX = 110;
const COPY_FEEDBACK_MS = 1800;

type ActiveDispatchModal = "dispatch" | "close" | null;

export function CardDetailDrawer({
  cardId,
  teamSlug,
  onClose,
  onSeenSequence,
  onNavigateToInstance,
  onNavigateToInstances,
}: {
  cardId: string;
  teamSlug?: string;
  onClose: () => void;
  onSeenSequence?: (cardId: string, sequence: number) => void;
  onNavigateToInstance?: (instanceId: string) => void;
  onNavigateToInstances?: () => void;
}) {
  const detailQuery = useBoardCardDetail(cardId);
  const canWriteBoards = useTeamPermissions().can(TeamPermissions.BoardsWrite);
  const bodyRef = useRef<HTMLDivElement>(null);
  const timelineEndRef = useRef<HTMLDivElement>(null);
  const detailRefetchRef = useRef(detailQuery.refetch);
  const freshTimersRef = useRef<Map<string, ReturnType<typeof setTimeout>>>(new Map());
  const copyTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const mountedRef = useRef(true);

  const [streamScopeCardId, setStreamScopeCardId] = useState(cardId);
  const [liveEvents, setLiveEvents] = useState<BoardCardEventDto[]>([]);
  const [freshEventIds, setFreshEventIds] = useState<ReadonlySet<string>>(() => new Set());
  const [hasUnseenBelow, setHasUnseenBelow] = useState(false);
  const [activeModal, setActiveModal] = useState<ActiveDispatchModal>(null);
  const [copyRunState, setCopyRunState] = useState<"idle" | "copied" | "failed">("idle");

  if (streamScopeCardId !== cardId) {
    setStreamScopeCardId(cardId);
    setLiveEvents([]);
    setFreshEventIds(new Set());
    setHasUnseenBelow(false);
    setActiveModal(null);
    setCopyRunState("idle");
  }

  useEffect(() => {
    detailRefetchRef.current = detailQuery.refetch;
  }, [detailQuery.refetch]);

  useEffect(() => {
    mountedRef.current = true;
    const timers = freshTimersRef.current;
    return () => {
      mountedRef.current = false;
      for (const timer of timers.values()) clearTimeout(timer);
      timers.clear();
      if (copyTimerRef.current) {
        clearTimeout(copyTimerRef.current);
        copyTimerRef.current = null;
      }
    };
  }, [cardId]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape" && !e.isComposing && e.keyCode !== 229 && !activeModal) onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose, activeModal]);

  const card = detailQuery.data?.card;
  const serverTimeline = detailQuery.data?.timeline;
  const watchedCards = useMemo(() => (card ? [card] : []), [card]);
  const nowMs = useDispatchExpirationNow(watchedCards);

  const timeline = useMemo(
    () => mergeTimelineEvents(serverTimeline ?? [], liveEvents),
    [serverTimeline, liveEvents],
  );

  const maxSequence = useMemo(
    () => timeline.reduce((max, ev) => Math.max(max, ev.sequence), card?.latestEventSequence ?? 0),
    [timeline, card?.latestEventSequence],
  );

  useEffect(() => {
    if (card && maxSequence > 0) {
      onSeenSequence?.(cardId, maxSequence);
    }
  }, [card, cardId, maxSequence, onSeenSequence]);

  const scrollToLatest = useCallback((behavior: ScrollBehavior = "smooth") => {
    setHasUnseenBelow(false);
    const body = bodyRef.current;
    if (timelineEndRef.current?.scrollIntoView) {
      timelineEndRef.current.scrollIntoView({ behavior, block: "end" });
    } else if (body) {
      body.scrollTop = body.scrollHeight;
    }
  }, []);

  const handleLiveEvent = useCallback(
    (ev: BoardCardEventDto) => {
      const body = bodyRef.current;
      const nearBottom = !body || (body.scrollHeight - body.scrollTop - body.clientHeight <= AUTO_SCROLL_THRESHOLD_PX);

      setLiveEvents((prev) => (prev.some((existing) => existing.id === ev.id) ? prev : [...prev, ev]));
      setFreshEventIds((prev) => {
        const next = new Set(prev);
        next.add(ev.id);
        return next;
      });

      const prevTimer = freshTimersRef.current.get(ev.id);
      if (prevTimer) clearTimeout(prevTimer);
      const timer = setTimeout(() => {
        freshTimersRef.current.delete(ev.id);
        setFreshEventIds((prev) => {
          if (!prev.has(ev.id)) return prev;
          const next = new Set(prev);
          next.delete(ev.id);
          return next;
        });
      }, FRESH_EVENT_HIGHLIGHT_MS);
      freshTimersRef.current.set(ev.id, timer);

      if (ev.sequence > 0) {
        onSeenSequence?.(cardId, ev.sequence);
      }

      if (CARD_MUTATION_EVENTS.has(ev.eventType)) {
        void detailRefetchRef.current?.();
      }

      if (nearBottom) {
        requestAnimationFrame(() => scrollToLatest("smooth"));
      } else {
        setHasUnseenBelow(true);
      }
    },
    [cardId, onSeenSequence, scrollToLatest],
  );

  const { live } = useBoardCardEventStream(cardId, {
    enabled: Boolean(card && !card.archivedAt),
    afterSequence: maxSequence,
    onEvent: handleLiveEvent,
  });

  const loadError = detailQuery.error;
  const loadNotFound = loadError instanceof ApiError && loadError.status === 404;
  const loadErrorMessage = loadError instanceof ApiError ? loadError.message : "Something went wrong. Please try again.";

  const activeAgentName = card ? resolveActiveAgentName(card) : null;
  // Only attribute a historical agent on PendingReview / Done cards; cards back in PendingDispatch
  // (e.g. reworked or expired) should reflect their current queued target instead of a stale attempt.
  const displayAgentName = activeAgentName
    ?? (card && (card.status === "PendingReview" || card.status === "Done")
      ? resolveHistoricalAgentName(card)
      : null);
  const queuedAgentName = card ? resolveQueuedTargetLabel(card) : null;
  const isWorking = Boolean(card?.status === "InProgress" && activeAgentName);

  const dispatchExpired = Boolean(card && isCardDispatchExpired(card, nowMs));
  const hasOpenDispatch = Boolean(card && hasOpenWp5Dispatch(card));
  const hasActiveDispatchRequest = Boolean(card && hasActiveExecutionRequest(card));
  const isActionableCard = Boolean(card && !card.archivedAt && card.status !== "Done");

  const canDispatch = Boolean(
    canWriteBoards
    && isActionableCard
    && card!.status === "PendingDispatch"
    && !card!.activeLeaseId
    && (!hasActiveDispatchRequest || dispatchExpired),
  );
  const canCloseDispatch = Boolean(
    canWriteBoards
    && isActionableCard
    && hasActiveDispatchRequest,
  );
  const hasDispatchActions = canDispatch || canCloseDispatch;

  const instanceHref = card?.targetAgentInstanceId && teamSlug
    ? `/teams/${encodeURIComponent(teamSlug)}/agents/instances/${encodeURIComponent(card.targetAgentInstanceId)}`
    : null;
  const instancesHref = teamSlug
    ? `/teams/${encodeURIComponent(teamSlug)}/agents/instances`
    : null;

  const wp5BannerState: "working" | "expired" | "pending" | "closed" = card?.status === "InProgress" && !card.activeLease
    ? "working"
    : dispatchExpired
      ? "expired"
      : hasOpenDispatch && card?.status === "PendingDispatch"
        ? "pending"
        : "closed";

  const scheduleCopyReset = (ms: number) => {
    if (copyTimerRef.current) clearTimeout(copyTimerRef.current);
    copyTimerRef.current = setTimeout(() => {
      copyTimerRef.current = null;
      setCopyRunState("idle");
    }, ms);
  };

  const handleCopyRunId = async (runId: string) => {
    if (typeof navigator === "undefined" || typeof navigator.clipboard?.writeText !== "function") {
      setCopyRunState("failed");
      scheduleCopyReset(COPY_FEEDBACK_MS * 2);
      return;
    }
    try {
      await navigator.clipboard.writeText(runId);
      if (!mountedRef.current) return;
      setCopyRunState("copied");
      scheduleCopyReset(COPY_FEEDBACK_MS);
    } catch {
      if (!mountedRef.current) return;
      setCopyRunState("failed");
      scheduleCopyReset(COPY_FEEDBACK_MS * 2);
    }
  };

  const handleSpaLinkClick = (e: React.MouseEvent<HTMLAnchorElement>, navigateFn?: () => void) => {
    if (!navigateFn || e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || e.button !== 0) return;
    e.preventDefault();
    navigateFn();
  };

  return createPortal(
    <div className="acs-root">
      <div className="brd-drawer-mask" onClick={onClose} />
      <aside className="brd-drawer" role="dialog" aria-modal="true" aria-label="Card detail">
        <div className="brd-drawer-head">
          <div className="brd-drawer-head-row">
            <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
              {card && <span style={{ color: "var(--muted)", fontWeight: 600 }}>#{card.cardNumber}</span>}
              {card && (
                <span className="brd-status-pill" data-status={card.status}>
                  {statusLabel(card.status)}
                </span>
              )}
              {card && dispatchExpired && (
                <span className="brd-drawer-badge brd-drawer-badge-warn" role="status">
                  <Ic.Clock size={11} />
                  Dispatch expired
                </span>
              )}
              {card && (
                <span className="brd-drawer-badge">
                  <span className="brd-policy-dot" data-policy={card.completionPolicy} aria-hidden="true" />
                  {card.completionPolicy === "OnDelivery" ? "Complete on delivery" : "External confirm"}
                </span>
              )}
              {card && live && !card.archivedAt && (
                <span className="brd-live-pill" role="status" title="Receiving live agent updates over SSE">
                  <span className="brd-live-pill-dot" aria-hidden="true" />
                  Live
                </span>
              )}
              {card?.archivedAt && <span className="brd-drawer-badge">Archived</span>}
            </div>
            <button type="button" className="mdl-x" onClick={onClose} aria-label="Close">
              <Ic.X size={14} />
            </button>
          </div>

          {card && (
            <div style={{ fontSize: 15, fontWeight: 600, color: "var(--ink)", lineHeight: 1.4 }}>
              {card.title}
            </div>
          )}

          {card && (
            <div className="brd-drawer-subrow">
              <span className="brd-drawer-subtitle">
                {hasDispatchActions
                  ? "Status, archive & comments are managed by workflows & agents · dispatch controls available"
                  : "Read-only · managed by workflows & agents"}
              </span>
              {hasDispatchActions && (
                <div className="brd-drawer-actions">
                  {canDispatch && (
                    <button
                      type="button"
                      className="btn btn-primary brd-btn-sm"
                      onClick={() => setActiveModal("dispatch")}
                    >
                      <Ic.Zap size={12} />
                      {dispatchExpired ? "Re-dispatch" : "Dispatch"}
                    </button>
                  )}
                  {canCloseDispatch && (
                    <button
                      type="button"
                      className="btn brd-btn-sm"
                      onClick={() => setActiveModal("close")}
                    >
                      Close dispatch
                    </button>
                  )}
                </div>
              )}
            </div>
          )}
        </div>

        <div
          ref={bodyRef}
          className="brd-drawer-body"
          onScroll={() => {
            const el = bodyRef.current;
            if (hasUnseenBelow && el && el.scrollHeight - el.scrollTop - el.clientHeight <= AUTO_SCROLL_THRESHOLD_PX) {
              setHasUnseenBelow(false);
            }
          }}
        >
          {detailQuery.isLoading && <div style={{ color: "var(--muted)" }}>Loading card…</div>}

          {loadError && !card && (
            <div className="cn-banner cn-banner-err">
              <div className="cn-banner-h">{loadNotFound ? "Card not found" : "Couldn't load card"}</div>
              <div className="cn-banner-p">{loadNotFound ? "This card may have been deleted or moved." : loadErrorMessage}</div>
              <div style={{ marginTop: 8 }}>
                <button type="button" className="btn" onClick={onClose}>Close</button>
              </div>
            </div>
          )}

          {loadError && card && (
            <div className="cn-banner cn-banner-err">
              <div className="cn-banner-h">Couldn't refresh card</div>
              <div className="cn-banner-p">{loadErrorMessage}</div>
            </div>
          )}

          {card && (
            <>
              {/* Metadata Grid */}
              <div className="brd-meta-grid">
                <div className="brd-meta-item">
                  <span className="brd-meta-label">Labels</span>
                  <div className="brd-labels">
                    {card.labels.length > 0
                      ? card.labels.map((l) => <span key={l} className="brd-label">{l}</span>)
                      : <span className="brd-meta-val" style={{ color: "var(--muted)" }}>—</span>}
                  </div>
                </div>

                <div className="brd-meta-item">
                  <span className="brd-meta-label">Agent</span>
                  <span className="brd-meta-val brd-meta-agent">
                    {displayAgentName ? (
                      <>
                        <AgentAvatar name={displayAgentName} working={isWorking} />
                        <span>{displayAgentName}</span>
                      </>
                    ) : queuedAgentName ? (
                      <>
                        <AgentAvatar name={queuedAgentName} muted />
                        <span>{queuedAgentName}</span>
                      </>
                    ) : (
                      <span style={{ color: "var(--muted)" }}>—</span>
                    )}
                  </span>
                </div>

                <div className="brd-meta-item">
                  <span className="brd-meta-label">Source</span>
                  <span className="brd-meta-val">
                    {isHttpUrl(card.sourceUrl) ? (
                      <a href={card.sourceUrl} target="_blank" rel="noopener noreferrer" style={{ color: "var(--accent)", textDecoration: "underline" }}>
                        {card.sourceType ?? "link"}{card.sourceId ? ` #${card.sourceId}` : ""}
                      </a>
                    ) : card.sourceUrl ? (
                      <span>
                        {[card.sourceType, card.sourceId ? `#${card.sourceId}` : null].filter(Boolean).join(" ") || "link"} · {card.sourceUrl}
                      </span>
                    ) : (
                      [card.sourceType, card.sourceId].filter(Boolean).join(" · ") || "—"
                    )}
                  </span>
                </div>

                <div className="brd-meta-item">
                  <span className="brd-meta-label">Repository &amp; PR</span>
                  <span className="brd-meta-val">
                    {card.repositoryFullPath && <div>{card.repositoryFullPath}</div>}
                    {isHttpUrl(card.prUrl) ? (
                      <a href={card.prUrl} target="_blank" rel="noopener noreferrer" style={{ color: "var(--accent)", textDecoration: "underline" }}>
                        {card.prUrl}
                      </a>
                    ) : card.prUrl ? (
                      <div>{card.prUrl}</div>
                    ) : (
                      !card.repositoryFullPath && "—"
                    )}
                  </span>
                </div>
              </div>

              {/* Active Legacy Lease Banner */}
              {card.activeLease && activeAgentName && (
                <div className="brd-lease-banner">
                  <div className="brd-lease-banner-h">
                    <AgentAvatar name={activeAgentName} working size="md" />
                    <span>Active agent · {activeAgentName}</span>
                    <span className="brd-working-pill">
                      <span className="brd-working-dot" aria-hidden="true" />
                      Working
                    </span>
                  </div>
                  <div className="brd-lease-banner-p">
                    Host owner: {card.activeLease.ownerUserName ?? card.activeLease.ownerUserId} · Client: {card.activeLease.clientInstanceId} · Expires: {formatBoardTimestamp(card.activeLease.expiresAt)}
                  </div>
                </div>
              )}

              {/* WP5 Dispatch Banner */}
              {card.dispatchManaged && !card.activeLease && (
                <div className="brd-dispatch-banner" data-state={wp5BannerState}>
                  <div className="brd-dispatch-banner-h">
                    {wp5BannerState === "working" && activeAgentName ? (
                      <>
                        <AgentAvatar name={activeAgentName} working size="md" />
                        <span>Dispatched agent · {activeAgentName}</span>
                        <span className="brd-working-pill">
                          <span className="brd-working-dot" aria-hidden="true" />
                          Working
                        </span>
                      </>
                    ) : wp5BannerState === "expired" ? (
                      <>
                        <Ic.Triangle size={14} />
                        <span>Dispatch expired</span>
                      </>
                    ) : wp5BannerState === "pending" ? (
                      <>
                        <Ic.Zap size={14} />
                        <span>WP5 dispatch · Awaiting claim</span>
                      </>
                    ) : card.status === "PendingDispatch" && !hasOpenDispatch ? (
                      <>
                        <Ic.Zap size={14} />
                        <span>WP5 dispatch · Closed</span>
                      </>
                    ) : (
                      <>
                        <Ic.Zap size={14} />
                        <span>WP5 dispatch</span>
                      </>
                    )}
                    {card.assignmentRevision != null && card.assignmentRevision > 0 && (
                      <span className="brd-dispatch-rev">Rev #{card.assignmentRevision}</span>
                    )}
                  </div>

                  {dispatchExpired && (
                    <div className="brd-dispatch-expired-note" role="alert">
                      Dispatch deadline expired without claim. Re-dispatch with a new window or close this dispatch.
                    </div>
                  )}

                  <div className="brd-dispatch-facts">
                    {card.dispatchMode && (
                      <div className="brd-dispatch-fact">
                        <span className="brd-dispatch-fact-k">Mode</span>
                        <span className="brd-dispatch-fact-v">{formatDispatchMode(card.dispatchMode)}</span>
                      </div>
                    )}

                    <div className="brd-dispatch-fact">
                      <span className="brd-dispatch-fact-k">Target</span>
                      <span className="brd-dispatch-fact-v">
                        {card.dispatchMode === "Instance" ? (
                          instanceHref ? (
                            <a
                              href={instanceHref}
                              className="brd-dispatch-link"
                              onClick={(e) =>
                                handleSpaLinkClick(
                                  e,
                                  onNavigateToInstance && card.targetAgentInstanceId
                                    ? () => onNavigateToInstance(card.targetAgentInstanceId!)
                                    : undefined,
                                )
                              }
                            >
                              {card.targetAgentInstanceName ?? card.targetAgentInstanceId}
                              <Ic.ArrowOut size={11} />
                            </a>
                          ) : (
                            card.targetAgentInstanceName ?? card.targetAgentInstanceId ?? "Agent instance"
                          )
                        ) : card.dispatchMode === "Builtin" ? (
                          "Builtin agent"
                        ) : card.assigneeUserName ? (
                          card.assigneeUserName
                        ) : card.assigneeUserId ? (
                          card.assigneeUserId
                        ) : (
                          "—"
                        )}
                      </span>
                    </div>

                    {card.dispatchDeadlineAt && hasOpenDispatch && (
                      <div className="brd-dispatch-fact">
                        <span className="brd-dispatch-fact-k">Deadline</span>
                        <span className="brd-dispatch-fact-v" data-expired={dispatchExpired || undefined}>
                          {formatBoardTimestamp(card.dispatchDeadlineAt)}
                          {dispatchExpired ? " · Expired" : ""}
                        </span>
                      </div>
                    )}

                    {card.currentAgentRunId && (
                      <div className="brd-dispatch-fact brd-dispatch-fact-full">
                        <span className="brd-dispatch-fact-k">Agent run</span>
                        <span className="brd-dispatch-fact-v brd-dispatch-run-row">
                          <code className="brd-run-id-code" title={card.currentAgentRunId}>
                            {card.currentAgentRunId}
                          </code>
                          <button
                            type="button"
                            className="brd-run-copy-btn"
                            aria-label="Copy agent run ID"
                            onClick={() => void handleCopyRunId(card.currentAgentRunId!)}
                          >
                            {copyRunState === "copied" ? <Ic.Check size={11} /> : <Ic.Copy size={11} />}
                            <span>{copyRunState === "copied" ? "Copied" : "Copy"}</span>
                          </button>
                          {copyRunState === "failed" && (
                            <span className="brd-run-copy-err" role="status">
                              Clipboard unavailable — copy manually.
                            </span>
                          )}
                          {instanceHref ? (
                            <a
                              href={instanceHref}
                              className="brd-dispatch-link"
                              onClick={(e) =>
                                handleSpaLinkClick(
                                  e,
                                  onNavigateToInstance && card.targetAgentInstanceId
                                    ? () => onNavigateToInstance(card.targetAgentInstanceId!)
                                    : undefined,
                                )
                              }
                            >
                              View instance runs
                              <Ic.ArrowOut size={11} />
                            </a>
                          ) : instancesHref && card.dispatchMode === "Member" ? (
                            <a
                              href={instancesHref}
                              className="brd-dispatch-link"
                              onClick={(e) => handleSpaLinkClick(e, onNavigateToInstances)}
                            >
                              View agent instances
                              <Ic.ArrowOut size={11} />
                            </a>
                          ) : null}
                        </span>
                      </div>
                    )}
                  </div>
                </div>
              )}

              {/* Delivery Summary */}
              {card.deliverySummary && (
                <div>
                  <div className="brd-sec-title">Delivery summary</div>
                  <div className="brd-section-card"><CardMarkdown>{card.deliverySummary}</CardMarkdown></div>
                </div>
              )}

              {/* Description */}
              <div>
                <div className="brd-sec-title">Description</div>
                <div className="brd-section-card">
                  {card.descriptionMd.trim() ? (
                    <CardMarkdown>{card.descriptionMd}</CardMarkdown>
                  ) : (
                    <span style={{ color: "var(--muted)" }}>No description</span>
                  )}
                </div>
              </div>

              {/* Timeline */}
              <div>
                <div className="brd-sec-title">Timeline ({timeline.length})</div>
                {timeline.length === 0 ? (
                  <div style={{ fontSize: 12, color: "var(--muted)" }}>No activity yet</div>
                ) : (
                  <div className="brd-timeline">
                    {timeline.map((ev) => {
                      const actorLabel = ev.actorNameSnapshot ?? ev.actorType;
                      const progressMeta = ev.eventType === "Progress" ? parseProgressMeta(ev.payloadJson) : null;
                      return (
                        <div
                          key={ev.id}
                          className="brd-tl-item"
                          data-event={ev.eventType}
                          data-fresh={freshEventIds.has(ev.id) || undefined}
                        >
                          <div className="brd-tl-head">
                            <span className="brd-tl-lead">
                              {ev.actorType === "Agent" && <AgentAvatar name={actorLabel} size="sm" />}
                              <span className="brd-tl-actor">{actorLabel}</span>
                              {" · "}
                              {formatEvent(ev)}
                              {progressMeta?.phase && (
                                <span className="brd-tl-meta-pill">{progressMeta.phase}</span>
                              )}
                              {progressMeta?.percent != null && (
                                <span className="brd-tl-meta-pill" data-tone="pct">{progressMeta.percent}%</span>
                              )}
                            </span>
                            <span>{formatBoardTimestamp(ev.createdDate)}</span>
                          </div>
                          {ev.bodyMd?.trim() && <div className="brd-tl-body"><CardMarkdown>{ev.bodyMd}</CardMarkdown></div>}
                        </div>
                      );
                    })}
                  </div>
                )}
                <div ref={timelineEndRef} />
              </div>
            </>
          )}
        </div>

        {hasUnseenBelow && (
          <button
            type="button"
            className="brd-jump-latest"
            onClick={() => scrollToLatest("smooth")}
          >
            New updates ↓
          </button>
        )}
      </aside>

      {card && activeModal === "dispatch" && (
        <DispatchCardModal
          card={card}
          isRedispatch={dispatchExpired}
          onClose={() => setActiveModal(null)}
          onDispatched={() => {
            void detailRefetchRef.current?.();
          }}
        />
      )}

      {card && activeModal === "close" && (
        <CloseCardDispatchModal
          card={card}
          onClose={() => setActiveModal(null)}
          onClosed={() => {
            void detailRefetchRef.current?.();
          }}
        />
      )}
    </div>,
    document.body,
  );
}

function mergeTimelineEvents(server: BoardCardEventDto[], live: BoardCardEventDto[]): BoardCardEventDto[] {
  if (live.length === 0) return server;
  const byId = new Map<string, BoardCardEventDto>();
  for (const ev of server) byId.set(ev.id, ev);
  for (const ev of live) {
    if (!byId.has(ev.id)) byId.set(ev.id, ev);
  }
  return Array.from(byId.values()).sort((a, b) => {
    if (a.sequence !== b.sequence) return a.sequence - b.sequence;
    return a.createdDate.localeCompare(b.createdDate);
  });
}

function formatEvent(ev: BoardCardEventDto): string {
  if (ev.eventType === "StatusChanged") {
    const change = parseStatusChange(ev.payloadJson);
    if (change) return `moved to ${statusLabel(change.to)}`;
  }
  return formatEventType(ev.eventType);
}

function formatEventType(type: string): string {
  switch (type) {
    case "Created": return "created the card";
    case "Updated": return "updated the card";
    case "Assigned": return "updated assignment";
    case "Commented": return "commented";
    case "Progress": return "reported progress";
    case "Leased": return "claimed the card";
    case "LeaseReleased": return "released the lease";
    case "LeaseRevoked": return "revoked the active lease";
    case "LeaseExpired": return "lease expired — returned to queue";
    case "Dispatched": return "dispatched the card";
    case "DispatchClosed": return "closed dispatch";
    case "DispatchExpired": return "dispatch expired — returned to queue";
    case "Delivered": return "reported delivered";
    case "StatusChanged": return "changed status";
    case "Completed": return "marked as done";
    case "Archived": return "archived the card";
    case "Restored": return "restored the card";
    default: return type;
  }
}
