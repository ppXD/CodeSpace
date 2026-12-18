import { createFileRoute, useNavigate } from "@tanstack/react-router";
import { useEffect, useMemo, useRef, useState } from "react";

import { Ic } from "@/_imported/ai-code-space/icons";
import { ApiError } from "@/api/request";
import { BoardGroupModal } from "@/components/boards/BoardModals";
import { useBoardGroups } from "@/hooks/use-boards";
import { TeamPermissions, useTeamPermissions } from "@/hooks/use-team-management";

export const Route = createFileRoute("/_app/teams/$teamSlug/boards/")({
  component: BoardGroupsListPage,
});

/**
 * AI Board groups landing page — matches CodeSpace's `.ct` list pattern (same chrome as Projects & Workflows).
 * Clicking any group opens the full-width 4-column board workspace with zero double-sidebar squeeze.
 */
function BoardGroupsListPage() {
  const { teamSlug } = Route.useParams();
  const navigate = useNavigate();
  const groupsQuery = useBoardGroups({ poll: true });
  const canWrite = useTeamPermissions().can(TeamPermissions.BoardsWrite);

  const [query, setQuery] = useState("");
  const modalSessionRef = useRef(0);
  const nextModalSession = () => {
    modalSessionRef.current += 1;
    return modalSessionRef.current;
  };
  const teamSlugRef = useRef(teamSlug);
  useEffect(() => {
    teamSlugRef.current = teamSlug;
  }, [teamSlug]);
  const [createGroupSession, setCreateGroupSession] = useState<number | null>(null);

  const groups = useMemo(() => groupsQuery.data ?? [], [groupsQuery.data]);
  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    if (!q) return groups;
    return groups.filter(
      (g) =>
        g.name.toLowerCase().includes(q)
        || g.slug.toLowerCase().includes(q)
        || (g.description?.toLowerCase().includes(q) ?? false),
    );
  }, [groups, query]);

  return (
    <section className="ct">
      <div className="ct-head" style={{ paddingBottom: 14 }}>
        <div className="ct-crumbs">
          <span className="cur">AI Board</span>
        </div>
        <div className="ct-title-row">
          <div>
            <h1 className="ct-title">AI Board</h1>
            <div className="brd-list-sub">Organize boards by group (independent of Projects), create cards from workflows, and dispatch work to agents.</div>
          </div>
          <div className="ct-actions">
            {canWrite && (
              <button type="button" className="btn btn-primary" onClick={() => setCreateGroupSession(nextModalSession())}>
                <Ic.Plus size={14} /> New group
              </button>
            )}
          </div>
        </div>
      </div>

      <div className="ct-toolbar">
        <div className="ct-search">
          <Ic.Search size={13} />
          <input
            placeholder="Search board groups…"
            value={query}
            onChange={(e) => setQuery(e.target.value)}
          />
          {query && (
            <button
              type="button"
              className="brd-search-clear brd-search-clear-inline"
              onClick={() => setQuery("")}
              aria-label="Clear search"
            >
              <Ic.X size={11} />
            </button>
          )}
        </div>
        <div className="ct-spacer" />
        <span style={{ fontSize: 12, color: "var(--muted)" }}>
          {filtered.length} {filtered.length === 1 ? "group" : "groups"}
        </span>
      </div>

      <div className="ct-body">
        {groupsQuery.isLoading && (
          <div className="ct-empty">
            <div className="ct-empty-h">Loading board groups…</div>
          </div>
        )}

        {groupsQuery.error && (
          <div className="cn-banner cn-banner-err" style={{ margin: 16 }}>
            <div className="cn-banner-h">Couldn't load board groups</div>
            <div className="cn-banner-p">
              {groupsQuery.error instanceof ApiError ? groupsQuery.error.message : "Something went wrong. Please try again."}
            </div>
          </div>
        )}

        {!groupsQuery.isLoading && !groupsQuery.error && groups.length === 0 && (
          <div className="ct-empty" style={{ maxWidth: 460, margin: "48px auto", textAlign: "center" }}>
            <div className="ct-empty-h">No board groups yet</div>
            <div className="ct-empty-p">
              Create a group (e.g. Frontend, Backend) to hold 4-column AI boards and connect them to workflows using <code>board.*</code> nodes.
            </div>
            {canWrite && (
              <div style={{ marginTop: 14 }}>
                <button type="button" className="btn btn-primary" onClick={() => setCreateGroupSession(nextModalSession())}>
                  <Ic.Plus size={14} /> Create first group
                </button>
              </div>
            )}
          </div>
        )}

        {!groupsQuery.isLoading && groups.length > 0 && filtered.length === 0 && (
          <div className="ct-empty">
            <div className="ct-empty-h">No matching board groups</div>
            <div className="ct-empty-p">Try clearing your search filter.</div>
          </div>
        )}

        {filtered.length > 0 && (
          <div className="brd-group-grid">
            {filtered.map((g) => (
              <button
                key={g.id}
                type="button"
                className="brd-group-card"
                onClick={() =>
                  navigate({
                    to: "/teams/$teamSlug/boards/$groupSlug",
                    params: { teamSlug, groupSlug: g.slug },
                  })
                }
              >
                <div className="brd-group-card-head">
                  <span className="brd-group-card-title">
                    <Ic.Board size={14} />
                    <span>{g.name}</span>
                  </span>
                  <span className="brd-tab-count">
                    {g.boardCount} {g.boardCount === 1 ? "board" : "boards"}
                  </span>
                </div>

                {g.description ? (
                  <div className="brd-group-card-desc">{g.description}</div>
                ) : (
                  <div className="brd-group-card-desc is-empty">No description</div>
                )}

                <div className="brd-group-card-stats">
                  <span className="brd-stat-chip" data-status="PendingDispatch">
                    <span className="brd-stat-chip-l"><span className="brd-col-dot" /> Pending</span>
                    <span className="brd-stat-chip-n">{g.pendingDispatchCount}</span>
                  </span>
                  <span className="brd-stat-chip" data-status="InProgress">
                    <span className="brd-stat-chip-l"><span className="brd-col-dot" /> In progress</span>
                    <span className="brd-stat-chip-n">{g.inProgressCount}</span>
                  </span>
                  <span className="brd-stat-chip" data-status="PendingReview">
                    <span className="brd-stat-chip-l"><span className="brd-col-dot" /> Review</span>
                    <span className="brd-stat-chip-n">{g.pendingReviewCount}</span>
                  </span>
                  <span className="brd-stat-chip" data-status="Done">
                    <span className="brd-stat-chip-l"><span className="brd-col-dot" /> Done</span>
                    <span className="brd-stat-chip-n">{g.doneCount}</span>
                  </span>
                </div>
              </button>
            ))}
          </div>
        )}
      </div>

      {createGroupSession !== null && (() => {
        const session = createGroupSession;
        const capturedTeam = teamSlug;
        return (
          <BoardGroupModal
            key={session}
            mode="create"
            onClose={() => setCreateGroupSession((cur) => (cur === session ? null : cur))}
            onSaved={(saved) => {
              if (teamSlugRef.current !== capturedTeam) return;
              navigate({
                to: "/teams/$teamSlug/boards/$groupSlug",
                params: { teamSlug: capturedTeam, groupSlug: saved.slug },
              });
            }}
          />
        );
      })()}
    </section>
  );
}
