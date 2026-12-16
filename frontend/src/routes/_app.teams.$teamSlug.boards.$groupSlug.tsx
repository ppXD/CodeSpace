import { createFileRoute, useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState } from "react";

import { Ic } from "@/_imported/ai-code-space/icons";
import type { BoardCardDto, BoardCardStatus, BoardGroupSummary, BoardSummary } from "@/api/boards";
import { ApiError } from "@/api/request";
import { BoardColumns } from "@/components/boards/BoardColumns";
import { BoardGroupModal, BoardModal } from "@/components/boards/BoardModals";
import { CardDetailDrawer } from "@/components/boards/CardDetailDrawer";
import { FilterSelect } from "@/components/workflows/FilterSelect";
import { useBoardCardsPage, useBoardGroup, useBoardGroups } from "@/hooks/use-boards";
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

  // Group switcher only needs names/board counts — no polling.
  const allGroupsQuery = useBoardGroups();
  // Set once this group is deleted: stop querying it so we leave without flashing a 404 state.
  const [groupDeleted, setGroupDeleted] = useState(false);
  const groupQuery = useBoardGroup(groupDeleted ? undefined : groupSlug);
  const group = groupQuery.data?.group;
  const boards = useMemo(() => groupQuery.data?.boards ?? [], [groupQuery.data?.boards]);
  const allGroups = useMemo(() => allGroupsQuery.data ?? [], [allGroupsQuery.data]);

  const activeBoard = useMemo(() => {
    if (boards.length === 0) return null;
    if (boardSlugParam) {
      const hit = boards.find((b) => b.slug === boardSlugParam || b.id === boardSlugParam);
      if (hit) return hit;
    }
    return boards[0];
  }, [boards, boardSlugParam]);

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

  const [createGroupOpen, setCreateGroupOpen] = useState(false);
  const [editingGroupTarget, setEditingGroupTarget] = useState<BoardGroupSummary | null>(null);
  const [createBoardOpen, setCreateBoardOpen] = useState(false);
  const [editingBoardTarget, setEditingBoardTarget] = useState<BoardSummary | null>(null);

  // Close open settings/create modals whenever the route target changes (tab switch, group switch,
  // or browser back/forward) so a draft for one target can never linger onto another.
  const routeTargetScope = `${teamSlug}|${groupSlug}|${boardSlugParam ?? ""}`;
  const [prevRouteTargetScope, setPrevRouteTargetScope] = useState(routeTargetScope);
  if (routeTargetScope !== prevRouteTargetScope) {
    setPrevRouteTargetScope(routeTargetScope);
    setEditingBoardTarget(null);
    setEditingGroupTarget(null);
    setCreateBoardOpen(false);
    setCreateGroupOpen(false);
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
  const editingBoardDeleted = Boolean(editingBoardTarget && !boards.some((b) => b.id === editingBoardTarget.id));
  const editingGroupDeleted = Boolean(editingGroupTarget && (!group || group.id !== editingGroupTarget.id));

  const setSearch = (patch: Partial<{ board?: string; card?: string; archived?: boolean }>) =>
    navigate({
      to: "/teams/$teamSlug/boards/$groupSlug",
      params: { teamSlug, groupSlug: group?.slug ?? groupSlug },
      search: {
        board: "board" in patch ? patch.board : activeBoard?.slug,
        card: "card" in patch ? patch.card : cardIdParam,
        archived: "archived" in patch ? patch.archived : includeArchived,
      },
    });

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
                      <span className="brd-tab-count">{g.boardCount}</span>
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
                        setCreateGroupOpen(true);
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
              <button type="button" className="btn btn-ghost" onClick={() => setEditingGroupTarget(group)}>
                <Ic.Settings size={13} /> Group settings
              </button>
            )}
            {canWrite && activeBoard && (
              <button type="button" className="btn" onClick={() => setEditingBoardTarget(activeBoard)}>
                <Ic.Settings size={13} /> Board settings
              </button>
            )}
          </div>
        </div>

        {/* Board tabs within group + "+ New board" at the end */}
        <div className="brd-tabs" role="tablist" aria-label="Boards in group">
          {boards.map((b) => {
            const selected = activeBoard?.id === b.id;
            return (
              <button
                key={b.id}
                type="button"
                role="tab"
                aria-selected={selected}
                className="brd-tab"
                data-active={selected || undefined}
                onClick={() => setSearch({ board: b.slug, card: undefined })}
              >
                <span>{b.name}</span>
                <span className="brd-tab-count">{b.cardCount}</span>
              </button>
            );
          })}
          {canWrite && (
            <button
              type="button"
              className="brd-tab brd-tab-add"
              onClick={() => setCreateBoardOpen(true)}
            >
              <Ic.Plus size={12} /> New board
            </button>
          )}
        </div>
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

      {!activeBoard ? (
        <div className="ct-empty" style={{ margin: "auto", textAlign: "center", maxWidth: 420 }}>
          <div className="ct-empty-h">No boards in this group yet</div>
          <div className="ct-empty-p">Create your first 4-column AI board to start tracking cards.</div>
          {canWrite && (
            <div style={{ marginTop: 12 }}>
              <button type="button" className="btn btn-primary" onClick={() => setCreateBoardOpen(true)}>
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
                  placeholder="Filter by title, #number, or source…"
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

              <select
                className="brd-status-select"
                aria-label="Filter by status"
                value={selectedStatus}
                onChange={(e) => setSelectedStatus(e.target.value as BoardCardStatus | "")}
              >
                {CARD_STATUS_OPTIONS.map((opt) => (
                  <option key={opt.value || "all"} value={opt.value}>{opt.label}</option>
                ))}
              </select>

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
                onClick={() => canWrite && setEditingBoardTarget(activeBoard)}
                disabled={!canWrite}
                title="Default completion policy for new cards (status transitions are governed by the state machine; drag-and-drop is disabled)"
              >
                <span className="brd-policy-dot" data-policy={activeBoard.defaultCompletionPolicy} aria-hidden="true" />
                <span>{activeBoard.defaultCompletionPolicy === "OnDelivery" ? "Complete on delivery" : "External confirm"}</span>
              </button>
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
                  onSelectCard={(card) => setSearch({ card: card.id })}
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
          onClose={() => setSearch({ card: undefined })}
        />
      )}

      {createGroupOpen && (
        <BoardGroupModal
          mode="create"
          onClose={() => setCreateGroupOpen(false)}
          onSaved={(saved) =>
            navigate({ to: "/teams/$teamSlug/boards/$groupSlug", params: { teamSlug, groupSlug: saved.slug } })
          }
        />
      )}

      {editingGroupTarget && (
        <BoardGroupModal
          key={editingGroupTarget.id}
          mode="edit"
          group={editingGroupTarget}
          targetDeleted={editingGroupDeleted}
          onClose={() => setEditingGroupTarget(null)}
          onDeleted={() => {
            setGroupDeleted(true);
            navigate({ to: "/teams/$teamSlug/boards", params: { teamSlug }, replace: true });
          }}
        />
      )}

      {createBoardOpen && (
        <BoardModal
          mode="create"
          groupId={group.id}
          onClose={() => setCreateBoardOpen(false)}
          onSaved={(saved) => setSearch({ board: saved.slug, card: undefined })}
        />
      )}

      {editingBoardTarget && (
        <BoardModal
          key={editingBoardTarget.id}
          mode="edit"
          groupId={editingBoardTarget.groupId}
          board={editingBoardTarget}
          targetDeleted={editingBoardDeleted}
          onClose={() => setEditingBoardTarget(null)}
          onDeleted={() => setSearch({ board: undefined, card: undefined })}
        />
      )}
    </section>
  );
}
