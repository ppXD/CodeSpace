import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import type { BoardCardDto, BoardCardPage, BoardGroupDetail, BoardGroupSummary, BoardSummary } from "@/api/boards";
import { ApiError } from "@/api/request";

const {
  navigateMock,
  groupQueryState,
  cardsQueryState,
  cardsPageCallSpy,
  allGroupsQueryState,
  permissionsState,
  routeParamsState,
  searchParamsState,
  updateBoardMutate,
  updateGroupMutate,
  deleteBoardMutate,
  reorderBoardsMutate,
  createCardMutate,
} = vi.hoisted(() => ({
  navigateMock: vi.fn(),
  groupQueryState: {
    data: undefined as BoardGroupDetail | undefined,
    error: null as unknown,
    isLoading: false,
    isFetching: false,
    refetch: vi.fn(),
  },
  cardsQueryState: {
    data: undefined as { pages: BoardCardPage[]; pageParams: Array<string | undefined> } | undefined,
    error: null as unknown,
    isLoading: false,
    isFetching: false,
    hasNextPage: false,
    isFetchingNextPage: false,
    fetchNextPage: vi.fn(),
    refetch: vi.fn(),
  },
  cardsPageCallSpy: vi.fn(),
  allGroupsQueryState: {
    data: [] as BoardGroupSummary[],
  },
  permissionsState: {
    canWrite: true,
  },
  routeParamsState: {
    teamSlug: "acme",
    groupSlug: "eng",
  },
  searchParamsState: {
    board: undefined as string | undefined,
    card: undefined as string | undefined,
    archived: undefined as boolean | undefined,
  },
  updateBoardMutate: vi.fn(),
  updateGroupMutate: vi.fn(),
  deleteBoardMutate: vi.fn(),
  reorderBoardsMutate: vi.fn(),
  createCardMutate: vi.fn(),
}));

vi.mock("@tanstack/react-router", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@tanstack/react-router")>();
  return {
    ...actual,
    useNavigate: () => navigateMock,
  };
});

vi.mock("@/components/dialog", () => ({
  useConfirm: () => vi.fn().mockResolvedValue(false),
}));

vi.mock("@/api/board-stream", () => ({
  streamBoardCardEvents: vi.fn(() => Promise.resolve()),
}));

vi.mock("@/hooks/use-boards", () => ({
  useBoardGroups: () => allGroupsQueryState,
  useBoardGroup: () => groupQueryState,
  useBoardCardsPage: (boardId: string | undefined, opts?: unknown) => {
    cardsPageCallSpy(boardId, opts);
    return cardsQueryState;
  },
  useBoardCardDetail: () => ({
    data: {
      card: cardsQueryState.data?.pages[0]?.items[0],
      timeline: [],
    },
    isLoading: false,
    error: null,
  }),
  useBoardMutations: () => ({
    createGroup: { mutateAsync: vi.fn(), isPending: false },
    updateGroup: { mutateAsync: updateGroupMutate, isPending: false },
    deleteGroup: { mutateAsync: vi.fn(), isPending: false },
    createBoard: { mutateAsync: vi.fn(), isPending: false },
    updateBoard: { mutateAsync: updateBoardMutate, isPending: false },
    deleteBoard: { mutateAsync: deleteBoardMutate, isPending: false },
    createCard: { mutateAsync: createCardMutate, isPending: false },
    createAndDispatchCard: { mutateAsync: vi.fn(), isPending: false },
    updateCard: { mutateAsync: vi.fn(), isPending: false },
    archiveCard: { mutateAsync: vi.fn(), isPending: false },
    openCardPullRequest: { mutateAsync: vi.fn(), isPending: false },
    confirmCardReview: { mutateAsync: vi.fn(), isPending: false },
    returnCardReview: { mutateAsync: vi.fn(), isPending: false },
    reorderBoards: { mutate: reorderBoardsMutate, isPending: false },
  }),
}));

vi.mock("@/hooks/use-projects", () => ({
  useProjects: () => ({ data: [] }),
}));

vi.mock("@/hooks/use-repositories", () => ({
  useRepositories: () => ({ data: [] }),
}));

vi.mock("@/hooks/use-team-members", () => ({
  useTeamMembers: () => ({ data: [] }),
}));

vi.mock("@/hooks/use-team-management", () => ({
  TeamPermissions: { BoardsWrite: "boards.write" },
  useTeamPermissions: () => ({
    can: (perm: string) => perm === "boards.write" && permissionsState.canWrite,
  }),
}));

import { BoardGroupPage, Route } from "./_app.teams.$teamSlug.boards.$groupSlug";

function renderWithProviders(ui: React.ReactElement) {
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false, gcTime: 0 } } });
  return render(ui, {
    wrapper: ({ children }) => <QueryClientProvider client={qc}>{children}</QueryClientProvider>,
  });
}

