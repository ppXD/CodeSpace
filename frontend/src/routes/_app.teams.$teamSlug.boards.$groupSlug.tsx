import { createFileRoute, useNavigate } from "@tanstack/react-router";
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from "react";

import { Ic } from "@/_imported/ai-code-space/icons";
import type { BoardCardDto, BoardCardStatus, BoardGroupSummary, BoardSummary } from "@/api/boards";
import { ApiError } from "@/api/request";
import { BoardColumns } from "@/components/boards/BoardColumns";
import { BoardGroupModal, BoardModal, CreateBoardCardModal } from "@/components/boards/BoardModals";
import { CardDetailDrawer } from "@/components/boards/CardDetailDrawer";
import { FilterSelect } from "@/components/workflows/FilterSelect";
import { useBoardCardActivity } from "@/hooks/use-board-unread";
import { useBoardCardsPage, useBoardGroup, useBoardGroups, useBoardMutations } from "@/hooks/use-boards";
import { TeamPermissions, useTeamPermissions } from "@/hooks/use-team-management";

const CARD_STATUS_OPTIONS: Array<{ value: "" | BoardCardStatus; label: string }> = [
  { value: "", label: "All statuses" },
  { value: "PendingDispatch", label: "Pending dispatch" },
  { value: "InProgress", label: "In progress" },
  { value: "PendingReview", label: "Pending review" },
  { value: "Done", label: "Done" },
];

export const Route = createFileRoute("/_app/teams/$teamSlug/boards/$groupSlug")({
  validateSearch: (raw: Record<string, unknown>): { board?: string; card?: string; archived?: boolean } => ({
    board: typeof raw.board === "string" && raw.board.trim() ? raw.board : undefined,
    card: typeof raw.card === "string" && raw.card.trim() ? raw.card : undefined,
    archived: raw.archived === true || raw.archived === "true" || raw.archived === "1" ? true : undefined,
  }),
  component: BoardGroupPage,
});

/**
 * Full-width AI Board group workspace:
 * Breadcrumb (`AI Board / <Group switcher ▾>`) + board tabs (`+ New board`) + filter toolbar + full-width 4-column board.
 */
