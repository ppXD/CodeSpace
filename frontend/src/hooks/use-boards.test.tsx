import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, renderHook } from "@testing-library/react";
import type { ReactNode } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type {
  BoardCardDetailDto,
  BoardCardDto,
  BoardCardPage,
  BoardGroupDetail,
  BoardGroupSummary,
  BoardSummary,
  CloseBoardCardDispatchInput,
  CloseBoardCardDispatchResult,
  CreateBoardCardInput,
  DispatchBoardCardInput,
  DispatchBoardCardResult,
  ListBoardCardsOptions,
} from "@/api/boards";
import { ApiError } from "@/api/request";

const mockListGroups = vi.fn<() => Promise<BoardGroupSummary[]>>();
const mockGetGroup = vi.fn<(idOrSlug: string) => Promise<BoardGroupDetail>>();
const mockListCards = vi.fn<(boardId: string, opts?: ListBoardCardsOptions) => Promise<BoardCardDto[]>>();
const mockListCardsPage = vi.fn<(boardId: string, opts?: ListBoardCardsOptions) => Promise<BoardCardPage>>();
const mockCreateCard = vi.fn<(boardId: string, input: CreateBoardCardInput) => Promise<BoardCardDto>>();
const mockGetCardDetail = vi.fn<(cardId: string) => Promise<BoardCardDetailDto>>();
const mockReorderBoards = vi.fn<(groupId: string, boardIds: string[], expectedBoardIds?: string[]) => Promise<BoardSummary[]>>();
const mockDispatchCard = vi.fn<(cardId: string, input: DispatchBoardCardInput) => Promise<DispatchBoardCardResult>>();
const mockCloseCardDispatch = vi.fn<(cardId: string, input: CloseBoardCardDispatchInput) => Promise<CloseBoardCardDispatchResult>>();

vi.mock("@/api/boards", () => ({
  boardsApi: {
    listGroups: () => mockListGroups(),
    getGroup: (idOrSlug: string) => mockGetGroup(idOrSlug),
    listCards: (boardId: string, opts?: ListBoardCardsOptions) => mockListCards(boardId, opts),
    listCardsPage: (boardId: string, opts?: ListBoardCardsOptions) => mockListCardsPage(boardId, opts),
    createCard: (boardId: string, input: CreateBoardCardInput) => mockCreateCard(boardId, input),
    getCardDetail: (cardId: string) => mockGetCardDetail(cardId),
    reorderBoards: (groupId: string, boardIds: string[], expectedBoardIds?: string[]) =>
      mockReorderBoards(groupId, boardIds, expectedBoardIds),
    dispatchCard: (cardId: string, input: DispatchBoardCardInput) => mockDispatchCard(cardId, input),
    closeCardDispatch: (cardId: string, input: CloseBoardCardDispatchInput) => mockCloseCardDispatch(cardId, input),
  },
}));

vi.mock("@/hooks/use-me", () => ({
  useActiveTeam: () => ({ active: { id: "team-1", slug: "personal", name: "Personal" } }),
}));

import { useBoardCardDetail, useBoardCards, useBoardCardsPage, useBoardGroup, useBoardGroups, useBoardMutations } from "./use-boards";

function createWrapper() {
  const qc = new QueryClient({
    defaultOptions: {
      queries: {
        retryDelay: 100, // Keep retry timings deterministic under fake timers.
        gcTime: 0,
      },
    },
  });
  const wrapper = ({ children }: { children: ReactNode }) => (
    <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  );
  return { qc, wrapper };
}

function makeCard(overrides: Partial<BoardCardDto> = {}): BoardCardDto {
  return {
    id: "card-1",
    teamId: "team-1",
    boardId: "board-1",
    cardNumber: 1,
    title: "Card 1",
    descriptionMd: "",
    status: "PendingDispatch",
    completionPolicy: "ExternalConfirm",
    labels: ["frontend"],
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
    deliveredAt: null,
    completedAt: null,
    archivedAt: null,
    createdDate: "2026-12-14T00:00:00Z",
    lastModifiedDate: "2026-12-14T00:00:00Z",
    ...overrides,
  };
}

function makeGroup(name = "Eng"): BoardGroupSummary {
  return {
    id: "group-1",
    teamId: "team-1",
    slug: "eng",
    name,
    description: null,
    sortOrder: 0,
    boardCount: 1,
    pendingDispatchCount: 1,
    inProgressCount: 0,
    pendingReviewCount: 0,
    doneCount: 0,
    createdDate: "2026-12-14T00:00:00Z",
  };
}

