import { useInfiniteQuery, useMutation, useQuery, useQueryClient, type InfiniteData, type QueryClient } from "@tanstack/react-query";

import {
  boardsApi,
  type ArchiveBoardCardInput,
  type BoardCardDto,
  type BoardCardPage,
  type BoardCardStatus,
  type BoardGroupDetail,
  type BoardSummary,
  type CloseBoardCardDispatchInput,
  type ConfirmBoardCardReviewInput,
  type CreateAndDispatchBoardCardInput,
  type CreateBoardCardInput,
  type CreateBoardGroupInput,
  type CreateBoardInput,
  type DispatchBoardCardInput,
  type OpenBoardCardPullRequestInput,
  type ReturnBoardCardReviewInput,
  type UpdateBoardCardInput,
  type UpdateBoardGroupInput,
  type UpdateBoardInput,
} from "@/api/boards";
import { ApiError } from "@/api/request";
import { useActiveTeam } from "@/hooks/use-me";

const BOARD_POLL_IDLE_MS = 5000;
const BOARD_POLL_ACTIVE_MS = 2000;
const BOARD_POLL_ERROR_BASE_MS = 5000;
const BOARD_POLL_ERROR_MAX_MS = 30000;

interface PollQuerySnapshot<TData = unknown> {
  state: {
    status: string;
    data?: TData;
    error: unknown;
    errorUpdatedAt?: number;
  };
}

const transientErrorStreaks = new WeakMap<object, { lastErrorUpdatedAt: number; streak: number }>();

const isTerminalClientError = (err: unknown): boolean =>
  err instanceof ApiError && err.status >= 400 && err.status < 500;

function pollDelayOnError(q: PollQuerySnapshot): number | false {
  if (isTerminalClientError(q.state.error)) {
    transientErrorStreaks.delete(q);
    return false;
  }

  const errorUpdatedAt = q.state.errorUpdatedAt ?? 0;
  const prev = transientErrorStreaks.get(q);
  let streak: number;
  if (!prev) {
    streak = 1;
  } else if (errorUpdatedAt !== prev.lastErrorUpdatedAt) {
    streak = prev.streak + 1;
  } else {
    streak = prev.streak;
  }
  transientErrorStreaks.set(q, { lastErrorUpdatedAt: errorUpdatedAt, streak });

  return Math.min(BOARD_POLL_ERROR_MAX_MS, BOARD_POLL_ERROR_BASE_MS * 2 ** Math.min(streak - 1, 3));
}

/** Stop polling on 4xx client errors (e.g. 404 for a deleted group/card); back off and recover on transient network/5xx errors. */
const pollUnlessError = (q: PollQuerySnapshot): number | false => {
  if (q.state.error != null || q.state.status === "error") {
    return pollDelayOnError(q);
  }
  if (q.state.status === "success") {
    transientErrorStreaks.delete(q);
  }
  return BOARD_POLL_IDLE_MS;
};

/** Poll faster (2s) while any card on the board is still in flight, relax to 5s when idle, and back off on transient errors. */
const pollBoardCards = (q: PollQuerySnapshot<BoardCardDto[]>): number | false => {
  if (q.state.error != null || q.state.status === "error") {
    return pollDelayOnError(q);
  }
  if (q.state.status === "success") {
    transientErrorStreaks.delete(q);
  }
  const hasActiveCard = q.state.data?.some((c) => !c.archivedAt && c.status !== "Done") ?? false;
  return hasActiveCard ? BOARD_POLL_ACTIVE_MS : BOARD_POLL_IDLE_MS;
};

const pollBoardCardsPage = (q: PollQuerySnapshot<InfiniteData<BoardCardPage, string | undefined>>): number | false => {
  if (q.state.error != null || q.state.status === "error") {
    return pollDelayOnError(q);
  }
  if (q.state.status === "success") {
    transientErrorStreaks.delete(q);
  }
  const hasActiveCard = q.state.data?.pages.some((p) =>
    p.items.some((c) => !c.archivedAt && c.status !== "Done"),
  ) ?? false;
  return hasActiveCard ? BOARD_POLL_ACTIVE_MS : BOARD_POLL_IDLE_MS;
};