export function BoardGroupPage() {
  const { teamSlug, groupSlug } = Route.useParams();
  const { board: boardSlugParam, card: cardIdParam, archived: includeArchived } = Route.useSearch();
  const navigate = useNavigate();
  const canWrite = useTeamPermissions().can(TeamPermissions.BoardsWrite);
  const { reorderBoards } = useBoardMutations();

  // Group switcher only needs names/board counts — no polling.
  const allGroupsQuery = useBoardGroups();
  // Set once this group is deleted: stop querying it so we leave without flashing a 404 state.
  const [groupDeleted, setGroupDeleted] = useState(false);
  const groupQuery = useBoardGroup(groupDeleted ? undefined : groupSlug);
  const group = groupQuery.data?.group;
  const boards = useMemo(() => groupQuery.data?.boards ?? [], [groupQuery.data?.boards]);
  const allGroups = useMemo(() => allGroupsQuery.data ?? [], [allGroupsQuery.data]);

  // Keep focus locked to the current active board when tabs reorder (by self or by a teammate's
  // background poll) while the URL has no explicit `?board=` parameter.
  const [pinnedBoardId, setPinnedBoardId] = useState<string | null>(null);
  const pinScope = `${groupSlug}|${boardSlugParam ?? ""}`;
  const [prevPinScope, setPrevPinScope] = useState(pinScope);
  if (pinScope !== prevPinScope) {
    setPrevPinScope(pinScope);
    setPinnedBoardId(null);
  }
  if (!boardSlugParam && boards.length > 0 && (!pinnedBoardId || !boards.some((b) => b.id === pinnedBoardId))) {
    setPinnedBoardId(boards[0].id);
  }

  const activeBoard = useMemo(() => {
    if (boards.length === 0) return null;
    if (boardSlugParam) {
      const hit = boards.find((b) => b.slug === boardSlugParam || b.id === boardSlugParam);
      if (hit) return hit;
    }
    if (pinnedBoardId) {
      const pinned = boards.find((b) => b.id === pinnedBoardId);
      if (pinned) return pinned;
    }
    return boards[0];
  }, [boards, boardSlugParam, pinnedBoardId]);

  useEffect(() => {
    if (group && group.slug !== groupSlug) {
      navigate({
        to: "/teams/$teamSlug/boards/$groupSlug",
        params: { teamSlug, groupSlug: group.slug },
        search: { board: boardSlugParam, card: cardIdParam, archived: includeArchived },
        replace: true,
      });
    }
  }, [group, groupSlug, teamSlug, boardSlugParam, cardIdParam, includeArchived, navigate]);

  const [searchText, setSearchText] = useState("");
  const [debouncedSearch, setDebouncedSearch] = useState("");
  const [selectedLabels, setSelectedLabels] = useState<string[]>([]);
  const [selectedStatus, setSelectedStatus] = useState<BoardCardStatus | "">("");
  const [seenLabels, setSeenLabels] = useState<string[]>([]);

  useEffect(() => {
    const trimmed = searchText.trim();
    if (!trimmed) return;
    const timer = window.setTimeout(() => setDebouncedSearch(trimmed), 200);
    return () => window.clearTimeout(timer);
  }, [searchText]);

  const activeSearchQuery = searchText.trim() ? debouncedSearch : "";

  const cardsQuery = useBoardCardsPage(activeBoard?.id, {
    includeArchived: !!includeArchived,
    status: selectedStatus || undefined,
    labels: selectedLabels.length > 0 ? selectedLabels : undefined,
    labelMatch: "any",
    q: activeSearchQuery || undefined,
  });

  // Filters are per board: reset them when switching board tab or group.
  const filterScope = `${groupSlug}|${activeBoard?.id ?? ""}`;
  const [prevFilterScope, setPrevFilterScope] = useState(filterScope);
  if (filterScope !== prevFilterScope) {
    setPrevFilterScope(filterScope);
    setSearchText("");
    setDebouncedSearch("");
    setSelectedLabels([]);
    setSelectedStatus("");
    setSeenLabels([]);
  }

  const [groupMenuOpen, setGroupMenuOpen] = useState(false);
  const groupMenuRef = useRef<HTMLDivElement>(null);
  const modalSessionRef = useRef(0);
  const nextModalSession = () => {
    modalSessionRef.current += 1;
    return modalSessionRef.current;
  };

  const [createGroupSession, setCreateGroupSession] = useState<number | null>(null);
  const [editingGroupTarget, setEditingGroupTarget] = useState<{ session: number; group: BoardGroupSummary } | null>(null);
  const [createBoardSession, setCreateBoardSession] = useState<{ session: number; groupId: string } | null>(null);
  const [editingBoardTarget, setEditingBoardTarget] = useState<{ session: number; board: BoardSummary } | null>(null);
  const [createCardBoardTarget, setCreateCardBoardTarget] = useState<{ session: number; board: BoardSummary } | null>(null);

  const [reorderError, setReorderError] = useState<{
    message: string;
    boardIds: string[];
    expectedBoardIds: string[];
    retryable: boolean;
  } | null>(null);

  // Close open settings/create modals whenever the route target changes (tab switch, group switch,
  // or browser back/forward) so a draft for one target can never linger onto another.
  const routeTargetScope = `${teamSlug}|${groupSlug}|${boardSlugParam ?? ""}`;
  const routeTargetScopeRef = useRef(routeTargetScope);
  useEffect(() => {
    routeTargetScopeRef.current = routeTargetScope;
  }, [routeTargetScope]);

  const [prevRouteTargetScope, setPrevRouteTargetScope] = useState(routeTargetScope);
  if (routeTargetScope !== prevRouteTargetScope) {
    setPrevRouteTargetScope(routeTargetScope);
    setEditingBoardTarget(null);
    setEditingGroupTarget(null);
    setCreateBoardSession(null);
    setCreateGroupSession(null);
    setCreateCardBoardTarget(null);
  }

  const groupErrorScope = `${teamSlug}|${groupSlug}`;
  const [prevGroupErrorScope, setPrevGroupErrorScope] = useState(groupErrorScope);
  if (groupErrorScope !== prevGroupErrorScope) {
    setPrevGroupErrorScope(groupErrorScope);
    setReorderError(null);
  }

  useEffect(() => {
    if (!groupMenuOpen) return;
    const onDown = (e: MouseEvent) => {
      if (!groupMenuRef.current?.contains(e.target as Node)) setGroupMenuOpen(false);
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") setGroupMenuOpen(false);
    };
    document.addEventListener("mousedown", onDown);
    document.addEventListener("keydown", onKey);
    return () => {
      document.removeEventListener("mousedown", onDown);
      document.removeEventListener("keydown", onKey);
    };
  }, [groupMenuOpen]);

  const rawCards = useMemo(() => {
    const pages = cardsQuery.data?.pages;
    if (!pages || pages.length === 0) return [];
    const deduped: BoardCardDto[] = [];
    const seen = new Set<string>();
    for (const page of pages) {
      for (const card of page.items) {
        if (seen.has(card.id)) continue;
        seen.add(card.id);
        deduped.push(card);
      }
    }
    return deduped;
  }, [cardsQuery.data]);

  const missingLabels = useMemo(() => {
    if (rawCards.length === 0) return [];
    const known = new Set(seenLabels);
    const added: string[] = [];
    for (const c of rawCards) {
      for (const l of c.labels) {
        if (!known.has(l)) {
          known.add(l);
          added.push(l);
        }
      }
    }
    return added;
  }, [rawCards, seenLabels]);

  if (missingLabels.length > 0) {
    setSeenLabels((prev) => [...new Set([...prev, ...missingLabels])].sort());
  }

  const labelOptions = useMemo(() => {
    const set = new Set<string>(seenLabels);
    for (const c of rawCards) for (const l of c.labels) set.add(l);
    for (const l of selectedLabels) set.add(l);
    return [...set].sort().map((l) => ({ value: l, label: l }));
  }, [seenLabels, rawCards, selectedLabels]);

  const hasServerFilters = Boolean(activeSearchQuery || selectedLabels.length > 0 || selectedStatus || includeArchived);
  const boardLatestEventSequence = cardsQuery.data?.pages[0]?.latestEventSequence ?? null;
  const { unreadCardIds, justClaimedIds, markCardSeen } = useBoardCardActivity(
    activeBoard?.teamId ?? group?.teamId,
    activeBoard?.id,
    rawCards,
    cardIdParam ?? null,
    {
      canSeedBaseline: Boolean(cardsQuery.data && !cardsQuery.isLoading && !cardsQuery.isPlaceholderData && !hasServerFilters),
      boardLatestEventSequence,
    },
  );
  const editingBoardDeleted = Boolean(editingBoardTarget && !boards.some((b) => b.id === editingBoardTarget.board.id));
  const createCardBoardDeleted = Boolean(createCardBoardTarget && !boards.some((b) => b.id === createCardBoardTarget.board.id));
  const editingGroupDeleted = Boolean(editingGroupTarget && (!group || group.id !== editingGroupTarget.group.id));

  const setSearch = (
    patch: Partial<{ board?: string; card?: string; archived?: boolean }>,
    opts?: { replace?: boolean },
  ) =>
    navigate({
      to: "/teams/$teamSlug/boards/$groupSlug",
      params: { teamSlug, groupSlug: group?.slug ?? groupSlug },
      search: {
        board: "board" in patch ? patch.board : activeBoard?.slug,
        card: "card" in patch ? patch.card : cardIdParam,
        archived: "archived" in patch ? patch.archived : includeArchived,
      },
      replace: opts?.replace,
    });

  const handleReorderBoards = (boardIds: string[], expectedBoardIdsOverride?: string[]) => {
    if (!group) return;
    setReorderError(null);
    if (activeBoard && !boardSlugParam) {
      // Lock active tab synchronously so moving index 0 (or inserting before it) never jumps focus to the new boards[0].
      setPinnedBoardId(activeBoard.id);
      setSearch({ board: activeBoard.slug }, { replace: true });
    }
    const expectedBoardIds = expectedBoardIdsOverride ?? boards.map((b) => b.id);
    reorderBoards.mutate(
      { groupId: group.id, boardIds, expectedBoardIds },
      {
        onError: (err) => {
          const isClientError = err instanceof ApiError && err.status >= 400 && err.status < 500;
          setReorderError({
            message: err instanceof ApiError ? err.message : "Something went wrong while saving the board order.",
            boardIds,
            expectedBoardIds,
            retryable: !isClientError,
          });
        },
      },
    );
  };

  if (groupDeleted) return null;

  if (groupQuery.isLoading) {
    return (
      <section className="ct">
        <div className="ct-body"><div className="ct-empty"><div className="ct-empty-h">Loading board group…</div></div></div>
      </section>
    );
  }

  const groupNotFound = groupQuery.error instanceof ApiError && groupQuery.error.status === 404;

  // Initial load failure (no cached group yet): show blocking error with Retry.
  // When cached group data already exists, keep the workspace mounted (preserving open drawers,
  // modals, and filters) and show a non-blocking refresh banner instead.
  if (groupQuery.error && !groupNotFound && !group) {
    return (
      <section className="ct">
        <div className="ct-body">
          <div className="cn-banner cn-banner-err" style={{ margin: 16 }}>
            <div className="cn-banner-h">Couldn't load board group</div>
            <div className="cn-banner-p">
              {groupQuery.error instanceof ApiError ? groupQuery.error.message : "Something went wrong. Please try again."}
            </div>
            <div style={{ marginTop: 8 }}>
              <button type="button" className="btn" onClick={() => groupQuery.refetch()} disabled={groupQuery.isFetching}>
                Retry
              </button>
            </div>
          </div>
        </div>
      </section>
    );
  }

  if (groupNotFound || !group) {
    return (
      <section className="ct">
        <div className="ct-body">
          <div className="ct-empty">
            <div className="ct-empty-h">Board group not found</div>
            <div className="ct-empty-p">
              This group may have been deleted.{" "}
              <button
                type="button"
                className="brd-crumb-link"
                style={{ display: "inline", textDecoration: "underline" }}
                onClick={() => navigate({ to: "/teams/$teamSlug/boards", params: { teamSlug } })}
              >
                Back to AI Board
              </button>
            </div>
          </div>
        </div>
      </section>
    );
  }

  return (
    <section className="ct brd-page">
      <header className="ct-head brd-head">
        <div className="ct-crumbs">
          <button
            type="button"
            className="brd-crumb-link"
            onClick={() => navigate({ to: "/teams/$teamSlug/boards", params: { teamSlug } })}
            title="Back to board groups"
          >
            <Ic.ArrowLeft size={12} />
            <span>AI Board</span>
          </button>
          <span className="sep">/</span>
          <div className="brd-group-switch" ref={groupMenuRef}>
            <button
              type="button"
              className="brd-group-switch-btn"
              data-open={groupMenuOpen || undefined}
              aria-haspopup="listbox"
              aria-expanded={groupMenuOpen}
              onClick={() => setGroupMenuOpen((o) => !o)}
            >
              <span>{group.name}</span>
              <Ic.ChevronDown size={12} />
            </button>
            {groupMenuOpen && (
              <div className="brd-group-pop" role="listbox" aria-label="Switch board group">
                <div className="brd-group-pop-head">Switch group</div>
                <div className="brd-group-pop-list">
                  {allGroups.map((g) => (
                    <button
                      key={g.id}
                      type="button"
                      role="option"
                      aria-selected={g.id === group.id}
                      className="brd-group-pop-row"
                      data-active={g.id === group.id || undefined}
                      onClick={() => {
                        setGroupMenuOpen(false);
                        navigate({
                          to: "/teams/$teamSlug/boards/$groupSlug",
                          params: { teamSlug, groupSlug: g.slug },
                        });
                      }}
                    >
                      <span className="brd-group-pop-name">{g.name}</span>
                      <span className="brd-group-pop-right">
                        {g.id === group.id && <span className="brd-status-check" aria-hidden="true"><Ic.Check size={12} /></span>}
                        <span className="brd-tab-count">{g.boardCount}</span>
                      </span>
                    </button>
                  ))}
                </div>
                <div className="brd-group-pop-foot">
                  <button
                    type="button"
                    className="brd-group-pop-row"
                    style={{ width: "100%", color: "var(--muted)" }}
                    onClick={() => {
                      setGroupMenuOpen(false);
                      navigate({ to: "/teams/$teamSlug/boards", params: { teamSlug } });
                    }}
                  >
                    <span style={{ display: "inline-flex", alignItems: "center", gap: 6 }}>
                      <Ic.ArrowLeft size={12} /> All board groups
                    </span>
                  </button>
                  {canWrite && (
                    <button
                      type="button"
                      className="brd-group-pop-add"
                      onClick={() => {
                        setGroupMenuOpen(false);
                        setCreateGroupSession(nextModalSession());
                      }}
                    >
                      <Ic.Plus size={12} /> New group
                    </button>
                  )}
                </div>
              </div>
            )}
          </div>
        </div>

        <div className="ct-title-row">
          <div className="brd-head-title">
            <h1 className="ct-title">{group.name}</h1>
            {group.description && <span className="brd-head-sub">{group.description}</span>}
          </div>
          <div className="brd-head-actions">
            {canWrite && (
              <button type="button" className="btn btn-ghost" onClick={() => setEditingGroupTarget({ session: nextModalSession(), group })}>
                <Ic.Settings size={13} /> Group settings
              </button>
            )}
            {canWrite && activeBoard && (
              <button type="button" className="btn" onClick={() => setEditingBoardTarget({ session: nextModalSession(), board: activeBoard })}>
                <Ic.Settings size={13} /> Board settings
              </button>
            )}
          </div>
        </div>

        {/* Board tabs within group: tabs scroll horizontally and support drag-and-drop reordering; "+ New board" follows last tab when space permits and pins right on overflow. */}
        <BoardTabsBar
          boards={boards}
          activeBoardId={activeBoard?.id}
          canWrite={canWrite}
          onSelectBoard={(slug) => setSearch({ board: slug, card: undefined })}
          onNewBoard={() => setCreateBoardSession({ session: nextModalSession(), groupId: group.id })}
          onReorderBoards={canWrite ? handleReorderBoards : undefined}
        />
      </header>

      {groupQuery.error && !groupNotFound && (
        <div className="cn-banner cn-banner-err" role="alert" style={{ margin: "12px 24px 0" }}>
          <div className="cn-banner-h">Couldn't refresh board group</div>
          <div className="cn-banner-p">
            {groupQuery.error instanceof ApiError ? groupQuery.error.message : "Connection lost — retrying automatically."}
          </div>
          <div style={{ marginTop: 8 }}>
            <button type="button" className="btn" onClick={() => groupQuery.refetch()} disabled={groupQuery.isFetching}>
              Retry
            </button>
          </div>
        </div>
      )}

      {reorderError && (() => {
        const currentIds = new Set(boards.map((b) => b.id));
        const canRetryReorder = reorderError.retryable
          && reorderError.boardIds.length === boards.length
          && reorderError.boardIds.every((id) => currentIds.has(id));
        return (
          <div className="cn-banner cn-banner-err" role="alert" style={{ margin: "12px 24px 0" }}>
            <div className="cn-banner-h">Couldn't save board order</div>
            <div className="cn-banner-p">{reorderError.message}</div>
            <div style={{ marginTop: 8, display: "flex", gap: 8 }}>
              {canRetryReorder && (
                <button
                  type="button"
                  className="btn"
                  onClick={() => handleReorderBoards(reorderError.boardIds, reorderError.expectedBoardIds)}
                  disabled={reorderBoards.isPending}
                >
                  Retry
                </button>
              )}
              <button type="button" className="btn btn-ghost" onClick={() => setReorderError(null)}>
                Dismiss
              </button>
            </div>
          </div>
        );
      })()}

      {!activeBoard ? (
        <div className="ct-empty" style={{ margin: "auto", textAlign: "center", maxWidth: 420 }}>
          <div className="ct-empty-h">No boards in this group yet</div>
          <div className="ct-empty-p">Create your first 4-column AI board to start tracking cards.</div>
          {canWrite && (
            <div style={{ marginTop: 12 }}>
              <button type="button" className="btn btn-primary" onClick={() => setCreateBoardSession({ session: nextModalSession(), groupId: group.id })}>
                <Ic.Plus size={13} /> New board
              </button>
            </div>
          )}
        </div>
      ) : (
        <>
          <div className="brd-toolbar">
            <div className="brd-toolbar-left">
              <div className="brd-search-wrap">
                <span className="brd-search-ic" aria-hidden="true"><Ic.Search size={13} /></span>
                <input
                  type="text"
                  className="brd-search"
                  value={searchText}
                  onChange={(e) => {
                    const next = e.target.value;
                    setSearchText(next);
                    if (!next.trim()) setDebouncedSearch("");
                  }}
                  placeholder="Filter cards, #number, source…"
                  aria-label="Filter cards"
                />
                {searchText && (
                  <button
                    type="button"
                    className="brd-search-clear"
                    onClick={() => {
                      setSearchText("");
                      setDebouncedSearch("");
                    }}
                    aria-label="Clear search"
                  >
                    <Ic.X size={11} />
                  </button>
                )}
              </div>

              <StatusFilterSelect value={selectedStatus} onChange={setSelectedStatus} />

              {(labelOptions.length > 0 || selectedLabels.length > 0) && (
                <FilterSelect
                  label="Label"
                  options={labelOptions}
                  values={selectedLabels}
                  onChange={setSelectedLabels}
                />
              )}

              <button
                type="button"
                className="brd-toggle-pill"
                data-active={includeArchived || undefined}
                onClick={() => setSearch({ archived: includeArchived ? undefined : true })}
              >
                <Ic.Archive size={12} />
                <span>Archived</span>
              </button>
            </div>

            <div className="brd-toolbar-right">
              <button
                type="button"
                className="brd-policy-pill"
                onClick={() => canWrite && setEditingBoardTarget({ session: nextModalSession(), board: activeBoard })}
                disabled={!canWrite}
                title="Default completion policy for new cards (status transitions are governed by the state machine; drag-and-drop is disabled)"
              >
                <span className="brd-policy-dot" data-policy={activeBoard.defaultCompletionPolicy} aria-hidden="true" />
                <span>{activeBoard.defaultCompletionPolicy === "OnDelivery" ? "Complete on delivery" : "External confirm"}</span>
              </button>
              {canWrite && (
                <button
                  type="button"
                  className="btn btn-primary brd-new-card-btn"
                  onClick={() => setCreateCardBoardTarget({ session: nextModalSession(), board: activeBoard })}
                >
                  <Ic.Plus size={13} />
                  <span>New card</span>
                </button>
              )}
            </div>
          </div>

          <div className="brd-columns-wrap">
            {cardsQuery.isLoading && !cardsQuery.data ? (
              <div className="ct-empty"><div className="ct-empty-h">Loading cards…</div></div>
            ) : cardsQuery.error && !cardsQuery.data ? (
              <div className="cn-banner cn-banner-err" style={{ margin: 16 }}>
                <div className="cn-banner-h">Couldn't load cards</div>
                <div className="cn-banner-p">
                  {cardsQuery.error instanceof ApiError ? cardsQuery.error.message : "Something went wrong. Please try again."}
                </div>
                <div style={{ marginTop: 8 }}>
                  <button type="button" className="btn" onClick={() => cardsQuery.refetch()} disabled={cardsQuery.isFetching}>
                    Retry
                  </button>
                </div>
              </div>
            ) : (
              <>
                {cardsQuery.error && (
                  <div className="cn-banner cn-banner-err" role="alert" style={{ marginBottom: 12 }}>
                    <div className="cn-banner-h">Couldn't refresh cards</div>
                    <div className="cn-banner-p">
                      {cardsQuery.error instanceof ApiError ? cardsQuery.error.message : "Connection lost — showing cached cards and retrying automatically."}
                    </div>
                    <div style={{ marginTop: 8 }}>
                      <button type="button" className="btn" onClick={() => cardsQuery.refetch()} disabled={cardsQuery.isFetching}>
                        Retry
                      </button>
                    </div>
                  </div>
                )}
                {cardsQuery.hasNextPage && (
                  <div className="brd-load-more-bar" role="status">
                    <span>
                      {!hasServerFilters && activeBoard.cardCount > rawCards.length
                        ? `Showing ${rawCards.length} of ${activeBoard.cardCount} cards — filter or search across the full board, or load older cards.`
                        : `Showing ${rawCards.length} cards — more matching cards are available.`}
                    </span>
                    <button
                      type="button"
                      className="btn"
                      onClick={() => cardsQuery.fetchNextPage()}
                      disabled={cardsQuery.isFetchingNextPage}
                    >
                      {cardsQuery.isFetchingNextPage ? "Loading more…" : "Load more"}
                    </button>
                  </div>
                )}
                <BoardColumns
                  cards={rawCards}
                  selectedCardId={cardIdParam ?? null}
                  unreadCardIds={unreadCardIds}
                  justClaimedIds={justClaimedIds}
                  onSelectCard={(card) => {
                    if ((card.latestEventSequence ?? 0) > 0) {
                      markCardSeen(card.id, card.latestEventSequence!);
                    }
                    setSearch({ card: card.id });
                  }}
                />
              </>
            )}
          </div>
        </>
      )}

      {cardIdParam && (
        <CardDetailDrawer
          key={cardIdParam}
          cardId={cardIdParam}
          teamSlug={teamSlug}
          onSeenSequence={markCardSeen}
          onNavigateToInstance={(instanceId) =>
            navigate({
              to: "/teams/$teamSlug/agents/instances/$instanceId",
              params: { teamSlug, instanceId },
            })
          }
          onNavigateToInstances={() =>
            navigate({
              to: "/teams/$teamSlug/agents/instances",
              params: { teamSlug },
            })
          }
          onNavigateToAgentRun={(runId) =>
            navigate({
              to: "/teams/$teamSlug/agents/runs/$runId",
              params: { teamSlug, runId },
            })
          }
          onClose={() => setSearch({ card: undefined })}
        />
      )}

      {createGroupSession !== null && (() => {
        const session = createGroupSession;
        const capturedScope = routeTargetScope;
        return (
          <BoardGroupModal
            key={session}
            mode="create"
            onClose={() => setCreateGroupSession((cur) => (cur === session ? null : cur))}
            onSaved={(saved) => {
              if (routeTargetScopeRef.current !== capturedScope) return;
              navigate({ to: "/teams/$teamSlug/boards/$groupSlug", params: { teamSlug, groupSlug: saved.slug } });
            }}
          />
        );
      })()}

      {editingGroupTarget && (() => {
        const { session, group: targetGroup } = editingGroupTarget;
        const capturedScope = routeTargetScope;
        return (
          <BoardGroupModal
            key={session}
            mode="edit"
            group={group.id === targetGroup.id ? group : targetGroup}
            targetDeleted={editingGroupDeleted}
            onClose={() => setEditingGroupTarget((cur) => (cur?.session === session ? null : cur))}
            onDeleted={() => {
              if (routeTargetScopeRef.current !== capturedScope) return;
              setGroupDeleted(true);
              navigate({ to: "/teams/$teamSlug/boards", params: { teamSlug }, replace: true });
            }}
          />
        );
      })()}

      {createBoardSession && (() => {
        const { session, groupId: targetGroupId } = createBoardSession;
        const capturedScope = routeTargetScope;
        return (
          <BoardModal
            key={session}
            mode="create"
            groupId={targetGroupId}
            onClose={() => setCreateBoardSession((cur) => (cur?.session === session ? null : cur))}
            onSaved={(saved) => {
              if (routeTargetScopeRef.current !== capturedScope) return;
              setSearch({ board: saved.slug, card: undefined });
            }}
          />
        );
      })()}

      {editingBoardTarget && (() => {
        const { session, board: targetBoard } = editingBoardTarget;
        const capturedScope = routeTargetScope;
        return (
          <BoardModal
            key={session}
            mode="edit"
            groupId={targetBoard.groupId}
            board={boards.find((b) => b.id === targetBoard.id) ?? targetBoard}
            targetDeleted={editingBoardDeleted}
            onClose={() => setEditingBoardTarget((cur) => (cur?.session === session ? null : cur))}
            onDeleted={() => {
              if (routeTargetScopeRef.current !== capturedScope) return;
              setSearch({ board: undefined, card: undefined });
            }}
          />
        );
      })()}

      {createCardBoardTarget && (() => {
        const { session, board: targetBoard } = createCardBoardTarget;
        return (
          <CreateBoardCardModal
            key={session}
            board={boards.find((b) => b.id === targetBoard.id) ?? targetBoard}
            teamSlug={teamSlug}
            suggestedLabels={seenLabels}
            targetDeleted={createCardBoardDeleted}
            onClose={() => setCreateCardBoardTarget((cur) => (cur?.session === session ? null : cur))}
            onCreated={(created) => {
              if ((created.latestEventSequence ?? 0) > 0) {
                markCardSeen(created.id, created.latestEventSequence!);
              }
            }}
            onViewCard={(created) => {
              if ((created.latestEventSequence ?? 0) > 0) {
                markCardSeen(created.id, created.latestEventSequence!);
              }
              setSearch({ card: created.id });
            }}
          />
        );
      })()}
    </section>
  );
}

