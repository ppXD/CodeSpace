import { QueryClientContext } from "@tanstack/react-query";
import { useCallback, useContext, useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";

import type { BoardCardDto, BoardCardStatus } from "@/api/boards";

interface StoredBoardWatermark {
  /** Highest sequence observed when this board first loaded unfiltered; null until first unfiltered load completes. */
  baselineSeq: number | null;
  seen: Record<string, number>;
}

const STORAGE_PREFIX = "codespace.boardUnread:v1";
const MAX_STORED_CARDS_PER_BOARD = 400;
const CLAIM_PULSE_DURATION_MS = 900;

function readActiveTeamIdFallback(): string | undefined {
  try {
    return typeof localStorage !== "undefined" ? (localStorage.getItem("codespace.activeTeamId") ?? undefined) : undefined;
  } catch {
    return undefined;
  }
}

function useOptionalMeId(): string | undefined {
  const queryClient = useContext(QueryClientContext);
  const subscribe = useCallback(
    (onStoreChange: () => void) => {
      if (!queryClient) return () => {};
      return queryClient.getQueryCache().subscribe(onStoreChange);
    },
    [queryClient],
  );
  return useSyncExternalStore(
    subscribe,
    () => queryClient?.getQueryData<{ id?: string }>(["me"])?.id,
    () => undefined,
  );
}

function buildStorageKey(teamId: string | undefined, userId: string | undefined, boardId: string | undefined): string | null {
  if (!boardId) return null;
  const resolvedTeam = teamId ?? readActiveTeamIdFallback();
  if (!resolvedTeam) return null;
  return `${STORAGE_PREFIX}:${resolvedTeam}:${userId ?? "current"}:${boardId}`;
}

function readWatermark(key: string | null): StoredBoardWatermark | null {
  if (!key) return null;
  try {
    const raw = localStorage.getItem(key);
    if (!raw) return null;
    const parsed: unknown = JSON.parse(raw);
    if (!parsed || typeof parsed !== "object") return null;
    const candidate = parsed as Partial<StoredBoardWatermark>;
    const baselineSeq = typeof candidate.baselineSeq === "number" && Number.isFinite(candidate.baselineSeq)
      ? Math.max(0, candidate.baselineSeq)
      : null;
    const seen: Record<string, number> = {};
    if (candidate.seen && typeof candidate.seen === "object") {
      for (const [cardId, seq] of Object.entries(candidate.seen)) {
        if (typeof seq === "number" && Number.isFinite(seq) && seq >= 0) {
          seen[cardId] = seq;
        }
      }
    }
    return { baselineSeq, seen };
  } catch {
    return null;
  }
}

function compactWatermark(data: StoredBoardWatermark): StoredBoardWatermark {
  let baseline = data.baselineSeq;
  let entries = Object.entries(data.seen);

  // Drop redundant entries already covered by baselineSeq.
  if (baseline !== null) {
    entries = entries.filter(([, seq]) => seq > baseline!);
  }

  // When exceeding the storage cap, raise baselineSeq to the highest evicted sequence so
  // previously-read cards never resurrect as unread after eviction.
  if (entries.length > MAX_STORED_CARDS_PER_BOARD) {
    entries.sort((a, b) => b[1] - a[1]);
    const kept = entries.slice(0, MAX_STORED_CARDS_PER_BOARD);
    const evicted = entries.slice(MAX_STORED_CARDS_PER_BOARD);
    const maxEvictedSeq = evicted.reduce((max, [, seq]) => Math.max(max, seq), 0);
    baseline = Math.max(baseline ?? 0, maxEvictedSeq);
    entries = kept.filter(([, seq]) => seq > baseline!);
  }

  return { baselineSeq: baseline, seen: Object.fromEntries(entries) };
}

function writeWatermark(key: string | null, data: StoredBoardWatermark): void {
  if (!key) return;
  try {
    const compacted = compactWatermark(data);
    localStorage.setItem(key, JSON.stringify(compacted));
  } catch {
    // Ignore storage quota or private browsing errors cleanly.
  }
}

function buildStatusSnapshot(cards: BoardCardDto[]): Record<string, BoardCardStatus> {
  const snapshot: Record<string, BoardCardStatus> = {};
  for (const card of cards) snapshot[card.id] = card.status;
  return snapshot;
}

function statusSnapshotEquals(prev: Record<string, BoardCardStatus>, cards: BoardCardDto[]): boolean {
  const prevKeys = Object.keys(prev);
  if (prevKeys.length !== cards.length) return false;
  for (const card of cards) {
    if (prev[card.id] !== card.status) return false;
  }
  return true;
}

/**
 * Tracks two live board-list UI signals per board:
 * 1. `unreadCardIds` — cards whose `latestEventSequence` advanced beyond this user's last-seen
 *    watermark (seeded to the initial unfiltered board snapshot on first visit so historical cards
 *    never trigger a red-dot flood, while brand-new cards on an empty board light up immediately).
 * 2. `justClaimedIds` — cards that just transitioned `PendingDispatch -> InProgress` while the
 *    user is viewing the board, so the tile can play a short claim-activation feedback animation.
 */
export function useBoardCardActivity(
  teamId: string | undefined,
  boardId: string | undefined,
  cards: BoardCardDto[],
  selectedCardId: string | null,
  opts?: { canSeedBaseline?: boolean; boardLatestEventSequence?: number | null },
): {
  unreadCardIds: ReadonlySet<string>;
  justClaimedIds: ReadonlySet<string>;
  markCardSeen: (cardId: string, sequence: number) => void;
} {
  const canSeedBaseline = opts?.canSeedBaseline ?? true;
  const boardLatestEventSequence = opts?.boardLatestEventSequence;
  const meId = useOptionalMeId();
  const storageKey = buildStorageKey(teamId, meId, boardId);

  const [scopeKey, setScopeKey] = useState<string | null>(storageKey);
  const [watermark, setWatermark] = useState<StoredBoardWatermark | null>(() => readWatermark(storageKey));

  const initialMaxSeq = useMemo(() => {
    const pageMax = cards.reduce((max, c) => Math.max(max, c.latestEventSequence ?? 0), 0);
    const serverWatermark = typeof boardLatestEventSequence === "number" && Number.isFinite(boardLatestEventSequence)
      ? Math.max(0, boardLatestEventSequence)
      : 0;
    return Math.max(pageMax, serverWatermark);
  }, [cards, boardLatestEventSequence]);

  // Mutually exclusive render-time state reconciliation so a board/team/user switch NEVER
  // merges the old board's watermark into the new board's storageKey.
  const openCardSeq = selectedCardId
    ? (cards.find((c) => c.id === selectedCardId)?.latestEventSequence ?? 0)
    : 0;

  if (scopeKey !== storageKey) {
    setScopeKey(storageKey);
    setWatermark(readWatermark(storageKey));
  } else if (storageKey && canSeedBaseline && (watermark === null || watermark.baselineSeq === null)) {
    const existingSeen = watermark?.seen ?? {};
    setWatermark(compactWatermark({ baselineSeq: initialMaxSeq, seen: existingSeen }));
  } else if (
    storageKey
    && selectedCardId
    && openCardSeq > 0
    && watermark !== null
    && watermark.baselineSeq !== null
    && (watermark.seen[selectedCardId] ?? watermark.baselineSeq) < openCardSeq
  ) {
    setWatermark(compactWatermark({
      baselineSeq: watermark.baselineSeq,
      seen: { ...watermark.seen, [selectedCardId]: openCardSeq },
    }));
  }

  // Persist watermark to localStorage ONLY once scopeKey matches storageKey (prevents cross-board writes).
  useEffect(() => {
    if (scopeKey === storageKey && storageKey && watermark !== null) {
      writeWatermark(storageKey, watermark);
    }
  }, [scopeKey, storageKey, watermark]);

  const markCardSeen = useCallback(
    (cardId: string, sequence: number) => {
      if (!storageKey || !cardId) return;
      const safeSeq = Math.max(0, sequence);
      setWatermark((prev) => {
        // Keep baselineSeq null when called from a deep-link drawer before the board list finishes
        // its initial unfiltered load, so seeding still captures the full historical snapshot.
        const base: StoredBoardWatermark = prev ?? { baselineSeq: null, seen: {} };
        const prevSeen = base.seen[cardId] ?? (base.baselineSeq ?? 0);
        if (safeSeq <= prevSeen && prev !== null) return prev;
        return compactWatermark({
          baselineSeq: base.baselineSeq,
          seen: { ...base.seen, [cardId]: Math.max(base.seen[cardId] ?? 0, safeSeq) },
        });
      });
    },
    [storageKey],
  );

  const unreadCardIds = useMemo(() => {
    const result = new Set<string>();
    if (scopeKey !== storageKey || !storageKey || watermark === null || watermark.baselineSeq === null) {
      return result;
    }
    for (const card of cards) {
      if (card.id === selectedCardId) continue;
      const seq = card.latestEventSequence ?? 0;
      if (seq <= 0) continue;
      const seenSeq = watermark.seen[card.id];
      const threshold = seenSeq !== undefined ? seenSeq : watermark.baselineSeq;
      if (seq > threshold) {
        result.add(card.id);
      }
    }
    return result;
  }, [scopeKey, storageKey, watermark, cards, selectedCardId]);

  // Detect live PendingDispatch -> InProgress transitions during render, and expire the brief
  // claim-activation pulse asynchronously via timers.
  const [trackedBoardId, setTrackedBoardId] = useState<string | undefined>(boardId);
  const [prevStatuses, setPrevStatuses] = useState<Record<string, BoardCardStatus>>(() => buildStatusSnapshot(cards));
  const [justClaimedIds, setJustClaimedIds] = useState<ReadonlySet<string>>(() => new Set());

  if (trackedBoardId !== boardId) {
    setTrackedBoardId(boardId);
    setPrevStatuses(buildStatusSnapshot(cards));
    if (justClaimedIds.size > 0) setJustClaimedIds(new Set());
  } else if (!statusSnapshotEquals(prevStatuses, cards)) {
    const newlyClaimed: string[] = [];
    for (const card of cards) {
      if (prevStatuses[card.id] === "PendingDispatch" && card.status === "InProgress") {
        newlyClaimed.push(card.id);
      }
    }
    setPrevStatuses(buildStatusSnapshot(cards));
    if (newlyClaimed.length > 0) {
      setJustClaimedIds((prev) => {
        const next = new Set(prev);
        for (const id of newlyClaimed) next.add(id);
        return next;
      });
    }
  }

  const claimTimersRef = useRef<Map<string, ReturnType<typeof setTimeout>>>(new Map());

  useEffect(() => {
    const timers = claimTimersRef.current;
    for (const [id, timer] of timers.entries()) {
      if (!justClaimedIds.has(id)) {
        clearTimeout(timer);
        timers.delete(id);
      }
    }
    for (const id of justClaimedIds) {
      if (timers.has(id)) continue;
      const timer = setTimeout(() => {
        timers.delete(id);
        setJustClaimedIds((prev) => {
          if (!prev.has(id)) return prev;
          const next = new Set(prev);
          next.delete(id);
          return next;
        });
      }, CLAIM_PULSE_DURATION_MS);
      timers.set(id, timer);
    }
  }, [justClaimedIds]);

  useEffect(() => {
    const timers = claimTimersRef.current;
    return () => {
      for (const timer of timers.values()) clearTimeout(timer);
      timers.clear();
    };
  }, []);

  return { unreadCardIds, justClaimedIds, markCardSeen };
}