/** Don't retry client errors (4xx); retry transient failures up to twice. */
const retryUnless4xx = (count: number, err: Error) =>
  !isTerminalClientError(err) && count < 2;

/** Groups list. Polls only when `poll` is set (the groups list page); pickers/resolvers read it once. */
export function useBoardGroups(opts?: { poll?: boolean; enabled?: boolean }) {
  const { active } = useActiveTeam();
  return useQuery({
    queryKey: ["board-groups", active?.id],
    queryFn: () => boardsApi.listGroups(),
    enabled: (opts?.enabled ?? true) && !!active,
    retry: retryUnless4xx,
    staleTime: opts?.poll ? 0 : undefined,
    refetchOnWindowFocus: !!opts?.poll,
    refetchInterval: opts?.poll ? pollUnlessError : false,
  });
}

export function useBoardGroup(idOrSlug: string | undefined) {
  const { active } = useActiveTeam();
  return useQuery({
    queryKey: ["board-group", active?.id, idOrSlug],
    queryFn: () => boardsApi.getGroup(idOrSlug!),
    enabled: !!active && !!idOrSlug,
    retry: retryUnless4xx,
    staleTime: 0,
    refetchOnWindowFocus: true,
    refetchInterval: pollUnlessError,
  });
}

export function useBoards(groupId?: string, opts?: { enabled?: boolean }) {
  const { active } = useActiveTeam();
  return useQuery({
    queryKey: ["boards", active?.id, groupId ?? "all"],
    queryFn: () => boardsApi.listBoards(groupId),
    enabled: (opts?.enabled ?? true) && !!active,
    retry: retryUnless4xx,
  });
}

export function useBoardCards(boardId: string | undefined, opts?: { includeArchived?: boolean }) {
  const { active } = useActiveTeam();
  const includeArchived = opts?.includeArchived ?? false;
  return useQuery({
    queryKey: ["board-cards", active?.id, boardId, includeArchived],
    queryFn: () => boardsApi.listCards(boardId!, { includeArchived }),
    enabled: !!active && !!boardId,
    // Keep the current board's cards mounted when toggling Archived so the 4-column grid and
    // label filter never unmount/flash on the first toggle after a refresh. Scoped strictly to
    // the same team + board so switching tabs or teams never leaks another board's cards.
    placeholderData: (prevData, prevQuery) => {
      const prevKey = prevQuery?.queryKey;
      if (!prevData || !prevKey || prevKey[1] !== active?.id || prevKey[2] !== boardId) {
        return undefined;
      }
      return includeArchived ? prevData : prevData.filter((c) => !c.archivedAt);
    },
    retry: retryUnless4xx,
    staleTime: 0,
    refetchOnWindowFocus: true,
    refetchInterval: pollBoardCards,
  });
}

export interface UseBoardCardsPageOptions {
  includeArchived?: boolean;
  status?: BoardCardStatus;
  labels?: string[];
  labelMatch?: "all" | "any";
  q?: string;
  limit?: number;
}

const DEFAULT_BOARD_CARD_PAGE_SIZE = 200;

