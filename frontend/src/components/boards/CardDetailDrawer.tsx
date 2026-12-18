import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";

import { Ic } from "@/_imported/ai-code-space/icons";
import type { BoardCardEventDto } from "@/api/boards";
import { ApiError } from "@/api/request";
import { useBoardCardEventStream } from "@/hooks/use-board-card-stream";
import { useBoardCardDetail } from "@/hooks/use-boards";

import { AgentAvatar } from "./AgentAvatar";
import { statusLabel } from "./boardColumnsMeta";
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

export function CardDetailDrawer({
  cardId,
  onClose,
  onSeenSequence,
}: {
  cardId: string;
  onClose: () => void;
  onSeenSequence?: (cardId: string, sequence: number) => void;
}) {
  const detailQuery = useBoardCardDetail(cardId);
  const bodyRef = useRef<HTMLDivElement>(null);
  const timelineEndRef = useRef<HTMLDivElement>(null);
  const detailRefetchRef = useRef(detailQuery.refetch);
  const freshTimersRef = useRef<Map<string, ReturnType<typeof setTimeout>>>(new Map());

  const [streamScopeCardId, setStreamScopeCardId] = useState(cardId);
  const [liveEvents, setLiveEvents] = useState<BoardCardEventDto[]>([]);
  const [freshEventIds, setFreshEventIds] = useState<ReadonlySet<string>>(() => new Set());
  const [hasUnseenBelow, setHasUnseenBelow] = useState(false);

  if (streamScopeCardId !== cardId) {
    setStreamScopeCardId(cardId);
    setLiveEvents([]);
    setFreshEventIds(new Set());
    setHasUnseenBelow(false);
  }

  useEffect(() => {
    detailRefetchRef.current = detailQuery.refetch;
  }, [detailQuery.refetch]);

  useEffect(() => {
    const timers = freshTimersRef.current;
    return () => {
      for (const timer of timers.values()) clearTimeout(timer);
      timers.clear();
    };
  }, [cardId]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  const card = detailQuery.data?.card;
  const serverTimeline = detailQuery.data?.timeline;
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

  const activeAgentName = card?.activeLease
    ? (card.activeLease.agentName ?? card.activeLease.clientInstanceId)
    : null;
  // Only attribute a historical agent on PendingReview / Done cards; cards back in PendingDispatch
  // (e.g. reworked or expired) should reflect their current queued target instead of a stale attempt.
  const displayAgentName = activeAgentName
    ?? ((card?.status === "PendingReview" || card?.status === "Done") ? (card.lastAgentName ?? null) : null);
  const isWorking = Boolean(card?.status === "InProgress" && activeAgentName);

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
            <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", gap: 8, flexWrap: "wrap" }}>
              <span style={{ fontSize: 11.5, color: "var(--muted)" }}>
                Read-only · managed by workflows &amp; agents
              </span>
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
                    ) : card.assigneeUserName ? (
                      <>
                        <AgentAvatar name={card.assigneeUserName} muted />
                        <span>{card.assigneeUserName}&apos;s agent</span>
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

              {/* Active Lease Banner */}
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
                    Host owner: {card.activeLease.ownerUserName ?? card.activeLease.ownerUserId} · Client: {card.activeLease.clientInstanceId} · Expires: {formatTime(card.activeLease.expiresAt)}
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
                            <span>{formatTime(ev.createdDate)}</span>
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

function formatTime(iso: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  return d.toLocaleString(undefined, { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" });
}
