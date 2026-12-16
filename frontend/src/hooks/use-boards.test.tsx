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
  ListBoardCardsOptions,
} from "@/api/boards";
import { ApiError } from "@/api/request";

const mockListGroups = vi.fn<() => Promise<BoardGroupSummary[]>>();
const mockGetGroup = vi.fn<(idOrSlug: string) => Promise<BoardGroupDetail>>();
const mockListCards = vi.fn<(boardId: string, opts?: ListBoardCardsOptions) => Promise<BoardCardDto[]>>();
const mockListCardsPage = vi.fn<(boardId: string, opts?: ListBoardCardsOptions) => Promise<BoardCardPage>>();
const mockGetCardDetail = vi.fn<(cardId: string) => Promise<BoardCardDetailDto>>();

vi.mock("@/api/boards", () => ({
  boardsApi: {
    listGroups: () => mockListGroups(),
    getGroup: (idOrSlug: string) => mockGetGroup(idOrSlug),
    listCards: (boardId: string, opts?: ListBoardCardsOptions) => mockListCards(boardId, opts),
    listCardsPage: (boardId: string, opts?: ListBoardCardsOptions) => mockListCardsPage(boardId, opts),
    getCardDetail: (cardId: string) => mockGetCardDetail(cardId),
  },
}));

vi.mock("@/hooks/use-me", () => ({
  useActiveTeam: () => ({ active: { id: "team-1", slug: "personal", name: "Personal" } }),
}));

import { useBoardCardDetail, useBoardCards, useBoardCardsPage, useBoardGroup, useBoardGroups } from "./use-boards";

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
