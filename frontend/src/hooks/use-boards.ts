import { useInfiniteQuery, useMutation, useQuery, useQueryClient, type InfiniteData } from "@tanstack/react-query";

import {
  boardsApi,
  type BoardCardDto,
  type BoardCardPage,
  type BoardCardStatus,
  type BoardGroupDetail,
  type BoardSummary,
  type CreateBoardGroupInput,
  type CreateBoardInput,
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

export function useBoardMutations() {
  const qc = useQueryClient();

  // Fire-and-forget: mutateAsync resolves as soon as the server responds; refetches run in the background.
  const invalidate = (...families: string[]) => {
    for (const family of families) void qc.invalidateQueries({ queryKey: [family] });
  };
  const onGroupChanged = () => invalidate("board-groups", "board-group", "boards");
  const onBoardChanged = () => invalidate("board-group", "boards", "board-groups");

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
    reorderBoards: useMutation({
      mutationFn: ({ groupId, boardIds }: { groupId: string; boardIds: string[] }) =>
        boardsApi.reorderBoards(groupId, boardIds),
      onMutate: async ({ groupId, boardIds }) => {
        await qc.cancelQueries({ queryKey: ["board-group"] });
        await qc.cancelQueries({ queryKey: ["boards"] });

        const previousGroups = qc.getQueriesData<BoardGroupDetail>({ queryKey: ["board-group"] });
        const previousBoards = qc.getQueriesData<BoardSummary[]>({ queryKey: ["boards"] });

        const reorderList = (list: BoardSummary[]): BoardSummary[] => {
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
        };

        for (const [key, data] of previousGroups) {
          if (data?.group.id === groupId) {
            qc.setQueryData<BoardGroupDetail>(key, { ...data, boards: reorderList(data.boards) });
          }
        }
        for (const [key, data] of previousBoards) {
          if (data && data.some((b) => b.groupId === groupId)) {
            const groupBoards = reorderList(data.filter((b) => b.groupId === groupId));
            let gi = 0;
            qc.setQueryData<BoardSummary[]>(
              key,
              data.map((b) => (b.groupId === groupId ? groupBoards[gi++] : b)),
            );
          }
        }

        return { previousGroups, previousBoards };
      },
      onError: (_err, _vars, ctx) => {
        if (!ctx) return;
        for (const [key, data] of ctx.previousGroups) qc.setQueryData(key, data);
        for (const [key, data] of ctx.previousBoards) qc.setQueryData(key, data);
      },
      onSettled: () => onBoardChanged(),
    }),
  };
}
