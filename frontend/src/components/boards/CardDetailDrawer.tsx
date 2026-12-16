import { useEffect } from "react";
import { createPortal } from "react-dom";

import { Ic } from "@/_imported/ai-code-space/icons";
import type { BoardCardEventDto } from "@/api/boards";
import { ApiError } from "@/api/request";
import { useBoardCardDetail } from "@/hooks/use-boards";

import { statusLabel } from "./boardColumnsMeta";
import { CardMarkdown } from "./CardMarkdown";
import { isHttpUrl, parseStatusChange } from "./cardMarkdownUtils";

export function CardDetailDrawer({
  cardId,
  onClose,
}: {
  cardId: string;
  onClose: () => void;
}) {
  const detailQuery = useBoardCardDetail(cardId);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  const card = detailQuery.data?.card;
  const timeline = detailQuery.data?.timeline ?? [];
  const loadError = detailQuery.error;
  const loadNotFound = loadError instanceof ApiError && loadError.status === 404;
  const loadErrorMessage = loadError instanceof ApiError ? loadError.message : "Something went wrong. Please try again.";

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
                <span className="brd-policy-pill">
                  {card.completionPolicy === "OnDelivery" ? "Complete on delivery" : "External confirm"}
                </span>
              )}
              {card?.archivedAt && <span className="brd-policy-pill">Archived</span>}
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

        <div className="brd-drawer-body">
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
                  <span className="brd-meta-label">Assignee</span>
                  <span className="brd-meta-val">
                    {card.assigneeUserName ?? "—"}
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
              {card.activeLease && (
                <div style={{ padding: "10px 12px", borderRadius: 8, background: "var(--wf-flow-soft)", border: "1px solid color-mix(in srgb, var(--wf-flow) 25%, transparent)" }}>
                  <div style={{ fontSize: 11.5, fontWeight: 600, color: "var(--wf-flow)", display: "flex", alignItems: "center", gap: 6 }}>
                    <Ic.Bot size={13} /> Active lease · {card.activeLease.agentName ?? card.activeLease.clientInstanceId}
                  </div>
                  <div style={{ fontSize: 11.5, color: "var(--ink-2)", marginTop: 4 }}>
                    Owner: {card.activeLease.ownerUserName ?? card.activeLease.ownerUserId} · Client: {card.activeLease.clientInstanceId} · Expires: {formatTime(card.activeLease.expiresAt)}
                  </div>
                </div>
              )}

              {/* Delivery Summary */}
              {card.deliverySummary && (
                <div>
                  <div className="brd-sec-title">Delivery summary</div>
                  <div className="brd-tl-body"><CardMarkdown>{card.deliverySummary}</CardMarkdown></div>
                </div>
              )}

              {/* Description */}
              <div>
                <div className="brd-sec-title">Description</div>
                <div style={{ background: "var(--bg)", border: "1px solid var(--line)", borderRadius: 8, padding: "10px 12px", fontSize: 12.5 }}>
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
                    {timeline.map((ev) => (
                      <div key={ev.id} className="brd-tl-item">
                        <div className="brd-tl-head">
                          <span>
                            <span className="brd-tl-actor">{ev.actorNameSnapshot ?? ev.actorType}</span>
                            {" · "}
                            {formatEvent(ev)}
                          </span>
                          <span>{formatTime(ev.createdDate)}</span>
                        </div>
                        {ev.bodyMd?.trim() && <div className="brd-tl-body"><CardMarkdown>{ev.bodyMd}</CardMarkdown></div>}
                      </div>
                    ))}
                  </div>
                )}
              </div>
            </>
          )}
        </div>
      </aside>
    </div>,
    document.body,
  );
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
    case "Leased": return "claimed the card";
    case "LeaseReleased": return "released the lease";
    case "LeaseRevoked": return "revoked the active lease";
    case "LeaseExpired": return "lease expired — returned to queue";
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