export function useBoardCardsPage(boardId: string | undefined, opts?: UseBoardCardsPageOptions) {
  const { active } = useActiveTeam();
  const includeArchived = opts?.includeArchived ?? false;
  const status = opts?.status ?? null;
  const normalizedLabels = opts?.labels ? [...new Set(opts.labels.map((l) => l.trim()).filter(Boolean))].sort() : [];
  const labelMatch = normalizedLabels.length > 1 ? (opts?.labelMatch ?? "all") : "all";
  const search = opts?.q?.trim() ?? "";
  const limit = opts?.limit ?? DEFAULT_BOARD_CARD_PAGE_SIZE;

  return useInfiniteQuery({
    queryKey: ["board-cards-page", active?.id, boardId, includeArchived, status, normalizedLabels, labelMatch, search, limit],
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) =>
      boardsApi.listCardsPage(boardId!, {
        includeArchived,
        status: opts?.status,
        labels: normalizedLabels.length > 0 ? normalizedLabels : undefined,
        labelMatch: normalizedLabels.length > 1 ? labelMatch : undefined,
        q: search || undefined,
        cursor: pageParam,
        limit,
      }),
    getNextPageParam: (lastPage) => (lastPage.hasMore && lastPage.nextCursor ? lastPage.nextCursor : undefined),
    enabled: !!active && !!boardId,
    // Keep the current board mounted across Archived toggles and filter changes so columns and
    // toolbars never flash/unmount, while clearing immediately when switching boards or teams.
    placeholderData: (prevData, prevQuery) => {
      const prevKey = prevQuery?.queryKey;
      if (!prevData || !prevKey || prevKey[1] !== active?.id || prevKey[2] !== boardId) {
        return undefined;
      }
      if (!includeArchived && prevKey[3] === true) {
        return {
          ...prevData,
          pages: prevData.pages.map((p) => ({
            ...p,
            items: p.items.filter((c) => !c.archivedAt),
          })),
        };
      }
      return prevData;
    },
    retry: retryUnless4xx,
    staleTime: 0,
    refetchOnWindowFocus: true,
    refetchInterval: pollBoardCardsPage,
  });
}

export function useBoardCardDetail(cardId: string | undefined) {
  const { active } = useActiveTeam();
  return useQuery({
    queryKey: ["board-card-detail", active?.id, cardId],
    queryFn: () => boardsApi.getCardDetail(cardId!),
    enabled: !!active && !!cardId,
    retry: retryUnless4xx,
    staleTime: 0,
    refetchOnWindowFocus: true,
    refetchInterval: pollUnlessError,
  });
}

interface ReorderWaiter {
  resolve: (boards: BoardSummary[]) => void;
  reject: (err: unknown) => void;
}

interface ReorderQueueEntry {
  inFlight: boolean;
  confirmedOrder: string[] | null;
  pending: {
    boardIds: string[];
    waiters: ReorderWaiter[];
  } | null;
  groupRollbacks: Map<string, { key: readonly unknown[]; previous: BoardGroupDetail; optimistic: BoardGroupDetail }>;
  boardRollbacks: Map<string, { key: readonly unknown[]; previous: BoardSummary[]; optimistic: BoardSummary[] }>;
}

const reorderQueues = new WeakMap<QueryClient, Map<string, ReorderQueueEntry>>();

function getReorderQueueEntry(qc: QueryClient, teamId: string | undefined, groupId: string): ReorderQueueEntry {
  let byGroup = reorderQueues.get(qc);
  if (!byGroup) {
    byGroup = new Map();
    reorderQueues.set(qc, byGroup);
  }
  const mapKey = `${teamId ?? ""}:${groupId}`;
  let entry = byGroup.get(mapKey);
  if (!entry) {
    entry = {
      inFlight: false,
      confirmedOrder: null,
      pending: null,
      groupRollbacks: new Map(),
      boardRollbacks: new Map(),
    };
    byGroup.set(mapKey, entry);
  }
  return entry;
}

function reorderBoardSummaryList(list: BoardSummary[], boardIds: string[]): BoardSummary[] {
  const byId = new Map(list.map((b) => [b.id, b]));
  const seen = new Set<string>();
  const ordered: BoardSummary[] = [];
  for (const id of boardIds) {
    const match = byId.get(id);
    if (match && !seen.has(id)) {
      seen.add(id);
      ordered.push({ ...match, sortOrder: ordered.length });
    }
  }
  for (const b of list) {
    if (!seen.has(b.id)) {
      ordered.push({ ...b, sortOrder: ordered.length });
    }
  }
  return ordered;
}

