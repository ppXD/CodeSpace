import type { BoardCardStatus } from "@/api/boards";

/** True for absolute http(s) URLs — the only kind rendered as a clickable meta-grid link. */
export function isHttpUrl(url: string | null | undefined): url is string {
  return !!url && /^https?:\/\//i.test(url.trim());
}

/** Markdown link hrefs allowed to render as anchors: http(s) and mailto. Anything else renders as plain text. */
export function isSafeMarkdownHref(href: string | null | undefined): href is string {
  return !!href && /^(https?:\/\/|mailto:)/i.test(href.trim());
}

/** Parses a StatusChanged event's `{ from, to }` payload; null when it isn't one. */
export function parseStatusChange(payloadJson: string): { from: BoardCardStatus | null; to: BoardCardStatus } | null {
  try {
    const parsed: unknown = JSON.parse(payloadJson);
    if (!parsed || typeof parsed !== "object") return null;
    const { from, to } = parsed as { from?: unknown; to?: unknown };
    if (typeof to !== "string" || !to) return null;
    return { from: typeof from === "string" ? (from as BoardCardStatus) : null, to: to as BoardCardStatus };
  } catch {
    return null;
  }
}

/** Parses a Progress event's optional `{ phase, percent }` metadata; null when neither is present. */
export function parseProgressMeta(payloadJson: string): { phase: string | null; percent: number | null } | null {
  try {
    const parsed: unknown = JSON.parse(payloadJson);
    if (!parsed || typeof parsed !== "object") return null;
    const { phase, percent } = parsed as { phase?: unknown; percent?: unknown };
    const cleanPhase = typeof phase === "string" && phase.trim() ? phase.trim() : null;
    const cleanPercent = typeof percent === "number" && Number.isFinite(percent) && percent >= 0 && percent <= 100
      ? Math.round(percent)
      : null;
    if (cleanPhase === null && cleanPercent === null) return null;
    return { phase: cleanPhase, percent: cleanPercent };
  } catch {
    return null;
  }
}
