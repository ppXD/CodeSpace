import { act, renderHook } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";

import type { BoardCardDto } from "@/api/boards";

import { useBoardCardActivity } from "./use-board-unread";

function makeCard(overrides: Partial<BoardCardDto>): BoardCardDto {
  return {
    id: "card-1",
    teamId: "team-1",
    boardId: "board-1",
    cardNumber: 1,
    title: "Card",
    descriptionMd: "",
    status: "PendingDispatch",
    completionPolicy: "ExternalConfirm",
    labels: [],
    sourceType: null,
    sourceId: null,
    sourceUrl: null,
    splitBatchId: null,
    repositoryId: null,
    repositoryFullPath: null,
    prUrl: null,
    deliverySummary: null,
    assigneeUserId: null,
    assigneeUserName: null,
    activeLeaseId: null,
    activeLease: null,
    lastAgentName: null,
    latestEventSequence: 0,
    deliveredAt: null,
    completedAt: null,
    archivedAt: null,
    createdDate: "2026-12-17T00:00:00Z",
    lastModifiedDate: "2026-12-17T00:00:00Z",
    ...overrides,
  };
}

describe("useBoardCardActivity", () => {
  afterEach(() => {
    localStorage.clear();
    vi.useRealTimers();
  });

  it("seeds initial baseline without unread flood, highlights new events, and clears when seen or opened", () => {
    const initialCards = [
      makeCard({ id: "c1", latestEventSequence: 10 }),
      makeCard({ id: "c2", latestEventSequence: 14 }),
    ];

    const { result, rerender } = renderHook(
      ({ cards, selected }: { cards: BoardCardDto[]; selected: string | null }) =>
        useBoardCardActivity("team-1", "board-1", cards, selected),
      { initialProps: { cards: initialCards, selected: null as string | null } },
    );

    expect(result.current.unreadCardIds.size).toBe(0);

    const updatedCards = [
      makeCard({ id: "c1", latestEventSequence: 15 }),
      makeCard({ id: "c2", latestEventSequence: 14 }),
      makeCard({ id: "c3", latestEventSequence: 16 }),
    ];
    rerender({ cards: updatedCards, selected: null });

    expect(result.current.unreadCardIds.has("c1")).toBe(true);
    expect(result.current.unreadCardIds.has("c2")).toBe(false);
    expect(result.current.unreadCardIds.has("c3")).toBe(true);

    rerender({ cards: updatedCards, selected: "c1" });
    expect(result.current.unreadCardIds.has("c1")).toBe(false);
    expect(result.current.unreadCardIds.has("c3")).toBe(true);

    rerender({ cards: updatedCards, selected: null });
    expect(result.current.unreadCardIds.has("c1")).toBe(false);
    expect(result.current.unreadCardIds.has("c3")).toBe(true);

    act(() => {
      result.current.markCardSeen("c3", 16);
    });
    expect(result.current.unreadCardIds.has("c3")).toBe(false);
  });

  it("preserves board B watermarks when switching boards and never leaks board A state into board B", () => {
    localStorage.setItem(
      "codespace.boardUnread:v1:team-1:current:board-b",
      JSON.stringify({ baselineSeq: 10, seen: { b1: 12 } }),
    );

    // Switch from an unloaded empty board A to board B that has unread card b2 (seq 15 > baseline 10).
    const { result, rerender } = renderHook(
      ({ boardId, cards, selected, canSeed }: { boardId: string; cards: BoardCardDto[]; selected: string | null; canSeed: boolean }) =>
        useBoardCardActivity("team-1", boardId, cards, selected, { canSeedBaseline: canSeed }),
      {
        initialProps: {
          boardId: "board-a",
          cards: [] as BoardCardDto[],
          selected: null as string | null,
          canSeed: false,
        },
      },
    );

    const boardBCards = [
      makeCard({ id: "b1", boardId: "board-b", latestEventSequence: 12 }),
      makeCard({ id: "b2", boardId: "board-b", latestEventSequence: 15 }),
    ];
    rerender({ boardId: "board-b", cards: boardBCards, selected: null, canSeed: true });

    expect(result.current.unreadCardIds.has("b1")).toBe(false);
    expect(result.current.unreadCardIds.has("b2")).toBe(true);

    // Switch from visited board B to board C with an open deep-linked card c1 (must not copy board B's seen map).
    const boardCCards = [
      makeCard({ id: "c1", boardId: "board-c", latestEventSequence: 20 }),
      makeCard({ id: "c2", boardId: "board-c", latestEventSequence: 22 }),
    ];
    rerender({ boardId: "board-c", cards: boardCCards, selected: "c1", canSeed: true });

    const storedC = JSON.parse(localStorage.getItem("codespace.boardUnread:v1:team-1:current:board-c") || "{}");
    expect(storedC.baselineSeq).toBe(22);
    expect(storedC.seen?.b1).toBeUndefined();
    expect(result.current.unreadCardIds.size).toBe(0);
  });

  it("does not flood historical cards when a deep-linked drawer marks a card seen before the board finishes loading", () => {
    const { result, rerender } = renderHook(
      ({ cards, selected, canSeed }: { cards: BoardCardDto[]; selected: string | null; canSeed: boolean }) =>
        useBoardCardActivity("team-1", "board-deep", cards, selected, { canSeedBaseline: canSeed }),
      {
        initialProps: {
          cards: [] as BoardCardDto[],
          selected: "c99" as string | null,
          canSeed: false,
        },
      },
    );

    // Drawer loads first and reports sequence 50 while board list is still loading.
    act(() => {
      result.current.markCardSeen("c99", 50);
    });

    // Board list finishes loading with historical cards up to sequence 50.
    rerender({
      cards: [
        makeCard({ id: "c1", boardId: "board-deep", latestEventSequence: 10 }),
        makeCard({ id: "c2", boardId: "board-deep", latestEventSequence: 45 }),
        makeCard({ id: "c99", boardId: "board-deep", latestEventSequence: 50 }),
      ],
      selected: null,
      canSeed: true,
    });

    // Historical cards must NOT be flooded with unread dots.
    expect(result.current.unreadCardIds.size).toBe(0);
  });

  it("lights up an unread dot for the very first card arriving on a loaded empty board", () => {
    const { result, rerender } = renderHook(
      ({ cards }: { cards: BoardCardDto[] }) =>
        useBoardCardActivity("team-1", "board-empty", cards, null, { canSeedBaseline: true }),
      { initialProps: { cards: [] as BoardCardDto[] } },
    );

    expect(result.current.unreadCardIds.size).toBe(0);

    // First card is created by a workflow while the user is watching the empty board.
    rerender({ cards: [makeCard({ id: "first", boardId: "board-empty", latestEventSequence: 7 })] });
    expect(result.current.unreadCardIds.has("first")).toBe(true);
  });

  it("advances baselineSeq on >400 card eviction so evicted read cards never resurrect as unread, and tolerates corrupt storage", () => {
    localStorage.setItem("codespace.boardUnread:v1:team-1:current:board-corrupt", "{bad-json");
    const { result: corruptRes } = renderHook(() =>
      useBoardCardActivity("team-1", "board-corrupt", [makeCard({ id: "x1", latestEventSequence: 5 })], null),
    );
    expect(corruptRes.current.unreadCardIds.size).toBe(0);

    // Populate 405 seen cards above baselineSeq=0 -> oldest 5 evicted and baselineSeq raised to >= 5.
    const seen: Record<string, number> = {};
    for (let i = 1; i <= 405; i++) seen[`c-${i}`] = i;
    localStorage.setItem(
      "codespace.boardUnread:v1:team-1:current:board-huge",
      JSON.stringify({ baselineSeq: 0, seen }),
    );

    const { result, rerender } = renderHook(
      ({ cards }: { cards: BoardCardDto[] }) =>
        useBoardCardActivity("team-1", "board-huge", cards, null),
      { initialProps: { cards: [makeCard({ id: "c-1", boardId: "board-huge", latestEventSequence: 1 })] } },
    );

    // Trigger a write compaction via marking c-406 seen.
    act(() => {
      result.current.markCardSeen("c-406", 406);
    });

    // Reload with evicted card c-1 (seq=1) -> must remain read because baselineSeq advanced past evicted entries.
    rerender({ cards: [makeCard({ id: "c-1", boardId: "board-huge", latestEventSequence: 1 })] });
    expect(result.current.unreadCardIds.has("c-1")).toBe(false);
    const stored = JSON.parse(localStorage.getItem("codespace.boardUnread:v1:team-1:current:board-huge") || "{}");
    expect(stored.baselineSeq).toBeGreaterThanOrEqual(6);
  });

  it("marks cards as justClaimed briefly when transitioning PendingDispatch -> InProgress", () => {
    vi.useFakeTimers();
    const { result, rerender } = renderHook(
      ({ cards }: { cards: BoardCardDto[] }) => useBoardCardActivity("team-1", "board-1", cards, null),
      { initialProps: { cards: [makeCard({ id: "c1", status: "PendingDispatch", latestEventSequence: 1 })] } },
    );

    expect(result.current.justClaimedIds.has("c1")).toBe(false);

    rerender({ cards: [makeCard({ id: "c1", status: "InProgress", latestEventSequence: 2 })] });
    expect(result.current.justClaimedIds.has("c1")).toBe(true);

    act(() => {
      vi.advanceTimersByTime(1000);
    });
    expect(result.current.justClaimedIds.has("c1")).toBe(false);
  });

  it("uses server board-level latestEventSequence watermark so historical page 2 cards with higher sequence are not marked unread", () => {
    // First visit: page 1 max sequence is 500, while an older card on page 2 was already updated at 550.
    const page1Cards = [
      makeCard({ id: "c-new-1", boardId: "board-paged", latestEventSequence: 480 }),
      makeCard({ id: "c-new-2", boardId: "board-paged", latestEventSequence: 500 }),
    ];

    const { result, rerender } = renderHook(
      ({ cards, serverWatermark }: { cards: BoardCardDto[]; serverWatermark: number | null }) =>
        useBoardCardActivity("team-1", "board-paged", cards, null, {
          canSeedBaseline: true,
          boardLatestEventSequence: serverWatermark,
        }),
      { initialProps: { cards: page1Cards, serverWatermark: 550 as number | null } },
    );

    expect(result.current.unreadCardIds.size).toBe(0);

    // Load more appends page 2 containing the older historical card at sequence 550 -> must stay read!
    const withPage2 = [
      ...page1Cards,
      makeCard({ id: "c-old-page2", boardId: "board-paged", latestEventSequence: 550 }),
    ];
    rerender({ cards: withPage2, serverWatermark: 550 });
    expect(result.current.unreadCardIds.has("c-old-page2")).toBe(false);

    // A genuine post-visit update at sequence 551 DOES light up as unread!
    const afterLiveUpdate = [
      ...page1Cards,
      makeCard({ id: "c-old-page2", boardId: "board-paged", latestEventSequence: 551 }),
    ];
    rerender({ cards: afterLiveUpdate, serverWatermark: 551 });
    expect(result.current.unreadCardIds.has("c-old-page2")).toBe(true);
  });
});