describe("use-boards polling resilience", () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.clearAllMocks();
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("recovers useBoardCards polling automatically after HTTP 503 exhausts retries (cached data -> outage -> recovery)", async () => {
    const initial = [makeCard({ status: "InProgress" })];
    const recovered = [makeCard({ status: "Done" })];

    let phase: "initial" | "down" | "recovered" = "initial";
    mockListCards.mockImplementation(async () => {
      if (phase === "initial") return initial;
      if (phase === "down") throw new ApiError(503, "unavailable", "Service Unavailable");
      return recovered;
    });

    const { wrapper } = createWrapper();
    const { result, unmount } = renderHook(() => useBoardCards("board-1"), { wrapper });

    await act(async () => {
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.isError).toBe(false);
    expect(result.current.data?.[0]?.status).toBe("InProgress");
    expect(mockListCards).toHaveBeenCalledTimes(1);

    // Outage starts: next 2s poll fails and exhausts its 2 retries (3 failed calls total).
    phase = "down";
    await act(async () => {
      await vi.advanceTimersByTimeAsync(2500);
    });
    expect(result.current.isError).toBe(true);
    expect(result.current.isRefetchError).toBe(true);
    expect(mockListCards).toHaveBeenCalledTimes(4);

    // Service recovers while the tab stays mounted without clicks, focus events, or remounts.
    phase = "recovered";
    await act(async () => {
      await vi.advanceTimersByTimeAsync(6000);
    });
    expect(result.current.isError).toBe(false);
    expect(result.current.data?.[0]?.status).toBe("Done");

    // Once all cards are Done, polling relaxes to 5s (no fetch after 2.5s, fetch after 5s).
    const callsAfterRecovery = mockListCards.mock.calls.length;
    await act(async () => {
      await vi.advanceTimersByTimeAsync(2500);
    });
    expect(mockListCards).toHaveBeenCalledTimes(callsAfterRecovery);
    await act(async () => {
      await vi.advanceTimersByTimeAsync(3000);
    });
    expect(mockListCards).toHaveBeenCalledTimes(callsAfterRecovery + 1);

    // Unmounting stops all scheduled timers cleanly.
    const callsBeforeUnmount = mockListCards.mock.calls.length;
    unmount();
    await act(async () => {
      await vi.advanceTimersByTimeAsync(20000);
    });
    expect(mockListCards).toHaveBeenCalledTimes(callsBeforeUnmount);
  });

  it("recovers automatically when initial request fails with a network error across all 4 polling hooks", async () => {
    let down = true;

    mockListGroups.mockImplementation(async () => {
      if (down) throw new TypeError("Failed to fetch");
      return [makeGroup("Recovered Groups")];
    });
    mockGetGroup.mockImplementation(async () => {
      if (down) throw new ApiError(502, "bad_gateway", "Bad Gateway");
      return { group: makeGroup("Recovered Group"), boards: [] };
    });
    mockListCards.mockImplementation(async () => {
      if (down) throw new TypeError("Network down");
      return [makeCard({ title: "Recovered Card" })];
    });
    mockGetCardDetail.mockImplementation(async () => {
      if (down) throw new ApiError(503, "unavailable", "Down");
      return { card: makeCard({ title: "Recovered Detail" }), timeline: [] };
    });

    const { wrapper } = createWrapper();
    const { result, unmount } = renderHook(
      () => ({
        groups: useBoardGroups({ poll: true }),
        group: useBoardGroup("eng"),
        cards: useBoardCards("board-1"),
        detail: useBoardCardDetail("card-1"),
      }),
      { wrapper },
    );

    // Exhaust initial fetch + 2 retries on all 4 hooks.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(500);
    });
    expect(result.current.groups.isError).toBe(true);
    expect(result.current.group.isError).toBe(true);
    expect(result.current.cards.isError).toBe(true);
    expect(result.current.detail.isError).toBe(true);

    // Service comes back online — backoff poll recovers all 4 without user interaction.
    down = false;
    await act(async () => {
      await vi.advanceTimersByTimeAsync(6000);
    });

    expect(result.current.groups.data?.[0]?.name).toBe("Recovered Groups");
    expect(result.current.group.data?.group.name).toBe("Recovered Group");
    expect(result.current.cards.data?.[0]?.title).toBe("Recovered Card");
    expect(result.current.detail.data?.card.title).toBe("Recovered Detail");

    unmount();
  });

  it("stops retrying and stops polling permanently on terminal 404 errors", async () => {
    mockGetCardDetail.mockRejectedValue(new ApiError(404, "not_found", "Card not found"));
    mockGetGroup.mockRejectedValue(new ApiError(404, "not_found", "Group not found"));

    const { wrapper } = createWrapper();
    const { result, unmount } = renderHook(
      () => ({
        group: useBoardGroup("deleted-group"),
        detail: useBoardCardDetail("deleted-card"),
      }),
      { wrapper },
    );

    await act(async () => {
      await vi.advanceTimersByTimeAsync(500);
    });
    expect(result.current.group.isError).toBe(true);
    expect(result.current.detail.isError).toBe(true);
    expect(mockGetGroup).toHaveBeenCalledTimes(1); // No retries on 4xx.
    expect(mockGetCardDetail).toHaveBeenCalledTimes(1);

    // Advance 60 seconds — polling must stay completely stopped.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(60000);
    });
    expect(mockGetGroup).toHaveBeenCalledTimes(1);
    expect(mockGetCardDetail).toHaveBeenCalledTimes(1);

    unmount();
  });

  it("backs off exponentially (5s -> 10s -> 20s) on consecutive initial-load failures without cached data", async () => {
    let down = true;
    mockListCards.mockImplementation(async () => {
      if (down) throw new ApiError(503, "unavailable", "Still down");
      return [makeCard({ status: "Done" })];
    });

    const { wrapper } = createWrapper();
    const { result, unmount } = renderHook(() => useBoardCards("board-1"), { wrapper });

    // Initial wave fails (1 + 2 retries = 3 calls); streak = 1 -> next poll in 5000ms.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(400);
    });
    expect(result.current.isError).toBe(true);
    expect(mockListCards).toHaveBeenCalledTimes(3);

    // Poll wave 2 fires at +5s (3 more failed calls -> 6 total); streak = 2 -> next poll in 10000ms.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5500);
    });
    expect(mockListCards).toHaveBeenCalledTimes(6);

    // At +6s (only 6s after wave 2), wave 3 MUST NOT have fired yet (proves backoff grew to 10s instead of resetting to 5s).
    await act(async () => {
      await vi.advanceTimersByTimeAsync(6000);
    });
    expect(mockListCards).toHaveBeenCalledTimes(6);

    // At +5s more (total ~11s since wave 2), wave 3 fires and fails (9 total); streak = 3 -> next poll in 20000ms.
    await act(async () => {
      await vi.advanceTimersByTimeAsync(5000);
    });
    expect(mockListCards).toHaveBeenCalledTimes(9);

    // At +12s, wave 4 MUST NOT have fired yet (backoff is 20s).
    down = false;
    await act(async () => {
      await vi.advanceTimersByTimeAsync(12000);
    });
    expect(mockListCards).toHaveBeenCalledTimes(9);

    // At +9s more (total ~21s since wave 3), wave 4 fires and succeeds!
    await act(async () => {
      await vi.advanceTimersByTimeAsync(9000);
    });
    expect(result.current.isError).toBe(false);
    expect(result.current.data?.[0]?.status).toBe("Done");

    unmount();
  });

  it("does not poll when disabled (e.g. missing boardId or poll=false)", async () => {
    mockListGroups.mockResolvedValue([makeGroup()]);
    const { wrapper } = createWrapper();
    const { unmount } = renderHook(
      () => ({
        groups: useBoardGroups({ poll: false }),
        cards: useBoardCards(undefined),
      }),
      { wrapper },
    );

    await act(async () => {
      await vi.advanceTimersByTimeAsync(20000);
    });
    expect(mockListGroups).toHaveBeenCalledTimes(1);
    expect(mockListCards).toHaveBeenCalledTimes(0);

    unmount();
  });

  it("keeps same-board cards visible without flashing loading on first Archived toggle, while clearing when switching boards", async () => {
    const liveCard = makeCard({ id: "card-live", title: "Live card", archivedAt: null });
    const archivedCard = makeCard({ id: "card-arch", title: "Archived card", archivedAt: "2026-12-14T12:00:00Z" });

    let resolveArchived!: (cards: BoardCardDto[]) => void;
    let resolveBoard2!: (cards: BoardCardDto[]) => void;

    mockListCards.mockImplementation((boardId, opts) => {
      if (boardId === "board-1" && !opts?.includeArchived) {
        return Promise.resolve([liveCard]);
      }
      if (boardId === "board-1" && opts?.includeArchived) {
        return new Promise<BoardCardDto[]>((resolve) => {
          resolveArchived = resolve;
        });
      }
      return new Promise<BoardCardDto[]>((resolve) => {
        resolveBoard2 = resolve;
      });
    });

    const { wrapper } = createWrapper();
    const { result, rerender, unmount } = renderHook(
      ({ boardId, includeArchived }: { boardId: string; includeArchived: boolean }) =>
        useBoardCards(boardId, { includeArchived }),
      {
        wrapper,
        initialProps: { boardId: "board-1", includeArchived: false },
      },
    );

    await act(async () => {
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.data).toEqual([liveCard]);

    // First toggle Archived ON (no cached data for includeArchived=true yet):
    // must keep live cards mounted instead of dropping data to undefined / isLoading=true.
    rerender({ boardId: "board-1", includeArchived: true });
    expect(result.current.isLoading).toBe(false);
    expect(result.current.isPlaceholderData).toBe(true);
    expect(result.current.data).toEqual([liveCard]);

    await act(async () => {
      resolveArchived([liveCard, archivedCard]);
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.isPlaceholderData).toBe(false);
    expect(result.current.data).toEqual([liveCard, archivedCard]);

    // Switching to a DIFFERENT board must NOT leak board-1's cards as placeholderData.
    rerender({ boardId: "board-2", includeArchived: true });
    expect(result.current.data).toBeUndefined();
    expect(result.current.isLoading).toBe(true);

    await act(async () => {
      resolveBoard2([]);
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.data).toEqual([]);

    unmount();
  });

  it("hides archived cards immediately when toggling Archived OFF on the first time after refresh", async () => {
    const liveCard = makeCard({ id: "card-live", title: "Live card", archivedAt: null });
    const archivedCard = makeCard({ id: "card-arch", title: "Archived card", archivedAt: "2026-12-14T12:00:00Z" });

    let resolveLiveOnly!: (cards: BoardCardDto[]) => void;

    mockListCards.mockImplementation((_boardId, opts) => {
      if (opts?.includeArchived) return Promise.resolve([liveCard, archivedCard]);
      return new Promise<BoardCardDto[]>((resolve) => {
        resolveLiveOnly = resolve;
      });
    });

    const { wrapper } = createWrapper();
    const { result, rerender, unmount } = renderHook(
      ({ includeArchived }: { includeArchived: boolean }) => useBoardCards("board-1", { includeArchived }),
      {
        wrapper,
        initialProps: { includeArchived: true },
      },
    );

    await act(async () => {
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.data).toEqual([liveCard, archivedCard]);

    // Toggle Archived OFF: live card remains mounted (no flicker) and archived card hides immediately.
    rerender({ includeArchived: false });
    expect(result.current.isLoading).toBe(false);
    expect(result.current.data).toEqual([liveCard]);

    await act(async () => {
      resolveLiveOnly([liveCard]);
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.isPlaceholderData).toBe(false);
    expect(result.current.data).toEqual([liveCard]);

    unmount();
  });

  it("pages cards via cursor in useBoardCardsPage and forwards server filters cleanly", async () => {
    const page1Card = makeCard({ id: "card-newest", cardNumber: 501, status: "Done" });
    const page2Card = makeCard({ id: "card-oldest", cardNumber: 1, status: "PendingDispatch" });

    mockListCardsPage.mockImplementation(async (_boardId, opts) => {
      if (!opts?.cursor) {
        return { items: [page1Card], nextCursor: "cur-page-2", hasMore: true };
      }
      return { items: [page2Card], nextCursor: null, hasMore: false };
    });

    const { wrapper } = createWrapper();
    const { result, unmount } = renderHook(
      () => useBoardCardsPage("board-1", {
        status: "PendingDispatch",
        labels: ["frontend", "backend"],
        labelMatch: "any",
        q: "#1",
        limit: 200,
      }),
      { wrapper },
    );

    await act(async () => {
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.data?.pages).toHaveLength(1);
    expect(result.current.hasNextPage).toBe(true);
    expect(mockListCardsPage).toHaveBeenCalledWith("board-1", {
      includeArchived: false,
      status: "PendingDispatch",
      labels: ["backend", "frontend"],
      labelMatch: "any",
      q: "#1",
      cursor: undefined,
      limit: 200,
    });

    await act(async () => {
      await result.current.fetchNextPage();
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.data?.pages).toHaveLength(2);
    expect(result.current.hasNextPage).toBe(false);
    expect(result.current.data?.pages.flatMap((p) => p.items).map((c) => c.id)).toEqual(["card-newest", "card-oldest"]);
    expect(mockListCardsPage).toHaveBeenLastCalledWith("board-1", expect.objectContaining({ cursor: "cur-page-2" }));

    unmount();
  });

  it("preserves same-board cards on Archived toggle in useBoardCardsPage without leaking across boards", async () => {
    const liveCard = makeCard({ id: "card-live", archivedAt: null });
    const archivedCard = makeCard({ id: "card-arch", archivedAt: "2026-12-14T12:00:00Z" });
    let resolveArchived!: (page: BoardCardPage) => void;
    let resolveBoard2!: (page: BoardCardPage) => void;

    mockListCardsPage.mockImplementation((boardId, opts) => {
      if (boardId === "board-1" && !opts?.includeArchived) {
        return Promise.resolve({ items: [liveCard], nextCursor: null, hasMore: false });
      }
      if (boardId === "board-1" && opts?.includeArchived) {
        return new Promise<BoardCardPage>((r) => { resolveArchived = r; });
      }
      return new Promise<BoardCardPage>((r) => { resolveBoard2 = r; });
    });

    const { wrapper } = createWrapper();
    const { result, rerender, unmount } = renderHook(
      ({ boardId, includeArchived }: { boardId: string; includeArchived: boolean }) =>
        useBoardCardsPage(boardId, { includeArchived }),
      { wrapper, initialProps: { boardId: "board-1", includeArchived: false } },
    );

    await act(async () => {
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.data?.pages[0]?.items).toEqual([liveCard]);

    rerender({ boardId: "board-1", includeArchived: true });
    expect(result.current.isLoading).toBe(false);
    expect(result.current.data?.pages[0]?.items).toEqual([liveCard]);

    await act(async () => {
      resolveArchived({ items: [liveCard, archivedCard], nextCursor: null, hasMore: false });
      await vi.advanceTimersByTimeAsync(10);
    });
    expect(result.current.data?.pages[0]?.items).toEqual([liveCard, archivedCard]);

    rerender({ boardId: "board-2", includeArchived: true });
    expect(result.current.data).toBeUndefined();
    expect(result.current.isLoading).toBe(true);

    await act(async () => {
      resolveBoard2({ items: [], nextCursor: null, hasMore: false });
      await vi.advanceTimersByTimeAsync(10);
    });

    unmount();
  });
});

function makeBoardSummary(overrides: Partial<BoardSummary> = {}): BoardSummary {
  return {
    id: "board-1",
    teamId: "team-1",
    groupId: "group-1",
    groupSlug: "eng",
    groupName: "Eng",
    slug: "board-1",
    name: "Board 1",
    description: null,
    defaultCompletionPolicy: "ExternalConfirm",
    defaultLeaseTtlSeconds: 1800,
    sortOrder: 0,
    cardCount: 0,
    createdDate: "2026-12-14T00:00:00Z",
    ...overrides,
  };
}

describe("useBoardMutations.reorderBoards serialization and cache isolation", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("serializes rapid same-group reorders and coalesces pending drags so older writes never overwrite newer order", async () => {
    const a = makeBoardSummary({ id: "b-a", name: "A", sortOrder: 0 });
    const b = makeBoardSummary({ id: "b-b", name: "B", sortOrder: 1 });
    const c = makeBoardSummary({ id: "b-c", name: "C", sortOrder: 2 });

    const qc = new QueryClient({ defaultOptions: { queries: { gcTime: Infinity } } });
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={qc}>{children}</QueryClientProvider>
    );
    qc.setQueryData<BoardGroupDetail>(["board-group", "team-1", "eng"], {
      group: makeGroup("Eng"),
      boards: [a, b, c],
    });

    const deferreds: Array<{ resolve: (v: BoardSummary[]) => void; reject: (e: unknown) => void }> = [];
    mockReorderBoards.mockImplementation(() => new Promise<BoardSummary[]>((resolve, reject) => {
      deferreds.push({ resolve, reject });
    }));

    const { result, unmount } = renderHook(() => useBoardMutations(), { wrapper });

    // Drag 1: [b, a, c] starts HTTP #1 immediately.
    let p1!: Promise<BoardSummary[]>;
    let p2!: Promise<BoardSummary[]>;
    let p3!: Promise<BoardSummary[]>;
    await act(async () => {
      p1 = result.current.reorderBoards.mutateAsync({ groupId: "group-1", boardIds: ["b-b", "b-a", "b-c"] });
      // Drag 2 & Drag 3 while HTTP #1 is still in flight: coalesced, NO concurrent PUTs!
      p2 = result.current.reorderBoards.mutateAsync({ groupId: "group-1", boardIds: ["b-c", "b-b", "b-a"] });
      p3 = result.current.reorderBoards.mutateAsync({ groupId: "group-1", boardIds: ["b-c", "b-a", "b-b"] });
      await Promise.resolve();
    });

    // Only ONE HTTP call in flight, and UI optimistically reflects Drag 3 immediately.
    expect(mockReorderBoards).toHaveBeenCalledTimes(1);
    expect(mockReorderBoards).toHaveBeenNthCalledWith(1, "group-1", ["b-b", "b-a", "b-c"], ["b-a", "b-b", "b-c"]);
    expect(qc.getQueryData<BoardGroupDetail>(["board-group", "team-1", "eng"])?.boards.map((x) => x.id))
      .toEqual(["b-c", "b-a", "b-b"]);

    // Resolve HTTP #1 -> p1 resolves immediately with HTTP #1's committed order; coordinator sends coalesced Drag 3 with server #1 order as expectedBoardIds.
    await act(async () => {
      deferreds[0].resolve([{ ...b, sortOrder: 0 }, { ...a, sortOrder: 1 }, { ...c, sortOrder: 2 }]);
      const r1 = await p1;
      expect(r1.map((x) => x.id)).toEqual(["b-b", "b-a", "b-c"]);
      await Promise.resolve();
    });

    expect(mockReorderBoards).toHaveBeenCalledTimes(2);
    expect(mockReorderBoards).toHaveBeenNthCalledWith(2, "group-1", ["b-c", "b-a", "b-b"], ["b-b", "b-a", "b-c"]);

    // Resolve HTTP #2 -> final persisted order [c, a, b] lands cleanly and coalesced waiters resolve with latest order.
    const finalBoards = [{ ...c, sortOrder: 0 }, { ...a, sortOrder: 1 }, { ...b, sortOrder: 2 }];
    await act(async () => {
      deferreds[1].resolve(finalBoards);
      const [r2, r3] = await Promise.all([p2, p3]);
      expect(r2.map((x) => x.id)).toEqual(["b-c", "b-a", "b-b"]);
      expect(r3.map((x) => x.id)).toEqual(["b-c", "b-a", "b-b"]);
    });

    expect(qc.getQueryData<BoardGroupDetail>(["board-group", "team-1", "eng"])?.boards.map((x) => x.id))
      .toEqual(["b-c", "b-a", "b-b"]);
    unmount();
  });

  it("never rolls back unrelated team caches, sibling groups, or fresher server responses on the same key when reorder fails", async () => {
    const a = makeBoardSummary({ id: "b-a", name: "A", sortOrder: 0 });
    const b = makeBoardSummary({ id: "b-b", name: "B", sortOrder: 1 });
    const siblingBoard = makeBoardSummary({ id: "b-sib", groupId: "group-2", groupSlug: "ops", name: "Ops 1" });
    const team2Old = makeBoardSummary({ id: "t2-old", teamId: "team-2", groupId: "group-t2", groupSlug: "t2", name: "Team 2 Old" });
    const team2Fresh = makeBoardSummary({ id: "t2-fresh", teamId: "team-2", groupId: "group-t2", groupSlug: "t2", name: "Team 2 Fresh" });

    const qc = new QueryClient({ defaultOptions: { queries: { gcTime: Infinity } } });
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={qc}>{children}</QueryClientProvider>
    );
    // Seed Team 1 Group 1, Team 1 Group 2, and Team 2 caches.
    qc.setQueryData<BoardGroupDetail>(["board-group", "team-1", "eng"], {
      group: makeGroup("Eng"),
      boards: [a, b],
    });
    qc.setQueryData<BoardGroupDetail>(["board-group", "team-1", "ops"], {
      group: { ...makeGroup("Ops"), id: "group-2", slug: "ops" },
      boards: [siblingBoard],
    });
    qc.setQueryData<BoardGroupDetail>(["board-group", "team-2", "t2"], {
      group: { ...makeGroup("Team 2"), id: "group-t2", teamId: "team-2", slug: "t2" },
      boards: [team2Old],
    });
    qc.setQueryData<BoardSummary[]>(["boards", "team-2", "all"], [team2Old]);

    let rejectReq!: (err: unknown) => void;
    mockReorderBoards.mockImplementation(() => new Promise<BoardSummary[]>((_res, rej) => { rejectReq = rej; }));

    const { result, unmount } = renderHook(() => useBoardMutations(), { wrapper });

    let reqPromise!: Promise<BoardSummary[]>;
    await act(async () => {
      reqPromise = result.current.reorderBoards.mutateAsync({ groupId: "group-1", boardIds: ["b-b", "b-a"] });
      await Promise.resolve();
    });

    // While Team 1 Group 1 reorder is in flight, Team 2 refreshes with newer server data AND Group 2 refreshes.
    const siblingFresh = { ...siblingBoard, name: "Ops 1 Fresh" };
    qc.setQueryData<BoardGroupDetail>(["board-group", "team-2", "t2"], {
      group: { ...makeGroup("Team 2"), id: "group-t2", teamId: "team-2", slug: "t2" },
      boards: [team2Fresh],
    });
    qc.setQueryData<BoardSummary[]>(["boards", "team-2", "all"], [team2Fresh]);
    qc.setQueryData<BoardGroupDetail>(["board-group", "team-1", "ops"], {
      group: { ...makeGroup("Ops"), id: "group-2", slug: "ops" },
      boards: [siblingFresh],
    });

    // Now Team 1 Group 1 reorder fails!
    await act(async () => {
      rejectReq(new ApiError(500, "err", "Boom"));
      await expect(reqPromise).rejects.toThrow("Boom");
    });

    // Target Group 1 rolled back cleanly to [a, b].
    expect(qc.getQueryData<BoardGroupDetail>(["board-group", "team-1", "eng"])?.boards.map((x) => x.id))
      .toEqual(["b-a", "b-b"]);
    // Team 2 and sibling Group 2 caches MUST retain their fresh values (never overwritten with old snapshots!).
    expect(qc.getQueryData<BoardGroupDetail>(["board-group", "team-2", "t2"])?.boards.map((x) => x.id))
      .toEqual(["t2-fresh"]);
    expect(qc.getQueryData<BoardSummary[]>(["boards", "team-2", "all"])?.map((x) => x.id))
      .toEqual(["t2-fresh"]);
    expect(qc.getQueryData<BoardGroupDetail>(["board-group", "team-1", "ops"])?.boards[0]?.name)
      .toBe("Ops 1 Fresh");

    // Case 2: even on the SAME key, if a fresher server result arrived before failure, rollback must NOT clobber it!
    let rejectReq2!: (err: unknown) => void;
    mockReorderBoards.mockImplementation(() => new Promise<BoardSummary[]>((_res, rej) => { rejectReq2 = rej; }));
    let req2Promise!: Promise<BoardSummary[]>;
    await act(async () => {
      req2Promise = result.current.reorderBoards.mutateAsync({ groupId: "group-1", boardIds: ["b-b", "b-a"] });
      await Promise.resolve();
    });

    const serverFresh = makeBoardSummary({ id: "b-server", name: "Server Added", sortOrder: 2 });
    qc.setQueryData<BoardGroupDetail>(["board-group", "team-1", "eng"], {
      group: makeGroup("Eng"),
      boards: [a, b, serverFresh],
    });

    await act(async () => {
      rejectReq2(new ApiError(409, "conflict", "Board order changed concurrently."));
      await expect(req2Promise).rejects.toThrow("Board order changed concurrently.");
    });

    expect(qc.getQueryData<BoardGroupDetail>(["board-group", "team-1", "eng"])?.boards.map((x) => x.id))
      .toEqual(["b-a", "b-b", "b-server"]);

    unmount();
  });

  it("keeps committed first drag resolved when coalesced second drag fails, and drops deleted boards when splicing all-boards cache", async () => {
    const a = makeBoardSummary({ id: "b-a", name: "A", sortOrder: 0 });
    const b = makeBoardSummary({ id: "b-b", name: "B", sortOrder: 1 });
    const c = makeBoardSummary({ id: "b-c", name: "C", sortOrder: 2 });
    const otherGroup = makeBoardSummary({ id: "b-x", groupId: "group-2", groupSlug: "ops", name: "Ops", sortOrder: 0 });

    const qc = new QueryClient({ defaultOptions: { queries: { gcTime: Infinity } } });
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={qc}>{children}</QueryClientProvider>
    );
    // Seed ["boards", "team-1", "all"] with a stale deleted board b-b alongside active boards and another group.
    qc.setQueryData<BoardGroupDetail>(["board-group", "team-1", "eng"], {
      group: makeGroup("Eng"),
      boards: [a, b, c],
    });
    qc.setQueryData<BoardSummary[]>(["boards", "team-1", "all"], [a, b, c, otherGroup]);

    const deferreds: Array<{ resolve: (v: BoardSummary[]) => void; reject: (e: unknown) => void }> = [];
    mockReorderBoards.mockImplementation(() => new Promise<BoardSummary[]>((resolve, reject) => {
      deferreds.push({ resolve, reject });
    }));

    const { result, unmount } = renderHook(() => useBoardMutations(), { wrapper });

    let p1!: Promise<BoardSummary[]>;
    let p2!: Promise<BoardSummary[]>;
    await act(async () => {
      p1 = result.current.reorderBoards.mutateAsync({ groupId: "group-1", boardIds: ["b-c", "b-a", "b-b"] });
      p2 = result.current.reorderBoards.mutateAsync({ groupId: "group-1", boardIds: ["b-a", "b-c", "b-b"] });
      await Promise.resolve();
    });

    // HTTP #1 commits with only [c, a] (server dropped deleted b-b); p1 resolves immediately and rollback baseline updates without duplicating c!
    const committed1 = [{ ...c, sortOrder: 0 }, { ...a, sortOrder: 1 }];
    await act(async () => {
      deferreds[0].resolve(committed1);
      const r1 = await p1;
      expect(r1.map((x) => x.id)).toEqual(["b-c", "b-a"]);
      await Promise.resolve();
    });

    // HTTP #2 fails -> ONLY p2 rejects, and both caches roll back cleanly to committed1 with zero duplicate/ghost board IDs.
    await act(async () => {
      deferreds[1].reject(new ApiError(500, "err", "Transient failure"));
      await expect(p2).rejects.toThrow("Transient failure");
    });

    expect(qc.getQueryData<BoardGroupDetail>(["board-group", "team-1", "eng"])?.boards.map((x) => x.id))
      .toEqual(["b-c", "b-a"]);
    expect(qc.getQueryData<BoardSummary[]>(["boards", "team-1", "all"])?.map((x) => x.id))
      .toEqual(["b-c", "b-a", "b-x"]);

    unmount();
  });

  it("invalidates team-scoped board card and summary caches after createCard succeeds", async () => {
    const { qc, wrapper } = createWrapper();
    const invalidateSpy = vi.spyOn(qc, "invalidateQueries");
    const created = makeCard({ id: "card-created", title: "Fresh card" });
    mockCreateCard.mockResolvedValue(created);

    const { result, unmount } = renderHook(() => useBoardMutations(), { wrapper });

    await act(async () => {
      const saved = await result.current.createCard.mutateAsync({
        boardId: "board-1",
        input: { title: "Fresh card" },
      });
      expect(saved.id).toBe("card-created");
    });

    const invalidatedKeys = invalidateSpy.mock.calls.map(([arg]) => arg?.queryKey);
    expect(invalidatedKeys).toEqual(expect.arrayContaining([
      ["board-cards", "team-1"],
      ["board-cards-page", "team-1"],
      ["board-group", "team-1"],
      ["boards", "team-1"],
      ["board-groups", "team-1"],
    ]));

    unmount();
  });
});

describe("useBoardMutations WP5 dispatch mutations", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("dispatchCard and closeCardDispatch call boardsApi and invalidate all 6 board query families", async () => {
    const qc = new QueryClient({ defaultOptions: { queries: { gcTime: Infinity } } });
    const invalidateSpy = vi.spyOn(qc, "invalidateQueries");
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={qc}>{children}</QueryClientProvider>
    );

    const card = makeCard({ id: "card-9", dispatchManaged: true, currentExecutionRequestId: "req-1" });
    mockDispatchCard.mockResolvedValueOnce({
      card,
      executionRequestId: "req-1",
      assignmentRevision: 1,
      dispatchMode: "Builtin",
      targetAssigneeUserId: null,
      targetAgentInstanceId: null,
      dispatchDeadlineAt: "2026-12-19T00:00:00Z",
      commitSha: null,
      acceptanceCriteria: null,
      agentRunId: "run-1",
    });
    mockCloseCardDispatch.mockResolvedValueOnce({
      card: { ...card, currentExecutionRequestId: null },
      executionRequestId: "req-1",
      assignmentRevision: 1,
      closedAt: "2026-12-18T12:00:00Z",
      closeReason: "Done manually",
    });

    const { result, unmount } = renderHook(() => useBoardMutations(), { wrapper });

    await act(async () => {
      await result.current.dispatchCard.mutateAsync({
        cardId: "card-9",
        input: { targetMode: "Builtin", executionRequestId: "req-1", dispatchTimeoutSeconds: 86400 },
      });
    });

    expect(mockDispatchCard).toHaveBeenCalledWith("card-9", {
      targetMode: "Builtin",
      executionRequestId: "req-1",
      dispatchTimeoutSeconds: 86400,
    });
    const expectedFamilies = [
      "board-card-detail",
      "board-cards",
      "board-cards-page",
      "board-group",
      "boards",
      "board-groups",
    ];
    for (const family of expectedFamilies) {
      expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: [family, "team-1"] });
    }

    invalidateSpy.mockClear();

    await act(async () => {
      await result.current.closeCardDispatch.mutateAsync({
        cardId: "card-9",
        input: { executionRequestId: "req-1", reason: "Done manually", returnToPending: true },
      });
    });

    expect(mockCloseCardDispatch).toHaveBeenCalledWith("card-9", {
      executionRequestId: "req-1",
      reason: "Done manually",
      returnToPending: true,
    });
    for (const family of expectedFamilies) {
      expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: [family, "team-1"] });
    }

    unmount();
  });
});
