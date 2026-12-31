import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { createFileRoute, Link } from "@tanstack/react-router";
import { AlertCircle, ArrowLeft, Layers, Pencil, Plus, RefreshCw, Trash2, Users } from "lucide-react";
import { useState } from "react";

import { agentPoolsApi, type AgentPoolSummaryDto } from "@/api/agentPools";
import { ApiError } from "@/api/request";
import { InstanceLoadState } from "@/components/agents/instances/InstanceLoadState";
import { loadFailure } from "@/components/agents/instances/instanceStatus";
import { PoolMembersDrawer } from "@/components/agents/pools/PoolMembersDrawer";
import { PoolModal } from "@/components/agents/pools/PoolModal";
import { useConfirm } from "@/components/dialog";
import { useTeamPermissions } from "@/hooks/use-team-management";

export const Route = createFileRoute("/_app/teams/$teamSlug/agents/pools")({
  component: AgentPoolsPage,
});

function AgentPoolsPage() {
  const { teamSlug } = Route.useParams();
  const queryClient = useQueryClient();
  const confirm = useConfirm();
  const canWrite = useTeamPermissions().can("agents.write");

  const [modalState, setModalState] = useState<{ mode: "create" } | { mode: "edit"; pool: AgentPoolSummaryDto } | null>(null);
  const [membersPoolId, setMembersPoolId] = useState<string | null>(null);
  const [deleteError, setDeleteError] = useState<string | null>(null);

  const poolsQuery = useQuery({
    queryKey: ["agent-pools", teamSlug, "list"],
    queryFn: ({ signal }) => agentPoolsApi.list(signal),
    retry: false,
  });

  const deleteMutation = useMutation({
    mutationFn: (poolId: string) => agentPoolsApi.remove(poolId),
    onSuccess: () => {
      setDeleteError(null);
      void queryClient.invalidateQueries({ queryKey: ["agent-pools", teamSlug] });
    },
    onError: (err) => {
      setDeleteError(err instanceof ApiError ? err.message : "Couldn't delete agent pool.");
    },
  });

  const pools = poolsQuery.data ?? [];

  const handleDelete = async (pool: AgentPoolSummaryDto) => {
    if (!canWrite || deleteMutation.isPending) return;
    setDeleteError(null);
    const ok = await confirm({
      title: `Delete pool "${pool.name}"?`,
      message: "This removes the pool from dispatch selection. Pools with open dispatches cannot be deleted until those dispatches close.",
      confirmLabel: "Delete",
      destructive: true,
    });
    if (!ok) return;
    deleteMutation.mutate(pool.id);
  };

  return (
    <section className="ct ai-instances">
      <div className="ct-head">
        <div className="ct-crumbs">
          <Link className="crumb-link" to="/teams/$teamSlug/agents/instances" params={{ teamSlug }}>
            <ArrowLeft size={14} aria-hidden="true" />
            Agent instances
          </Link>
          <span className="ai-sep" aria-hidden="true">/</span>
          <span className="cur">Agent pools</span>
        </div>
        <div className="ct-title-row">
          <h1 className="ct-title">Agent pools</h1>
          <div className="ct-actions">
            <button
              type="button"
              className="btn btn-icon"
              aria-label="Refresh agent pools"
              title="Refresh agent pools"
              disabled={poolsQuery.isFetching}
              onClick={() => void poolsQuery.refetch()}
            >
              <RefreshCw size={14} className={poolsQuery.isFetching ? "ai-spin" : undefined} aria-hidden="true" />
            </button>
            {canWrite && (
              <button
                type="button"
                className="btn btn-primary"
                onClick={() => setModalState({ mode: "create" })}
              >
                <Plus size={14} aria-hidden="true" />
                New pool
              </button>
            )}
          </div>
        </div>
      </div>

      <div className="ct-body">
        <div className="ai-list-page">
          {deleteError && (
            <div className="ai-banner ai-banner-err" role="alert" style={{ marginTop: 0 }}>
              <AlertCircle size={14} aria-hidden="true" />
              <span>{deleteError}</span>
            </div>
          )}

          {poolsQuery.isError ? (
            <div className="ai-card ai-state-card">
              <InstanceLoadState status={loadFailure(poolsQuery.error)} onRetry={() => void poolsQuery.refetch()} />
            </div>
          ) : poolsQuery.isPending ? (
            <div className="ai-card ai-state-card">
              <InstanceLoadState status="loading" />
            </div>
          ) : pools.length === 0 ? (
            <div className="ai-card ai-state-card">
              <div className="ai-message" style={{ flexDirection: "column", gap: 10 }}>
                <span>No agent pools yet. Group Team pool instances to dispatch board cards automatically.</span>
                {canWrite && (
                  <button
                    type="button"
                    className="btn btn-primary"
                    onClick={() => setModalState({ mode: "create" })}
                  >
                    <Plus size={14} aria-hidden="true" />
                    Create your first pool
                  </button>
                )}
              </div>
            </div>
          ) : (
            <ul className="ai-list">
              {pools.map((pool) => {
                const selectorLabels = pool.defaultSelector?.requiredLabels ?? [];
                const selectorCaps = pool.defaultSelector?.requiredCapabilities ?? [];
                const selectorHarness = pool.defaultSelector?.preferredHarness ?? null;
                return (
                  <li key={pool.id}>
                    <article className="ai-instance-card">
                      <div className="ai-instance-top">
                        <div className="ai-instance-icon" data-host="cloud" aria-hidden="true">
                          <Layers size={18} />
                        </div>
                        <div className="ai-pool-metrics">
                          <span
                            className="ai-pill-scope ai-tnum"
                            data-eligible={pool.onlineAutoMemberCount > 0 ? "true" : undefined}
                          >
                            {pool.onlineAutoMemberCount} online auto
                          </span>
                          <span className="ai-pill-meta ai-tnum">
                            {pool.effectiveMemberCount}/{pool.memberCount} effective
                          </span>
                        </div>
                      </div>

                      <div className="ai-instance-title-row">
                        <strong className="ai-instance-name" title={pool.name}>{pool.name}</strong>
                        <code className="ai-id-chip">{pool.slug}</code>
                      </div>

                      <div className="ai-instance-body">
                        {pool.description && (
                          <p className="ai-instance-desc" title={pool.description}>{pool.description}</p>
                        )}
                        <div className="ai-instance-meta">
                          <span className="ai-pill-meta">Least busy</span>
                          {selectorHarness && (
                            <span className="ai-pill-meta">harness: {selectorHarness}</span>
                          )}
                          {selectorLabels.map((label) => (
                            <span key={`lbl:${label}`} className="ai-pill-meta">#{label}</span>
                          ))}
                          {selectorCaps.map((cap) => (
                            <span key={`cap:${cap}`} className="ai-pill-meta">cap: {cap}</span>
                          ))}
                        </div>
                      </div>

                      <div className="ai-instance-foot">
                        <div className="ai-pool-card-actions">
                          <button
                            type="button"
                            className="btn"
                            onClick={() => setMembersPoolId(pool.id)}
                          >
                            <Users size={13} aria-hidden="true" />
                            Members
                          </button>
                          {canWrite && (
                            <>
                              <button
                                type="button"
                                className="btn"
                                onClick={() => setModalState({ mode: "edit", pool })}
                              >
                                <Pencil size={13} aria-hidden="true" />
                                Edit
                              </button>
                              <button
                                type="button"
                                className="btn"
                                disabled={deleteMutation.isPending}
                                aria-label={`Delete ${pool.name}`}
                                onClick={() => void handleDelete(pool)}
                              >
                                <Trash2 size={13} aria-hidden="true" />
                                Delete
                              </button>
                            </>
                          )}
                        </div>
                      </div>
                    </article>
                  </li>
                );
              })}
            </ul>
          )}
        </div>
      </div>

      {modalState && (
        <PoolModal
          mode={modalState.mode}
          pool={modalState.mode === "edit" ? modalState.pool : undefined}
          onClose={() => setModalState(null)}
          onSaved={() => {
            void queryClient.invalidateQueries({ queryKey: ["agent-pools", teamSlug] });
          }}
        />
      )}

      {membersPoolId && (
        <PoolMembersDrawer
          poolId={membersPoolId}
          teamSlug={teamSlug}
          canWrite={canWrite}
          onClose={() => setMembersPoolId(null)}
          onSaved={() => {
            void queryClient.invalidateQueries({ queryKey: ["agent-pools", teamSlug] });
          }}
        />
      )}
    </section>
  );
}