type DropPosition = "before" | "after";

/**
 * Pure insertion-based reorder helper.
 * Example: ["A", "B", "C", "D"], draggedId="A", targetId="C", position="after" -> ["B", "C", "A", "D"].
 * Returns null if the resulting order is unchanged.
 */
function computeReorderedBoardIds(
  ids: readonly string[],
  draggedId: string,
  targetId: string,
  position: DropPosition,
): string[] | null {
  if (draggedId === targetId) return null;
  if (!ids.includes(draggedId) || !ids.includes(targetId)) return null;

  const without = ids.filter((id) => id !== draggedId);
  const targetIdx = without.indexOf(targetId);
  if (targetIdx < 0) return null;

  const insertIdx = position === "before" ? targetIdx : targetIdx + 1;
  const next = [...without];
  next.splice(insertIdx, 0, draggedId);

  if (next.every((id, i) => id === ids[i])) return null;
  return next;
}

/**
 * Horizontal board tab bar:
 * - When tabs fit, "+ New board" sits immediately after the last tab (flex: 0 1 auto scroll container).
 * - When tabs overflow, only the tab list scrolls horizontally (wheel, trackpad, left/right arrows, and
 *   an auto-hiding overlay scrollbar that appears only while scrolling/dragging) while "+ New board"
 *   stays pinned to the right edge until room returns.
 * - Users with write permission can drag tabs to reorder them (insertion-based with live drop indicator).
 */