function spliceGroupBoards(allBoards: BoardSummary[], groupId: string, orderedGroupBoards: BoardSummary[]): BoardSummary[] {
  let gi = 0;
  const result: BoardSummary[] = [];
  for (const b of allBoards) {
    if (b.groupId === groupId) {
      if (gi < orderedGroupBoards.length) {
        result.push(orderedGroupBoards[gi++]);
      }
    } else {
      result.push(b);
    }
  }
  while (gi < orderedGroupBoards.length) {
    result.push(orderedGroupBoards[gi++]);
  }
  return result;
}

function applyOptimisticBoardOrder(
  qc: QueryClient,
  teamId: string | undefined,
  groupId: string,
  boardIds: string[],
  entry: ReorderQueueEntry,
): string[] | undefined {
  let observedOrder: string[] | undefined;

  // Scope strictly to the active team + target group (never touch unrelated teams or sibling groups).
  const groupMatches = qc.getQueriesData<BoardGroupDetail>({
    queryKey: ["board-group", teamId],
    predicate: (q) => (q.state.data as BoardGroupDetail | undefined)?.group.id === groupId,
  });
  for (const [key, data] of groupMatches) {
    if (!data || data.group.id !== groupId) continue;
    observedOrder ??= data.boards.map((b) => b.id);
    const optimistic: BoardGroupDetail = { ...data, boards: reorderBoardSummaryList(data.boards, boardIds) };
    const stored = qc.setQueryData<BoardGroupDetail>(key, optimistic) ?? optimistic;
    const serializedKey = JSON.stringify(key);
    const existing = entry.groupRollbacks.get(serializedKey);
    entry.groupRollbacks.set(serializedKey, {
      key,
      previous: existing ? existing.previous : data,
      optimistic: stored,
    });
  }

  const boardMatches = qc.getQueriesData<BoardSummary[]>({
    queryKey: ["boards", teamId],
    predicate: (q) =>
      q.queryKey[2] === groupId
      || (q.queryKey[2] === "all" && ((q.state.data as BoardSummary[] | undefined)?.some((b) => b.groupId === groupId) ?? false)),
  });
  for (const [key, data] of boardMatches) {
    if (!data || !data.some((b) => b.groupId === groupId)) continue;
    const currentGroupBoards = data.filter((b) => b.groupId === groupId);
    observedOrder ??= currentGroupBoards.map((b) => b.id);
    const orderedGroup = reorderBoardSummaryList(currentGroupBoards, boardIds);
    const optimistic = spliceGroupBoards(data, groupId, orderedGroup);
    const stored = qc.setQueryData<BoardSummary[]>(key, optimistic) ?? optimistic;
    const serializedKey = JSON.stringify(key);
    const existing = entry.boardRollbacks.get(serializedKey);
    entry.boardRollbacks.set(serializedKey, {
      key,
      previous: existing ? existing.previous : data,
      optimistic: stored,
    });
  }

  return observedOrder;
}

function advanceRollbackBaseline(
  qc: QueryClient,
  teamId: string | undefined,
  groupId: string,
  serverBoards: BoardSummary[],
  entry: ReorderQueueEntry,
) {
  const groupMatches = qc.getQueriesData<BoardGroupDetail>({
    queryKey: ["board-group", teamId],
    predicate: (q) => (q.state.data as BoardGroupDetail | undefined)?.group.id === groupId,
  });
  for (const [key, data] of groupMatches) {
    if (!data) continue;
    const serializedKey = JSON.stringify(key);
    const existing = entry.groupRollbacks.get(serializedKey);
    if (existing) {
      entry.groupRollbacks.set(serializedKey, {
        ...existing,
        previous: { ...existing.previous, boards: serverBoards },
      });
    }
  }
  for (const [serializedKey, existing] of entry.boardRollbacks) {
    entry.boardRollbacks.set(serializedKey, {
      ...existing,
      previous: spliceGroupBoards(existing.previous, groupId, serverBoards),
    });
  }
}

