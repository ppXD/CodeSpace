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
  }),
}));

vi.mock("@/hooks/use-team-management", () => ({
  TeamPermissions: { BoardsWrite: "boards.write" },
  useTeamPermissions: () => ({
    can: (perm: string) => perm === "boards.write" && permissionsState.canWrite,
  }),
}));

import { BoardGroupPage, Route } from "./_app.teams.$teamSlug.boards.$groupSlug";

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

    const { rerender } = render(<BoardGroupPage />);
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

    render(<BoardGroupPage />);
    expect(screen.getByText("Couldn't load board group")).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Retry" }));
    expect(groupQueryState.refetch).toHaveBeenCalledTimes(1);
  });

  it("renders a keyboard-accessible button for Back to AI Board on 404", () => {
    groupQueryState.data = undefined;
    groupQueryState.error = new ApiError(404, "not_found", "Not found");

    render(<BoardGroupPage />);
    expect(screen.getByText("Board group not found")).toBeTruthy();
    const backBtn = screen.getByRole("button", { name: "Back to AI Board" });
    fireEvent.click(backBtn);
    expect(navigateMock).toHaveBeenCalledWith({ to: "/teams/$teamSlug/boards", params: { teamSlug: "acme" } });
  });

  it("hides write controls for Viewer role", () => {
    permissionsState.canWrite = false;

    render(<BoardGroupPage />);
    expect(screen.queryByRole("button", { name: /Group settings/i })).toBeNull();
    expect(screen.queryByRole("button", { name: /Board settings/i })).toBeNull();
    expect(screen.queryByRole("button", { name: /New board/i })).toBeNull();
  });

  it("blocks Board A draft from overwriting Board B when Board A is deleted during polling", () => {
    const boardA = makeBoard({ id: "board-a", slug: "board-a", name: "Board A", description: "Desc A", defaultLeaseTtlSeconds: 90 });
    const boardB = makeBoard({ id: "board-b", slug: "board-b", name: "Board B", description: "Desc B", defaultLeaseTtlSeconds: 3600 });
    searchParamsState.board = "board-a";
    groupQueryState.data = { group: makeGroup({ boardCount: 2 }), boards: [boardA, boardB] };

    const { rerender } = render(<BoardGroupPage />);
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

    const { rerender } = render(<BoardGroupPage />);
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

    const { rerender } = render(<BoardGroupPage />);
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
          description: null,
          defaultCompletionPolicy: "ExternalConfirm",
          defaultLeaseTtlSeconds: 90,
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

    render(<BoardGroupPage />);

    // Pagination bar clearly signals >page cards and triggers fetchNextPage on click.
    expect(screen.getByText(/Showing 2 of 501 cards/i)).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "Load more" }));
    expect(cardsQueryState.fetchNextPage).toHaveBeenCalledTimes(1);

    // Selecting Status forwards status=PendingDispatch directly to server query.
    fireEvent.change(screen.getByLabelText("Filter by status"), { target: { value: "PendingDispatch" } });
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
      render(<BoardGroupPage />);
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
});