function BoardTabsBar({ boards, activeBoardId, canWrite, onSelectBoard, onNewBoard, onReorderBoards }: {
  boards: BoardSummary[];
  activeBoardId: string | undefined;
  canWrite: boolean;
  onSelectBoard: (slug: string) => void;
  onNewBoard: () => void;
  onReorderBoards?: (boardIds: string[]) => void;
}) {
  const scrollRef = useRef<HTMLDivElement>(null);
  const activeTabRef = useRef<HTMLButtonElement>(null);
  const tabRefs = useRef<Map<string, HTMLButtonElement>>(new Map());
  const pendingFocusBoardIdRef = useRef<string | null>(null);
  const hideTimerRef = useRef<ReturnType<typeof setTimeout> | null>(null);
  const dragRef = useRef<{ startX: number; startScrollLeft: number } | null>(null);
  const draggedBoardIdRef = useRef<string | null>(null);
  const [scrolling, setScrolling] = useState(false);
  const [dragging, setDragging] = useState(false);
  const [draggedBoardId, setDraggedBoardId] = useState<string | null>(null);
  const [dropTarget, setDropTarget] = useState<{ boardId: string; position: DropPosition } | null>(null);
  const [scrollState, setScrollState] = useState({
    overflow: false,
    left: false,
    right: false,
    thumbWidthPct: 0,
    thumbLeftPct: 0,
  });

  const canReorder = Boolean(canWrite && onReorderBoards && boards.length > 1);

  // Restore focus after React commits a keyboard-triggered DOM reorder (moving a focused tab via insertBefore blurs it in real browsers).
  useLayoutEffect(() => {
    const targetId = pendingFocusBoardIdRef.current;
    if (!targetId) return;
    pendingFocusBoardIdRef.current = null;
    tabRefs.current.get(targetId)?.focus();
  }, [boards]);

  const clearTabDrag = () => {
    draggedBoardIdRef.current = null;
    setDraggedBoardId(null);
    setDropTarget(null);
  };

  const resolveDropPosition = (dragId: string, targetId: string, clientX: number, rect: DOMRect): DropPosition => {
    const fromIdx = boards.findIndex((b) => b.id === dragId);
    const toIdx = boards.findIndex((b) => b.id === targetId);
    // Dropping onto an immediate neighbor always swaps cleanly regardless of which half the cursor lands on.
    if (fromIdx >= 0 && toIdx === fromIdx + 1) return "after";
    if (fromIdx >= 0 && toIdx === fromIdx - 1) return "before";
    const midX = rect.left + rect.width / 2;
    return clientX < midX ? "before" : "after";
  };

  const handleTabDragStart = (e: React.DragEvent<HTMLButtonElement>, boardId: string) => {
    if (!canReorder) return;
    draggedBoardIdRef.current = boardId;
    setDraggedBoardId(boardId);
    setDropTarget(null);
    if (e.dataTransfer) {
      e.dataTransfer.effectAllowed = "move";
      try {
        e.dataTransfer.setData("text/plain", boardId);
      } catch {
        // Synthetic drag events in tests may omit writable dataTransfer.
      }
    }
  };

  const handleTabDragOver = (e: React.DragEvent<HTMLButtonElement>, targetBoardId: string) => {
    const activeDragId = draggedBoardIdRef.current ?? draggedBoardId;
    if (!canReorder || !activeDragId) return;
    e.preventDefault();
    if (e.dataTransfer) e.dataTransfer.dropEffect = "move";

    // Auto-scroll the tab list gently when dragging near its left/right edges.
    const scroller = scrollRef.current;
    if (scroller && scroller.scrollWidth > scroller.clientWidth + 1) {
      const sRect = scroller.getBoundingClientRect();
      const edgeZone = 44;
      if (e.clientX < sRect.left + edgeZone) scroller.scrollLeft -= 16;
      else if (e.clientX > sRect.right - edgeZone) scroller.scrollLeft += 16;
    }

    if (activeDragId === targetBoardId) {
      setDropTarget((prev) => (prev === null ? prev : null));
      return;
    }

    const pos = resolveDropPosition(activeDragId, targetBoardId, e.clientX, e.currentTarget.getBoundingClientRect());
    const candidate = computeReorderedBoardIds(
      boards.map((b) => b.id),
      activeDragId,
      targetBoardId,
      pos,
    );
    if (!candidate) {
      setDropTarget((prev) => (prev === null ? prev : null));
      return;
    }
    setDropTarget((prev) =>
      prev && prev.boardId === targetBoardId && prev.position === pos
        ? prev
        : { boardId: targetBoardId, position: pos },
    );
  };

  const handleTabDrop = (e: React.DragEvent<HTMLButtonElement>, targetBoardId: string) => {
    const activeDragId = draggedBoardIdRef.current ?? draggedBoardId;
    if (!canReorder || !activeDragId || !onReorderBoards) {
      clearTabDrag();
      return;
    }
    e.preventDefault();
    const pos = dropTarget && dropTarget.boardId === targetBoardId
      ? dropTarget.position
      : resolveDropPosition(activeDragId, targetBoardId, e.clientX, e.currentTarget.getBoundingClientRect());
    const nextIds = computeReorderedBoardIds(
      boards.map((b) => b.id),
      activeDragId,
      targetBoardId,
      pos,
    );
    clearTabDrag();
    if (nextIds) onReorderBoards(nextIds);
  };

  const handleTabKeyDown = (e: React.KeyboardEvent<HTMLButtonElement>, boardId: string, index: number) => {
    if (e.altKey && canReorder && onReorderBoards && (e.key === "ArrowLeft" || e.key === "ArrowRight")) {
      e.preventDefault();
      const targetIndex = e.key === "ArrowLeft" ? index - 1 : index + 1;
      if (targetIndex < 0 || targetIndex >= boards.length) return;
      const targetBoard = boards[targetIndex];
      const nextIds = computeReorderedBoardIds(
        boards.map((b) => b.id),
        boardId,
        targetBoard.id,
        e.key === "ArrowLeft" ? "before" : "after",
      );
      if (nextIds) {
        pendingFocusBoardIdRef.current = boardId;
        onReorderBoards(nextIds);
      }
      return;
    }

    if (e.altKey || e.ctrlKey || e.metaKey || boards.length <= 1) return;

    let focusIndex: number | null = null;
    if (e.key === "ArrowRight") focusIndex = (index + 1) % boards.length;
    else if (e.key === "ArrowLeft") focusIndex = (index - 1 + boards.length) % boards.length;
    else if (e.key === "Home") focusIndex = 0;
    else if (e.key === "End") focusIndex = boards.length - 1;

    if (focusIndex !== null) {
      e.preventDefault();
      const target = boards[focusIndex];
      if (target) tabRefs.current.get(target.id)?.focus();
    }
  };

  useEffect(() => {
    const el = scrollRef.current;
    if (!el) return;

    const scheduleHide = () => {
      if (hideTimerRef.current) clearTimeout(hideTimerRef.current);
      hideTimerRef.current = setTimeout(() => {
        if (!dragRef.current) setScrolling(false);
      }, 900);
    };

    const sync = (reveal = false) => {
      const { scrollWidth, clientWidth, scrollLeft } = el;
      const maxScroll = scrollWidth - clientWidth;
      const overflow = maxScroll > 1;
      const left = overflow && scrollLeft > 1;
      const right = overflow && scrollLeft < maxScroll - 1;
      const thumbWidthPct = overflow ? Math.max(12, Math.min(100, (clientWidth / scrollWidth) * 100)) : 0;
      const ratio = overflow && maxScroll > 0 ? Math.max(0, Math.min(1, scrollLeft / maxScroll)) : 0;
      const thumbLeftPct = overflow ? ratio * (100 - thumbWidthPct) : 0;

      setScrollState((prev) =>
        prev.overflow === overflow &&
        prev.left === left &&
        prev.right === right &&
        Math.abs(prev.thumbWidthPct - thumbWidthPct) < 0.05 &&
        Math.abs(prev.thumbLeftPct - thumbLeftPct) < 0.05
          ? prev
          : { overflow, left, right, thumbWidthPct, thumbLeftPct },
      );

      if (reveal && overflow) {
        setScrolling(true);
        scheduleHide();
      } else if (!overflow) {
        setScrolling(false);
      }
    };

    sync(false);

    const onScroll = () => sync(true);
    const onWheel = (e: WheelEvent) => {
      if (el.scrollWidth <= el.clientWidth + 1) return;
      if (Math.abs(e.deltaY) > Math.abs(e.deltaX) && e.deltaY !== 0) {
        e.preventDefault();
        el.scrollLeft += e.deltaY;
        sync(true);
      } else if (e.deltaX !== 0) {
        sync(true);
      }
    };

    el.addEventListener("scroll", onScroll, { passive: true });
    el.addEventListener("wheel", onWheel, { passive: false });

    let ro: ResizeObserver | undefined;
    if (typeof ResizeObserver !== "undefined") {
      ro = new ResizeObserver(() => sync(false));
      ro.observe(el);
      if (el.parentElement) ro.observe(el.parentElement);
    }
    const onResize = () => sync(false);
    window.addEventListener("resize", onResize);

    return () => {
      if (hideTimerRef.current) clearTimeout(hideTimerRef.current);
      el.removeEventListener("scroll", onScroll);
      el.removeEventListener("wheel", onWheel);
      ro?.disconnect();
      window.removeEventListener("resize", onResize);
    };
  }, [boards, canWrite]);

  useEffect(() => {
    const tab = activeTabRef.current;
    if (tab && typeof tab.scrollIntoView === "function") {
      tab.scrollIntoView({ block: "nearest", inline: "nearest" });
    }
  }, [activeBoardId, boards.length]);

  const scrollByDelta = (delta: number) => {
    const el = scrollRef.current;
    if (!el) return;
    if (typeof el.scrollBy === "function") {
      el.scrollBy({ left: delta, behavior: "smooth" });
    } else {
      el.scrollLeft += delta;
    }
  };

  const handleThumbPointerDown = (e: React.PointerEvent<HTMLDivElement>) => {
    const el = scrollRef.current;
    if (!el || el.scrollWidth <= el.clientWidth + 1) return;
    e.preventDefault();
    e.stopPropagation();
    if (hideTimerRef.current) clearTimeout(hideTimerRef.current);
    dragRef.current = { startX: e.clientX, startScrollLeft: el.scrollLeft };
    setDragging(true);
    setScrolling(true);
    if (typeof e.currentTarget.setPointerCapture === "function") {
      e.currentTarget.setPointerCapture(e.pointerId);
    }
  };

  const handleThumbPointerMove = (e: React.PointerEvent<HTMLDivElement>) => {
    const drag = dragRef.current;
    const el = scrollRef.current;
    if (!drag || !el) return;
    const maxScroll = el.scrollWidth - el.clientWidth;
    if (maxScroll <= 0) return;
    const trackWidth = el.clientWidth;
    const thumbPx = (scrollState.thumbWidthPct / 100) * trackWidth;
    const usableTrack = Math.max(1, trackWidth - thumbPx);
    const deltaX = e.clientX - drag.startX;
    el.scrollLeft = drag.startScrollLeft + (deltaX / usableTrack) * maxScroll;
  };

  const handleThumbPointerEnd = (e: React.PointerEvent<HTMLDivElement>) => {
    if (!dragRef.current) return;
    dragRef.current = null;
    setDragging(false);
    if (typeof e.currentTarget.releasePointerCapture === "function" && e.currentTarget.hasPointerCapture?.(e.pointerId)) {
      e.currentTarget.releasePointerCapture(e.pointerId);
    }
    if (hideTimerRef.current) clearTimeout(hideTimerRef.current);
    hideTimerRef.current = setTimeout(() => setScrolling(false), 900);
  };

  const showOverlayBar = scrollState.overflow && (scrolling || dragging);

  return (
    <div
      className="brd-tabs-bar"
      data-overflow={scrollState.overflow || undefined}
      data-scrolling={showOverlayBar || undefined}
      data-dragging={dragging || undefined}
    >
      <div className="brd-tabs-scroll-wrap">
        {scrollState.left && (
          <button
            type="button"
            className="brd-tabs-nav brd-tabs-nav-left"
            onClick={() => scrollByDelta(-240)}
            aria-label="Scroll boards left"
          >
            <Ic.ChevronLeft size={13} />
          </button>
        )}
        <div
          ref={scrollRef}
          className="brd-tabs"
          role="tablist"
          aria-label="Boards in group"
        >
          {boards.map((b, index) => {
            const selected = activeBoardId === b.id;
            const isDragged = draggedBoardId === b.id;
            const dropPos = dropTarget?.boardId === b.id ? dropTarget.position : undefined;
            return (
              <button
                key={b.id}
                ref={(el) => {
                  if (el) tabRefs.current.set(b.id, el);
                  else tabRefs.current.delete(b.id);
                  if (selected) activeTabRef.current = el;
                }}
                type="button"
                role="tab"
                aria-selected={selected}
                aria-keyshortcuts={canReorder ? "Alt+ArrowLeft Alt+ArrowRight" : undefined}
                title={canReorder ? "Drag or press Alt+Left / Alt+Right to reorder" : undefined}
                draggable={canReorder}
                className="brd-tab"
                data-active={selected || undefined}
                data-dragging={isDragged || undefined}
                data-drop-position={dropPos}
                onClick={() => onSelectBoard(b.slug)}
                onKeyDown={(e) => handleTabKeyDown(e, b.id, index)}
                onDragStart={(e) => handleTabDragStart(e, b.id)}
                onDragOver={(e) => handleTabDragOver(e, b.id)}
                onDrop={(e) => handleTabDrop(e, b.id)}
                onDragEnd={clearTabDrag}
              >
                <span>{b.name}</span>
                <span className="brd-tab-count">{b.cardCount}</span>
              </button>
            );
          })}
        </div>
        {scrollState.right && (
          <button
            type="button"
            className="brd-tabs-nav brd-tabs-nav-right"
            onClick={() => scrollByDelta(240)}
            aria-label="Scroll boards right"
          >
            <Ic.ChevronRight size={13} />
          </button>
        )}
        {scrollState.overflow && (
          <div className="brd-tabs-scrollbar" aria-hidden="true">
            <div
              className="brd-tabs-scrollbar-thumb"
              style={{
                width: `${scrollState.thumbWidthPct}%`,
                left: `${scrollState.thumbLeftPct}%`,
              }}
              onPointerDown={handleThumbPointerDown}
              onPointerMove={handleThumbPointerMove}
              onPointerUp={handleThumbPointerEnd}
              onPointerCancel={handleThumbPointerEnd}
            />
          </div>
        )}
      </div>

      {canWrite && (
        <button
          type="button"
          className="brd-tab brd-tab-add"
          onClick={onNewBoard}
        >
          <Ic.Plus size={12} />
          <span>New board</span>
        </button>
      )}
    </div>
  );
}