function applyConfirmedBoardOrder(
  qc: QueryClient,
  teamId: string | undefined,
  groupId: string,
  serverBoards: BoardSummary[],
) {
  const groupMatches = qc.getQueriesData<BoardGroupDetail>({
    queryKey: ["board-group", teamId],
    predicate: (q) => (q.state.data as BoardGroupDetail | undefined)?.group.id === groupId,
  });
  for (const [key, data] of groupMatches) {
    if (!data || data.group.id !== groupId) continue;
    qc.setQueryData<BoardGroupDetail>(key, { ...data, boards: serverBoards });
  }

  const boardMatches = qc.getQueriesData<BoardSummary[]>({
    queryKey: ["boards", teamId],
    predicate: (q) =>
      q.queryKey[2] === groupId
      || (q.queryKey[2] === "all" && ((q.state.data as BoardSummary[] | undefined)?.some((b) => b.groupId === groupId) ?? false)),
  });
  for (const [key, data] of boardMatches) {
    if (!data) continue;
    qc.setQueryData<BoardSummary[]>(key, spliceGroupBoards(data, groupId, serverBoards));
  }
}

function rollbackOptimisticBoardOrder(qc: QueryClient, entry: ReorderQueueEntry) {
  // Restore ONLY keys that still hold the exact optimistic object we wrote — a newer server response
  // that landed while the mutation was in flight must never be overwritten by an older snapshot.
  for (const { key, previous, optimistic } of entry.groupRollbacks.values()) {
    if (qc.getQueryData(key) === optimistic) {
      qc.setQueryData(key, previous);
    }
  }
  for (const { key, previous, optimistic } of entry.boardRollbacks.values()) {
    if (qc.getQueryData(key) === optimistic) {
      qc.setQueryData(key, previous);
    }
  }
  entry.groupRollbacks.clear();
  entry.boardRollbacks.clear();
}

function invalidateScopedBoardOrderQueries(qc: QueryClient, teamId: string | undefined, groupId: string) {
  void qc.invalidateQueries({
    queryKey: ["board-group", teamId],
    predicate: (q) =>
      q.queryKey[2] === groupId
      || (q.state.data as BoardGroupDetail | undefined)?.group.id === groupId,
  });
  void qc.invalidateQueries({
    queryKey: ["boards", teamId],
    predicate: (q) => q.queryKey[2] === groupId || q.queryKey[2] === "all",
  });
}

function cancelScopedBoardOrderQueries(qc: QueryClient, teamId: string | undefined, groupId: string) {
  void qc.cancelQueries({
    queryKey: ["board-group", teamId],
    predicate: (q) =>
      q.queryKey[2] === groupId
      || (q.state.data as BoardGroupDetail | undefined)?.group.id === groupId,
  });
  void qc.cancelQueries({
    queryKey: ["boards", teamId],
    predicate: (q) => q.queryKey[2] === groupId || q.queryKey[2] === "all",
  });
}