function makeGroup(overrides: Partial<BoardGroupSummary> = {}): BoardGroupSummary {
  return {
    id: "group-1",
    teamId: "team-1",
    slug: "eng",
    name: "Engineering",
    description: "Core delivery",
    sortOrder: 0,
    boardCount: 1,
    pendingDispatchCount: 1,
    inProgressCount: 0,
    pendingReviewCount: 0,
    doneCount: 0,
    createdDate: "2026-12-14T00:00:00Z",
    ...overrides,
  };
}

function makeBoard(overrides: Partial<BoardSummary> = {}): BoardSummary {
  return {
    id: "board-1",
    teamId: "team-1",
    groupId: "group-1",
    groupSlug: "eng",
    groupName: "Engineering",
    slug: "sprint-1",
    name: "Sprint 1",
    description: null,
    defaultCompletionPolicy: "ExternalConfirm",
    defaultLeaseTtlSeconds: 1800,
    sortOrder: 0,
    cardCount: 1,
    createdDate: "2026-12-14T00:00:00Z",
    ...overrides,
  };
}

function makeCard(overrides: Partial<BoardCardDto> = {}): BoardCardDto {
  return {
    id: "card-1",
    teamId: "team-1",
    boardId: "board-1",
    cardNumber: 7,
    title: "Keep workspace mounted during 503",
    descriptionMd: "Cached detail body",
    status: "InProgress",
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

function setCardsPages(pages: BoardCardPage[]) {
  cardsQueryState.data = {
    pages,
    pageParams: pages.map((_, idx) => (idx === 0 ? undefined : `cur-${idx}`)),
  };
  cardsQueryState.hasNextPage = pages[pages.length - 1]?.hasMore ?? false;
}

describe("BoardGroupPage — polling error preservation, accessibility, Viewer RBAC, draft isolation & pagination", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    routeParamsState.teamSlug = "acme";
    routeParamsState.groupSlug = "eng";
    vi.spyOn(Route, "useParams").mockImplementation(() => routeParamsState as never);
    vi.spyOn(Route, "useSearch").mockImplementation(() => searchParamsState as never);
    permissionsState.canWrite = true;
    searchParamsState.board = undefined;
    searchParamsState.card = undefined;
    searchParamsState.archived = undefined;
    allGroupsQueryState.data = [makeGroup()];
    groupQueryState.data = { group: makeGroup(), boards: [makeBoard()] };
    groupQueryState.error = null;
    groupQueryState.isLoading = false;
    groupQueryState.isFetching = false;
    setCardsPages([{ items: [makeCard()], nextCursor: null, hasMore: false }]);
    cardsQueryState.error = null;
    cardsQueryState.isLoading = false;
    cardsQueryState.isFetching = false;
    cardsQueryState.isFetchingNextPage = false;
  });

  it("keeps cached workspace, 4-column cards, and open CardDetailDrawer mounted during transient 503 polling errors", () => {
    searchParamsState.card = "card-1";

    const { rerender } = renderWithProviders(<BoardGroupPage />);
    expect(screen.getAllByText("Keep workspace mounted during 503").length).toBeGreaterThanOrEqual(2); // card + drawer
    expect(screen.getByRole("dialog", { name: "Card detail" })).toBeTruthy();

    // Transient outage hits BOTH group and cards polling queries while cached data is present.
    groupQueryState.error = new ApiError(503, "unavailable", "Service Unavailable");
    cardsQueryState.error = new ApiError(503, "unavailable", "Cards polling failed");
    rerender(<BoardGroupPage />);

    // Cached board, card, and open drawer MUST stay mounted alongside non-blocking refresh banners!
    expect(screen.getByText("Couldn't refresh board group")).toBeTruthy();
    expect(screen.getByText("Couldn't refresh cards")).toBeTruthy();
    expect(screen.getAllByText("Keep workspace mounted during 503").length).toBeGreaterThanOrEqual(2);
    expect(screen.getByRole("dialog", { name: "Card detail" })).toBeTruthy();

    // Retry buttons trigger manual refetch.
    const retryButtons = screen.getAllByRole("button", { name: "Retry" });
    expect(retryButtons.length).toBe(2);
    fireEvent.click(retryButtons[0]);
    fireEvent.click(retryButtons[1]);
    expect(groupQueryState.refetch).toHaveBeenCalledTimes(1);
    expect(cardsQueryState.refetch).toHaveBeenCalledTimes(1);

    // Recovery clears both banners.
    groupQueryState.error = null;
    cardsQueryState.error = null;
    rerender(<BoardGroupPage />);
    expect(screen.queryByText("Couldn't refresh board group")).toBeNull();
    expect(screen.queryByText("Couldn't refresh cards")).toBeNull();
  });

  it("shows blocking error with Retry only when initial group load fails with no cached data", () => {
    groupQueryState.data = undefined;
    groupQueryState.error = new ApiError(503, "unavailable", "Initial load failed");

    renderWithProviders(<BoardGroupPage />);
    expect(screen.getByText("Couldn't load board group")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    expect(groupQueryState.refetch).toHaveBeenCalledTimes(1);
  });

  it("renders a keyboard-accessible button for Back to AI Board on 404", () => {
    groupQueryState.data = undefined;
    groupQueryState.error = new ApiError(404, "not_found", "Not found");

    renderWithProviders(<BoardGroupPage />);
    expect(screen.getByText("Board group not found")).toBeTruthy();
    const backBtn = screen.getByRole("button", { name: "Back to AI Board" });
    fireEvent.click(backBtn);
    expect(navigateMock).toHaveBeenCalledWith({ to: "/teams/$teamSlug/boards", params: { teamSlug: "acme" } });
  });

  it("hides write controls for Viewer role", () => {
    permissionsState.canWrite = false;

    renderWithProviders(<BoardGroupPage />);
    expect(screen.queryByRole("button", { name: /Group settings/i })).toBeNull();
    expect(screen.queryByRole("button", { name: /Board settings/i })).toBeNull();
    expect(screen.queryByRole("button", { name: /New board/i })).toBeNull();
  });

  it("blocks Board A draft from overwriting Board B when Board A is deleted during polling", () => {
    const boardA = makeBoard({ id: "board-a", slug: "board-a", name: "Board A", description: "Desc A", defaultLeaseTtlSeconds: 90 });
    const boardB = makeBoard({ id: "board-b", slug: "board-b", name: "Board B", description: "Desc B", defaultLeaseTtlSeconds: 3600 });
    searchParamsState.board = "board-a";
    groupQueryState.data = { group: makeGroup({ boardCount: 2 }), boards: [boardA, boardB] };

    const { rerender } = renderWithProviders(<BoardGroupPage />);
    fireEvent.click(screen.getByRole("button", { name: /Board settings/i }));

    // User edits Board A draft.
    const nameInput = screen.getByLabelText(/Board name/i) as HTMLInputElement;
    expect(nameInput.value).toBe("Board A");
    fireEvent.change(nameInput, { target: { value: "Board A Edited" } });

    // Another user deletes Board A; next group poll returns ONLY Board B (activeBoard falls back to B).
    groupQueryState.data = { group: makeGroup({ boardCount: 1 }), boards: [boardB] };
    rerender(<BoardGroupPage />);

    // Modal must stay pinned to deleted Board A, show unavailable alert, and disable Save so Board B is never overwritten!
    expect(screen.getByText(/This board no longer exists/i)).toBeTruthy();
    const saveBtn = screen.getByRole("button", { name: "Save" }) as HTMLButtonElement;
    expect(saveBtn.disabled).toBe(true);
    fireEvent.click(saveBtn);
    expect(updateBoardMutate).not.toHaveBeenCalled();
  });

  it("closes Board settings modal on route/board navigation so stale drafts never cross targets", () => {
    const boardA = makeBoard({ id: "board-a", slug: "board-a", name: "Board A" });
    const boardB = makeBoard({ id: "board-b", slug: "board-b", name: "Board B" });
    searchParamsState.board = "board-a";
    groupQueryState.data = { group: makeGroup({ boardCount: 2 }), boards: [boardA, boardB] };

    const { rerender } = renderWithProviders(<BoardGroupPage />);
    fireEvent.click(screen.getByRole("button", { name: /Board settings/i }));
    fireEvent.change(screen.getByLabelText(/Board name/i), { target: { value: "Draft for A" } });
    expect(screen.getByRole("dialog", { name: "Board settings" })).toBeTruthy();

    // Simulate browser back/forward or route change to Board B.
    searchParamsState.board = "board-b";
    rerender(<BoardGroupPage />);

    expect(screen.queryByRole("dialog", { name: "Board settings" })).toBeNull();
    expect(updateBoardMutate).not.toHaveBeenCalled();
  });

  it("preserves in-progress draft during same-target polling refreshes and supports retry after save failure", async () => {
    const boardA = makeBoard({ id: "board-a", slug: "board-a", name: "Board A", cardCount: 1, defaultLeaseTtlSeconds: 90 });
    searchParamsState.board = "board-a";
    groupQueryState.data = { group: makeGroup(), boards: [boardA] };

    const { rerender } = renderWithProviders(<BoardGroupPage />);
    fireEvent.click(screen.getByRole("button", { name: /Board settings/i }));
    fireEvent.change(screen.getByLabelText(/Board name/i), { target: { value: "My In-Progress Edit" } });

    // Background poll refreshes same board (cardCount incremented): draft MUST NOT be wiped.
    groupQueryState.data = { group: makeGroup(), boards: [{ ...boardA, cardCount: 5 }] };
    rerender(<BoardGroupPage />);
    expect((screen.getByLabelText(/Board name/i) as HTMLInputElement).value).toBe("My In-Progress Edit");

    // First save fails with 500 -> error shown, dialog stays open, retry succeeds with Board A's ID and exact 90s TTL.
    updateBoardMutate.mockRejectedValueOnce(new ApiError(500, "internal", "Temporary error"));
    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    expect(await screen.findByText("Temporary error")).toBeTruthy();

    updateBoardMutate.mockResolvedValueOnce({ ...boardA, name: "My In-Progress Edit" });
    fireEvent.click(screen.getByRole("button", { name: "Save" }));
    await waitFor(() => {
      expect(updateBoardMutate).toHaveBeenLastCalledWith({
        boardId: "board-a",
        input: {
          name: "My In-Progress Edit",
        },
      });
    });
  });

  it("renders Load more bar when hasNextPage is true and forwards status, search, and labels to server query", async () => {
    groupQueryState.data = { group: makeGroup(), boards: [makeBoard({ id: "board-1", cardCount: 501 })] };
    setCardsPages([
      {
        items: [
          makeCard({ id: "c-501", cardNumber: 501, title: "Done 501", status: "Done", labels: ["backend"] }),
          makeCard({ id: "c-500", cardNumber: 500, title: "Done 500", status: "Done", labels: ["frontend"] }),
        ],
        nextCursor: "cur-next",
        hasMore: true,
      },
    ]);

    renderWithProviders(<BoardGroupPage />);

    // Pagination bar clearly signals >page cards and triggers fetchNextPage on click.
    expect(screen.getByText(/Showing 2 of 501 cards/i)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Load more" }));
    expect(cardsQueryState.fetchNextPage).toHaveBeenCalledTimes(1);

    // Selecting Status via the custom status popover forwards status=PendingDispatch directly to server query.
    fireEvent.click(screen.getByRole("button", { name: "Filter by status" }));
    fireEvent.click(screen.getByRole("option", { name: "Pending dispatch" }));
    expect(cardsPageCallSpy).toHaveBeenLastCalledWith(
      "board-1",
      expect.objectContaining({ status: "PendingDispatch" }),
    );

    // Typing search forwards debounced q to server query.
    vi.useFakeTimers();
    try {
      fireEvent.change(screen.getByLabelText("Filter cards"), { target: { value: "#1" } });
      act(() => {
        vi.advanceTimersByTime(250);
      });
      expect(cardsPageCallSpy).toHaveBeenLastCalledWith(
        "board-1",
        expect.objectContaining({ q: "#1", status: "PendingDispatch" }),
      );
    } finally {
      vi.useRealTimers();
    }

    // Selecting multiple labels forwards labels + labelMatch="any" to server query.
    fireEvent.click(screen.getByRole("button", { name: /Label/i }));
    fireEvent.click(screen.getByRole("option", { name: "backend" }));
    fireEvent.click(screen.getByRole("option", { name: "frontend" }));
    expect(cardsPageCallSpy).toHaveBeenLastCalledWith(
      "board-1",
      expect.objectContaining({ labels: ["backend", "frontend"], labelMatch: "any" }),
    );
  });

  it("forwards partial label search terms to server query and renders server-matched cards without client-side dropping", () => {
    const labelMatchedCard = makeCard({
      id: "c-label-match",
      cardNumber: 1,
      title: "A task",
      sourceId: null,
      labels: ["frontend"],
      status: "PendingDispatch",
    });
    groupQueryState.data = { group: makeGroup(), boards: [makeBoard({ id: "board-1", cardCount: 1 })] };
    setCardsPages([{ items: [labelMatchedCard], nextCursor: null, hasMore: false }]);

    vi.useFakeTimers();
    try {
      renderWithProviders(<BoardGroupPage />);
      fireEvent.change(screen.getByLabelText("Filter cards"), { target: { value: "front" } });
      act(() => {
        vi.advanceTimersByTime(250);
      });

      expect(cardsPageCallSpy).toHaveBeenLastCalledWith(
        "board-1",
        expect.objectContaining({ q: "front" }),
      );
      expect(screen.getByText("A task")).toBeTruthy();
    } finally {
      vi.useRealTimers();
    }
  });

  it("keeps New board outside the scrollable tablist and reveals the overlay scrollbar only while scrolling", () => {
    const manyBoards = Array.from({ length: 10 }, (_, idx) =>
      makeBoard({ id: `board-${idx}`, slug: `board-${idx}`, name: `Board ${idx + 1}` }),
    );
    groupQueryState.data = { group: makeGroup({ boardCount: 10 }), boards: manyBoards };

    vi.useFakeTimers();
    try {
      const { container } = renderWithProviders(<BoardGroupPage />);
      const tablist = screen.getByRole("tablist", { name: "Boards in group" });
      const newBoardBtn = screen.getByRole("button", { name: /New board/i });
      const bar = container.querySelector(".brd-tabs-bar")!;

      // "+ New board" is a sibling of the scrollable tab container so it stays pinned on overflow.
      expect(tablist.contains(newBoardBtn)).toBe(false);
      expect(bar.contains(newBoardBtn)).toBe(true);

      // Simulate horizontal overflow: overlay scrollbar stays hidden while idle.
      Object.defineProperty(tablist, "clientWidth", { configurable: true, value: 400 });
      Object.defineProperty(tablist, "scrollWidth", { configurable: true, value: 1200 });
      fireEvent(window, new Event("resize"));

      expect(bar.getAttribute("data-overflow")).toBe("true");
      expect(bar.getAttribute("data-scrolling")).toBeNull();
      expect(screen.getByRole("button", { name: "Scroll boards right" })).toBeTruthy();

      // Wheel scrolling translates deltaY to scrollLeft and reveals the overlay scrollbar temporarily.
      fireEvent.wheel(tablist, { deltaY: 120, deltaX: 0 });
      expect(tablist.scrollLeft).toBe(120);
      expect(bar.getAttribute("data-scrolling")).toBe("true");
      expect(screen.getByRole("button", { name: "Scroll boards left" })).toBeTruthy();

      // After idle timeout, overlay scrollbar hides cleanly again.
      act(() => {
        vi.advanceTimersByTime(1000);
      });
      expect(bar.getAttribute("data-scrolling")).toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it("reorders tabs by drag-and-drop (A after C -> B C A D, adjacent A onto B -> B A C D) and disables drag for Viewers", () => {
    const boards = [
      makeBoard({ id: "b-a", slug: "a", name: "A" }),
      makeBoard({ id: "b-b", slug: "b", name: "B" }),
      makeBoard({ id: "b-c", slug: "c", name: "C" }),
      makeBoard({ id: "b-d", slug: "d", name: "D" }),
    ];
    groupQueryState.data = { group: makeGroup({ id: "group-1", boardCount: 4 }), boards };

    const { rerender } = renderWithProviders(<BoardGroupPage />);
    const tabA = screen.getByRole("tab", { name: /^A/ });
    const tabC = screen.getByRole("tab", { name: /^C/ });
    expect(tabA.getAttribute("draggable")).toBe("true");

    // Mock tabC bounding rect [200..300] so clientX=280 lands on the right half ("after C").
    vi.spyOn(tabC, "getBoundingClientRect").mockReturnValue({
      left: 200,
      right: 300,
      width: 100,
      top: 0,
      bottom: 36,
      height: 36,
      x: 200,
      y: 0,
      toJSON: () => ({}),
    });

    // 1. Move A after C -> [B, C, A, D], and active tab stays locked on A (even when URL has no `?board=` yet).
    expect(tabA.getAttribute("aria-selected")).toBe("true");
    fireEvent.dragStart(tabA);
    fireEvent.dragOver(tabC, { clientX: 280 });
    expect(tabC.getAttribute("data-drop-position")).toBe("after");
    fireEvent.drop(tabC, { clientX: 280 });
    expect(reorderBoardsMutate).toHaveBeenLastCalledWith(
      {
        groupId: "group-1",
        boardIds: ["b-b", "b-c", "b-a", "b-d"],
        expectedBoardIds: ["b-a", "b-b", "b-c", "b-d"],
      },
      expect.objectContaining({ onError: expect.any(Function) }),
    );
    expect(navigateMock).toHaveBeenCalledWith(expect.objectContaining({
      search: expect.objectContaining({ board: "a" }),
      replace: true,
    }));

    // Simulate the optimistic reorder [B, C, A, D] arriving BEFORE URL search updates: focus MUST remain on A, not B!
    groupQueryState.data = {
      group: makeGroup({ id: "group-1", boardCount: 4 }),
      boards: [boards[1], boards[2], boards[0], boards[3]],
    };
    rerender(<BoardGroupPage />);
    expect(screen.getByRole("tab", { name: /^A/ }).getAttribute("aria-selected")).toBe("true");
    expect(screen.getByRole("tab", { name: /^B/ }).getAttribute("aria-selected")).toBe("false");

    // Restore original order for the adjacent-swap test below.
    groupQueryState.data = { group: makeGroup({ id: "group-1", boardCount: 4 }), boards };
    rerender(<BoardGroupPage />);

    // 2. Move A onto immediate neighbor B (even left half) -> swaps to [B, A, C, D]
    const freshTabA = screen.getByRole("tab", { name: /^A/ });
    const freshTabB = screen.getByRole("tab", { name: /^B/ });
    vi.spyOn(freshTabB, "getBoundingClientRect").mockReturnValue({
      left: 100,
      right: 200,
      width: 100,
      top: 0,
      bottom: 36,
      height: 36,
      x: 100,
      y: 0,
      toJSON: () => ({}),
    });
    fireEvent.dragStart(freshTabA);
    fireEvent.dragOver(freshTabB, { clientX: 110 });
    expect(freshTabB.getAttribute("data-drop-position")).toBe("after");
    fireEvent.drop(freshTabB, { clientX: 110 });
    expect(reorderBoardsMutate).toHaveBeenLastCalledWith(
      {
        groupId: "group-1",
        boardIds: ["b-b", "b-a", "b-c", "b-d"],
        expectedBoardIds: ["b-a", "b-b", "b-c", "b-d"],
      },
      expect.objectContaining({ onError: expect.any(Function) }),
    );

    // 3. Viewer role cannot drag tabs.
    permissionsState.canWrite = false;
    rerender(<BoardGroupPage />);
    expect(screen.getByRole("tab", { name: /^A/ }).getAttribute("draggable")).toBe("false");
  });

  it("keeps focus locked on the viewed board when another teammate reorders tabs during background polling, and falls back if deleted", () => {
    const boards = [
      makeBoard({ id: "b-a", slug: "a", name: "A" }),
      makeBoard({ id: "b-b", slug: "b", name: "B" }),
      makeBoard({ id: "b-c", slug: "c", name: "C" }),
      makeBoard({ id: "b-d", slug: "d", name: "D" }),
    ];
    // No `?board=` in URL: user implicitly lands on boards[0] (A).
    searchParamsState.board = undefined;
    groupQueryState.data = { group: makeGroup({ id: "group-1", boardCount: 4 }), boards };

    const { rerender } = renderWithProviders(<BoardGroupPage />);
    expect(screen.getByRole("tab", { name: /^A/ }).getAttribute("aria-selected")).toBe("true");

    // Another teammate reorders [A, B, C, D] -> [B, C, A, D] and our next poll receives the new list.
    groupQueryState.data = {
      group: makeGroup({ id: "group-1", boardCount: 4 }),
      boards: [boards[1], boards[2], boards[0], boards[3]],
    };
    rerender(<BoardGroupPage />);

    // Tab order updates to [B, C, A, D], while active focus stays calmly on A instead of jumping to B.
    expect(screen.getAllByRole("tab").map((t) => t.textContent?.replace(/\d+$/, "").trim())).toEqual(["B", "C", "A", "D"]);
    expect(screen.getByRole("tab", { name: /^A/ }).getAttribute("aria-selected")).toBe("true");
    expect(screen.getByRole("tab", { name: /^B/ }).getAttribute("aria-selected")).toBe("false");

    // If A is deleted by a teammate, focus falls back cleanly to the new first board (B).
    groupQueryState.data = {
      group: makeGroup({ id: "group-1", boardCount: 3 }),
      boards: [boards[1], boards[2], boards[3]],
    };
    rerender(<BoardGroupPage />);
    expect(screen.getByRole("tab", { name: /^B/ }).getAttribute("aria-selected")).toBe("true");
  });

  it("shows an actionable save error banner with Retry for transient failures and Dismiss-only for 409 conflicts", () => {
    const boards = [
      makeBoard({ id: "b-a", slug: "a", name: "A" }),
      makeBoard({ id: "b-b", slug: "b", name: "B" }),
    ];
    groupQueryState.data = { group: makeGroup({ id: "group-1", boardCount: 2 }), boards };

    reorderBoardsMutate.mockImplementationOnce((_vars: unknown, opts?: { onError?: (err: unknown) => void }) => {
      opts?.onError?.(new ApiError(500, "server_error", "Temporary database error."));
    });

    renderWithProviders(<BoardGroupPage />);
    const tabA = screen.getByRole("tab", { name: /^A/ });
    fireEvent.keyDown(tabA, { key: "ArrowRight", altKey: true });

    expect(screen.getByRole("alert").textContent).toContain("Couldn't save board order");
    expect(screen.getByRole("alert").textContent).toContain("Temporary database error.");

    // Clicking Retry re-submits the failed reorder and clears the banner.
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    expect(reorderBoardsMutate).toHaveBeenCalledTimes(2);
    expect(reorderBoardsMutate).toHaveBeenLastCalledWith(
      {
        groupId: "group-1",
        boardIds: ["b-b", "b-a"],
        expectedBoardIds: ["b-a", "b-b"],
      },
      expect.objectContaining({ onError: expect.any(Function) }),
    );
    expect(screen.queryByText("Couldn't save board order")).toBeNull();

    // 409 Conflict hides Retry so stale boardIds cannot blindly overwrite a teammate's layout or replay deleted IDs.
    reorderBoardsMutate.mockImplementationOnce((_vars: unknown, opts?: { onError?: (err: unknown) => void }) => {
      opts?.onError?.(new ApiError(409, "conflict", "Board order changed concurrently."));
    });
    fireEvent.keyDown(tabA, { key: "ArrowRight", altKey: true });
    expect(screen.getByRole("alert").textContent).toContain("Board order changed concurrently.");
    expect(screen.queryByRole("button", { name: "Retry" })).toBeNull();
    fireEvent.click(screen.getByRole("button", { name: "Dismiss" }));
    expect(screen.queryByRole("alert")).toBeNull();
  });

  it("supports keyboard reordering (Alt+ArrowRight / Alt+ArrowLeft) preserving focus after reorder and StatusFilterSelect arrow navigation with focus return", () => {
    const boards = [
      makeBoard({ id: "b-a", slug: "a", name: "A" }),
      makeBoard({ id: "b-b", slug: "b", name: "B" }),
      makeBoard({ id: "b-c", slug: "c", name: "C" }),
    ];
    groupQueryState.data = { group: makeGroup({ id: "group-1", boardCount: 3 }), boards };

    const { rerender } = renderWithProviders(<BoardGroupPage />);

    // 1. Keyboard reorder on tablist: Alt+ArrowRight moves A right -> [B, A, C], preserving focus after React commits the DOM reorder.
    const tabA = screen.getByRole("tab", { name: /^A/ });
    tabA.focus();
    expect(tabA.getAttribute("aria-keyshortcuts")).toBe("Alt+ArrowLeft Alt+ArrowRight");

    fireEvent.keyDown(tabA, { key: "ArrowRight", altKey: true });
    expect(reorderBoardsMutate).toHaveBeenLastCalledWith(
      {
        groupId: "group-1",
        boardIds: ["b-b", "b-a", "b-c"],
        expectedBoardIds: ["b-a", "b-b", "b-c"],
      },
      expect.objectContaining({ onError: expect.any(Function) }),
    );

    // Simulate the DOM reorder arriving via React re-render and verify focus lands back on tab A.
    tabA.blur();
    groupQueryState.data = {
      group: makeGroup({ id: "group-1", boardCount: 3 }),
      boards: [boards[1], boards[0], boards[2]],
    };
    rerender(<BoardGroupPage />);
    expect(document.activeElement).toBe(screen.getByRole("tab", { name: /^A/ }));

    const tabC = screen.getByRole("tab", { name: /^C/ });
    fireEvent.keyDown(tabC, { key: "ArrowLeft", altKey: true });
    expect(reorderBoardsMutate).toHaveBeenLastCalledWith(
      {
        groupId: "group-1",
        boardIds: ["b-b", "b-c", "b-a"],
        expectedBoardIds: ["b-b", "b-a", "b-c"],
      },
      expect.objectContaining({ onError: expect.any(Function) }),
    );

    // 2. StatusFilterSelect: ArrowDown opens & navigates options, Enter/Click selects and restores focus to trigger, Escape closes and restores focus.
    const statusTrigger = screen.getByRole("button", { name: "Filter by status" });
    statusTrigger.focus();
    fireEvent.keyDown(statusTrigger, { key: "ArrowDown" });

    const options = screen.getAllByRole("option");
    expect(document.activeElement).toBe(options[0]);

    fireEvent.keyDown(options[0], { key: "ArrowDown" });
    expect(document.activeElement).toBe(options[1]);

    fireEvent.keyDown(options[1], { key: "End" });
    expect(document.activeElement).toBe(options[options.length - 1]);

    fireEvent.keyDown(options[options.length - 1], { key: "Home" });
    expect(document.activeElement).toBe(options[0]);

    // Selecting option 1 closes the menu and restores focus to the trigger button.
    fireEvent.click(options[1]);
    expect(screen.queryByRole("listbox", { name: "Status" })).toBeNull();
    expect(document.activeElement).toBe(statusTrigger);

    // Reopen and press Escape -> closes and restores focus to trigger button.
    fireEvent.click(statusTrigger);
    expect(screen.getByRole("listbox", { name: "Status" })).toBeTruthy();
    fireEvent.keyDown(document, { key: "Escape" });
    expect(screen.queryByRole("listbox", { name: "Status" })).toBeNull();
    expect(document.activeElement).toBe(statusTrigger);
  });

  it("shows New card action only for writers and opens the create-card modal", async () => {
    const board = makeBoard({ id: "b-1", slug: "main", name: "Main" });
    groupQueryState.data = { group: makeGroup({ id: "group-1", boardCount: 1 }), boards: [board] };
    cardsQueryState.data = { pages: [{ items: [], nextCursor: null, hasMore: false }], pageParams: [undefined] };
    createCardMutate.mockResolvedValue({
      id: "c-new",
      teamId: "team-1",
      boardId: "b-1",
      cardNumber: 1,
      title: "Created from toolbar",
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
      latestEventSequence: 1,
      deliveredAt: null,
      completedAt: null,
      archivedAt: null,
      createdDate: "2026-12-18T00:00:00Z",
      lastModifiedDate: "2026-12-18T00:00:00Z",
    });

    permissionsState.canWrite = false;
    const { rerender } = renderWithProviders(<BoardGroupPage />);
    expect(screen.queryByRole("button", { name: /New card/i })).toBeNull();

    permissionsState.canWrite = true;
    rerender(<BoardGroupPage />);
    fireEvent.click(screen.getByRole("button", { name: /New card/i }));
    expect(screen.getByRole("dialog", { name: "New card" })).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText(/Title/i), { target: { value: "Created from toolbar" } });
    fireEvent.click(screen.getByRole("button", { name: "Create only" }));

    await waitFor(() => {
      expect(createCardMutate).toHaveBeenCalledWith({
        boardId: "b-1",
        input: {
          title: "Created from toolbar",
          descriptionMd: null,
          labels: undefined,
          completionPolicyOverride: null,
          repositoryId: null,
          assigneeUserId: null,
        },
      });
    });
    expect(screen.queryByRole("dialog", { name: "New card" })).toBeNull();
  });

  it("keeps reopened CreateBoardCardModal draft B open when an earlier closed submission A resolves late", async () => {
    const board = makeBoard({ id: "b-1", slug: "main", name: "Main" });
    groupQueryState.data = { group: makeGroup({ id: "group-1", boardCount: 1 }), boards: [board] };
    cardsQueryState.data = { pages: [{ items: [], nextCursor: null, hasMore: false, latestEventSequence: 0 }], pageParams: [undefined] };

    let resolveFirst!: (card: BoardCardDto) => void;
    createCardMutate.mockImplementationOnce(() => new Promise<BoardCardDto>((resolve) => { resolveFirst = resolve; }));

    renderWithProviders(<BoardGroupPage />);

    // Open modal A, type Draft A, submit (request stays in flight), then close via Cancel.
    fireEvent.click(screen.getByRole("button", { name: /New card/i }));
    fireEvent.change(screen.getByLabelText(/Title/i), { target: { value: "Draft A" } });
    fireEvent.click(screen.getByRole("button", { name: "Create only" }));
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    expect(screen.queryByRole("dialog", { name: "New card" })).toBeNull();

    // Reopen modal B on the SAME board and type Draft B.
    fireEvent.click(screen.getByRole("button", { name: /New card/i }));
    const titleInputB = screen.getByLabelText(/Title/i) as HTMLInputElement;
    fireEvent.change(titleInputB, { target: { value: "Draft B" } });
    expect(titleInputB.value).toBe("Draft B");

    // Now the stale request A resolves! Modal B MUST stay open with Draft B intact.
    await act(async () => {
      resolveFirst({
        id: "card-a",
        teamId: "team-1",
        boardId: "b-1",
        cardNumber: 1,
        title: "Draft A",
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
        latestEventSequence: 1,
        deliveredAt: null,
        completedAt: null,
        archivedAt: null,
        createdDate: "2026-12-18T00:00:00Z",
        lastModifiedDate: "2026-12-18T00:00:00Z",
      });
      await Promise.resolve();
    });

    expect(screen.getByRole("dialog", { name: "New card" })).toBeInTheDocument();
    expect((screen.getByLabelText(/Title/i) as HTMLInputElement).value).toBe("Draft B");
  });

  it("preserves original expectedBoardIds across poll updates when retrying a failed board reorder so conflicts return 409", async () => {
    const boardA = makeBoard({ id: "b-a", slug: "a", name: "Board A", sortOrder: 0 });
    const boardB = makeBoard({ id: "b-b", slug: "b", name: "Board B", sortOrder: 1 });
    const boardC = makeBoard({ id: "b-c", slug: "c", name: "Board C", sortOrder: 2 });

    groupQueryState.data = {
      group: makeGroup({ id: "group-1", boardCount: 3 }),
      boards: [boardA, boardB, boardC],
    };
    cardsQueryState.data = { pages: [{ items: [], nextCursor: null, hasMore: false }], pageParams: [undefined] };

    // Attempt 1 fails with transient 500; Attempt 2 (Retry) fails with 409 Conflict from backend concurrency check.
    reorderBoardsMutate
      .mockImplementationOnce((_vars: unknown, opts?: { onError?: (err: unknown) => void }) => {
        opts?.onError?.(new ApiError(500, "internal", "Temporary error"));
      })
      .mockImplementationOnce((_vars: unknown, opts?: { onError?: (err: unknown) => void }) => {
        opts?.onError?.(new ApiError(409, "conflict", "Board order changed concurrently."));
      });

    const { rerender } = renderWithProviders(<BoardGroupPage />);

    // User reorders [A, B, C] -> [B, A, C] via Alt+ArrowRight on Board A tab.
    const tabA = screen.getByRole("tab", { name: /Board A/i });
    fireEvent.keyDown(tabA, { key: "ArrowRight", altKey: true });

    expect(reorderBoardsMutate).toHaveBeenCalledTimes(1);
    expect(reorderBoardsMutate.mock.calls[0][0]).toEqual({
      groupId: "group-1",
      boardIds: ["b-b", "b-a", "b-c"],
      expectedBoardIds: ["b-a", "b-b", "b-c"],
    });
    expect(screen.getByText("Temporary error")).toBeInTheDocument();

    // Background poll delivers a teammate's new order [C, A, B].
    groupQueryState.data = {
      group: makeGroup({ id: "group-1", boardCount: 3 }),
      boards: [boardC, boardA, boardB],
    };
    rerender(<BoardGroupPage />);

    // Clicking Retry MUST send the ORIGINAL expectedBoardIds ["b-a", "b-b", "b-c"], NOT ["b-c", "b-a", "b-b"]!
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));

    expect(reorderBoardsMutate).toHaveBeenCalledTimes(2);
    expect(reorderBoardsMutate.mock.calls[1][0]).toEqual({
      groupId: "group-1",
      boardIds: ["b-b", "b-a", "b-c"],
      expectedBoardIds: ["b-a", "b-b", "b-c"],
    });
    expect(screen.getByText("Board order changed concurrently.")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Retry" })).toBeNull();
  });
});