/**
 * Single-select status filter pill matching {@link FilterSelect}'s visual grammar and popover surface
 * (avoids native `<select>` OS menus and misaligned glyphs).
 */
function StatusFilterSelect({ value, onChange }: {
  value: "" | BoardCardStatus;
  onChange: (next: "" | BoardCardStatus) => void;
}) {
  const [open, setOpen] = useState(false);
  const rootRef = useRef<HTMLDivElement>(null);
  const triggerRef = useRef<HTMLButtonElement>(null);
  const optionRefs = useRef<Array<HTMLButtonElement | null>>([]);
  const [focusedIndex, setFocusedIndex] = useState(0);

  const selectedIndex = Math.max(0, CARD_STATUS_OPTIONS.findIndex((opt) => opt.value === value));

  const closeAndRestoreFocus = () => {
    setOpen(false);
    triggerRef.current?.focus();
  };

  useEffect(() => {
    if (!open) return;
    optionRefs.current[focusedIndex]?.focus();
  }, [open, focusedIndex]);

  useEffect(() => {
    if (!open) return;
    const onDown = (e: MouseEvent) => {
      if (!rootRef.current?.contains(e.target as Node)) setOpen(false);
    };
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.preventDefault();
        setOpen(false);
        triggerRef.current?.focus();
      }
    };
    document.addEventListener("mousedown", onDown);
    document.addEventListener("keydown", onKey);
    return () => {
      document.removeEventListener("mousedown", onDown);
      document.removeEventListener("keydown", onKey);
    };
  }, [open]);

  const openMenu = (initialIndex = selectedIndex) => {
    setFocusedIndex(initialIndex);
    setOpen(true);
  };

  const handleTriggerKeyDown = (e: React.KeyboardEvent<HTMLButtonElement>) => {
    if (e.key === "ArrowDown" || e.key === "ArrowUp") {
      e.preventDefault();
      if (!open) {
        openMenu(selectedIndex);
      } else {
        const delta = e.key === "ArrowDown" ? 1 : -1;
        setFocusedIndex((selectedIndex + delta + CARD_STATUS_OPTIONS.length) % CARD_STATUS_OPTIONS.length);
      }
    }
  };

  const handleOptionKeyDown = (e: React.KeyboardEvent<HTMLButtonElement>, index: number) => {
    const count = CARD_STATUS_OPTIONS.length;
    if (e.key === "ArrowDown") {
      e.preventDefault();
      setFocusedIndex((index + 1) % count);
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      setFocusedIndex((index - 1 + count) % count);
    } else if (e.key === "Home") {
      e.preventDefault();
      setFocusedIndex(0);
    } else if (e.key === "End") {
      e.preventDefault();
      setFocusedIndex(count - 1);
    } else if (e.key === "Tab") {
      setOpen(false);
    }
  };

  const active = CARD_STATUS_OPTIONS.find((opt) => opt.value === value);

  return (
    <div className="filterpill-root" ref={rootRef}>
      <div className="filterpill" data-armed={value ? true : undefined}>
        <button
          ref={triggerRef}
          type="button"
          className="filterpill-main"
          aria-label="Filter by status"
          aria-haspopup="listbox"
          aria-expanded={open}
          onClick={() => (open ? setOpen(false) : openMenu(selectedIndex))}
          onKeyDown={handleTriggerKeyDown}
        >
          {value && <span className="brd-status-dot" data-status={value} aria-hidden="true" />}
          <span className="filterpill-label">{value && active ? active.label : "Status"}</span>
          <span className="filterpill-caret" aria-hidden="true"><Ic.ChevronDown size={11} /></span>
        </button>
      </div>

      {open && (
        <div className="filterpop">
          <div className="filterpop-head">
            <span className="filterpop-head-label">Status</span>
            {value && (
              <button
                type="button"
                className="filterpop-head-clear"
                onClick={() => {
                  onChange("");
                  closeAndRestoreFocus();
                }}
              >
                Clear
              </button>
            )}
          </div>
          <div className="filterpop-list" role="listbox" aria-label="Status">
            {CARD_STATUS_OPTIONS.map((opt, index) => {
              const selected = opt.value === value;
              return (
                <button
                  key={opt.value || "all"}
                  ref={(el) => { optionRefs.current[index] = el; }}
                  type="button"
                  role="option"
                  aria-selected={selected}
                  tabIndex={focusedIndex === index ? 0 : -1}
                  className="filterpop-opt"
                  data-selected={selected || undefined}
                  onFocus={() => setFocusedIndex(index)}
                  onKeyDown={(e) => handleOptionKeyDown(e, index)}
                  onClick={() => {
                    onChange(opt.value);
                    closeAndRestoreFocus();
                  }}
                >
                  <span className="brd-status-dot" data-status={opt.value || "All"} aria-hidden="true" />
                  <span className="filterpop-opt-label">{opt.label}</span>
                  {selected && (
                    <span className="brd-status-check" aria-hidden="true"><Ic.Check size={12} /></span>
                  )}
                </button>
              );
            })}
          </div>
        </div>
      )}
    </div>
  );
}