export function useBoardMutations() {
  const qc = useQueryClient();
  const { active } = useActiveTeam();
  const activeTeamId = active?.id;

  // Fire-and-forget: mutateAsync resolves as soon as the server responds; refetches run in the background.
  const invalidate = (...families: string[]) => {
    for (const family of families) void qc.invalidateQueries({ queryKey: [family, activeTeamId] });
  };
  const onGroupChanged = () => invalidate("board-groups", "board-group", "boards");
  const onBoardChanged = () => invalidate("board-group", "boards", "board-groups");
  const onCardDispatchChanged = () =>
    invalidate("board-card-detail", "board-cards", "board-cards-page", "board-group", "boards", "board-groups");

  return {
    createGroup: useMutation({
      mutationFn: (input: CreateBoardGroupInput) => boardsApi.createGroup(input),
      onSuccess: () => onGroupChanged(),
    }),
    updateGroup: useMutation({
      mutationFn: ({ groupId, input }: { groupId: string; input: UpdateBoardGroupInput }) =>
        boardsApi.updateGroup(groupId, input),
      onSuccess: () => onGroupChanged(),
    }),
    deleteGroup: useMutation({
      mutationFn: (groupId: string) => boardsApi.deleteGroup(groupId),
      onSuccess: (_data, groupId) => {
        // Drop cached card lists for boards in the deleted group and drop the group detail so
        // neither is refetched into a 404 after deletion.
        const deletedBoardIds = new Set<string>();
        for (const [, data] of qc.getQueriesData<BoardGroupDetail>({ queryKey: ["board-group"] })) {
          if (data?.group.id === groupId) {
            for (const b of data.boards) deletedBoardIds.add(b.id);
          }
        }
        if (deletedBoardIds.size > 0) {
          qc.removeQueries({
            queryKey: ["board-cards"],
            predicate: (q) => typeof q.queryKey[2] === "string" && deletedBoardIds.has(q.queryKey[2]),
          });
          qc.removeQueries({
            queryKey: ["board-cards-page"],
            predicate: (q) => typeof q.queryKey[2] === "string" && deletedBoardIds.has(q.queryKey[2]),
          });
        }
        qc.removeQueries({
          queryKey: ["board-group"],
          predicate: (q) =>
            q.queryKey[2] === groupId
            || (q.state.data as BoardGroupDetail | undefined)?.group.id === groupId,
        });
        onGroupChanged();
      },
    }),
    createBoard: useMutation({
      mutationFn: ({ groupId, input }: { groupId: string; input: CreateBoardInput }) =>
        boardsApi.createBoard(groupId, input),
      onSuccess: () => onBoardChanged(),
    }),
    updateBoard: useMutation({
      mutationFn: ({ boardId, input }: { boardId: string; input: UpdateBoardInput }) =>
        boardsApi.updateBoard(boardId, input),
      onSuccess: () => onBoardChanged(),
    }),
    deleteBoard: useMutation({
      mutationFn: (boardId: string) => boardsApi.deleteBoard(boardId),
      onSuccess: (_data, boardId) => {
        qc.removeQueries({
          queryKey: ["board-cards"],
          predicate: (q) => q.queryKey[2] === boardId,
        });
        qc.removeQueries({
          queryKey: ["board-cards-page"],
          predicate: (q) => q.queryKey[2] === boardId,
        });
        onBoardChanged();
      },
    }),
    createCard: useMutation({
      mutationFn: ({ boardId, input }: { boardId: string; input: CreateBoardCardInput }) =>
        boardsApi.createCard(boardId, input),
      onSuccess: () => invalidate("board-cards", "board-cards-page", "board-group", "boards", "board-groups"),
    }),
    createAndDispatchCard: useMutation({
      mutationFn: ({ boardId, input }: { boardId: string; input: CreateAndDispatchBoardCardInput }) =>
        boardsApi.createAndDispatchCard(boardId, input),
      onSuccess: () => onCardDispatchChanged(),
    }),
    updateCard: useMutation({
      mutationFn: ({ cardId, input }: { cardId: string; input: UpdateBoardCardInput }) =>
        boardsApi.updateCard(cardId, input),
      onSuccess: () => onCardDispatchChanged(),
    }),
    archiveCard: useMutation({
      mutationFn: ({ cardId, input }: { cardId: string; input?: ArchiveBoardCardInput }) =>
        boardsApi.archiveCard(cardId, input),
      onSuccess: () => onCardDispatchChanged(),
    }),
    confirmCardReview: useMutation({
      mutationFn: ({ cardId, input }: { cardId: string; input: ConfirmBoardCardReviewInput }) =>
        boardsApi.confirmCardReview(cardId, input),
      onSuccess: () => onCardDispatchChanged(),
    }),
    returnCardReview: useMutation({
      mutationFn: ({ cardId, input }: { cardId: string; input: ReturnBoardCardReviewInput }) =>
        boardsApi.returnCardReview(cardId, input),
      onSuccess: () => onCardDispatchChanged(),
    }),
    reorderBoards: useMutation({
      mutationFn: ({
        groupId,
        boardIds,
        expectedBoardIds,
      }: {
        groupId: string;
        boardIds: string[];
        expectedBoardIds?: string[];
      }) => {
        const teamId = activeTeamId;
        const entry = getReorderQueueEntry(qc, teamId, groupId);

        // Apply optimistic order synchronously scoped strictly to (teamId, groupId) and cancel
        // only matching in-flight reads so unrelated teams/groups are never disturbed.
        cancelScopedBoardOrderQueries(qc, teamId, groupId);
        const observedOrder = applyOptimisticBoardOrder(qc, teamId, groupId, boardIds, entry);

        // Serialize per (teamId, groupId): if a save is already in flight, coalesce subsequent
        // drags into a single latest pending order instead of firing racing PUTs.
        if (entry.inFlight) {
          return new Promise<BoardSummary[]>((resolve, reject) => {
            const existingWaiters = entry.pending?.waiters ?? [];
            entry.pending = {
              boardIds,
              waiters: [...existingWaiters, { resolve, reject }],
            };
          });
        }

        entry.inFlight = true;
        const initialExpected = expectedBoardIds ?? observedOrder ?? entry.confirmedOrder ?? undefined;

        return new Promise<BoardSummary[]>((resolveFirst, rejectFirst) => {
          const runLoop = async () => {
            let currentBoardIds = boardIds;
            let currentExpected = initialExpected;
            let currentWaiters: ReorderWaiter[] = [{ resolve: resolveFirst, reject: rejectFirst }];

            while (true) {
              try {
                const saved = await boardsApi.reorderBoards(groupId, currentBoardIds, currentExpected);
                entry.confirmedOrder = saved.map((b) => b.id);

                // Resolve the committed attempt's waiters immediately so a subsequent coalesced drag
                // failure never rejects a write that already persisted on the server.
                const settledWaiters = currentWaiters;
                if (entry.pending) {
                  const next = entry.pending;
                  entry.pending = null;
                  advanceRollbackBaseline(qc, teamId, groupId, saved, entry);
                  for (const w of settledWaiters) w.resolve(saved);
                  currentWaiters = next.waiters;
                  currentBoardIds = next.boardIds;
                  currentExpected = entry.confirmedOrder;
                  continue;
                }

                entry.inFlight = false;
                entry.groupRollbacks.clear();
                entry.boardRollbacks.clear();
                applyConfirmedBoardOrder(qc, teamId, groupId, saved);
                invalidateScopedBoardOrderQueries(qc, teamId, groupId);
                for (const w of settledWaiters) w.resolve(saved);
                return;
              } catch (err) {
                const droppedWaiters = entry.pending ? [...currentWaiters, ...entry.pending.waiters] : currentWaiters;
                entry.pending = null;
                entry.inFlight = false;
                entry.confirmedOrder = null;
                rollbackOptimisticBoardOrder(qc, entry);
                invalidateScopedBoardOrderQueries(qc, teamId, groupId);
                for (const w of droppedWaiters) w.reject(err);
                return;
              }
            }
          };

          void runLoop();
        });
      },
    }),
    dispatchCard: useMutation({
      mutationFn: ({ cardId, input }: { cardId: string; input: DispatchBoardCardInput }) =>
        boardsApi.dispatchCard(cardId, input),
      onSuccess: () => onCardDispatchChanged(),
    }),
    closeCardDispatch: useMutation({
      mutationFn: ({ cardId, input }: { cardId: string; input: CloseBoardCardDispatchInput }) =>
        boardsApi.closeCardDispatch(cardId, input),
      onSuccess: () => onCardDispatchChanged(),
    }),
    openCardPullRequest: useMutation({
      mutationFn: ({ cardId, input }: { cardId: string; input?: OpenBoardCardPullRequestInput }) =>
        boardsApi.openCardPullRequest(cardId, input),
      onSuccess: () => onCardDispatchChanged(),
    }),
  };
}
